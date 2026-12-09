using Banned.Video.Core.Models;
using Banned.Video.Vulkan.Utils;
using System.Numerics;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>执行一个阶段（<c>LUMA</c> 或 <c>MAIN</c>）的 mpv <c>.hook</c> 多 Pass 序列：为每个已规划 Pass 建立管线、UBO 与描述符集，
///         按当帧纹理环境绑定输入并写入独立输出图像，支持 <c>//!SAVE</c> 命名纹理与 <c>//!OFFSET</c> 对齐。</para>
///     <para>Executes the mpv <c>.hook</c> multi-pass sequence of one stage (<c>LUMA</c> or <c>MAIN</c>): it builds a pipeline, UBO and
///         descriptor set per planned pass, binds inputs from the per-frame texture environment and writes a dedicated output image,
///         supporting <c>//!SAVE</c> named textures and <c>//!OFFSET</c> alignment.</para>
/// </summary>
/// <remarks>
///     <para>
///         建图期允许分配，执行期只查已缓存句柄并录制显式屏障，因此每帧零托管堆分配。所有中间图像使用
///         <c>VK_FORMAT_R16G16B16A16_SFLOAT</c>；读写分离由"每个 Pass 分配独立输出图像"保证。图像布局转换全部由本类型用显式
///         <c>vkCmdPipelineBarrier</c> 完成，RenderPass 的初始与最终布局保持一致。
///     </para>
///     <para>
///         Graph building may allocate while execution only looks up cached handles and records explicit barriers, so each frame
///         allocates nothing on the managed heap. Every intermediate image is <c>VK_FORMAT_R16G16B16A16_SFLOAT</c>, and read/write
///         separation comes from giving every pass its own output image. All layout transitions are recorded here with explicit
///         <c>vkCmdPipelineBarrier</c> calls, keeping render-pass initial and final layouts identical.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanHookStageGraph : IDisposable
{
    /// <summary>
    ///     <para>单个 Pass 允许采样的纹理数量上限；UBO 之外的绑定槽位为 <c>binding = 1..15</c>。</para>
    ///     <para>Upper bound on textures a single pass may sample; texture bindings occupy <c>binding = 1..15</c>.</para>
    /// </summary>
    internal const int MaxSampledTextures = 15;

    /// <summary>
    ///     <para>与 <c>VulkanGlsl450Rewriter</c> 的 <c>uTexInfo[16]</c> 保持一致的纹理信息数组长度。</para>
    ///     <para>Length of the texture-info array, matching <c>uTexInfo[16]</c> in <c>VulkanGlsl450Rewriter</c>.</para>
    /// </summary>
    internal const int TexInfoArrayLength = 16;

    /// <summary>
    ///     <para>单个帧槽 hook UBO 的数据字节数：<c>uOutputInfo</c> + <c>uFrameInfo</c> + <c>uTexInfo[16]</c>，共 18 个 <c>vec4</c>。</para>
    ///     <para>Data bytes of one frame slot in the hook UBO: <c>uOutputInfo</c> + <c>uFrameInfo</c> + <c>uTexInfo[16]</c>, 18 <c>vec4</c> values.</para>
    /// </summary>
    internal const uint HookUniformDataSize = (2 + TexInfoArrayLength) * 16;

    private const int FullscreenVertexCount = 3;
    private const int FrameSlotCount = 2;
    private const VkFormat GraphFormat = VkFormat.R16G16B16A16Sfloat;

    private static readonly byte[] s_mainEntryPoint = "main\0"u8.ToArray();

    private readonly VulkanContext _context;
    private readonly RenderPassCache _renderPassCache;
    private readonly VkShaderModule _vertexModule;
    private readonly List<Node> _nodes = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private VkExtent2D _outputExtent;
    private Slot? _outputSlot;
    private uint _uniformOffsetAlignment;
    private bool _disposed;

    /// <summary>
    ///     <para>创建阶段执行器并准备空的执行序列。</para>
    ///     <para>Creates the stage executor and prepares an empty execution sequence.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    /// <param name="renderPassCache">
    ///     <para>与主渲染器共享的渲染通道缓存。</para>
    ///     <para>The render-pass cache shared with the main renderer.</para>
    /// </param>
    /// <param name="vertexModule">
    ///     <para>全屏三角形顶点着色器模块；由调用方持有并在本对象之后释放。</para>
    ///     <para>The fullscreen-triangle vertex shader module; owned by the caller and released after this object.</para>
    /// </param>
    internal VulkanHookStageGraph(VulkanContext context, RenderPassCache renderPassCache, VkShaderModule vertexModule)
    {
        _context         = context;
        _renderPassCache = renderPassCache;
        _vertexModule    = vertexModule;
    }

    /// <summary>
    ///     <para>获取该阶段最终输出的图像视图；没有可执行 Pass 时为 <see cref="VkImageView.Null" />。</para>
    ///     <para>Gets the image view of the stage's final output, or <see cref="VkImageView.Null" /> when no pass is executable.</para>
    /// </summary>
    internal VkImageView OutputView => _outputSlot?.View ?? VkImageView.Null;

    /// <summary>
    ///     <para>获取该阶段最终输出的采样描述符集；没有可执行 Pass 时为 <see cref="VkDescriptorSet.Null" />。</para>
    ///     <para>Gets the sampled descriptor set of the stage's final output, or <see cref="VkDescriptorSet.Null" /> when no pass is executable.</para>
    /// </summary>
    internal VkDescriptorSet OutputDescriptor => _outputSlot?.DescriptorSet ?? VkDescriptorSet.Null;

    /// <summary>
    ///     <para>获取该阶段最终输出宽度（像素）；没有可执行 Pass 时为 0。</para>
    ///     <para>Gets the final output width in pixels, or 0 when no pass is executable.</para>
    /// </summary>
    internal int OutputWidth => _outputSlot?.Width ?? 0;

    /// <summary>
    ///     <para>获取该阶段最终输出高度（像素）；没有可执行 Pass 时为 0。</para>
    ///     <para>Gets the final output height in pixels, or 0 when no pass is executable.</para>
    /// </summary>
    internal int OutputHeight => _outputSlot?.Height ?? 0;

    /// <summary>
    ///     <para>获取实际建立的 Pass 节点数量。</para>
    ///     <para>Gets the number of pass nodes actually built.</para>
    /// </summary>
    internal int NodeCount => _nodes.Count;

    /// <summary>
    ///     <para>获取该阶段是否需要建立额外的描述符集布局：任一 Pass 的绑定数量决定 <c>binding 1..N</c> 的最大值。</para>
    ///     <para>Gets the sampled binding count this stage requires: the largest binding count across its passes drives <c>binding 1..N</c>.</para>
    /// </summary>
    internal int RequiredSampledBindings { get; private set; }

    /// <summary>
    ///     <para>按建图结果重建执行序列：为每个 Pass 编译 SPIR-V、创建管线与 UBO、分配输出图像，并按纹理环境解析绑定来源。</para>
    ///     <para>Rebuilds the execution sequence from the plan: compiles SPIR-V, creates pipelines and UBOs, allocates output images, and resolves binding sources from the texture environment.</para>
    /// </summary>
    /// <param name="plan">
    ///     <para>建图期规划结果；<see cref="HookGraphPlan.HasWork" /> 为假时释放既有序列并返回 <see langword="true" />。</para>
    ///     <para>The build-time plan; when <see cref="HookGraphPlan.HasWork" /> is false this method releases any existing sequence and returns <see langword="true" />.</para>
    /// </param>
    /// <param name="shader">
    ///     <para>提供每个 Pass 原始 GLSL 代码体的着色器模型。</para>
    ///     <para>The shader model supplying each pass's raw GLSL body.</para>
    /// </param>
    /// <param name="inputSlot">
    ///     <para>阶段初始主槽；本类型只引用，不拥有它。</para>
    ///     <para>The stage's initial main slot; referenced but not owned by this type.</para>
    /// </param>
    /// <param name="createDescriptorSetLayout">
    ///     <para>按采样绑定数量创建描述符集布局的工厂；缓存命中时由调用方复用。</para>
    ///     <para>Factory creating a descriptor set layout for a sampled-binding count; the caller reuses cached layouts on hits.</para>
    /// </param>
    /// <param name="compiler">
    ///     <para>用于把改写后的 GLSL 编译为 SPIR-V 的编译器。</para>
    ///     <para>The compiler used to turn rewritten GLSL into SPIR-V.</para>
    /// </param>
    /// <param name="diagnosticMessage">
    ///     <para>建图失败时接收原因文本；成功时为 <see langword="null" />。</para>
    ///     <para>Receives the failure reason, or <see langword="null" /> on success.</para>
    /// </param>
    /// <param name="externalSlots">
    ///     <para>阶段开始前已存在的命名纹理槽（例如把 <c>LUMA</c> 输出暴露给 <c>MAIN</c> 的 <c>//!BIND LUMA</c>）；
    ///         先于阶段主槽写入，主槽与 <c>HOOKED</c> 的同名项随后覆盖。</para>
    ///     <para>Named texture slots that already exist before the stage starts (for example exposing the <c>LUMA</c> output to
    ///         <c>//!BIND LUMA</c> in <c>MAIN</c>); they are seeded before the stage main slots, whose same-named entries overwrite them.</para>
    /// </param>
    /// <param name="outputExtent">
    ///     <para>最终呈现目标尺寸，写入 <c>OUTPUT_size</c> / <c>OUTPUT_pt</c>；任一维为 0 时回退到各 Pass 自身输出尺寸。</para>
    ///     <para>The final presentation target size written into <c>OUTPUT_size</c> / <c>OUTPUT_pt</c>; when either dimension is 0 the pass output size is used instead.</para>
    /// </param>
    /// <returns>
    ///     <para>全部 Pass 建图成功时为 <see langword="true" />；失败时本次建图资源已释放，调用方应回退直通路径。</para>
    ///     <para><see langword="true" /> when every pass built successfully; on failure this build's resources are released and the caller should fall back to pass-through.</para>
    /// </returns>
    internal bool TryBuild(
        HookGraphPlan plan, MpvHookShader shader, Slot inputSlot,
        Func<int, VkDescriptorSetLayout> createDescriptorSetLayout,
        ShadercCompiler compiler, out string? diagnosticMessage,
        IReadOnlyList<NamedSlot>? externalSlots = null,
        VkExtent2D outputExtent = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(createDescriptorSetLayout);

        diagnosticMessage = null;
        ReleaseNodes();

        if (!plan.HasWork) return true;

        _slots.Clear();
        _outputExtent = outputExtent;

        // 外部槽先写入，阶段主槽随后覆盖同名项，保证 HOOKED/主槽语义优先于外部注入。
        if (externalSlots is not null)
        {
            for (int i = 0; i < externalSlots.Count; i++)
            {
                NamedSlot external = externalSlots[i];
                _slots[external.Name] = external.Value;
            }
        }

        _slots["HOOKED"]                  = inputSlot;
        _slots[StageMainName(plan.Stage)] = inputSlot;

        try
        {
            for (int i = 0; i < plan.Passes.Count; i++)
            {
                HookPlannedPass planned = plan.Passes[i];
                MpvHookPass pass = shader.Passes[planned.PassIndex];

                if (planned.Bindings.Count > MaxSampledTextures)
                {
                    throw new NotSupportedException(
                        $"Pass {planned.PassIndex} 需要 {planned.Bindings.Count} 个纹理绑定，超过上限 {MaxSampledTextures}。");
                }

                VkDescriptorSetLayout layout = createDescriptorSetLayout(planned.Bindings.Count);
                string glsl = VulkanGlsl450Rewriter.Rewrite(pass, plan.Stage);
                ReadOnlyMemory<byte> spirv = compiler.CompileFragment(glsl, $"{shader.Name}#pass{planned.PassIndex}");

                Node node = BuildNode(planned, spirv.Span, layout);
                _nodes.Add(node);

                if (planned.Bindings.Count > RequiredSampledBindings)
                    RequiredSampledBindings = planned.Bindings.Count;

                Slot outputSlot = new(node.OutputImage, node.OutputView, node.OutputSampler,
                                      node.DescriptorSet, planned.OutputWidth, planned.OutputHeight);

                if (planned.OverwritesCurrentStage)
                {
                    _slots["HOOKED"]                  = outputSlot;
                    _slots[StageMainName(plan.Stage)] = outputSlot;
                    _outputSlot                       = outputSlot;
                }
                else
                {
                    _slots[planned.SaveTarget] = outputSlot;
                }
            }

            // 全部 Pass 只写旁路纹理时，阶段输出回退到执行前的主槽。
            _outputSlot ??= inputSlot;
            return true;
        }
        catch (Exception exception)
        {
            // 建图失败不向渲染循环抛异常：记录原因、释放本次建图已创建的资源，由调用方回退直通路径。
            diagnosticMessage = exception.Message;
            ReleaseNodes();
            return false;
        }
    }

    /// <summary>
    ///     <para>录制该阶段的全部 Pass：逐节点写入 UBO、转换布局、绑定描述符集并绘制。</para>
    ///     <para>Records every pass of the stage: writes the UBO, transitions layouts, binds the descriptor set, and draws for each node.</para>
    /// </summary>
    /// <param name="cmd"><para>处于录制状态的命令缓冲。</para><para>Command buffer currently in recording state.</para></param>
    /// <param name="frameSlot"><para>当前帧槽索引，用于写入对应槽的 UBO 副本。</para><para>Current frame slot index, selecting the UBO copy to write.</para></param>
    /// <param name="frameNumber"><para>呈现帧序号，供 <c>frame</c> 变量使用。</para><para>Presented frame index for the <c>frame</c> variable.</para></param>
    /// <param name="randomSeed"><para>本帧随机种子，供 <c>random</c> 变量使用。</para><para>Per-frame random seed for the <c>random</c> variable.</para></param>
    internal void Record(VkCommandBuffer cmd, int frameSlot, long frameNumber, float randomSeed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)frameSlot >= FrameSlotCount) throw new ArgumentOutOfRangeException(nameof(frameSlot), frameSlot, "帧槽索引超出范围。");

        for (int i = 0; i < _nodes.Count; i++)
        {
            Node node = _nodes[i];

            WriteHookUniforms(node, frameSlot, frameNumber, randomSeed);

            TransitionToColorAttachment(cmd, node.OutputImage, node.OutputLayout);
            node.OutputLayout = VkImageLayout.ColorAttachmentOptimal;

            BeginPass(cmd, node.Framebuffer, node.OutputWidth, node.OutputHeight);
            _context.DeviceApi.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, node.Pipeline);

            _context.DeviceApi.vkCmdBindDescriptorSets(
                cmd, VkPipelineBindPoint.Graphics, node.PipelineLayout, 0,
                node.DescriptorSets.AsSpan(frameSlot, 1));

            _context.DeviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
            _context.DeviceApi.vkCmdEndRenderPass(cmd);

            // 本节点输出可能被链内后续 Pass 采样，必须在下一节点录制前就转入只读布局；
            // 延迟到整条链结束会让后续 Pass 采样到仍处于附件布局的图像（验证层报 layout 不匹配）。
            TransitionToShaderRead(cmd, node.OutputImage, node.OutputLayout);
            node.OutputLayout = VkImageLayout.ShaderReadOnlyOptimal;
        }
    }

    /// <summary>
    ///     <para>释放全部 Pass 节点，保留顶点着色器模块。</para>
    ///     <para>Releases every pass node, keeping the vertex shader module.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ReleaseNodes();
    }

    private Node BuildNode(HookPlannedPass planned, ReadOnlySpan<byte> spirv, VkDescriptorSetLayout descriptorSetLayout)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        // 节点在 TryBuild 里 _nodes.Add 之后才对外可见，因此建图中途失败必须在此自行逆序回收：
        // 任何一步抛出后，外层 ReleaseNodes 看不到这个半成品节点。
        VkShaderModule fragmentModule   = VkShaderModule.Null;
        VkPipelineLayout pipelineLayout = VkPipelineLayout.Null;
        VkPipeline pipeline             = VkPipeline.Null;
        VkImage image                   = VkImage.Null;
        VkDeviceMemory memory           = VkDeviceMemory.Null;
        VkSampler outputSampler         = VkSampler.Null;
        VkImageView view                = VkImageView.Null;
        VkFramebuffer framebuffer       = VkFramebuffer.Null;
        VkDescriptorPool descriptorPool = VkDescriptorPool.Null;
        UniformBlock uniform            = default;

        try
        {
            fragmentModule   = CreateShaderModule(spirv);
            pipelineLayout   = CreatePipelineLayout(descriptorSetLayout);

            VkRenderPass renderPass = _renderPassCache.GetIntermediate(GraphFormat);
            pipeline        = CreatePipeline(renderPass, pipelineLayout, fragmentModule, planned.PassIndex);
            image           = CreateImage((uint)planned.OutputWidth, (uint)planned.OutputHeight);
            memory          = AllocateAndBindMemory(deviceApi, image);
            outputSampler   = CreateSampler(deviceApi);
            view            = CreateImageView(deviceApi, image);
            framebuffer     = CreateFramebuffer(renderPass, view, planned.OutputWidth, planned.OutputHeight);
            descriptorPool  = CreateDescriptorPool(deviceApi, planned.Bindings.Count);

            VkDescriptorSet[] descriptorSets = AllocateDescriptorSets(deviceApi, descriptorPool, descriptorSetLayout);
            uniform = CreateUniformBlock(deviceApi);

            Node node = new(planned, pipeline, pipelineLayout, image, memory, view, framebuffer,
                            descriptorPool, descriptorSets, uniform, outputSampler);

            BindNodeDescriptors(node);
            WriteHookUniforms(node, 0, 0, 0f);
            WriteHookUniforms(node, 1, 0, 0f);

            return node;
        }
        catch
        {
            // 依赖逆序销毁：描述符集随池一起释放，framebuffer → view → sampler → image → memory，pipeline → pipelineLayout。
            // AllocateAndBindMemory 与 CreateUniformBlock 已各自清理失败前分配的资源，这里只处理已成功返回的句柄。
            uniform.Release(deviceApi);
            if (descriptorPool.IsNotNull) deviceApi.vkDestroyDescriptorPool(descriptorPool);
            if (framebuffer.IsNotNull) deviceApi.vkDestroyFramebuffer(framebuffer);
            if (view.IsNotNull) deviceApi.vkDestroyImageView(view);
            if (outputSampler.IsNotNull) deviceApi.vkDestroySampler(outputSampler);
            if (image.IsNotNull) deviceApi.vkDestroyImage(image);
            if (memory.IsNotNull) deviceApi.vkFreeMemory(memory);
            if (pipeline.IsNotNull) deviceApi.vkDestroyPipeline(pipeline);
            if (pipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(pipelineLayout);
            throw;
        }
        finally
        {
            // 管线创建后不再需要模块，成功与失败路径都在此处统一销毁。
            if (fragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(fragmentModule);
        }
    }

    // 描述符集只在建图期写入一次：binding 0 为 UBO，binding 1..N 为已解析的输入纹理。
    private void BindNodeDescriptors(Node node)
    {
        int bindingCount = node.Plan.Bindings.Count;

        // 每个帧槽绑定到自己的 UBO 切片；范围限制为该槽数据长度，避免着色器读到相邻槽。
        VkDescriptorBufferInfo* bufferInfos = stackalloc VkDescriptorBufferInfo[FrameSlotCount];
        for (int slot = 0; slot < FrameSlotCount; slot++)
        {
            bufferInfos[slot] = new VkDescriptorBufferInfo
            {
                buffer = node.Uniform.Buffer,
                offset = (ulong)node.Uniform.Stride * (ulong)slot,
                range  = HookUniformDataSize,
            };
        }

        VkDescriptorImageInfo* imageInfos = stackalloc VkDescriptorImageInfo[Math.Max(bindingCount, 1)];
        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[bindingCount + 1];

        writes[0] = new VkWriteDescriptorSet
        {
            dstSet          = node.DescriptorSets[0],
            dstBinding      = 0,
            descriptorCount = 1,
            descriptorType  = VkDescriptorType.UniformBuffer,
            pBufferInfo     = &bufferInfos[0],
        };

        for (int i = 0; i < bindingCount; i++)
        {
            Slot slot = _slots[node.Plan.Bindings[i]];

            imageInfos[i] = new VkDescriptorImageInfo
            {
                sampler     = slot.Sampler,
                imageView   = slot.View,
                imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
            };

            writes[i + 1] = new VkWriteDescriptorSet
            {
                dstSet          = node.DescriptorSets[0],
                dstBinding      = 1 + (uint)i,
                descriptorCount = 1,
                descriptorType  = VkDescriptorType.CombinedImageSampler,
                pImageInfo      = &imageInfos[i],
            };
        }

        _context.DeviceApi.vkUpdateDescriptorSets((uint)(bindingCount + 1), writes, 0, null);

        // 第二个帧槽的描述符集内容相同，只有 UBO 偏移不同，因此替换目标集与 bufferInfo 后重放同一批写入。
        if (node.DescriptorSets[1].IsNotNull)
        {
            writes[0].pBufferInfo = &bufferInfos[1];
            for (int i = 0; i <= bindingCount; i++) writes[i].dstSet = node.DescriptorSets[1];
            _context.DeviceApi.vkUpdateDescriptorSets((uint)(bindingCount + 1), writes, 0, null);
        }
    }

    // 每帧只写入已持久映射的 UBO 副本：OUTPUT 信息、frame/random/对齐偏移与各绑定尺寸及其倒数。
    // OUTPUT_size 必须是最终呈现目标尺寸，与 //!WIDTH 求值保持同一套；缺失任一维时整体回退该 Pass 输出尺寸，避免宽高混用两套来源。
    private void WriteHookUniforms(Node node, int frameSlot, long frameNumber, float randomSeed)
    {
        int outputWidth  = (int)_outputExtent.width;
        int outputHeight = (int)_outputExtent.height;
        if (outputWidth == 0 || outputHeight == 0)
        {
            outputWidth  = node.OutputWidth;
            outputHeight = node.OutputHeight;
        }

        Span<Vector4> data = stackalloc Vector4[2 + TexInfoArrayLength];
        data[0] = new Vector4(outputWidth, outputHeight,
                              outputWidth > 0 ? 1f / outputWidth : 0f,
                              outputHeight > 0 ? 1f / outputHeight : 0f);
        data[1] = new Vector4(frameNumber, randomSeed, node.Plan.AlignOffset.X, node.Plan.AlignOffset.Y);

        for (int i = 0; i < node.Plan.BindingTextureInfo.Count && i < TexInfoArrayLength; i++)
        {
            data[2 + i] = node.Plan.BindingTextureInfo[i];
        }

        byte* destination = (byte*)node.Uniform.MappedPointer + node.Uniform.Stride * frameSlot;
        fixed (Vector4* source = data)
        {
            Buffer.MemoryCopy(source, destination, node.Uniform.Stride, HookUniformDataSize);
        }
    }

    private UniformBlock CreateUniformBlock(VkDeviceApi deviceApi)
    {
        // 两个帧槽共用一块缓冲，第二个槽必须按设备的 minUniformBufferOffsetAlignment 对齐才能作为 UBO 绑定偏移；
        // 直接按数据长度切片在多数设备上（对齐要求 256）不合法。
        uint stride = AlignUp(HookUniformDataSize, ResolveUniformBufferOffsetAlignment());

        VkBufferCreateInfo bufferInfo = new()
        {
            size        = stride * FrameSlotCount,
            usage       = VkBufferUsageFlags.UniformBuffer,
            sharingMode = VkSharingMode.Exclusive,
        };

        VkResult createResult = deviceApi.vkCreateBuffer(in bufferInfo, out VkBuffer buffer);
        VulkanApi.CheckResult(createResult, "创建 hook UBO 失败。");

        deviceApi.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements requirements);
        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(
            _context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        VkMemoryAllocateInfo allocateInfo = new()
        {
            allocationSize  = requirements.size,
            memoryTypeIndex = FindHostVisibleMemoryType(requirements.memoryTypeBits, memoryProperties),
        };

        VkResult allocateResult = deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory);
        if (allocateResult != VkResult.Success)
        {
            deviceApi.vkDestroyBuffer(buffer);
            VulkanApi.CheckResult(allocateResult, "为 hook UBO 分配内存失败。");
        }

        VkResult bindResult = deviceApi.vkBindBufferMemory(buffer, memory, 0);
        if (bindResult != VkResult.Success)
        {
            deviceApi.vkFreeMemory(memory);
            deviceApi.vkDestroyBuffer(buffer);
            VulkanApi.CheckResult(bindResult, "绑定 hook UBO 内存失败。");
        }

        void* mapped = null;
        VkResult mapResult = deviceApi.vkMapMemory(memory, 0, VulkanApi.VK_WHOLE_SIZE, VkMemoryMapFlags.None, &mapped);
        if (mapResult != VkResult.Success)
        {
            deviceApi.vkFreeMemory(memory);
            deviceApi.vkDestroyBuffer(buffer);
            VulkanApi.CheckResult(mapResult, "映射 hook UBO 内存失败。");
        }

        return new UniformBlock(buffer, memory, (IntPtr)mapped, stride);
    }

    // 每个 Pass 的 UBO 都按设备对齐要求切片，第二个帧槽以 stride 为描述符偏移。
    private uint ResolveUniformBufferOffsetAlignment()
    {
        if (_uniformOffsetAlignment > 0) return _uniformOffsetAlignment;

        VkPhysicalDeviceLimits limits = _context.InstanceApi
            .vkGetPhysicalDeviceProperties(_context.PhysicalDevice).limits;
        ulong alignment = limits.minUniformBufferOffsetAlignment;
        if (alignment == 0) alignment = 1;

        _uniformOffsetAlignment = alignment > uint.MaxValue ? uint.MaxValue : (uint)alignment;
        return _uniformOffsetAlignment;
    }

    private static uint AlignUp(uint value, uint alignment) =>
        alignment <= 1 ? value : checked((value + alignment - 1) / alignment * alignment);

    private static uint FindHostVisibleMemoryType(uint memoryTypeBits, VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) == 0) continue;

            VkMemoryPropertyFlags flags = memoryProperties.memoryTypes[i].propertyFlags;
            if ((flags & VkMemoryPropertyFlags.HostVisible) != 0 && (flags & VkMemoryPropertyFlags.HostCoherent) != 0)
                return (uint)i;
        }

        throw new NotSupportedException("未找到满足 hook UBO 要求的 HostVisible|HostCoherent 内存类型。");
    }

    private void ReleaseNodes()
    {
        bool hasDevice = _context.HasDevice;

        for (int i = 0; i < _nodes.Count; i++)
        {
            Node node = _nodes[i];
            if (!hasDevice) continue;

            VkDeviceApi deviceApi = _context.DeviceApi;
            node.Uniform.Release(deviceApi);
            if (node.DescriptorPool.IsNotNull) deviceApi.vkDestroyDescriptorPool(node.DescriptorPool);
            if (node.Framebuffer.IsNotNull) deviceApi.vkDestroyFramebuffer(node.Framebuffer);
            if (node.OutputView.IsNotNull) deviceApi.vkDestroyImageView(node.OutputView);
            if (node.OutputSampler.IsNotNull) deviceApi.vkDestroySampler(node.OutputSampler);
            if (node.OutputImage.IsNotNull) deviceApi.vkDestroyImage(node.OutputImage);
            if (node.OutputMemory.IsNotNull) deviceApi.vkFreeMemory(node.OutputMemory);
            if (node.Pipeline.IsNotNull) deviceApi.vkDestroyPipeline(node.Pipeline);
            if (node.PipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(node.PipelineLayout);
        }

        _nodes.Clear();
        _slots.Clear();
        _outputSlot            = null;
        RequiredSampledBindings = 0;
    }

    private static string StageMainName(MpvHookStage stage) => stage == MpvHookStage.Luma ? "LUMA" : "MAIN";

    private VkShaderModule CreateShaderModule(ReadOnlySpan<byte> spirv)
    {
        VkResult result = _context.DeviceApi.vkCreateShaderModule(spirv, null, out VkShaderModule module);
        VulkanApi.CheckResult(result, "创建 hook Pass 着色器模块失败。");
        return module;
    }

    private VkPipelineLayout CreatePipelineLayout(VkDescriptorSetLayout descriptorSetLayout)
    {
        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[1];
        setLayouts[0] = descriptorSetLayout;

        VkPipelineLayoutCreateInfo createInfo = new()
        {
            setLayoutCount = 1,
            pSetLayouts    = setLayouts,
        };

        VkResult result = _context.DeviceApi.vkCreatePipelineLayout(in createInfo, out VkPipelineLayout layout);
        VulkanApi.CheckResult(result, "创建 hook Pass 管线布局失败。");
        return layout;
    }

    private VkPipeline CreatePipeline(
        VkRenderPass renderPass, VkPipelineLayout pipelineLayout, VkShaderModule fragmentModule, int passIndex)
    {
        VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[2];

        fixed (byte* entryPoint = s_mainEntryPoint)
        {
            stages[0] = new VkPipelineShaderStageCreateInfo
            {
                stage  = VkShaderStageFlags.Vertex,
                module = _vertexModule,
                pName  = entryPoint,
            };

            stages[1] = new VkPipelineShaderStageCreateInfo
            {
                stage  = VkShaderStageFlags.Fragment,
                module = fragmentModule,
                pName  = entryPoint,
            };

            VkPipelineVertexInputStateCreateInfo vertexInput = new();
            VkPipelineInputAssemblyStateCreateInfo inputAssembly = new()
            {
                topology               = VkPrimitiveTopology.TriangleList,
                primitiveRestartEnable = false,
            };
            VkPipelineViewportStateCreateInfo viewportState = new() { viewportCount = 1, scissorCount = 1 };
            VkPipelineRasterizationStateCreateInfo rasterization = new()
            {
                depthClampEnable        = false,
                rasterizerDiscardEnable = false,
                polygonMode             = VkPolygonMode.Fill,
                cullMode                = VkCullModeFlags.None,
                frontFace               = VkFrontFace.CounterClockwise,
                depthBiasEnable         = false,
                lineWidth               = 1f,
            };
            VkPipelineMultisampleStateCreateInfo multisample = new()
            {
                rasterizationSamples = VkSampleCountFlags.Count1,
                sampleShadingEnable  = false,
            };
            VkPipelineColorBlendAttachmentState blendAttachment = new()
            {
                blendEnable         = false,
                srcColorBlendFactor = VkBlendFactor.One,
                dstColorBlendFactor = VkBlendFactor.Zero,
                colorBlendOp        = VkBlendOp.Add,
                srcAlphaBlendFactor = VkBlendFactor.One,
                dstAlphaBlendFactor = VkBlendFactor.Zero,
                alphaBlendOp        = VkBlendOp.Add,
                colorWriteMask      = VkColorComponentFlags.All,
            };
            VkPipelineColorBlendStateCreateInfo colorBlend = new()
            {
                logicOpEnable   = false,
                logicOp         = VkLogicOp.Copy,
                attachmentCount = 1,
                pAttachments    = &blendAttachment,
            };

            VkDynamicState* dynamicStates = stackalloc VkDynamicState[2];
            dynamicStates[0] = VkDynamicState.Viewport;
            dynamicStates[1] = VkDynamicState.Scissor;

            VkPipelineDynamicStateCreateInfo dynamicState = new()
            {
                dynamicStateCount = 2,
                pDynamicStates    = dynamicStates,
            };

            VkGraphicsPipelineCreateInfo createInfo = new()
            {
                stageCount          = 2,
                pStages             = stages,
                pVertexInputState   = &vertexInput,
                pInputAssemblyState = &inputAssembly,
                pViewportState      = &viewportState,
                pRasterizationState = &rasterization,
                pMultisampleState   = &multisample,
                pColorBlendState    = &colorBlend,
                pDynamicState       = &dynamicState,
                layout              = pipelineLayout,
                renderPass          = renderPass,
                subpass             = 0,
                basePipelineHandle  = VkPipeline.Null,
                basePipelineIndex   = -1,
            };

            VkPipeline pipeline = VkPipeline.Null;
            VkResult result = _context.DeviceApi.vkCreateGraphicsPipelines(VkPipelineCache.Null, 1, &createInfo, &pipeline);
            VulkanApi.CheckResult(result, $"创建 hook Pass {passIndex} 图形管线失败。");
            return pipeline;
        }
    }

    private VkImage CreateImage(uint width, uint height)
    {
        VkImageCreateInfo createInfo = new()
        {
            imageType     = VkImageType.Image2D,
            format        = GraphFormat,
            extent        = new VkExtent3D(width, height, 1),
            mipLevels     = 1,
            arrayLayers   = 1,
            samples       = VkSampleCountFlags.Count1,
            tiling        = VkImageTiling.Optimal,
            usage         = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
            sharingMode   = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };

        VkResult result = _context.DeviceApi.vkCreateImage(in createInfo, out VkImage image);
        VulkanApi.CheckResult(result, $"创建 hook Pass 输出图像 {width}x{height} 失败。");
        return image;
    }

    private VkDeviceMemory AllocateAndBindMemory(VkDeviceApi deviceApi, VkImage image)
    {
        deviceApi.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);

        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(
            _context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        VkMemoryAllocateInfo allocateInfo = new()
        {
            allocationSize  = requirements.size,
            memoryTypeIndex = FindDeviceLocalMemoryType(requirements.memoryTypeBits, memoryProperties),
        };

        VkResult result = deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory);
        VulkanApi.CheckResult(result, "为 hook Pass 输出图像分配内存失败。");

        VkResult bindResult = deviceApi.vkBindImageMemory(image, memory, 0);
        if (bindResult != VkResult.Success)
        {
            deviceApi.vkFreeMemory(memory);
            VulkanApi.CheckResult(bindResult, "绑定 hook Pass 输出图像内存失败。");
        }

        return memory;
    }

    private static uint FindDeviceLocalMemoryType(uint memoryTypeBits, VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) == 0) continue;
            if ((memoryProperties.memoryTypes[i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) != 0) return (uint)i;
        }

        throw new NotSupportedException("未找到满足 hook Pass 输出图像要求的 DeviceLocal 内存类型。");
    }

    private static VkSampler CreateSampler(VkDeviceApi deviceApi)
    {
        VkSamplerCreateInfo createInfo = new()
        {
            magFilter        = VkFilter.Linear,
            minFilter        = VkFilter.Linear,
            mipmapMode       = VkSamplerMipmapMode.Linear,
            addressModeU     = VkSamplerAddressMode.ClampToEdge,
            addressModeV     = VkSamplerAddressMode.ClampToEdge,
            addressModeW     = VkSamplerAddressMode.ClampToEdge,
            mipLodBias       = 0f,
            anisotropyEnable = false,
            maxAnisotropy    = 1f,
            compareEnable    = false,
            compareOp        = VkCompareOp.Always,
            minLod           = 0f,
            maxLod           = 0f,
            borderColor      = VkBorderColor.FloatOpaqueBlack,
        };

        VkResult result = deviceApi.vkCreateSampler(in createInfo, out VkSampler sampler);
        VulkanApi.CheckResult(result, "创建 hook Pass 采样器失败。");
        return sampler;
    }

    private static VkImageView CreateImageView(VkDeviceApi deviceApi, VkImage image)
    {
        VkImageViewCreateInfo createInfo = new()
        {
            image            = image,
            viewType         = VkImageViewType.Image2D,
            format           = GraphFormat,
            components       = VkComponentMapping.Identity,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };

        VkResult result = deviceApi.vkCreateImageView(in createInfo, out VkImageView view);
        VulkanApi.CheckResult(result, "创建 hook Pass 图像视图失败。");
        return view;
    }

    private VkFramebuffer CreateFramebuffer(VkRenderPass renderPass, VkImageView view, int width, int height)
    {
        VkFramebufferCreateInfo createInfo = new()
        {
            renderPass      = renderPass,
            attachmentCount = 1,
            pAttachments    = &view,
            width           = (uint)width,
            height          = (uint)height,
            layers          = 1,
        };

        VkResult result = _context.DeviceApi.vkCreateFramebuffer(in createInfo, out VkFramebuffer framebuffer);
        VulkanApi.CheckResult(result, "创建 hook Pass 帧缓冲失败。");
        return framebuffer;
    }

    private static VkDescriptorPool CreateDescriptorPool(VkDeviceApi deviceApi, int sampledBindingCount)
    {
        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[2];
        poolSizes[0] = new VkDescriptorPoolSize(VkDescriptorType.UniformBuffer, FrameSlotCount);
        poolSizes[1] = new VkDescriptorPoolSize(
            VkDescriptorType.CombinedImageSampler, (uint)(Math.Max(sampledBindingCount, 1) * FrameSlotCount));

        VkDescriptorPoolCreateInfo createInfo = new()
        {
            maxSets       = FrameSlotCount,
            poolSizeCount = 2,
            pPoolSizes    = poolSizes,
        };

        VkResult result = deviceApi.vkCreateDescriptorPool(in createInfo, out VkDescriptorPool pool);
        VulkanApi.CheckResult(result, "创建 hook Pass 描述符池失败。");
        return pool;
    }

    private static VkDescriptorSet[] AllocateDescriptorSets(
        VkDeviceApi deviceApi, VkDescriptorPool pool, VkDescriptorSetLayout layout)
    {
        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[FrameSlotCount];
        for (int i = 0; i < FrameSlotCount; i++) setLayouts[i] = layout;

        VkDescriptorSetAllocateInfo allocateInfo = new()
        {
            descriptorPool     = pool,
            descriptorSetCount = FrameSlotCount,
            pSetLayouts        = setLayouts,
        };

        VkDescriptorSet* sets = stackalloc VkDescriptorSet[FrameSlotCount];
        VkResult result = deviceApi.vkAllocateDescriptorSets(allocateInfo, sets);
        VulkanApi.CheckResult(result, "分配 hook Pass 描述符集失败。");

        VkDescriptorSet[] managed = new VkDescriptorSet[FrameSlotCount];
        for (int i = 0; i < FrameSlotCount; i++) managed[i] = sets[i];
        return managed;
    }

    private void TransitionToColorAttachment(VkCommandBuffer cmd, VkImage image, VkImageLayout current)
    {
        if (current == VkImageLayout.ColorAttachmentOptimal) return;

        bool fromShaderRead = current == VkImageLayout.ShaderReadOnlyOptimal;

        RecordImageBarrier(cmd, image,
                           fromShaderRead ? VkPipelineStageFlags.FragmentShader : VkPipelineStageFlags.TopOfPipe,
                           fromShaderRead ? VkAccessFlags.ShaderRead : VkAccessFlags.None,
                           VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                           current, VkImageLayout.ColorAttachmentOptimal);
    }

    private void TransitionToShaderRead(VkCommandBuffer cmd, VkImage image, VkImageLayout current)
    {
        RecordImageBarrier(cmd, image,
                           VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                           VkPipelineStageFlags.FragmentShader, VkAccessFlags.ShaderRead,
                           current, VkImageLayout.ShaderReadOnlyOptimal);
    }

    private void RecordImageBarrier(
        VkCommandBuffer cmd, VkImage image, VkPipelineStageFlags srcStage, VkAccessFlags srcAccess,
        VkPipelineStageFlags dstStage, VkAccessFlags dstAccess, VkImageLayout oldLayout, VkImageLayout newLayout)
    {
        Span<VkImageMemoryBarrier> barriers = stackalloc VkImageMemoryBarrier[1];
        barriers[0] = new VkImageMemoryBarrier
        {
            srcAccessMask       = srcAccess,
            dstAccessMask       = dstAccess,
            oldLayout           = oldLayout,
            newLayout           = newLayout,
            srcQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            image               = image,
            subresourceRange    = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };

        _context.DeviceApi.vkCmdPipelineBarrier(cmd, srcStage, dstStage, VkDependencyFlags.None,
                                                Span<VkMemoryBarrier>.Empty, Span<VkBufferMemoryBarrier>.Empty, barriers);
    }

    private void BeginPass(VkCommandBuffer cmd, VkFramebuffer framebuffer, int width, int height)
    {
        VkClearValue clearValue = new(0f, 0f, 0f, 1f);

        VkRenderPassBeginInfo beginInfo = new()
        {
            renderPass      = _renderPassCache.GetIntermediate(GraphFormat),
            framebuffer     = framebuffer,
            renderArea      = new VkRect2D(0, 0, (uint)width, (uint)height),
            clearValueCount = 1,
            pClearValues    = &clearValue,
        };

        _context.DeviceApi.vkCmdBeginRenderPass(cmd, &beginInfo, VkSubpassContents.Inline);
        _context.DeviceApi.vkCmdSetViewport(cmd, 0, new VkViewport(0f, 0f, width, height, 0f, 1f));
        _context.DeviceApi.vkCmdSetScissor(cmd, 0, new VkRect2D(0, 0, (uint)width, (uint)height));
    }

    /// <summary>
    ///     <para>阶段图上可引用的纹理槽：图像、视图与采样描述符集，以及该槽当前尺寸。</para>
    ///     <para>A texture slot referenceable from the stage graph: image, view, sampled descriptor set, and current size.</para>
    /// </summary>
    /// <param name="Image"><para>纹理图像。</para><para>The texture image.</para></param>
    /// <param name="View"><para>图像视图。</para><para>The image view.</para></param>
    /// <param name="Sampler"><para>与视图布局匹配的采样器。</para><para>The sampler matching the view layout.</para></param>
    /// <param name="DescriptorSet"><para>首帧槽的采样描述符集。</para><para>The sampled descriptor set of the first frame slot.</para></param>
    /// <param name="Width"><para>纹理宽度（像素）。</para><para>Texture width in pixels.</para></param>
    /// <param name="Height"><para>纹理高度（像素）。</para><para>Texture height in pixels.</para></param>
    internal readonly record struct Slot(
        VkImage Image, VkImageView View, VkSampler Sampler, VkDescriptorSet DescriptorSet, int Width, int Height);

    /// <summary>
    ///     <para>阶段开始前已存在的命名纹理槽，用于把 <c>LUMA</c> 阶段输出暴露给 <c>MAIN</c> 阶段的 <c>//!BIND LUMA</c>。</para>
    ///     <para>A named texture slot that already exists before the stage starts, exposing the <c>LUMA</c> stage output to <c>//!BIND LUMA</c> in the <c>MAIN</c> stage.</para>
    /// </summary>
    internal readonly record struct NamedSlot(string Name, Slot Value);

    private sealed class Node
    {
        internal Node(
            HookPlannedPass plan, VkPipeline pipeline, VkPipelineLayout pipelineLayout,
            VkImage outputImage, VkDeviceMemory outputMemory, VkImageView outputView, VkFramebuffer framebuffer,
            VkDescriptorPool descriptorPool, VkDescriptorSet[] descriptorSets, UniformBlock uniform, VkSampler outputSampler)
        {
            Plan           = plan;
            Pipeline       = pipeline;
            PipelineLayout = pipelineLayout;
            OutputImage    = outputImage;
            OutputMemory   = outputMemory;
            OutputView     = outputView;
            OutputSampler  = outputSampler;
            Framebuffer    = framebuffer;
            DescriptorPool = descriptorPool;
            DescriptorSets = descriptorSets;
            DescriptorSet  = descriptorSets[0];
            Uniform        = uniform;
        }

        internal HookPlannedPass Plan { get; }

        internal VkPipeline Pipeline { get; }

        internal VkPipelineLayout PipelineLayout { get; }

        internal VkImage OutputImage { get; }

        internal VkDeviceMemory OutputMemory { get; }

        internal VkImageView OutputView { get; }

        internal VkSampler OutputSampler { get; }

        internal VkFramebuffer Framebuffer { get; }

        internal VkDescriptorPool DescriptorPool { get; }

        internal VkDescriptorSet[] DescriptorSets { get; }

        internal VkDescriptorSet DescriptorSet { get; }

        internal UniformBlock Uniform { get; }

        internal VkImageLayout OutputLayout { get; set; } = VkImageLayout.Undefined;

        internal int OutputWidth => Plan.OutputWidth;

        internal int OutputHeight => Plan.OutputHeight;
    }

    private readonly record struct UniformBlock(VkBuffer Buffer, VkDeviceMemory Memory, IntPtr MappedPointer, uint Stride)
    {
        internal void Release(VkDeviceApi deviceApi)
        {
            if (MappedPointer != IntPtr.Zero) deviceApi.vkUnmapMemory(Memory);
            if (Buffer.IsNotNull) deviceApi.vkDestroyBuffer(Buffer);
            if (Memory.IsNotNull) deviceApi.vkFreeMemory(Memory);
        }
    }
}