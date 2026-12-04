using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Utils;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>录制视频帧的 YUV 转 RGB、HDR 转 SDR 色调映射、缩放与最终呈现四个渲染 Pass，并管理管线、描述符布局、双域纹理池与帧缓冲。</para>
///     <para>Records the YUV-to-RGB, HDR-to-SDR tone mapping, scaling, and final presentation passes for video frames, and owns the pipelines, descriptor layouts, two-domain texture pool, and framebuffers.</para>
/// </summary>
/// <remarks>
///     <para>
///         源分辨率 YUV 转 RGB 与 HDR 色调映射两个中间 Pass 在源域 Ping-Pong 图像间依次读写，目标分辨率缩放 Pass 写入
///         <c>VK_FORMAT_R16G16B16A16_SFLOAT</c> 纹理，最终呈现 Pass 直接写入 Swapchain 图像。所有图像布局转换都由本类型在录制期用显式
///         <c>vkCmdPipelineBarrier</c> 完成，RenderPass 的初始与最终布局保持一致，不产生隐式转换。
///         录制热路径严格零托管堆分配。
///     </para>
///     <para>
///         The source-resolution YUV-to-RGB and HDR tone mapping passes read and write successive images of the source-domain
///         Ping-Pong pair, the target-resolution scaling pass writes to <c>VK_FORMAT_R16G16B16A16_SFLOAT</c> textures, and the
///         final presentation pass writes directly to the swapchain image. Every image layout transition is recorded explicitly
///         with <c>vkCmdPipelineBarrier</c>, while render passes keep identical initial and final layouts so no implicit
///         transitions occur. Recording performs zero managed heap allocations.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanRenderer : IDisposable
{
    private const uint SingleTextureBinding = 0;
    private const uint YuvPlaneBindingCount = 3;
    private const int FullscreenVertexCount = 3;
    private const uint YuvPushConstantSize = 96;
    private const uint HdrToneMapPushConstantSize = 80;
    private const uint ScalePushConstantSize = 48;
    private const VkFormat IntermediateFormat = VkFormat.R16G16B16A16Sfloat;

    // 入口点名称只在管线创建路径使用；静态 UTF-8 缓冲区避免每次创建时重新编码。
    private static readonly byte[] s_mainEntryPoint = "main\0"u8.ToArray();

    private readonly VulkanContext _context;
    private readonly VulkanSwapchain _swapchain;
    private readonly VkDeviceApi _deviceApi;
    private readonly RenderPassCache _renderPassCache;
    private readonly VulkanTexturePool _texturePool;
    private readonly VkFramebuffer[] _sourceFramebuffers =
        new VkFramebuffer[VulkanTexturePool.FrameSlotCount * VulkanTexturePool.SourceImagesPerSlot];
    private readonly VkFramebuffer[] _targetFramebuffers = new VkFramebuffer[VulkanTexturePool.FrameSlotCount];

    private VkShaderModule _fullscreenVertexModule;
    private VkShaderModule _yuvToRgbFragmentModule;
    private VkShaderModule _hdrToneMapFragmentModule;
    private VkShaderModule _scaleFragmentModule;
    private VkShaderModule _presentVideoFragmentModule;

    private VkDescriptorSetLayout _yuvDescriptorSetLayout;
    private VkDescriptorSetLayout _singleTextureDescriptorSetLayout;

    private VkPipelineLayout _yuvPipelineLayout;
    private VkPipelineLayout _hdrToneMapPipelineLayout;
    private VkPipelineLayout _scalePipelineLayout;
    private VkPipelineLayout _presentPipelineLayout;

    private VkPipeline _yuvPipeline;
    private VkPipeline _hdrToneMapPipeline;
    private VkPipeline _scalePipeline;
    private VkPipeline _presentPipeline = VkPipeline.Null;

    private VkRenderPass _intermediateRenderPass;
    private VkRenderPass _presentRenderPass = VkRenderPass.Null;
    private VkFormat _presentFormat = VkFormat.Undefined;

    private VkFramebuffer[] _presentFramebuffers = Array.Empty<VkFramebuffer>();

    private VkExtent2D _sourceExtent;
    private VkExtent2D _extent;
    private bool _sourceResourcesCreated;
    private bool _swapchainResourcesCreated;
    private bool _disposed;

    /// <summary>
    ///     <para>加载内置着色器，创建描述符集布局、管线布局与中间 Pass 管线，并初始化双域中间纹理池。</para>
    ///     <para>Loads built-in shaders, creates descriptor set layouts, pipeline layouts, and intermediate pipelines, and initializes the two-domain intermediate texture pool.</para>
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
    ///     <para>逻辑设备尚未创建、Push Constant 布局字节数与着色器契约不符，或嵌入的 SPIR-V 资源缺失或损坏。</para>
    ///     <para>The logical device is missing, push-constant struct sizes do not match the shader contract, or an embedded SPIR-V resource is missing or malformed.</para>
    /// </exception>
    internal VulkanRenderer(VulkanContext context, VulkanSwapchain swapchain)
    {
        if (sizeof(YuvToRgbPushConstants) != YuvPushConstantSize)
            throw new InvalidOperationException($"YuvToRgbPushConstants 大小应为 {YuvPushConstantSize} 字节，实际为 {sizeof(YuvToRgbPushConstants)} 字节。");

        if (sizeof(HdrToneMapPushConstants) != HdrToneMapPushConstantSize)
            throw new InvalidOperationException($"HdrToneMapPushConstants 大小应为 {HdrToneMapPushConstantSize} 字节，实际为 {sizeof(HdrToneMapPushConstants)} 字节。");

        if (sizeof(ScalePushConstants) != ScalePushConstantSize)
            throw new InvalidOperationException($"ScalePushConstants 大小应为 {ScalePushConstantSize} 字节，实际为 {sizeof(ScalePushConstants)} 字节。");

        _context = context;
        _swapchain = swapchain;
        _deviceApi = context.DeviceApi;
        _renderPassCache = new RenderPassCache(context);

        _singleTextureDescriptorSetLayout = CreateSingleTextureDescriptorSetLayout();
        _texturePool = new VulkanTexturePool(context, _singleTextureDescriptorSetLayout, SingleTextureBinding);

        try
        {
            _yuvDescriptorSetLayout = CreateYuvDescriptorSetLayout();

            _fullscreenVertexModule = CreateShaderModule(BuiltInShaders.FullscreenVertex, "fullscreen.vert");
            _yuvToRgbFragmentModule = CreateShaderModule(BuiltInShaders.YuvToRgbFragment, "yuv_to_rgb.frag");
            _hdrToneMapFragmentModule = CreateShaderModule(BuiltInShaders.HdrToneMapFragment, "hdr_tonemap.frag");
            _scaleFragmentModule = CreateShaderModule(BuiltInShaders.ScaleFragment, "scale.frag");
            _presentVideoFragmentModule = CreateShaderModule(BuiltInShaders.PresentVideoFragment, "present_video.frag");

            _yuvPipelineLayout = CreatePipelineLayout(_yuvDescriptorSetLayout, YuvPushConstantSize);
            _hdrToneMapPipelineLayout = CreatePipelineLayout(_singleTextureDescriptorSetLayout, HdrToneMapPushConstantSize);
            _scalePipelineLayout = CreatePipelineLayout(_singleTextureDescriptorSetLayout, ScalePushConstantSize);
            _presentPipelineLayout = CreatePipelineLayout(_singleTextureDescriptorSetLayout, 0);

            _intermediateRenderPass = _renderPassCache.GetIntermediate(IntermediateFormat);

            _yuvPipeline = CreatePipeline(
                _intermediateRenderPass, _yuvPipelineLayout, _fullscreenVertexModule, _yuvToRgbFragmentModule, "yuv_to_rgb");
            _hdrToneMapPipeline = CreatePipeline(
                _intermediateRenderPass, _hdrToneMapPipelineLayout, _fullscreenVertexModule, _hdrToneMapFragmentModule, "hdr_tonemap");
            _scalePipeline = CreatePipeline(
                _intermediateRenderPass, _scalePipelineLayout, _fullscreenVertexModule, _scaleFragmentModule, "scale");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>获取 YUV 三平面输入描述符集布局（<c>set = 0, binding = 0, 1, 2</c>），供上传器分配兼容描述符集。</para>
    ///     <para>Gets the three-plane YUV input descriptor set layout (<c>set = 0, binding = 0, 1, 2</c>) for allocating compatible descriptor sets in the uploader.</para>
    /// </summary>
    internal VkDescriptorSetLayout YuvDescriptorSetLayout => _yuvDescriptorSetLayout;

    /// <summary>
    ///     <para>确保源分辨率中间纹理与源帧缓冲匹配指定的视频帧尺寸；尺寸未变化时直接复用。</para>
    ///     <para>Ensures source-resolution intermediate textures and framebuffers match the specified video frame size, reusing them when unchanged.</para>
    /// </summary>
    /// <param name="srcWidth">
    ///     <para>视频帧宽度（像素），必须大于 0。</para>
    ///     <para>Video frame width in pixels; must be positive.</para>
    /// </param>
    /// <param name="srcHeight">
    ///     <para>视频帧高度（像素），必须大于 0。</para>
    ///     <para>Video frame height in pixels; must be positive.</para>
    /// </param>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；本方法不触碰目标尺寸与 Swapchain 资源。</para>
    ///     <para>The caller must ensure the GPU is idle first; this method does not touch target-size or swapchain resources.</para>
    /// </remarks>
    internal void EnsureSourceResources(uint srcWidth, uint srcHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (srcWidth == 0) throw new ArgumentOutOfRangeException(nameof(srcWidth), "源纹理宽度必须为正。");
        if (srcHeight == 0) throw new ArgumentOutOfRangeException(nameof(srcHeight), "源纹理高度必须为正。");

        if (_sourceResourcesCreated && _sourceExtent.width == srcWidth && _sourceExtent.height == srcHeight) return;

        DestroySourceResources();

        VkExtent2D extent = new(srcWidth, srcHeight);
        try
        {
            _texturePool.EnsureSourceSize(srcWidth, srcHeight);

            for (int slot = 0; slot < VulkanTexturePool.FrameSlotCount; slot++)
            {
                for (int index = 0; index < VulkanTexturePool.SourceImagesPerSlot; index++)
                {
                    _sourceFramebuffers[SourceFramebufferIndex(slot, index)] = CreateFramebuffer(
                        _intermediateRenderPass, _texturePool.GetSourceView(slot, index), extent);
                }
            }
        }
        catch
        {
            DestroySourceResources();
            throw;
        }

        _sourceExtent = extent;
        _sourceResourcesCreated = true;
    }

    /// <summary>
    ///     <para>按当前 Swapchain 尺寸重建目标分辨率中间纹理、目标与呈现帧缓冲，并确保呈现管线匹配 Swapchain 格式。</para>
    ///     <para>Rebuilds target-resolution intermediate textures, target and presentation framebuffers at the current swapchain extent, and ensures the presentation pipeline matches the swapchain format.</para>
    /// </summary>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；本方法不释放或重建源分辨率域资源。</para>
    ///     <para>The caller must ensure the GPU is idle first; this method does not release or rebuild source-resolution domain resources.</para>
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
            _texturePool.EnsureTargetSize(extent.width, extent.height);
            CreateTargetFramebuffers(extent);
            EnsurePresentPipeline();
            CreatePresentFramebuffers(extent);
        }
        catch
        {
            DestroySwapchainResources();
            throw;
        }

        _extent = extent;
        _swapchainResourcesCreated = true;
    }

    /// <summary>
    ///     <para>销毁目标分辨率帧缓冲、呈现帧缓冲及纹理池目标域资源，保留源分辨率域资源以支持 Swapchain 缩放复用。</para>
    ///     <para>Destroys target and presentation framebuffers and releases the texture pool's target domain while preserving source-domain resources across swapchain resizes.</para>
    /// </summary>
    internal void DestroySwapchainResources()
    {
        _swapchainResourcesCreated = false;

        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            for (int i = 0; i < _targetFramebuffers.Length; i++)
            {
                if (_targetFramebuffers[i].IsNotNull) deviceApi.vkDestroyFramebuffer(_targetFramebuffers[i]);
            }

            for (int i = 0; i < _presentFramebuffers.Length; i++)
            {
                if (_presentFramebuffers[i].IsNotNull) deviceApi.vkDestroyFramebuffer(_presentFramebuffers[i]);
            }
        }

        Array.Clear(_targetFramebuffers);
        _presentFramebuffers = Array.Empty<VkFramebuffer>();
        _extent = default;

        _texturePool.ReleaseTarget();
    }

    /// <summary>
    ///     <para>当尚未提交任何视频帧时，仅对指定 Swapchain 图像执行一次清屏为纯黑不透明的呈现通道。</para>
    ///     <para>Executes a single clear-to-opaque-black presentation pass on the specified swapchain image when no video frame has been submitted yet.</para>
    /// </summary>
    /// <param name="cmd">
    ///     <para>处于录制状态的命令缓冲。</para>
    ///     <para>Command buffer currently in recording state.</para>
    /// </param>
    /// <param name="swapchainExtent">
    ///     <para>当前 Swapchain 图像尺寸。</para>
    ///     <para>Current swapchain image extent.</para>
    /// </param>
    /// <param name="imageIndex">
    ///     <para>本帧获取到的 Swapchain 图像索引。</para>
    ///     <para>Acquired swapchain image index for the current frame.</para>
    /// </param>
    internal void RenderEmpty(VkCommandBuffer cmd, VkExtent2D swapchainExtent, uint imageIndex)
    {
        ValidatePresentArguments(swapchainExtent, imageIndex);

        BeginPass(cmd, _presentFramebuffers[imageIndex], _presentRenderPass, swapchainExtent);
        _deviceApi.vkCmdEndRenderPass(cmd);
    }

    /// <summary>
    ///     <para>录制 YUV 转 RGB（源分辨率）、HDR 转 SDR 色调映射（源分辨率，直通时跳过）、Letterbox 缩放（目标分辨率）与最终呈现四个 Pass，全程零托管堆分配。</para>
    ///     <para>Records the YUV-to-RGB (source resolution), HDR-to-SDR tone mapping (source resolution, skipped when passing through), letterbox scaling (target resolution), and final presentation passes with zero managed heap allocations.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         色调映射 Pass 是否执行由 <see cref="HdrToneMapParameters.NeedsPass" /> 决定：源与目标的色域及传输函数完全一致
    ///         （SDR 直通）时跳过该 Pass，缩放直接采样 YUV 转 RGB 的输出，不产生任何额外读写。
    ///     </para>
    ///     <para>
    ///         Whether the tone mapping pass runs is decided by <see cref="HdrToneMapParameters.NeedsPass" />: when source and target
    ///         share the same primaries and transfer function (SDR pass-through), the pass is skipped and scaling samples the
    ///         YUV-to-RGB output directly without any additional read or write.
    ///     </para>
    /// </remarks>
    /// <param name="cmd">
    ///     <para>处于录制状态的命令缓冲。</para>
    ///     <para>Command buffer currently in recording state.</para>
    /// </param>
    /// <param name="frameSlot">
    ///     <para>当前帧槽索引（0 或 1）。</para>
    ///     <para>Current frame slot index (0 or 1).</para>
    /// </param>
    /// <param name="swapchainExtent">
    ///     <para>当前 Swapchain 渲染范围。</para>
    ///     <para>Current swapchain render extent.</para>
    /// </param>
    /// <param name="imageIndex">
    ///     <para>本帧获取到的 Swapchain 图像索引，其布局必须已由调用方转换为 <c>COLOR_ATTACHMENT_OPTIMAL</c>。</para>
    ///     <para>Acquired swapchain image index whose layout must already be <c>COLOR_ATTACHMENT_OPTIMAL</c>.</para>
    /// </param>
    /// <param name="frame">
    ///     <para>上传器提供的当前帧平面描述符集与色彩转换参数快照。</para>
    ///     <para>Current frame plane descriptor set and color-transform snapshot from the uploader.</para>
    /// </param>
    /// <param name="options">
    ///     <para>当前生效的视频渲染管线选项。</para>
    ///     <para>Active video rendering pipeline options.</para>
    /// </param>
    internal void Render(
        VkCommandBuffer cmd, int frameSlot, VkExtent2D swapchainExtent, uint imageIndex,
        in UploadFrameBinding frame, VideoRenderOptions options)
    {
        ValidatePresentArguments(swapchainExtent, imageIndex);

        if ((uint)frameSlot >= VulkanTexturePool.FrameSlotCount)
            throw new ArgumentOutOfRangeException(nameof(frameSlot), frameSlot, "帧槽索引超出范围。");

        if (!_sourceResourcesCreated)
            throw new InvalidOperationException("源分辨率渲染资源尚未建立，不能录制视频帧渲染命令。");

        VideoFrameDescriptor desc = frame.Descriptor;
        if (_sourceExtent.width != (uint)desc.Width || _sourceExtent.height != (uint)desc.Height)
        {
            throw new InvalidOperationException(
                $"源分辨率渲染资源尺寸 {_sourceExtent.width}x{_sourceExtent.height} 与输入帧尺寸 {desc.Width}x{desc.Height} 不一致。");
        }

        // 色调映射参数为纯值类型计算，零堆分配；SDR 同色域同传输函数时 NeedsPass 为 false。
        HdrToneMapParameters toneMap = ColorPipelineMath.ComputeHdrToneMapParameters(desc, options);

        // Stage 1：YUV 平面纹理 → 源分辨率 RGBA16F（源域 Ping-Pong 0）。
        TransitionSourceForColorAttachment(cmd, frameSlot, 0);
        BeginPass(cmd, _sourceFramebuffers[SourceFramebufferIndex(frameSlot, 0)], _intermediateRenderPass, _sourceExtent);
        BindPipelineAndDescriptor(cmd, _yuvPipeline, _yuvPipelineLayout, frame.DescriptorSet);

        YuvToRgbPushConstants yuvConstants = new()
        {
            Row0AndScale = new Vector4(frame.Transform.Row0, frame.SampleScale),
            Row1 = new Vector4(frame.Transform.Row1, 0f),
            Row2 = new Vector4(frame.Transform.Row2, 0f),
            YuvOffset = new Vector4(frame.Transform.Offset, 0f),
            LumaWidth = desc.Width,
            LumaHeight = desc.Height,
            ChromaWidth = desc.ChromaWidth,
            ChromaHeight = desc.ChromaHeight,
            LayoutMode = desc.PlaneCount == 3 ? 0 : 1,
            Packed16Fallback = frame.UsePackedFallback ? 1 : 0,
            ManualChroma = frame.UseManualChroma ? 1 : 0,
            Reserved = 0,
        };
        _deviceApi.vkCmdPushConstants(
            cmd, _yuvPipelineLayout, VkShaderStageFlags.Fragment, 0, YuvPushConstantSize, &yuvConstants);
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
        TransitionSourceToShaderRead(cmd, frameSlot, 0);

        // Stage 4：HDR 转 SDR 色调映射，读源域 Ping-Pong 0、写源域 Ping-Pong 1；直通时整段跳过。
        int scaleInputIndex = 0;
        if (toneMap.NeedsPass)
        {
            TransitionSourceForColorAttachment(cmd, frameSlot, 1);
            BeginPass(cmd, _sourceFramebuffers[SourceFramebufferIndex(frameSlot, 1)], _intermediateRenderPass, _sourceExtent);
            BindPipelineAndDescriptor(cmd, _hdrToneMapPipeline, _hdrToneMapPipelineLayout, _texturePool.GetSourceDescriptor(frameSlot, 0));

            // 传输函数按 TransferFunction 枚举整数值编码，与着色器的常量约定一致。
            HdrToneMapPushConstants toneMapConstants = new()
            {
                GamutRow0AndSrcPeak = new Vector4(toneMap.GamutRow0, toneMap.SourcePeakNits),
                GamutRow1AndDstPeak = new Vector4(toneMap.GamutRow1, toneMap.TargetPeakNits),
                GamutRow2AndHlgGamma = new Vector4(toneMap.GamutRow2, toneMap.HlgSystemGamma),
                MinLuminanceAndHlgRefPeak = new Vector4(toneMap.SourceMinNits, toneMap.TargetMinNits, toneMap.HlgReferencePeakNits, 0f),
                SourceTransfer = (int)toneMap.SourceTransfer,
                TargetTransfer = (int)toneMap.TargetTransfer,
                ToneMappingEnabled = toneMap.ToneMappingEnabled ? 1 : 0,
                ApplyGamutMatrix = desc.ColorPrimaries == ColorPrimaries.Bt709 ? 0 : 1,
            };
            _deviceApi.vkCmdPushConstants(
                cmd, _hdrToneMapPipelineLayout, VkShaderStageFlags.Fragment, 0, HdrToneMapPushConstantSize, &toneMapConstants);
            _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
            _deviceApi.vkCmdEndRenderPass(cmd);
            TransitionSourceToShaderRead(cmd, frameSlot, 1);
            scaleInputIndex = 1;
        }

        // Stage 5：源分辨率 RGBA16F → 目标分辨率 RGBA16F（支持 Bilinear 与 Catmull-Rom，保持宽高比居中）。
        TransitionTargetForColorAttachment(cmd, frameSlot);
        BeginPass(cmd, _targetFramebuffers[frameSlot], _intermediateRenderPass, swapchainExtent);
        BindPipelineAndDescriptor(
            cmd, _scalePipeline, _scalePipelineLayout, _texturePool.GetSourceDescriptor(frameSlot, scaleInputIndex));

        Vector4 contentRect = ColorPipelineMath.ComputeLetterboxRect(
            desc.Width, desc.Height, (int)swapchainExtent.width, (int)swapchainExtent.height);
        ScalePushConstants scaleConstants = new()
        {
            ContentRect = contentRect,
            SrcSize = new Vector2(desc.Width, desc.Height),
            DstSize = new Vector2(swapchainExtent.width, swapchainExtent.height),
            FilterMode = options.ScalingFilter == ScalingFilter.Bilinear ? 0 : 1,
            Reserved1 = 0,
            Reserved2 = 0,
            Reserved3 = 0,
        };
        _deviceApi.vkCmdPushConstants(
            cmd, _scalePipelineLayout, VkShaderStageFlags.Fragment, 0, ScalePushConstantSize, &scaleConstants);
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
        TransitionTargetToShaderRead(cmd, frameSlot);

        // Present：目标分辨率 RGBA16F → Swapchain UNORM 图像。
        BeginPass(cmd, _presentFramebuffers[imageIndex], _presentRenderPass, swapchainExtent);
        BindPipelineAndDescriptor(
            cmd, _presentPipeline, _presentPipelineLayout, _texturePool.GetTargetDescriptor(frameSlot));
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
    }

    /// <summary>
    ///     <para>销毁全部帧缓冲、纹理池、管线、布局、着色器模块与渲染通道缓存。</para>
    ///     <para>Destroys all framebuffers, the texture pool, pipelines, layouts, shader modules, and the render-pass cache.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DestroySwapchainResources();
        DestroySourceResources();
        _texturePool.Dispose();

        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            if (_presentPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_presentPipeline);
            if (_scalePipeline.IsNotNull) deviceApi.vkDestroyPipeline(_scalePipeline);
            if (_hdrToneMapPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_hdrToneMapPipeline);
            if (_yuvPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_yuvPipeline);

            if (_presentPipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_presentPipelineLayout);
            if (_scalePipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_scalePipelineLayout);
            if (_hdrToneMapPipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_hdrToneMapPipelineLayout);
            if (_yuvPipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_yuvPipelineLayout);

            if (_yuvDescriptorSetLayout.IsNotNull) deviceApi.vkDestroyDescriptorSetLayout(_yuvDescriptorSetLayout);
            if (_singleTextureDescriptorSetLayout.IsNotNull)
                deviceApi.vkDestroyDescriptorSetLayout(_singleTextureDescriptorSetLayout);

            if (_presentVideoFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_presentVideoFragmentModule);
            if (_scaleFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_scaleFragmentModule);
            if (_hdrToneMapFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_hdrToneMapFragmentModule);
            if (_yuvToRgbFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_yuvToRgbFragmentModule);
            if (_fullscreenVertexModule.IsNotNull) deviceApi.vkDestroyShaderModule(_fullscreenVertexModule);
        }

        _presentPipeline = VkPipeline.Null;
        _scalePipeline = VkPipeline.Null;
        _hdrToneMapPipeline = VkPipeline.Null;
        _yuvPipeline = VkPipeline.Null;
        _presentPipelineLayout = VkPipelineLayout.Null;
        _scalePipelineLayout = VkPipelineLayout.Null;
        _hdrToneMapPipelineLayout = VkPipelineLayout.Null;
        _yuvPipelineLayout = VkPipelineLayout.Null;
        _yuvDescriptorSetLayout = VkDescriptorSetLayout.Null;
        _singleTextureDescriptorSetLayout = VkDescriptorSetLayout.Null;
        _presentVideoFragmentModule = VkShaderModule.Null;
        _scaleFragmentModule = VkShaderModule.Null;
        _hdrToneMapFragmentModule = VkShaderModule.Null;
        _yuvToRgbFragmentModule = VkShaderModule.Null;
        _fullscreenVertexModule = VkShaderModule.Null;

        _presentRenderPass = VkRenderPass.Null;
        _intermediateRenderPass = VkRenderPass.Null;
        _presentFormat = VkFormat.Undefined;
        _presentFramebuffers = Array.Empty<VkFramebuffer>();
        _sourceExtent = default;
        _extent = default;

        _renderPassCache.Dispose();
    }

    private void DestroySourceResources()
    {
        _sourceResourcesCreated = false;

        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;
            for (int i = 0; i < _sourceFramebuffers.Length; i++)
            {
                if (_sourceFramebuffers[i].IsNotNull) deviceApi.vkDestroyFramebuffer(_sourceFramebuffers[i]);
            }
        }

        Array.Clear(_sourceFramebuffers);
        _sourceExtent = default;
        _texturePool.ReleaseSource();
    }

    private void ValidatePresentArguments(VkExtent2D extent, uint imageIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_swapchainResourcesCreated)
            throw new InvalidOperationException("呈现资源尚未创建，不能录制渲染命令。");

        if (extent.width != _extent.width || extent.height != _extent.height)
        {
            throw new ArgumentOutOfRangeException(
                nameof(extent), $"渲染范围 {extent.width}x{extent.height} 与已创建的呈现资源尺寸 {_extent.width}x{_extent.height} 不一致。");
        }

        if (imageIndex >= (uint)_presentFramebuffers.Length)
            throw new ArgumentOutOfRangeException(nameof(imageIndex), imageIndex, "Swapchain 图像索引超出范围。");
    }

    private void CreateTargetFramebuffers(VkExtent2D extent)
    {
        for (int slot = 0; slot < VulkanTexturePool.FrameSlotCount; slot++)
        {
            _targetFramebuffers[slot] = CreateFramebuffer(_intermediateRenderPass, _texturePool.GetTargetView(slot), extent);
        }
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

        _presentRenderPass = _renderPassCache.GetPresent(format);
        _presentPipeline = CreatePipeline(
            _presentRenderPass, _presentPipelineLayout, _fullscreenVertexModule, _presentVideoFragmentModule, "present_video");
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

    private void TransitionSourceForColorAttachment(VkCommandBuffer cmd, int slot, int index)
    {
        VkImageLayout current = _texturePool.GetSourceLayout(slot, index);
        if (current == VkImageLayout.ColorAttachmentOptimal) return;

        TransitionToColorAttachment(cmd, _texturePool.GetSourceImage(slot, index), current);
        _texturePool.SetSourceLayout(slot, VkImageLayout.ColorAttachmentOptimal, index);
    }

    private void TransitionSourceToShaderRead(VkCommandBuffer cmd, int slot, int index)
    {
        VkImageLayout current = _texturePool.GetSourceLayout(slot, index);
        if (current == VkImageLayout.ShaderReadOnlyOptimal) return;

        TransitionToShaderRead(cmd, _texturePool.GetSourceImage(slot, index), current);
        _texturePool.SetSourceLayout(slot, VkImageLayout.ShaderReadOnlyOptimal, index);
    }

    private void TransitionTargetForColorAttachment(VkCommandBuffer cmd, int slot)
    {
        VkImageLayout current = _texturePool.GetTargetLayout(slot);
        if (current == VkImageLayout.ColorAttachmentOptimal) return;

        TransitionToColorAttachment(cmd, _texturePool.GetTargetImage(slot), current);
        _texturePool.SetTargetLayout(slot, VkImageLayout.ColorAttachmentOptimal);
    }

    private void TransitionTargetToShaderRead(VkCommandBuffer cmd, int slot)
    {
        VkImageLayout current = _texturePool.GetTargetLayout(slot);
        if (current == VkImageLayout.ShaderReadOnlyOptimal) return;

        TransitionToShaderRead(cmd, _texturePool.GetTargetImage(slot), current);
        _texturePool.SetTargetLayout(slot, VkImageLayout.ShaderReadOnlyOptimal);
    }

    private void TransitionToColorAttachment(VkCommandBuffer cmd, VkImage image, VkImageLayout current)
    {
        VkPipelineStageFlags srcStage;
        VkAccessFlags srcAccess;

        if (current == VkImageLayout.ShaderReadOnlyOptimal)
        {
            srcStage = VkPipelineStageFlags.FragmentShader;
            srcAccess = VkAccessFlags.ShaderRead;
        }
        else
        {
            srcStage = VkPipelineStageFlags.TopOfPipe;
            srcAccess = VkAccessFlags.None;
        }

        RecordImageBarrier(cmd, image, srcStage, srcAccess,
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

    private void BindPipelineAndDescriptor(
        VkCommandBuffer cmd, VkPipeline pipeline, VkPipelineLayout pipelineLayout, VkDescriptorSet descriptorSet)
    {
        _deviceApi.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, pipeline);

        Span<VkDescriptorSet> descriptorSets = stackalloc VkDescriptorSet[1];
        descriptorSets[0] = descriptorSet;

        _deviceApi.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, pipelineLayout, 0, descriptorSets);
    }

    private VkShaderModule CreateShaderModule(ReadOnlySpan<byte> bytecode, string name)
    {
        VkResult result = _deviceApi.vkCreateShaderModule(bytecode, null, out VkShaderModule module);
        VulkanApi.CheckResult(result, $"创建着色器模块 {name} 失败。");
        return module;
    }

    private VkDescriptorSetLayout CreateSingleTextureDescriptorSetLayout()
    {
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[1];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            binding = SingleTextureBinding,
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
        VulkanApi.CheckResult(result, "创建单纹理描述符集布局失败。");
        return setLayout;
    }

    private VkDescriptorSetLayout CreateYuvDescriptorSetLayout()
    {
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[(int)YuvPlaneBindingCount];
        for (uint i = 0; i < YuvPlaneBindingCount; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                binding = i,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
                pImmutableSamplers = null,
            };
        }

        VkDescriptorSetLayoutCreateInfo createInfo = new()
        {
            bindingCount = YuvPlaneBindingCount,
            pBindings = bindings,
        };

        VkResult result = _deviceApi.vkCreateDescriptorSetLayout(in createInfo, out VkDescriptorSetLayout setLayout);
        VulkanApi.CheckResult(result, "创建 YUV 三平面描述符集布局失败。");
        return setLayout;
    }

    private VkPipelineLayout CreatePipelineLayout(VkDescriptorSetLayout setLayout, uint pushConstantSize)
    {
        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[1];
        setLayouts[0] = setLayout;

        VkPushConstantRange pushConstantRange = new()
        {
            stageFlags = VkShaderStageFlags.Fragment,
            offset = 0,
            size = pushConstantSize,
        };

        VkPipelineLayoutCreateInfo createInfo = new()
        {
            setLayoutCount = 1,
            pSetLayouts = setLayouts,
            pushConstantRangeCount = pushConstantSize > 0 ? 1u : 0u,
            pPushConstantRanges = pushConstantSize > 0 ? &pushConstantRange : null,
        };

        VkResult result = _deviceApi.vkCreatePipelineLayout(in createInfo, out VkPipelineLayout pipelineLayout);
        VulkanApi.CheckResult(result, "创建管线布局失败。");
        return pipelineLayout;
    }

    private VkPipeline CreatePipeline(
        VkRenderPass renderPass, VkPipelineLayout pipelineLayout,
        VkShaderModule vertexShader, VkShaderModule fragmentShader, string description)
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
                layout = pipelineLayout,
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

    // 源域帧缓冲按 (帧槽 × 每槽图像数 + Ping-Pong 索引) 平铺，与纹理池的源域索引规则一致。
    private static int SourceFramebufferIndex(int slot, int index) =>
        slot * VulkanTexturePool.SourceImagesPerSlot + index;

    [StructLayout(LayoutKind.Sequential)]
    private struct YuvToRgbPushConstants
    {
        public Vector4 Row0AndScale;
        public Vector4 Row1;
        public Vector4 Row2;
        public Vector4 YuvOffset;
        public int LumaWidth;
        public int LumaHeight;
        public int ChromaWidth;
        public int ChromaHeight;
        public int LayoutMode;
        public int Packed16Fallback;
        public int ManualChroma;
        public int Reserved;
    }

    // 与 hdr_tonemap.frag 的同名 Push Constant 块逐分量对应，共 80 字节（4 × vec4 + ivec4）。
    [StructLayout(LayoutKind.Sequential)]
    private struct HdrToneMapPushConstants
    {
        public Vector4 GamutRow0AndSrcPeak;         // xyz = 色域矩阵第 0 行，w = BT.2390 的内容峰值 (nits)
        public Vector4 GamutRow1AndDstPeak;         // xyz = 色域矩阵第 1 行，w = 目标峰值 (nits)
        public Vector4 GamutRow2AndHlgGamma;        // xyz = 色域矩阵第 2 行，w = HLG 系统伽马
        public Vector4 MinLuminanceAndHlgRefPeak;   // x = 源黑电平，y = 目标黑电平，z = HLG OOTF 的参考显示峰值 (nits)，w 保留为 0
        public int SourceTransfer;                  // 源传输函数，取 TransferFunction 的枚举值
        public int TargetTransfer;                  // 目标传输函数，取 TransferFunction 的枚举值
        public int ToneMappingEnabled;              // 0 = 关闭 / 1 = 启用 BT.2390 滚降
        public int ApplyGamutMatrix;                // 0 = 跳过 / 1 = 应用色域矩阵
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScalePushConstants
    {
        public Vector4 ContentRect;
        public Vector2 SrcSize;
        public Vector2 DstSize;
        public int FilterMode;
        public int Reserved1;
        public int Reserved2;
        public int Reserved3;
    }
}
