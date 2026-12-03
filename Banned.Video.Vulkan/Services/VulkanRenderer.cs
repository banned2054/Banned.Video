using Banned.Video.Vulkan.Utils;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>录制合成图案的四个渲染 Pass：图案、水平翻转、线性亮度缩放与 sRGB 呈现，并管理管线、描述符与帧缓冲。</para>
///     <para>Records the four synthetic-pattern passes — pattern, horizontal flip, linear luminance scale and sRGB presentation — and owns the pipelines, descriptors and framebuffers.</para>
/// </summary>
/// <remarks>
///     <para>
///         三个中间 Pass 写入 <c>VK_FORMAT_R16G16B16A16_SFLOAT</c> 纹理，最终 Pass 直接写入 Swapchain 图像。
///         所有图像布局转换都由本类型在 <see cref="Render" /> 内用显式 <c>vkCmdPipelineBarrier</c> 完成，
///         RenderPass 的初始与最终布局保持一致，不产生隐式转换。录制过程零托管堆分配。
///     </para>
///     <para>
///         The three intermediate passes write to <c>VK_FORMAT_R16G16B16A16_SFLOAT</c> textures and the final pass writes
///         directly to the swapchain image. Every image layout transition is performed here inside <see cref="Render" />
///         with explicit <c>vkCmdPipelineBarrier</c> calls, and render passes keep identical initial and final layouts so
///         no implicit transition occurs. Recording performs no managed heap allocation.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanRenderer : IDisposable
{
    private const uint TextureBinding = 1;
    private const int FullscreenVertexCount = 3;
    private const VkFormat IntermediateFormat = VkFormat.R16G16B16A16Sfloat;

    // 入口点名称只在管线创建路径使用；静态 UTF-8 缓冲区避免每次创建时重新编码。
    private static readonly byte[] s_mainEntryPoint = "main\0"u8.ToArray();

    private readonly VulkanContext _context;
    private readonly VulkanSwapchain _swapchain;
    private readonly VkDeviceApi _deviceApi;
    private readonly RenderPassCache _renderPassCache;
    private readonly VulkanTexturePool _texturePool;

    private VkShaderModule _fullscreenVertexModule;
    private VkShaderModule _patternFragmentModule;
    private VkShaderModule _flipFragmentModule;
    private VkShaderModule _scaleFragmentModule;
    private VkShaderModule _presentFragmentModule;
    private VkDescriptorSetLayout _descriptorSetLayout;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _patternPipeline;
    private VkPipeline _flipPipeline;
    private VkPipeline _scalePipeline;
    private VkRenderPass _intermediateRenderPass;

    private VkFramebuffer[] _intermediateFramebuffers = Array.Empty<VkFramebuffer>();
    private VkFramebuffer[] _presentFramebuffers = Array.Empty<VkFramebuffer>();
    private VkPipeline _presentPipeline = VkPipeline.Null;
    private VkRenderPass _presentRenderPass = VkRenderPass.Null;
    private VkFormat _presentFormat = VkFormat.Undefined;
    private VkExtent2D _extent;
    private bool _swapchainResourcesCreated;
    private bool _disposed;

    /// <summary>
    ///     <para>加载内置着色器、创建描述符集布局、管线布局与三个中间 Pass 管线，并建立空的纹理池。</para>
    ///     <para>Loads the built-in shaders, creates the descriptor set layout, pipeline layout and the three intermediate-pass pipelines, and prepares an empty texture pool.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    /// <param name="swapchain">
    ///     <para>呈现目标；其 Swapchain 与格式可以在构造后才创建。</para>
    ///     <para>The presentation target; its swapchain and format may be created after construction.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>逻辑设备尚未创建，或嵌入的 SPIR-V 资源缺失或损坏。</para>
    ///     <para>The logical device is missing, or an embedded SPIR-V resource is missing or malformed.</para>
    /// </exception>
    /// <remarks>
    ///     <para>
    ///         呈现管线依赖 Swapchain 格式，因此在 <see cref="CreateSwapchainResources" /> 中按需创建；
    ///         构造失败时已创建的原生对象会立即回收。
    ///     </para>
    ///     <para>
    ///         The presentation pipeline depends on the swapchain format and is therefore created on demand by
    ///         <see cref="CreateSwapchainResources" />; objects created before a constructor failure are released immediately.
    ///     </para>
    /// </remarks>
    internal VulkanRenderer(VulkanContext context, VulkanSwapchain swapchain)
    {
        _context = context;
        _swapchain = swapchain;
        _deviceApi = context.DeviceApi;
        _renderPassCache = new RenderPassCache(context);

        // 描述符布局与纹理池不创建原生图像，先于可能失败的部分完成赋值，保证构造失败时 Dispose 仍有完整对象可回收。
        _descriptorSetLayout = CreateDescriptorSetLayout();
        _texturePool = new VulkanTexturePool(context, _descriptorSetLayout, TextureBinding);

        try
        {
            _fullscreenVertexModule = CreateShaderModule(BuiltInShaders.FullscreenVertex, "fullscreen.vert");
            _patternFragmentModule = CreateShaderModule(BuiltInShaders.PatternFragment, "pattern.frag");
            _flipFragmentModule = CreateShaderModule(BuiltInShaders.FlipFragment, "flip.frag");
            _scaleFragmentModule = CreateShaderModule(BuiltInShaders.ScaleFragment, "scale.frag");
            _presentFragmentModule = CreateShaderModule(BuiltInShaders.PresentFragment, "present.frag");

            _pipelineLayout = CreatePipelineLayout(_descriptorSetLayout);
            _intermediateRenderPass = _renderPassCache.GetIntermediate(IntermediateFormat);

            _patternPipeline = CreatePipeline(_intermediateRenderPass, _fullscreenVertexModule, _patternFragmentModule, "pattern");
            _flipPipeline = CreatePipeline(_intermediateRenderPass, _fullscreenVertexModule, _flipFragmentModule, "flip");
            _scalePipeline = CreatePipeline(_intermediateRenderPass, _fullscreenVertexModule, _scaleFragmentModule, "scale");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>按当前 Swapchain 尺寸重建中间纹理、中间与呈现帧缓冲，并确保呈现管线匹配当前 Swapchain 格式。</para>
    ///     <para>Rebuilds the intermediate textures, intermediate and presentation framebuffers at the current swapchain size, and ensures the presentation pipeline matches the current swapchain format.</para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <para>Swapchain 尚未创建或尺寸为零。</para>
    ///     <para>The swapchain is not created yet or its extent is zero.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>设备不支持所需的中间纹理格式或尺寸。</para>
    ///     <para>The device does not support the required intermediate texture format or size.</para>
    /// </exception>
    /// <remarks>
    ///     <para>
    ///         调用方必须先保证 GPU 空闲并已销毁引用旧帧缓冲的同步对象；本方法会先释放旧尺寸资源再重建。
    ///         重复调用是安全的。
    ///     </para>
    ///     <para>
    ///         The caller must first ensure the GPU is idle and that synchronization objects referencing the old
    ///         framebuffers are gone; this method releases the old size-dependent resources before rebuilding.
    ///         Repeated calls are safe.
    ///     </para>
    /// </remarks>
    internal void CreateSwapchainResources()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_swapchain.Handle.IsNull) throw new InvalidOperationException("Swapchain 尚未创建，无法建立呈现资源。");

        VkExtent2D extent = _swapchain.Extent;
        if (extent.width == 0 || extent.height == 0) throw new InvalidOperationException("Swapchain 尺寸为零，无法建立呈现资源。");

        DestroySwapchainResources();

        try
        {
            _texturePool.EnsureSize(extent.width, extent.height);
            CreateIntermediateFramebuffers(extent);
            EnsurePresentPipeline();
            CreatePresentFramebuffers(extent);
        }
        catch
        {
            // 建立中途失败时回到"无呈现资源"状态，避免调用方持有半初始化的帧缓冲。
            DestroySwapchainResources();
            throw;
        }

        _extent = extent;
        _swapchainResourcesCreated = true;
    }

    /// <summary>
    ///     <para>销毁中间与呈现帧缓冲，并释放纹理池中与尺寸相关的图像、视图、采样器与描述符集。</para>
    ///     <para>Destroys the intermediate and presentation framebuffers and releases the size-dependent images, views, samplers and descriptor sets of the texture pool.</para>
    /// </summary>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；重复调用是幂等的。</para>
    ///     <para>The caller must ensure the GPU is idle first; repeated calls are idempotent.</para>
    /// </remarks>
    internal void DestroySwapchainResources()
    {
        _swapchainResourcesCreated = false;

        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            for (int i = 0; i < _intermediateFramebuffers.Length; i++)
            {
                if (_intermediateFramebuffers[i].IsNotNull) deviceApi.vkDestroyFramebuffer(_intermediateFramebuffers[i]);
            }

            for (int i = 0; i < _presentFramebuffers.Length; i++)
            {
                if (_presentFramebuffers[i].IsNotNull) deviceApi.vkDestroyFramebuffer(_presentFramebuffers[i]);
            }
        }

        _intermediateFramebuffers = Array.Empty<VkFramebuffer>();
        _presentFramebuffers = Array.Empty<VkFramebuffer>();
        _extent = default;

        _texturePool.Release();
    }

    /// <summary>
    ///     <para>在一个已开始录制的 CommandBuffer 中依次录制图案、翻转、缩放与呈现四个 Pass，并插入所需的图像布局与访问同步屏障。</para>
    ///     <para>Records the pattern, flip, scale and presentation passes into an already-begun command buffer, inserting the required image layout and access synchronization barriers.</para>
    /// </summary>
    /// <param name="cmd">
    ///     <para>处于录制状态的 CommandBuffer。</para>
    ///     <para>The command buffer in recording state.</para>
    /// </param>
    /// <param name="frameSlot">
    ///     <para>帧槽索引，决定写入哪一组中间纹理。</para>
    ///     <para>The frame slot index that selects the intermediate texture set to write.</para>
    /// </param>
    /// <param name="extent">
    ///     <para>渲染范围，必须与 <see cref="CreateSwapchainResources" /> 使用的尺寸一致。</para>
    ///     <para>The render extent, which must match the size used by <see cref="CreateSwapchainResources" />.</para>
    /// </param>
    /// <param name="imageIndex">
    ///     <para>本帧获取到的 Swapchain 图像索引，其布局必须已由调用方转换为 <c>COLOR_ATTACHMENT_OPTIMAL</c>。</para>
    ///     <para>The acquired swapchain image index, whose layout must already be <c>COLOR_ATTACHMENT_OPTIMAL</c> as arranged by the caller.</para>
    /// </param>
    /// <exception cref="ObjectDisposedException">
    ///     <para>渲染器已释放。</para>
    ///     <para>The renderer has been disposed.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧槽或图像索引越界，或渲染范围与已创建的呈现资源尺寸不一致。</para>
    ///     <para>The frame slot or image index is out of range, or the render extent differs from the created presentation resources.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>呈现资源尚未创建。</para>
    ///     <para>The presentation resources have not been created.</para>
    /// </exception>
    internal void Render(VkCommandBuffer cmd, int frameSlot, VkExtent2D extent, uint imageIndex)
    {
        ValidateRenderArguments(frameSlot, extent, imageIndex);

        // Pass 1：四象限图案写入中间纹理 0。
        TransitionForColorAttachment(cmd, 0, frameSlot);
        BeginPass(cmd, _intermediateFramebuffers[FramebufferIndex(0, frameSlot)], _intermediateRenderPass, extent);
        BindPipeline(cmd, _patternPipeline);
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
        TransitionToShaderRead(cmd, 0, frameSlot);

        // Pass 2：采样纹理 0 做水平翻转，写入中间纹理 1。
        TransitionForColorAttachment(cmd, 1, frameSlot);
        BeginPass(cmd, _intermediateFramebuffers[FramebufferIndex(1, frameSlot)], _intermediateRenderPass, extent);
        BindPipelineWithTexture(cmd, _flipPipeline, _texturePool.GetDescriptor(0, frameSlot));
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
        TransitionToShaderRead(cmd, 1, frameSlot);

        // Pass 3：采样纹理 1 做线性亮度缩放，写入中间纹理 2。
        TransitionForColorAttachment(cmd, 2, frameSlot);
        BeginPass(cmd, _intermediateFramebuffers[FramebufferIndex(2, frameSlot)], _intermediateRenderPass, extent);
        BindPipelineWithTexture(cmd, _scalePipeline, _texturePool.GetDescriptor(1, frameSlot));
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
        TransitionToShaderRead(cmd, 2, frameSlot);

        // 最终 Pass：采样纹理 2 做 sRGB 编码并直接写入 Swapchain 图像。
        BeginPass(cmd, _presentFramebuffers[imageIndex], _presentRenderPass, extent);
        BindPipelineWithTexture(cmd, _presentPipeline, _texturePool.GetDescriptor(2, frameSlot));
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
    }

    /// <summary>
    ///     <para>销毁呈现资源、管线、着色器模块、描述符布局与渲染通道缓存。</para>
    ///     <para>Destroys the presentation resources, pipelines, shader modules, descriptor layout and render-pass cache.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         调用方必须先保证 GPU 空闲；本方法不销毁 <see cref="VulkanSwapchain" /> 与逻辑设备本身。
    ///         重复调用是幂等的。
    ///     </para>
    ///     <para>
    ///         The caller must ensure the GPU is idle first; this method does not destroy the <see cref="VulkanSwapchain" />
    ///         or the logical device. Repeated calls are idempotent.
    ///     </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DestroySwapchainResources();
        _texturePool.Dispose();

        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            if (_presentPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_presentPipeline);
            if (_patternPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_patternPipeline);
            if (_flipPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_flipPipeline);
            if (_scalePipeline.IsNotNull) deviceApi.vkDestroyPipeline(_scalePipeline);

            if (_pipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_pipelineLayout);
            if (_descriptorSetLayout.IsNotNull) deviceApi.vkDestroyDescriptorSetLayout(_descriptorSetLayout);

            if (_presentFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_presentFragmentModule);
            if (_scaleFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_scaleFragmentModule);
            if (_flipFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_flipFragmentModule);
            if (_patternFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_patternFragmentModule);
            if (_fullscreenVertexModule.IsNotNull) deviceApi.vkDestroyShaderModule(_fullscreenVertexModule);
        }

        // 销毁后统一回到空句柄，保持"句柄非空才销毁"的幂等约定。
        _presentPipeline = VkPipeline.Null;
        _patternPipeline = VkPipeline.Null;
        _flipPipeline = VkPipeline.Null;
        _scalePipeline = VkPipeline.Null;
        _pipelineLayout = VkPipelineLayout.Null;
        _descriptorSetLayout = VkDescriptorSetLayout.Null;
        _presentFragmentModule = VkShaderModule.Null;
        _scaleFragmentModule = VkShaderModule.Null;
        _flipFragmentModule = VkShaderModule.Null;
        _patternFragmentModule = VkShaderModule.Null;
        _fullscreenVertexModule = VkShaderModule.Null;

        // 两个 RenderPass 句柄由缓存持有并销毁，这里只清空本类的引用。
        _presentRenderPass = VkRenderPass.Null;
        _intermediateRenderPass = VkRenderPass.Null;
        _presentFormat = VkFormat.Undefined;
        _intermediateFramebuffers = Array.Empty<VkFramebuffer>();
        _presentFramebuffers = Array.Empty<VkFramebuffer>();
        _extent = default;

        _renderPassCache.Dispose();
    }

    private void ValidateRenderArguments(int frameSlot, VkExtent2D extent, uint imageIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if ((uint)frameSlot >= VulkanTexturePool.FrameSlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(frameSlot), frameSlot, "帧槽索引超出范围。");
        }

        if (!_swapchainResourcesCreated) throw new InvalidOperationException("呈现资源尚未创建，不能录制渲染命令。");

        if (extent.width != _extent.width || extent.height != _extent.height)
        {
            throw new ArgumentOutOfRangeException(
                nameof(extent), $"渲染范围 {extent.width}x{extent.height} 与已创建的呈现资源尺寸 {_extent.width}x{_extent.height} 不一致。");
        }

        if (imageIndex >= (uint)_presentFramebuffers.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(imageIndex), imageIndex, "Swapchain 图像索引超出范围。");
        }
    }

    private void CreateIntermediateFramebuffers(VkExtent2D extent)
    {
        int count = VulkanTexturePool.PassCount * VulkanTexturePool.FrameSlotCount;
        VkFramebuffer[] framebuffers = new VkFramebuffer[count];

        for (int pass = 0; pass < VulkanTexturePool.PassCount; pass++)
        {
            for (int slot = 0; slot < VulkanTexturePool.FrameSlotCount; slot++)
            {
                framebuffers[FramebufferIndex(pass, slot)] =
                    CreateFramebuffer(_intermediateRenderPass, _texturePool.GetView(pass, slot), extent);
            }
        }

        _intermediateFramebuffers = framebuffers;
    }

    private void CreatePresentFramebuffers(VkExtent2D extent)
    {
        VkImageView[] views = _swapchain.Views;
        VkFramebuffer[] framebuffers = new VkFramebuffer[views.Length];

        for (int i = 0; i < views.Length; i++)
        {
            framebuffers[i] = CreateFramebuffer(_presentRenderPass, views[i], extent);
        }

        _presentFramebuffers = framebuffers;
    }

    private void EnsurePresentPipeline()
    {
        VkFormat format = _swapchain.Format;
        if (_presentPipeline.IsNotNull && _presentFormat == format) return;

        if (_presentPipeline.IsNotNull)
        {
            _deviceApi.vkDestroyPipeline(_presentPipeline);
            _presentPipeline = VkPipeline.Null;
        }

        // 呈现通道的初始与最终布局都是 COLOR_ATTACHMENT_OPTIMAL；与 PRESENT_SRC_KHR 的转换由渲染引擎用显式屏障负责。
        _presentRenderPass = _renderPassCache.GetPresent(format);
        _presentPipeline = CreatePipeline(_presentRenderPass, _fullscreenVertexModule, _presentFragmentModule, "present");
        _presentFormat = format;
    }

    private VkFramebuffer CreateFramebuffer(VkRenderPass renderPass, VkImageView view, VkExtent2D extent)
    {
        VkFramebufferCreateInfo createInfo = new()
        {
            renderPass = renderPass,
            attachmentCount = 1,
            pAttachments = &view,
            width = extent.width,
            height = extent.height,
            layers = 1,
        };

        VkResult result = _deviceApi.vkCreateFramebuffer(in createInfo, out VkFramebuffer framebuffer);
        VulkanApi.CheckResult(result, "创建 Framebuffer 失败。");
        return framebuffer;
    }

    private void TransitionForColorAttachment(VkCommandBuffer cmd, int pass, int slot)
    {
        VkImageLayout current = _texturePool.GetLayout(pass, slot);
        if (current == VkImageLayout.ColorAttachmentOptimal) return;

        VkPipelineStageFlags srcStage;
        VkAccessFlags srcAccess;

        if (current == VkImageLayout.ShaderReadOnlyOptimal)
        {
            // 上一帧采样过该纹理：等待片元着色器读取完成后才能作为颜色附件写入。
            srcStage = VkPipelineStageFlags.FragmentShader;
            srcAccess = VkAccessFlags.ShaderRead;
        }
        else
        {
            // 首次使用（UNDEFINED）：无需等待前序访问，内容由 RenderPass 的 Clear 覆盖。
            srcStage = VkPipelineStageFlags.TopOfPipe;
            srcAccess = VkAccessFlags.None;
        }

        RecordImageBarrier(cmd, _texturePool.GetImage(pass, slot), srcStage, srcAccess,
                           VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                           current, VkImageLayout.ColorAttachmentOptimal);

        _texturePool.SetLayout(pass, slot, VkImageLayout.ColorAttachmentOptimal);
    }

    private void TransitionToShaderRead(VkCommandBuffer cmd, int pass, int slot)
    {
        VkImageLayout current = _texturePool.GetLayout(pass, slot);
        if (current == VkImageLayout.ShaderReadOnlyOptimal) return;

        RecordImageBarrier(cmd, _texturePool.GetImage(pass, slot),
                           VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                           VkPipelineStageFlags.FragmentShader, VkAccessFlags.ShaderRead,
                           current, VkImageLayout.ShaderReadOnlyOptimal);

        _texturePool.SetLayout(pass, slot, VkImageLayout.ShaderReadOnlyOptimal);
    }

    private void RecordImageBarrier(
        VkCommandBuffer cmd, VkImage image, VkPipelineStageFlags srcStage, VkAccessFlags srcAccess,
        VkPipelineStageFlags dstStage, VkAccessFlags dstAccess, VkImageLayout oldLayout, VkImageLayout newLayout)
    {
        Span<VkImageMemoryBarrier> barriers = stackalloc VkImageMemoryBarrier[1];
        barriers[0] = new VkImageMemoryBarrier
        {
            srcAccessMask = srcAccess,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VulkanApi.VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };

        _deviceApi.vkCmdPipelineBarrier(cmd, srcStage, dstStage, VkDependencyFlags.None,
                                        Span<VkMemoryBarrier>.Empty, Span<VkBufferMemoryBarrier>.Empty, barriers);
    }

    private void BeginPass(VkCommandBuffer cmd, VkFramebuffer framebuffer, VkRenderPass renderPass, VkExtent2D extent)
    {
        VkClearValue clearValue = new(0f, 0f, 0f, 1f);

        VkRenderPassBeginInfo beginInfo = new()
        {
            renderPass = renderPass,
            framebuffer = framebuffer,
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            clearValueCount = 1,
            pClearValues = &clearValue,
        };

        _deviceApi.vkCmdBeginRenderPass(cmd, &beginInfo, VkSubpassContents.Inline);
        _deviceApi.vkCmdSetViewport(cmd, 0, new VkViewport(0f, 0f, extent.width, extent.height, 0f, 1f));
        _deviceApi.vkCmdSetScissor(cmd, 0, new VkRect2D(0, 0, extent.width, extent.height));
    }

    private void BindPipeline(VkCommandBuffer cmd, VkPipeline pipeline)
    {
        _deviceApi.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, pipeline);
    }

    private void BindPipelineWithTexture(VkCommandBuffer cmd, VkPipeline pipeline, VkDescriptorSet descriptorSet)
    {
        _deviceApi.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, pipeline);

        Span<VkDescriptorSet> descriptorSets = stackalloc VkDescriptorSet[1];
        descriptorSets[0] = descriptorSet;

        _deviceApi.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _pipelineLayout, 0, descriptorSets);
    }

    private VkShaderModule CreateShaderModule(ReadOnlySpan<byte> bytecode, string name)
    {
        VkResult result = _deviceApi.vkCreateShaderModule(bytecode, null, out VkShaderModule module);
        VulkanApi.CheckResult(result, $"创建着色器模块 {name} 失败。");
        return module;
    }

    private VkDescriptorSetLayout CreateDescriptorSetLayout()
    {
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[1];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            binding = TextureBinding,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            descriptorCount = 1,
            stageFlags = VkShaderStageFlags.Fragment,
            pImmutableSamplers = null,
        };

        VkDescriptorSetLayoutCreateInfo createInfo = new()
        {
            bindingCount = 1,
            pBindings = bindings,
        };

        VkResult result = _deviceApi.vkCreateDescriptorSetLayout(in createInfo, out VkDescriptorSetLayout setLayout);
        VulkanApi.CheckResult(result, "创建描述符集布局失败。");
        return setLayout;
    }

    private VkPipelineLayout CreatePipelineLayout(VkDescriptorSetLayout setLayout)
    {
        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[1];
        setLayouts[0] = setLayout;

        VkPipelineLayoutCreateInfo createInfo = new()
        {
            setLayoutCount = 1,
            pSetLayouts = setLayouts,
            pushConstantRangeCount = 0,
            pPushConstantRanges = null,
        };

        VkResult result = _deviceApi.vkCreatePipelineLayout(in createInfo, out VkPipelineLayout pipelineLayout);
        VulkanApi.CheckResult(result, "创建管线布局失败。");
        return pipelineLayout;
    }

    private VkPipeline CreatePipeline(
        VkRenderPass renderPass, VkShaderModule vertexShader, VkShaderModule fragmentShader, string description)
    {
        VkPipelineShaderStageCreateInfo* stages = stackalloc VkPipelineShaderStageCreateInfo[2];

        fixed (byte* entryPoint = s_mainEntryPoint)
        {
            stages[0] = new VkPipelineShaderStageCreateInfo
            {
                stage = VkShaderStageFlags.Vertex,
                module = vertexShader,
                pName = entryPoint,
            };

            stages[1] = new VkPipelineShaderStageCreateInfo
            {
                stage = VkShaderStageFlags.Fragment,
                module = fragmentShader,
                pName = entryPoint,
            };

            VkPipelineVertexInputStateCreateInfo vertexInput = new();
            VkPipelineInputAssemblyStateCreateInfo inputAssembly = new()
            {
                topology = VkPrimitiveTopology.TriangleList,
                primitiveRestartEnable = false,
            };
            VkPipelineViewportStateCreateInfo viewportState = new()
            {
                viewportCount = 1,
                scissorCount = 1,
            };
            VkPipelineRasterizationStateCreateInfo rasterization = new()
            {
                depthClampEnable = false,
                rasterizerDiscardEnable = false,
                polygonMode = VkPolygonMode.Fill,
                cullMode = VkCullModeFlags.None,
                frontFace = VkFrontFace.CounterClockwise,
                depthBiasEnable = false,
                lineWidth = 1f,
            };
            VkPipelineMultisampleStateCreateInfo multisample = new()
            {
                rasterizationSamples = VkSampleCountFlags.Count1,
                sampleShadingEnable = false,
            };
            VkPipelineColorBlendAttachmentState blendAttachment = new()
            {
                blendEnable = false,
                srcColorBlendFactor = VkBlendFactor.One,
                dstColorBlendFactor = VkBlendFactor.Zero,
                colorBlendOp = VkBlendOp.Add,
                srcAlphaBlendFactor = VkBlendFactor.One,
                dstAlphaBlendFactor = VkBlendFactor.Zero,
                alphaBlendOp = VkBlendOp.Add,
                colorWriteMask = VkColorComponentFlags.All,
            };
            VkPipelineColorBlendStateCreateInfo colorBlend = new()
            {
                logicOpEnable = false,
                logicOp = VkLogicOp.Copy,
                attachmentCount = 1,
                pAttachments = &blendAttachment,
            };

            VkDynamicState* dynamicStates = stackalloc VkDynamicState[2];
            dynamicStates[0] = VkDynamicState.Viewport;
            dynamicStates[1] = VkDynamicState.Scissor;

            VkPipelineDynamicStateCreateInfo dynamicState = new()
            {
                dynamicStateCount = 2,
                pDynamicStates = dynamicStates,
            };

            VkGraphicsPipelineCreateInfo createInfo = new()
            {
                stageCount = 2,
                pStages = stages,
                pVertexInputState = &vertexInput,
                pInputAssemblyState = &inputAssembly,
                pViewportState = &viewportState,
                pRasterizationState = &rasterization,
                pMultisampleState = &multisample,
                pColorBlendState = &colorBlend,
                pDynamicState = &dynamicState,
                layout = _pipelineLayout,
                renderPass = renderPass,
                subpass = 0,
                basePipelineHandle = VkPipeline.Null,
                basePipelineIndex = -1,
            };

            VkPipeline pipeline = VkPipeline.Null;
            VkResult result = _deviceApi.vkCreateGraphicsPipelines(VkPipelineCache.Null, 1, &createInfo, &pipeline);
            VulkanApi.CheckResult(result, $"创建 {description} 图形管线失败。");
            return pipeline;
        }
    }

    private static int FramebufferIndex(int pass, int slot) => pass * VulkanTexturePool.FrameSlotCount + slot;
}
