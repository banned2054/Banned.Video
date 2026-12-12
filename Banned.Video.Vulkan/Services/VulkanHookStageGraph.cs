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
///         每个实例由一个帧槽独占，调用方确认本槽 GPU 工作完成后才能再次录制。建图期允许分配，录制期只更新帧参数并使用缓存句柄。所有中间图像使用
///         <c>VK_FORMAT_R16G16B16A16_SFLOAT</c>；读写分离由"每个 Pass 分配独立输出图像"保证。图像布局转换全部由本类型用显式
///         <c>vkCmdPipelineBarrier</c> 完成，RenderPass 的初始与最终布局保持一致。
///     </para>
///     <para>
///         Each instance belongs to one frame slot. The caller must wait for that slot's GPU work before recording again.
///         Building may allocate, but recording only updates frame parameters and uses cached handles. Each pass writes to its
///         own <c>VK_FORMAT_R16G16B16A16_SFLOAT</c> image to separate reads and writes. All transitions are recorded with explicit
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
    ///     <para>每节点 UBO 的字节数，包含 <c>uOutputInfo</c>、<c>uFrameInfo</c> 和 <c>uTexInfo[16]</c>。</para>
    ///     <para>Byte size of each node's UBO containing <c>uOutputInfo</c>, <c>uFrameInfo</c> and <c>uTexInfo[16]</c>.</para>
    /// </summary>
    internal const uint HookUniformDataSize = (2 + TexInfoArrayLength) * 16;

    private const int FullscreenVertexCount = 3;
    private const VkFormat GraphFormat = VkFormat.R16G16B16A16Sfloat;

    private readonly VulkanContext _context;
    private readonly RenderPassCache _renderPassCache;
    private readonly VkShaderModule _vertexModule;
    private readonly List<Node> _nodes = new();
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
    ///     <para>阶段的最终主槽。无可执行 Pass 时为空，仅写旁路纹理时沿用输入。</para>
    ///     <para>The final main slot. It is empty without executable passes and retains the input for side outputs only.</para>
    /// </summary>
    internal Slot Output { get; private set; }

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
    /// <param name="inputView">
    ///     <para>借用阶段初始主槽的视图。</para>
    ///     <para>The borrowed view of the stage's initial main slot.</para>
    /// </param>
    /// <param name="sampler">
    ///     <para>所有绑定共用的线性采样器，由图持有并在全部节点释放后销毁。</para>
    ///     <para>Linear sampler shared by all bindings. The owning graph destroys it after every node is released.</para>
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
        HookGraphPlan plan, MpvHookShader shader, VkImageView inputView, VkSampler sampler,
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

        // 外部槽先写入，阶段主槽随后覆盖同名项，保证 HOOKED/主槽语义优先于外部注入。
        Dictionary<string, VkImageView> views = new(StringComparer.OrdinalIgnoreCase);
        if (externalSlots is not null)
        {
            for (int i = 0; i < externalSlots.Count; i++)
            {
                NamedSlot external = externalSlots[i];
                views[external.Name] = external.View;
            }
        }

        string mainName = StageMainName(plan.Stage);
        views["HOOKED"] = views[mainName] = inputView;

        try
        {
            _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(_context.PhysicalDevice,
                                                                     out VkPhysicalDeviceMemoryProperties memoryProperties);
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

                Node node = BuildNode(planned, spirv.Span, layout, memoryProperties);
                BindNodeDescriptors(node, planned.Bindings, sampler, views);
                InitializeUniforms(node.Uniform, planned, outputExtent);

                if (planned.OverwritesCurrentStage) views["HOOKED"] = views[mainName] = node.OutputView;
                else views[planned.SaveTarget] = node.OutputView;
            }

            // 规划器跟踪主槽尺寸，若全部 Pass 只写旁路纹理，HOOKED 仍指向输入。
            Output = new Slot(views["HOOKED"], plan.OutputWidth, plan.OutputHeight);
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
    /// <param name="frameNumber"><para>呈现帧序号，供 <c>frame</c> 变量使用。</para><para>Presented frame index for the <c>frame</c> variable.</para></param>
    /// <param name="randomSeed"><para>本帧随机种子，供 <c>random</c> 变量使用。</para><para>Per-frame random seed for the <c>random</c> variable.</para></param>
    internal void Record(VkCommandBuffer cmd, long frameNumber, float randomSeed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        for (int i = 0; i < _nodes.Count; i++)
        {
            Node node = _nodes[i];
            ref Vector4 frameInfo = ref node.Uniform.Data[1];
            frameInfo.X = frameNumber;
            frameInfo.Y = randomSeed;

            if (node.OutputLayout != VkImageLayout.ColorAttachmentOptimal)
                VulkanImageOperations.TransitionToColorAttachment(_context.DeviceApi, cmd, node.OutputImage, node.OutputLayout);
            node.OutputLayout = VkImageLayout.ColorAttachmentOptimal;

            VulkanPipelineOperations.BeginPass(_context.DeviceApi, cmd, node.Framebuffer, node.RenderPass, node.Extent);
            VulkanPipelineOperations.BindPipelineAndDescriptor(_context.DeviceApi, cmd, node.Pipeline, node.PipelineLayout, node.DescriptorSet);
            _context.DeviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
            _context.DeviceApi.vkCmdEndRenderPass(cmd);

            // 本节点输出可能被链内后续 Pass 采样，必须在下一节点录制前就转入只读布局；
            // 延迟到整条链结束会让后续 Pass 采样到仍处于附件布局的图像（验证层报 layout 不匹配）。
            VulkanImageOperations.TransitionToShaderRead(_context.DeviceApi, cmd, node.OutputImage, node.OutputLayout);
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

    /// <summary>
    ///     <para>创建单帧槽的 Pass 资源。节点先登记，再由建图失败路径统一回收。</para>
    ///     <para>Creates pass resources for one frame slot. Registration precedes allocation so build rollback owns partial nodes.</para>
    /// </summary>
    private Node BuildNode(
        in HookPlannedPass planned, ReadOnlySpan<byte> spirv, VkDescriptorSetLayout descriptorSetLayout,
        in VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;
        VkExtent2D extent = new((uint)planned.OutputWidth, (uint)planned.OutputHeight);
        Node node = new(_renderPassCache.GetIntermediate(GraphFormat), extent);
        _nodes.Add(node);

        VkShaderModule fragmentModule = CreateShaderModule(spirv);
        try
        {
            node.PipelineLayout = CreatePipelineLayout(descriptorSetLayout);
            node.Pipeline =
                VulkanPipelineOperations.CreateFullscreenPipeline(deviceApi, node.RenderPass, node.PipelineLayout,
                                                                  _vertexModule, fragmentModule, $"创建 hook Pass {planned.PassIndex} 图形管线失败。");
        }
        finally
        {
            deviceApi.vkDestroyShaderModule(fragmentModule);
        }

        (node.OutputImage, node.OutputMemory, node.OutputView) =
            VulkanImageOperations.CreateColorImage(deviceApi, memoryProperties, extent, GraphFormat,
                                                   VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
                                                   imageError: $"创建 hook Pass 输出图像 {extent.width}x{extent.height} 失败。",
                                                   allocationError: "为 hook Pass 输出图像分配内存失败。", bindError: "绑定 hook Pass 输出图像内存失败。",
                                                   viewError: "创建 hook Pass 图像视图失败。",
                                                   memoryTypeError: "未找到满足 hook Pass 输出图像要求的 DeviceLocal 内存类型。");
        node.Framebuffer =
            VulkanPipelineOperations.CreateFramebuffer(deviceApi, node.RenderPass, node.OutputView, extent, "创建 hook Pass 帧缓冲失败。");
        node.DescriptorPool = CreateDescriptorPool(deviceApi, planned.Bindings.Count);
        node.DescriptorSet =
            VulkanPipelineOperations.AllocateDescriptorSet(deviceApi, node.DescriptorPool, descriptorSetLayout, "分配 hook Pass 描述符集失败。");
        node.Uniform = CreateUniformBlock(deviceApi, memoryProperties);
        return node;
    }

    /// <summary>
    ///     <para>建图时一次写入节点的 UBO 和全部采样绑定，描述符集随节点的池释放。</para>
    ///     <para>Writes the node's UBO and all sampled bindings once at build time. Its pool owns the descriptor set.</para>
    /// </summary>
    private void BindNodeDescriptors(
        Node node, IReadOnlyList<string> bindings, VkSampler sampler, Dictionary<string, VkImageView> views)
    {
        int bindingCount = bindings.Count;
        VkDescriptorBufferInfo bufferInfo = new()
        {
            buffer = node.Uniform.Buffer,
            range  = HookUniformDataSize,
        };

        VkDescriptorImageInfo* imageInfos = stackalloc VkDescriptorImageInfo[Math.Max(bindingCount, 1)];
        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[bindingCount + 1];

        writes[0] = new VkWriteDescriptorSet
        {
            dstSet          = node.DescriptorSet,
            dstBinding      = 0,
            descriptorCount = 1,
            descriptorType  = VkDescriptorType.UniformBuffer,
            pBufferInfo     = &bufferInfo,
        };

        for (int i = 0; i < bindingCount; i++)
        {
            imageInfos[i] = new VkDescriptorImageInfo
            {
                sampler     = sampler,
                imageView   = views[bindings[i]],
                imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
            };

            writes[i + 1] = new VkWriteDescriptorSet
            {
                dstSet          = node.DescriptorSet,
                dstBinding      = 1 + (uint)i,
                descriptorCount = 1,
                descriptorType  = VkDescriptorType.CombinedImageSampler,
                pImageInfo      = &imageInfos[i],
            };
        }

        _context.DeviceApi.vkUpdateDescriptorSets((uint)(bindingCount + 1), writes, 0, null);
    }

    /// <summary>
    ///     <para>建图时写入固定尺寸、对齐偏移和纹理信息。录制时仅更新 <c>uFrameInfo.xy</c>。</para>
    ///     <para>Writes fixed sizes, alignment and texture data at build time. Only <c>uFrameInfo.xy</c> changes when recording.</para>
    /// </summary>
    private static void InitializeUniforms(UniformBlock uniform, in HookPlannedPass planned, VkExtent2D outputExtent)
    {
        // OUTPUT_size 使用呈现目标尺寸，缺失任一维时整体回退到本 Pass 的输出尺寸。
        int outputWidth  = (int)outputExtent.width;
        int outputHeight = (int)outputExtent.height;
        if (outputWidth == 0 || outputHeight == 0)
        {
            outputWidth  = planned.OutputWidth;
            outputHeight = planned.OutputHeight;
        }

        Span<Vector4> data = uniform.Data;
        data[0] = new Vector4(outputWidth, outputHeight,
                              outputWidth > 0 ? 1f / outputWidth : 0f,
                              outputHeight > 0 ? 1f / outputHeight : 0f);
        data[1] = new Vector4(0f, 0f, planned.AlignOffset.X, planned.AlignOffset.Y);

        int count = Math.Min(planned.BindingTextureInfo.Count, TexInfoArrayLength);
        for (int i = 0; i < count; i++) data[2 + i] = planned.BindingTextureInfo[i];
        data[(2 + count)..].Clear();
    }

    /// <summary>
    ///     <para>创建持久映射的单节点 UBO，失败时只释放已经成功取得的资源。</para>
    ///     <para>Creates one persistently mapped UBO per node and releases only acquired resources on failure.</para>
    /// </summary>
    private static UniformBlock CreateUniformBlock(VkDeviceApi deviceApi, in VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        VkBufferCreateInfo bufferInfo = new()
        {
            size        = HookUniformDataSize,
            usage       = VkBufferUsageFlags.UniformBuffer,
            sharingMode = VkSharingMode.Exclusive,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateBuffer(in bufferInfo, out VkBuffer buffer), "创建 hook UBO 失败。");
        UniformBlock uniform = new() { Buffer = buffer };
        try
        {
            deviceApi.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements requirements);
            const VkMemoryPropertyFlags flags = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
            VkMemoryAllocateInfo allocateInfo = new()
            {
                allocationSize  = requirements.size,
                memoryTypeIndex = VulkanImageOperations.FindMemoryType(requirements.memoryTypeBits, flags, memoryProperties,
                                                                       "未找到满足 hook UBO 要求的 HostVisible|HostCoherent 内存类型。"),
            };

            VulkanApi.CheckResult(deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory), "为 hook UBO 分配内存失败。");
            uniform.Memory = memory;
            VulkanApi.CheckResult(deviceApi.vkBindBufferMemory(buffer, memory, 0), "绑定 hook UBO 内存失败。");

            void* mapped = null;
            VkResult result = deviceApi.vkMapMemory(memory, 0, VulkanApi.VK_WHOLE_SIZE, VkMemoryMapFlags.None, &mapped);
            VulkanApi.CheckResult(result, "映射 hook UBO 内存失败。");
            uniform.MappedPointer = mapped;
            return uniform;
        }
        catch
        {
            uniform.Release(deviceApi);
            throw;
        }
    }

    /// <summary>
    ///     <para>释放完整或部分构建的节点并清空阶段绑定。</para>
    ///     <para>Releases complete or partially built nodes and clears stage bindings.</para>
    /// </summary>
    private void ReleaseNodes()
    {
        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;
            for (int i = _nodes.Count - 1; i >= 0; i--)
            {
                Node node = _nodes[i];
                if (node.DescriptorPool.IsNotNull) deviceApi.vkDestroyDescriptorPool(node.DescriptorPool);
                node.Uniform.Release(deviceApi);
                if (node.Framebuffer.IsNotNull) deviceApi.vkDestroyFramebuffer(node.Framebuffer);
                if (node.OutputView.IsNotNull) deviceApi.vkDestroyImageView(node.OutputView);
                if (node.OutputImage.IsNotNull) deviceApi.vkDestroyImage(node.OutputImage);
                if (node.OutputMemory.IsNotNull) deviceApi.vkFreeMemory(node.OutputMemory);
                if (node.Pipeline.IsNotNull) deviceApi.vkDestroyPipeline(node.Pipeline);
                if (node.PipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(node.PipelineLayout);
            }
        }

        _nodes.Clear();
        Output = default;
    }

    private static string StageMainName(MpvHookStage stage) => stage == MpvHookStage.Luma ? "LUMA" : "MAIN";

    private VkShaderModule CreateShaderModule(ReadOnlySpan<byte> spirv)
    {
        VkResult result = _context.DeviceApi.vkCreateShaderModule(spirv, null, out VkShaderModule module);
        VulkanApi.CheckResult(result, "创建 hook Pass 着色器模块失败。");
        return module;
    }

    /// <summary>
    ///     <para>为节点的唯一描述符集创建管线布局。</para>
    ///     <para>Creates the pipeline layout for the node's single descriptor set.</para>
    /// </summary>
    private VkPipelineLayout CreatePipelineLayout(VkDescriptorSetLayout descriptorSetLayout)
    {
        VkPipelineLayoutCreateInfo createInfo = new()
        {
            setLayoutCount = 1,
            pSetLayouts    = &descriptorSetLayout,
        };

        VkResult result = _context.DeviceApi.vkCreatePipelineLayout(in createInfo, out VkPipelineLayout layout);
        VulkanApi.CheckResult(result, "创建 hook Pass 管线布局失败。");
        return layout;
    }

    /// <summary>
    ///     <para>为节点的唯一描述符集预留一个 UBO 及实际需要的纹理绑定。</para>
    ///     <para>Reserves one UBO and the required texture bindings for the node's single descriptor set.</para>
    /// </summary>
    private static VkDescriptorPool CreateDescriptorPool(VkDeviceApi deviceApi, int sampledBindingCount)
    {
        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[2];
        poolSizes[0] = new VkDescriptorPoolSize(VkDescriptorType.UniformBuffer, 1);
        poolSizes[1] = new VkDescriptorPoolSize(VkDescriptorType.CombinedImageSampler, (uint)sampledBindingCount);

        VkDescriptorPoolCreateInfo createInfo = new()
        {
            maxSets       = 1,
            poolSizeCount = sampledBindingCount == 0 ? 1u : 2u,
            pPoolSizes    = poolSizes,
        };

        VkResult result = deviceApi.vkCreateDescriptorPool(in createInfo, out VkDescriptorPool pool);
        VulkanApi.CheckResult(result, "创建 hook Pass 描述符池失败。");
        return pool;
    }

    /// <summary>
    ///     <para>借用阶段输入或输出的采样视图及其像素尺寸。</para>
    ///     <para>A borrowed stage input or output view with its pixel dimensions.</para>
    /// </summary>
    /// <param name="View"><para>图像视图。</para><para>The image view.</para></param>
    /// <param name="Width"><para>纹理宽度（像素）。</para><para>Texture width in pixels.</para></param>
    /// <param name="Height"><para>纹理高度（像素）。</para><para>Texture height in pixels.</para></param>
    internal readonly record struct Slot(VkImageView View, int Width, int Height);

    /// <summary>
    ///     <para>阶段开始前已存在的命名纹理槽，用于把 <c>LUMA</c> 阶段输出暴露给 <c>MAIN</c> 阶段的 <c>//!BIND LUMA</c>。</para>
    ///     <para>A named texture slot that already exists before the stage starts, exposing the <c>LUMA</c> stage output to <c>//!BIND LUMA</c> in the <c>MAIN</c> stage.</para>
    /// </summary>
    internal readonly record struct NamedSlot(string Name, VkImageView View);

    /// <summary>
    ///     <para>单帧槽中一个 Pass 的资源。渲染通道由缓存持有，描述符集由节点的池持有。</para>
    ///     <para>Resources for one pass in one frame slot. The cache owns the render pass and the node's pool owns the descriptor set.</para>
    /// </summary>
    private sealed class Node(VkRenderPass renderPass, VkExtent2D extent)
    {
        internal readonly VkRenderPass RenderPass = renderPass;
        internal readonly VkExtent2D Extent = extent;
        internal VkPipeline Pipeline;
        internal VkPipelineLayout PipelineLayout;
        internal VkImage OutputImage;
        internal VkDeviceMemory OutputMemory;
        internal VkImageView OutputView;
        internal VkImageLayout OutputLayout = VkImageLayout.Undefined;
        internal VkFramebuffer Framebuffer;
        internal VkDescriptorPool DescriptorPool;
        internal VkDescriptorSet DescriptorSet;
        internal UniformBlock Uniform;
    }

    /// <summary>
    ///     <para>节点独占的持久映射缓冲，按资源取得顺序登记句柄。</para>
    ///     <para>A persistently mapped buffer owned by one node. Handles are recorded as they are acquired.</para>
    /// </summary>
    private struct UniformBlock
    {
        internal VkBuffer Buffer;
        internal VkDeviceMemory Memory;
        internal void* MappedPointer;

        /// <summary>
        ///     <para>从零偏移开始的完整 std140 数据区。</para>
        ///     <para>The complete std140 data region starting at offset zero.</para>
        /// </summary>
        internal readonly Span<Vector4> Data => new(MappedPointer, 2 + TexInfoArrayLength);

        /// <summary>
        ///     <para>解除已有映射后销毁缓冲，最后释放内存。</para>
        ///     <para>Unmaps any active mapping, destroys the buffer and then frees its memory.</para>
        /// </summary>
        internal readonly void Release(VkDeviceApi deviceApi)
        {
            if (MappedPointer != null) deviceApi.vkUnmapMemory(Memory);
            if (Buffer.IsNotNull) deviceApi.vkDestroyBuffer(Buffer);
            if (Memory.IsNotNull) deviceApi.vkFreeMemory(Memory);
        }
    }
}
