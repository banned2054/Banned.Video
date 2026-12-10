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
///     <para>录制视频帧的 YUV 转 RGB、去色带、HDR 转 SDR 色调映射、缩放与带蓝噪声抖动的最终呈现 Pass，并管理管线、描述符布局、双域纹理池、蓝噪声纹理与帧缓冲。</para>
///     <para>Records the YUV-to-RGB, Deband, HDR-to-SDR tone mapping, scaling, and final presentation passes (with blue-noise dithering) for video frames, and owns the pipelines, descriptor layouts, two-domain texture pool, blue-noise texture, and framebuffers.</para>
/// </summary>
/// <remarks>
///     <para>
///         源分辨率 YUV 转 RGB、去色带（按需）与 HDR 色调映射（直通时跳过）三个 Pass 在源域 Ping-Pong 图像间依次读写，目标分辨率缩放 Pass 写入
///         <c>VK_FORMAT_R16G16B16A16_SFLOAT</c> 纹理，最终呈现 Pass 直接写入 Swapchain 图像。所有图像布局转换都由本类型在录制期用显式
///         <c>vkCmdPipelineBarrier</c> 完成，RenderPass 的初始与最终布局保持一致，不产生隐式转换。
///         录制热路径严格零托管堆分配。
///     </para>
///     <para>
///         The source-resolution YUV-to-RGB, Deband (on demand), and HDR tone mapping (skipped when passing through) passes
///         read and write successive images of the source-domain Ping-Pong pair, the target-resolution scaling pass writes to
///         <c>VK_FORMAT_R16G16B16A16_SFLOAT</c> textures, and the final presentation pass writes directly to the swapchain image.
///         Every image layout transition is recorded explicitly with <c>vkCmdPipelineBarrier</c>, while render passes keep
///         identical initial and final layouts so no implicit transitions occur. Recording performs zero managed heap allocations.
///     </para>
/// </remarks>
internal sealed unsafe partial class VulkanRenderer : IDisposable
{
    private const uint SingleTextureBinding = 0;
    private const uint YuvPlaneBindingCount = 3;
    private const int FullscreenVertexCount = 3;
    private const uint YuvPushConstantSize = 104;
    private const uint DebandPushConstantSize = 32;
    private const uint HdrToneMapPushConstantSize = 80;
    private const uint ScalePushConstantSize = 64;
    private const uint PresentPushConstantSize = 16;
    private const uint LumaNormalizePushConstantSize = 16;
    private const int HookSetLayoutCapacity = VulkanHookStageGraph.MaxSampledTextures + 1;
    private const VkFormat IntermediateFormat = VkFormat.R16G16B16A16Sfloat;
    private const VkFormat LumaInputFormat = VkFormat.R16Sfloat;

    // 入口点名称只在管线创建路径使用；静态 UTF-8 缓冲区避免每次创建时重新编码。
    private static readonly byte[] s_mainEntryPoint = "main\0"u8.ToArray();

    private readonly VulkanContext _context;
    private readonly VulkanSwapchain? _swapchain;
    private readonly VkDeviceApi _deviceApi;
    private readonly RenderPassCache _renderPassCache;
    private readonly VulkanTexturePool _texturePool;
    private readonly VkFramebuffer[] _sourceFramebuffers =
        new VkFramebuffer[VulkanTexturePool.FrameSlotCount * VulkanTexturePool.SourceImagesPerSlot];
    private VkFramebuffer[] _targetFramebuffers = Array.Empty<VkFramebuffer>();

    private VkShaderModule _fullscreenVertexModule;
    private VkShaderModule _yuvToRgbFragmentModule;
    private VkShaderModule _debandFragmentModule;
    private VkShaderModule _hdrToneMapFragmentModule;
    private VkShaderModule _scaleFragmentModule;
    private VkShaderModule _presentVideoFragmentModule;

    private VkDescriptorSetLayout _yuvDescriptorSetLayout;
    private VkDescriptorSetLayout _singleTextureDescriptorSetLayout;

    private VkPipelineLayout _yuvPipelineLayout;
    private VkPipelineLayout _debandPipelineLayout;
    private VkPipelineLayout _hdrToneMapPipelineLayout;
    private VkPipelineLayout _scalePipelineLayout;
    private VkPipelineLayout _presentPipelineLayout;

    private VkPipeline _yuvPipeline;
    private VkPipeline _debandPipeline;
    private VkPipeline _hdrToneMapPipeline;
    private VkPipeline _scalePipeline;
    private VkPipeline _presentPipeline = VkPipeline.Null;

    // 蓝噪声纹理分两阶段初始化：构造期只创建对象，上传由引擎在登记本对象后调用 UploadStaticResources 触发。
    private VulkanBlueNoiseTexture? _blueNoiseTexture;

    private VkRenderPass _intermediateRenderPass;
    private VkRenderPass _presentRenderPass = VkRenderPass.Null;
    private VkFormat _presentFormat = VkFormat.Undefined;
    private bool _presentExternal;
    private float _presentDitherScale;

    private VkFramebuffer[] _presentFramebuffers = Array.Empty<VkFramebuffer>();

    private VkExtent2D _sourceExtent;
    private VkExtent2D _extent;
    private bool _sourceResourcesCreated;
    private bool _swapchainResourcesCreated;
    private bool _disposed;

    /// <summary>
    ///     <para>加载内置着色器，创建描述符集布局、管线布局与中间 Pass 管线，初始化双域中间纹理池，并创建蓝噪声纹理对象（其上传延后到 <see cref="UploadStaticResources" />）。</para>
    ///     <para>Loads built-in shaders, creates descriptor set layouts, pipeline layouts and intermediate pipelines, initializes the two-domain intermediate texture pool, and creates the blue-noise texture object (whose upload is deferred to <see cref="UploadStaticResources" />).</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    /// <param name="swapchain">
    ///     <para>直出呈现的 Swapchain；共享纹理合成路径传 <see langword="null" />，此时由 <see cref="CreateTargetResources" /> 直接提供呈现目标。</para>
    ///     <para>The swapchain used for direct presentation; the shared texture composition path passes <see langword="null" /> and supplies the presentation target through <see cref="CreateTargetResources" /> instead.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>逻辑设备尚未创建、Push Constant 布局字节数与着色器契约不符，或嵌入的 SPIR-V 资源缺失或损坏。</para>
    ///     <para>The logical device is missing, push-constant struct sizes do not match the shader contract, or an embedded SPIR-V resource is missing or malformed.</para>
    /// </exception>
    internal VulkanRenderer(VulkanContext context, VulkanSwapchain? swapchain)
    {
        if (sizeof(YuvToRgbPushConstants) != YuvPushConstantSize)
            throw new InvalidOperationException($"YuvToRgbPushConstants 大小应为 {YuvPushConstantSize} 字节，实际为 {sizeof(YuvToRgbPushConstants)} 字节。");

        if (sizeof(HdrToneMapPushConstants) != HdrToneMapPushConstantSize)
            throw new InvalidOperationException($"HdrToneMapPushConstants 大小应为 {HdrToneMapPushConstantSize} 字节，实际为 {sizeof(HdrToneMapPushConstants)} 字节。");

        if (sizeof(ScalePushConstants) != ScalePushConstantSize)
            throw new InvalidOperationException($"ScalePushConstants 大小应为 {ScalePushConstantSize} 字节，实际为 {sizeof(ScalePushConstants)} 字节。");

        if (sizeof(DebandPushConstants) != DebandPushConstantSize)
            throw new InvalidOperationException($"DebandPushConstants 大小应为 {DebandPushConstantSize} 字节，实际为 {sizeof(DebandPushConstants)} 字节。");

        if (sizeof(PresentPushConstants) != PresentPushConstantSize)
            throw new InvalidOperationException($"PresentPushConstants 大小应为 {PresentPushConstantSize} 字节，实际为 {sizeof(PresentPushConstants)} 字节。");

        _context = context;
        _swapchain = swapchain;
        _deviceApi = context.DeviceApi;
        _renderPassCache = new RenderPassCache(context);

        _singleTextureDescriptorSetLayout = CreateSingleTextureDescriptorSetLayout();
        _texturePool = new VulkanTexturePool(context, _singleTextureDescriptorSetLayout, SingleTextureBinding);

        try
        {
            // 蓝噪声纹理在构造期只创建对象并录制上传命令，不向队列提交；上传由引擎登记本对象后调用 UploadStaticResources 触发，
            // 因此无论创建或上传在哪一步失败，本对象与它都已在引擎的所有权链上。
            _blueNoiseTexture = new VulkanBlueNoiseTexture(context, _singleTextureDescriptorSetLayout);

            _yuvDescriptorSetLayout = CreateYuvDescriptorSetLayout();

            _fullscreenVertexModule = CreateShaderModule(BuiltInShaders.FullscreenVertex, "fullscreen.vert");
            _yuvToRgbFragmentModule = CreateShaderModule(BuiltInShaders.YuvToRgbFragment, "yuv_to_rgb.frag");
            _debandFragmentModule = CreateShaderModule(BuiltInShaders.DebandFragment, "deband.frag");
            _hdrToneMapFragmentModule = CreateShaderModule(BuiltInShaders.HdrToneMapFragment, "hdr_tonemap.frag");
            _scaleFragmentModule = CreateShaderModule(BuiltInShaders.ScaleFragment, "scale.frag");
            _presentVideoFragmentModule = CreateShaderModule(BuiltInShaders.PresentVideoFragment, "present_video.frag");

            _yuvPipelineLayout = CreatePipelineLayout(_yuvDescriptorSetLayout, YuvPushConstantSize);
            _debandPipelineLayout = CreatePipelineLayout(_singleTextureDescriptorSetLayout, DebandPushConstantSize);
            _hdrToneMapPipelineLayout = CreatePipelineLayout(_singleTextureDescriptorSetLayout, HdrToneMapPushConstantSize);
            _scalePipelineLayout = CreatePipelineLayout(_singleTextureDescriptorSetLayout, ScalePushConstantSize);
            _presentPipelineLayout = CreatePipelineLayout(_singleTextureDescriptorSetLayout, _singleTextureDescriptorSetLayout, PresentPushConstantSize);

            _intermediateRenderPass = _renderPassCache.GetIntermediate(IntermediateFormat);

            _yuvPipeline = CreatePipeline(
                _intermediateRenderPass, _yuvPipelineLayout, _fullscreenVertexModule, _yuvToRgbFragmentModule, "yuv_to_rgb");
            _debandPipeline = CreatePipeline(
                _intermediateRenderPass, _debandPipelineLayout, _fullscreenVertexModule, _debandFragmentModule, "deband");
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
    ///     <para>获取当前呈现目标是否为外部共享纹理；为真时 Stage 6 的渲染通道首尾布局均为 <c>GENERAL</c>。</para>
    ///     <para>Gets whether the current presentation target is an external shared texture; when true the Stage 6 render pass uses <c>GENERAL</c> at both ends.</para>
    /// </summary>
    internal bool IsExternalTarget { get; private set; }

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

        // hook 阶段引用源域 Ping-Pong 图像与固定源尺寸的中间纹理，必须先于它们硬释放并由引擎在空闲期重建；
        // 此处不保留旧图，因为随后的 DestroySourceResources 会让它的视图悬垂。
        ReleaseHookGraphNow();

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
    ///     <para>调用方必须先确认 GPU 完成。新目标帧缓冲全部建成后才替换旧目标，共享尺寸变更沿用相同呈现格式。</para>
    ///     <para>The caller must first confirm GPU completion. The old target is replaced once all new framebuffers are ready. Shared resize keeps the presentation format.</para>
    /// </remarks>
    internal void CreateSwapchainResources()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        VulkanSwapchain swapchain = _swapchain ?? throw new InvalidOperationException("本渲染器没有直出 Swapchain，无法建立呈现资源。");
        if (swapchain.Handle.IsNull) throw new InvalidOperationException("Swapchain 尚未创建，无法建立呈现资源。");

        CreateTargetResources(swapchain.Format, swapchain.Extent, swapchain.Views, external: false);
    }

    /// <summary>
    ///     <para>按给定格式、尺寸与呈现图像视图建立目标分辨率中间纹理、目标帧缓冲、呈现管线与呈现帧缓冲，供直出 Swapchain 与外部共享纹理两种呈现目标共用。</para>
    ///     <para>Creates the target-resolution intermediate textures, target framebuffers, presentation pipeline, and presentation framebuffers for the given format, extent, and presentation image views, shared by the direct swapchain and external shared texture presentation targets.</para>
    /// </summary>
    /// <param name="format">
    ///     <para>呈现目标图像的格式；决定抖动量化步长与呈现渲染通道。</para>
    ///     <para>Format of the presentation target image, deciding the dither quantization step and the presentation render pass.</para>
    /// </param>
    /// <param name="extent">
    ///     <para>呈现目标像素尺寸，必须非零。</para>
    ///     <para>Presentation target extent in pixels; must be non-zero.</para>
    /// </param>
    /// <param name="views">
    ///     <para>逐帧可写的呈现图像视图；外部共享路径传入纹理环全部槽位的视图。</para>
    ///     <para>Per-frame writable presentation image views; the external sharing path passes the views of every ring slot.</para>
    /// </param>
    /// <param name="external">
    ///     <para>为 <see langword="true" /> 时按外部共享图像建立渲染通道，初始与最终布局均为 <c>GENERAL</c>。</para>
    ///     <para>When <see langword="true" />, builds the render pass for an external shared image with <c>GENERAL</c> at both ends.</para>
    /// </param>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；本方法不释放或重建源分辨率域资源。</para>
    ///     <para>The caller must ensure the GPU is idle first; this method does not release or rebuild source-resolution domain resources.</para>
    /// </remarks>
    internal void CreateTargetResources(VkFormat format, VkExtent2D extent, VkImageView[] views, bool external)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(views);
        if (extent.width == 0 || extent.height == 0) throw new InvalidOperationException("呈现目标尺寸为零，无法建立呈现资源。");

        VkFramebuffer[] targetFramebuffers = new VkFramebuffer[VulkanTexturePool.FrameSlotCount];
        VkFramebuffer[] presentFramebuffers = new VkFramebuffer[views.Length];
        VulkanTexturePool.TextureDomain target = _texturePool.CreateTargetDomain(extent.width, extent.height);

        try
        {
            EnsurePresentPipeline(format, external);
            CreateFramebuffers(_intermediateRenderPass, extent, target.Views, targetFramebuffers);
            CreateFramebuffers(_presentRenderPass, extent, views, presentFramebuffers);
        }
        catch
        {
            DestroyFramebuffers(presentFramebuffers);
            DestroyFramebuffers(targetFramebuffers);
            _texturePool.ReleaseDomain(target);
            throw;
        }

        // 两组帧缓冲均已建成后再释放旧目标。共享 resize 沿用原有格式和呈现管线。
        DestroySwapchainResources();
        _texturePool.AdoptTargetDomain(target);
        _targetFramebuffers = targetFramebuffers;
        _presentFramebuffers = presentFramebuffers;

        // hook 的 OUTPUT_size 取自 _extent，必须在建立目标资源时同步，共享纹理路径也依赖这一赋值。
        _extent = extent;
        IsExternalTarget = external;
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
            DestroyFramebuffers(_targetFramebuffers);
            DestroyFramebuffers(_presentFramebuffers);
        }

        _targetFramebuffers = Array.Empty<VkFramebuffer>();
        _presentFramebuffers = Array.Empty<VkFramebuffer>();
        _extent = default;
        IsExternalTarget = false;

        _texturePool.ReleaseTarget();
    }

    /// <summary>
    ///     <para>提交蓝噪声抖动查找表的一次性上传并阻塞等待完成；每次挂载表面时在建立呈现资源之前调用一次，不在每帧路径调用。</para>
    ///     <para>Submits the one-shot upload of the blue-noise dither lookup table and blocks until it completes; called once per surface attachment before the presentation resources are created, never on the per-frame path.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         调用方必须已把本对象登记进所有权链，上传失败时才能沿同一条释放路径销毁已创建的句柄。
    ///         上传成功后重复调用为空操作；Swapchain 重建时不重复上传。
    ///     </para>
    ///     <para>
    ///         The caller must already have registered this object in its ownership chain so that a failed upload destroys the
    ///         created handles along the same release path. Repeated calls are no-ops once the upload has succeeded, and the
    ///         upload is not repeated on swapchain rebuilds.
    ///     </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">
    ///     <para>本对象已释放。</para>
    ///     <para>This object has been disposed.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>逻辑设备已不存在，或上传因设备丢失、等待 Fence 失败而未完成。</para>
    ///     <para>The logical device is gone, or the upload did not complete because the device was lost or the fence wait failed.</para>
    /// </exception>
    /// <exception cref="Vortice.Vulkan.VkException">
    ///     <para>上传命令提交失败且确定未被队列接收。</para>
    ///     <para>The upload command submission failed and was definitely not accepted by the queue.</para>
    /// </exception>
    internal void UploadStaticResources()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _blueNoiseTexture!.Upload();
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
    ///     <para>录制 YUV 转 RGB（源分辨率）、去色带（源分辨率，关闭时跳过）、HDR 转 SDR 色调映射（源分辨率，直通时跳过）、Letterbox 缩放（目标分辨率）与带蓝噪声抖动的最终呈现 Pass，全程零托管堆分配。</para>
    ///     <para>Records the YUV-to-RGB (source resolution), Deband (source resolution, skipped when disabled), HDR-to-SDR tone mapping (source resolution, skipped when passing through), letterbox scaling (target resolution), and final presentation pass with blue-noise dithering, with zero managed heap allocations.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         去色带 Pass 是否执行由 <see cref="DebandParameters.NeedsPass" /> 决定，色调映射 Pass 是否执行由
    ///         <see cref="HdrToneMapParameters.NeedsPass" /> 决定。两者都在源域 Ping-Pong 图像间读写：YUV 转 RGB 固定写入索引 0，
    ///         每个被启用的中间 Pass 读取当前有效图像并写入另一张，缩放始终采样最后一张被写入的图像。
    ///         因此两种开关的任意组合下缩放的输入都正确，被跳过的 Pass 不产生任何额外读写。
    ///     </para>
    ///     <para>
    ///         Whether the Deband pass runs is decided by <see cref="DebandParameters.NeedsPass" /> and whether the tone mapping
    ///         pass runs by <see cref="HdrToneMapParameters.NeedsPass" />. Both read and write successive images of the
    ///         source-domain Ping-Pong pair: YUV-to-RGB always writes index 0, each enabled intermediate pass reads the current
    ///         image and writes the other one, and scaling always samples the image written last. Scaling therefore receives the
    ///         correct input for every combination of the two switches, and a skipped pass performs no additional read or write.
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
        DebandParameters deband = ColorPipelineMath.ComputeDebandParameters(options);

        // 外部 hook 建图由引擎在 GPU 空闲时完成；此处只读取已建好的阶段开关，不做分配也不创建资源。
        // 阶段无工作时两处分支都不录制任何命令，Stage 0.5 与 Stage 3 不产生额外 Pass 或资源。
        if (_lumaActive || _mainActive) BeginHookFrame();

        // Stage 0.5：LUMA hook，作用于 YUV→RGB 之前的亮度平面。
        if (_lumaActive) RecordLumaStage(cmd, frameSlot, in frame);

        // Stage 1：YUV 平面纹理 → 源分辨率 RGBA16F（源域 Ping-Pong 0）。
        int currentSourceIndex = 0;
        TransitionSourceForColorAttachment(cmd, frameSlot, currentSourceIndex);
        BeginPass(cmd, _sourceFramebuffers[SourceFramebufferIndex(frameSlot, currentSourceIndex)], _intermediateRenderPass, _sourceExtent);

        // LUMA 有输出时改绑渲染器自建的三平面描述符集：binding 0 为 LUMA 输出，binding 1/2 每帧从上传器复制。
        if (_lumaActive)
        {
            CopyChromaDescriptors(frameSlot, frame.DescriptorSet, _stage1Sets[frameSlot]);
            BindPipelineAndDescriptor(cmd, _yuvPipeline, _yuvPipelineLayout, _stage1Sets[frameSlot]);
        }
        else
        {
            BindPipelineAndDescriptor(cmd, _yuvPipeline, _yuvPipelineLayout, frame.DescriptorSet);
        }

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
            LumaMode = _lumaActive ? 2 : 0,
            LumaOffsetUv = _lumaActive ? _lumaOffsetUv : Vector2.Zero,
        };
        _deviceApi.vkCmdPushConstants(
            cmd, _yuvPipelineLayout, VkShaderStageFlags.Fragment, 0, YuvPushConstantSize, &yuvConstants);
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
        TransitionSourceToShaderRead(cmd, frameSlot, currentSourceIndex);

        // Stage 2：去色带，读当前有效源域图像、写另一张（单 Pass）；关闭时整段跳过。
        if (deband.NeedsPass)
        {
            int nextSourceIndex = 1 - currentSourceIndex;
            TransitionSourceForColorAttachment(cmd, frameSlot, nextSourceIndex);
            BeginPass(cmd, _sourceFramebuffers[SourceFramebufferIndex(frameSlot, nextSourceIndex)], _intermediateRenderPass, _sourceExtent);
            BindPipelineAndDescriptor(cmd, _debandPipeline, _debandPipelineLayout,
                                      _texturePool.GetSourceDescriptor(frameSlot, currentSourceIndex));

            // 采样偏移以源像素为单位计算，因此把源尺寸与其倒数一并传给着色器；种子固定为 0，静态帧不随时间蠕动。
            DebandPushConstants debandConstants = new()
            {
                SrcSize = new Vector2(desc.Width, desc.Height),
                InvSrcSize = new Vector2(1f / desc.Width, 1f / desc.Height),
                Threshold = deband.Threshold,
                Range = deband.Range,
                Iterations = deband.Iterations,
                Seed = 0u,
            };
            _deviceApi.vkCmdPushConstants(
                cmd, _debandPipelineLayout, VkShaderStageFlags.Fragment, 0, DebandPushConstantSize, &debandConstants);
            _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
            _deviceApi.vkCmdEndRenderPass(cmd);
            TransitionSourceToShaderRead(cmd, frameSlot, nextSourceIndex);
            currentSourceIndex = nextSourceIndex;
        }

        // Stage 3：MAIN hook，读当前有效源域图像，输出独立 RGBA16F 图像；未挂载时整段跳过。
        VkDescriptorSet stage4Descriptor = default;
        VkExtent2D stage4Extent = _sourceExtent;
        bool stage4WritesPostMain = false;

        if (_mainActive)
        {
            RecordMainStage(cmd, frameSlot);

            stage4Descriptor = _mainOutputSets[frameSlot];
            stage4Extent = _mainOutExtent;

            // MAIN 输出尺寸与源尺寸不同时，Stage 4 无法写入源域 Ping-Pong，改用独立的后置纹理。
            stage4WritesPostMain = _postMainViews[frameSlot].IsNotNull;
        }

        // Stage 4：HDR 转 SDR 色调映射，读当前有效图像、写另一张；直通时整段跳过。
        if (toneMap.NeedsPass)
        {
            if (stage4WritesPostMain)
            {
                TransitionPostMainForColorAttachment(cmd, frameSlot);
                BeginPass(cmd, _postMainFramebuffers[frameSlot], _intermediateRenderPass, stage4Extent);
                BindPipelineAndDescriptor(cmd, _hdrToneMapPipeline, _hdrToneMapPipelineLayout, stage4Descriptor);
            }
            else
            {
                int nextSourceIndex = 1 - currentSourceIndex;
                TransitionSourceForColorAttachment(cmd, frameSlot, nextSourceIndex);
                BeginPass(cmd, _sourceFramebuffers[SourceFramebufferIndex(frameSlot, nextSourceIndex)], _intermediateRenderPass, _sourceExtent);
                BindPipelineAndDescriptor(
                    cmd, _hdrToneMapPipeline, _hdrToneMapPipelineLayout,
                    _mainActive ? stage4Descriptor : _texturePool.GetSourceDescriptor(frameSlot, currentSourceIndex));
                currentSourceIndex = nextSourceIndex;
            }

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

            if (stage4WritesPostMain) TransitionPostMainToShaderRead(cmd, frameSlot);
            else TransitionSourceToShaderRead(cmd, frameSlot, currentSourceIndex);
        }

        // Stage 5：源分辨率 RGBA16F → 目标分辨率 RGBA16F（支持 Bilinear 与 Catmull-Rom，保持宽高比居中）。
        TransitionTargetForColorAttachment(cmd, frameSlot);
        BeginPass(cmd, _targetFramebuffers[frameSlot], _intermediateRenderPass, swapchainExtent);

        VkDescriptorSet scaleDescriptor;
        Vector2 scaleSourceSize;
        if (toneMap.NeedsPass && stage4WritesPostMain)
        {
            scaleDescriptor = _postMainSets[frameSlot];
            scaleSourceSize = new Vector2(_mainOutExtent.width, _mainOutExtent.height);
        }
        else if (toneMap.NeedsPass)
        {
            // 色调映射写回了源域 Ping-Pong，缩放必须采样那张图像；它的尺寸仍是源尺寸。
            scaleDescriptor = _texturePool.GetSourceDescriptor(frameSlot, currentSourceIndex);
            scaleSourceSize = _mainActive ? new Vector2(_mainOutExtent.width, _mainOutExtent.height) : new Vector2(desc.Width, desc.Height);
        }
        else if (_mainActive)
        {
            scaleDescriptor = _mainOutputSets[frameSlot];
            scaleSourceSize = new Vector2(_mainOutExtent.width, _mainOutExtent.height);
        }
        else
        {
            scaleDescriptor = _texturePool.GetSourceDescriptor(frameSlot, currentSourceIndex);
            scaleSourceSize = new Vector2(desc.Width, desc.Height);
        }

        BindPipelineAndDescriptor(cmd, _scalePipeline, _scalePipelineLayout, scaleDescriptor);

        // Letterbox 始终按原始视频显示尺寸计算；只有 SrcSize 采用 MAIN 输出尺寸，避免中间非等比缩放引入黑边。
        Vector4 contentRect = ColorPipelineMath.ComputeLetterboxRect(
            desc.Width, desc.Height, (int)swapchainExtent.width, (int)swapchainExtent.height);
        ScalePushConstants scaleConstants = new()
        {
            ContentRect = contentRect,
            SrcSize = scaleSourceSize,
            DstSize = new Vector2(swapchainExtent.width, swapchainExtent.height),
            FilterMode = options.ScalingFilter == ScalingFilter.Bilinear ? 0 : 1,
            Reserved1 = 0,
            Reserved2 = 0,
            Reserved3 = 0,

            // MAIN 阶段的 //!OFFSET 由本 Pass 校正：偏移是归一化到 MAIN 输出尺寸的反向修正，未挂载时为零。
            SourceOffsetUv = _mainActive ? _mainOffsetUv : Vector2.Zero,
            Reserved4 = Vector2.Zero,
        };
        _deviceApi.vkCmdPushConstants(
            cmd, _scalePipelineLayout, VkShaderStageFlags.Fragment, 0, ScalePushConstantSize, &scaleConstants);
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
        TransitionTargetToShaderRead(cmd, frameSlot);

        // Stage 6：目标分辨率 RGBA16F → Swapchain UNORM 图像；开启时叠加 64x64 蓝噪声抖动，由着色器显式保住 0/1 端点。
        BeginPass(cmd, _presentFramebuffers[imageIndex], _presentRenderPass, swapchainExtent);
        BindPresentDescriptors(cmd, frameSlot);

        PresentPushConstants presentConstants = new()
        {
            DitherScale = _presentDitherScale,
            DitherEnabled = options.DitherEnabled ? 1 : 0,
            Reserved0 = 0,
            Reserved1 = 0,
        };
        _deviceApi.vkCmdPushConstants(
            cmd, _presentPipelineLayout, VkShaderStageFlags.Fragment, 0, PresentPushConstantSize, &presentConstants);
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
    }

    /// <summary>
    ///     <para>销毁全部帧缓冲、纹理池、蓝噪声纹理、管线、布局、着色器模块与渲染通道缓存。</para>
    ///     <para>Destroys all framebuffers, the texture pool, the blue-noise texture, pipelines, layouts, shader modules, and the render-pass cache.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DestroySwapchainResources();

        // hook 阶段资源引用源域图像与共享描述符集布局，必须先于两者释放。
        DisposeHookResources();

        DestroySourceResources();
        _texturePool.Dispose();

        // 蓝噪声纹理的描述符集依赖单纹理描述符集布局，必须在该布局销毁之前释放。
        _blueNoiseTexture?.Dispose();
        _blueNoiseTexture = null;

        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            if (_presentPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_presentPipeline);
            if (_scalePipeline.IsNotNull) deviceApi.vkDestroyPipeline(_scalePipeline);
            if (_hdrToneMapPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_hdrToneMapPipeline);
            if (_debandPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_debandPipeline);
            if (_yuvPipeline.IsNotNull) deviceApi.vkDestroyPipeline(_yuvPipeline);

            if (_presentPipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_presentPipelineLayout);
            if (_scalePipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_scalePipelineLayout);
            if (_hdrToneMapPipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_hdrToneMapPipelineLayout);
            if (_debandPipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_debandPipelineLayout);
            if (_yuvPipelineLayout.IsNotNull) deviceApi.vkDestroyPipelineLayout(_yuvPipelineLayout);

            if (_yuvDescriptorSetLayout.IsNotNull) deviceApi.vkDestroyDescriptorSetLayout(_yuvDescriptorSetLayout);
            if (_singleTextureDescriptorSetLayout.IsNotNull)
                deviceApi.vkDestroyDescriptorSetLayout(_singleTextureDescriptorSetLayout);

            if (_presentVideoFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_presentVideoFragmentModule);
            if (_scaleFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_scaleFragmentModule);
            if (_hdrToneMapFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_hdrToneMapFragmentModule);
            if (_debandFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_debandFragmentModule);
            if (_yuvToRgbFragmentModule.IsNotNull) deviceApi.vkDestroyShaderModule(_yuvToRgbFragmentModule);
            if (_fullscreenVertexModule.IsNotNull) deviceApi.vkDestroyShaderModule(_fullscreenVertexModule);
        }

        _presentPipeline = VkPipeline.Null;
        _scalePipeline = VkPipeline.Null;
        _hdrToneMapPipeline = VkPipeline.Null;
        _debandPipeline = VkPipeline.Null;
        _yuvPipeline = VkPipeline.Null;
        _presentPipelineLayout = VkPipelineLayout.Null;
        _scalePipelineLayout = VkPipelineLayout.Null;
        _hdrToneMapPipelineLayout = VkPipelineLayout.Null;
        _debandPipelineLayout = VkPipelineLayout.Null;
        _yuvPipelineLayout = VkPipelineLayout.Null;
        _yuvDescriptorSetLayout = VkDescriptorSetLayout.Null;
        _singleTextureDescriptorSetLayout = VkDescriptorSetLayout.Null;
        _presentVideoFragmentModule = VkShaderModule.Null;
        _scaleFragmentModule = VkShaderModule.Null;
        _hdrToneMapFragmentModule = VkShaderModule.Null;
        _debandFragmentModule = VkShaderModule.Null;
        _yuvToRgbFragmentModule = VkShaderModule.Null;
        _fullscreenVertexModule = VkShaderModule.Null;

        _presentRenderPass = VkRenderPass.Null;
        _intermediateRenderPass = VkRenderPass.Null;
        _presentFormat = VkFormat.Undefined;
        _presentExternal = false;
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

    private void CreateFramebuffers(VkRenderPass renderPass, VkExtent2D extent, VkImageView[] views, VkFramebuffer[] framebuffers)
    {
        for (int i = 0; i < views.Length; i++)
        {
            framebuffers[i] = CreateFramebuffer(renderPass, views[i], extent);
        }
    }

    private void DestroyFramebuffers(VkFramebuffer[] framebuffers)
    {
        for (int i = 0; i < framebuffers.Length; i++)
        {
            if (framebuffers[i].IsNotNull) _deviceApi.vkDestroyFramebuffer(framebuffers[i]);
        }
    }

    private void EnsurePresentPipeline(VkFormat format, bool external)
    {
        if (_presentPipeline.IsNotNull && _presentFormat == format && _presentExternal == external) return;

        if (_presentPipeline.IsNotNull)
        {
            _deviceApi.vkDestroyPipeline(_presentPipeline);
            _presentPipeline = VkPipeline.Null;
        }

        // 抖动的量化步长与呈现目标的 UNORM 位深对应：居中偏移 [-0.5, 0.5) 乘以它后恰好落在半个量化步长之内。
        _presentDitherScale = format switch
        {
            VkFormat.B8G8R8A8Unorm or VkFormat.R8G8B8A8Unorm => 1f / 255f,
            VkFormat.A2B10G10R10UnormPack32 or VkFormat.A2R10G10B10UnormPack32 => 1f / 1023f,
            _ => throw new NotSupportedException($"呈现格式 {format} 没有对应的抖动量化步长。"),
        };

        _presentRenderPass = external ? _renderPassCache.GetPresentExternal(format) : _renderPassCache.GetPresent(format);
        _presentPipeline = CreatePipeline(
            _presentRenderPass, _presentPipelineLayout, _fullscreenVertexModule, _presentVideoFragmentModule, "present_video");
        _presentFormat = format;
        _presentExternal = external;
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

    /// <summary>
    ///     <para>在 Stage 6 渲染通道之外录制外部共享图像的所有权获取屏障：把队列族所有权从外部消费者移交给图形队列，并转换到 <c>GENERAL</c>。</para>
    ///     <para>Records the ownership-acquire barrier of an external shared image outside the Stage 6 render pass: it transfers queue-family ownership from the external consumer to the graphics queue and transitions to <c>GENERAL</c>.</para>
    /// </summary>
    /// <param name="cmd">
    ///     <para>处于录制状态的命令缓冲。</para>
    ///     <para>Command buffer currently in recording state.</para>
    /// </param>
    /// <param name="image">
    ///     <para>本帧即将写入的共享槽位图像。</para>
    ///     <para>Shared slot image about to be written this frame.</para>
    /// </param>
    /// <param name="firstUse">
    ///     <para>该槽位首次使用时为 <see langword="true" />：源布局为 <c>UNDEFINED</c> 且不等待任何先前的访问；复用槽位时为 <see langword="false" />，源布局为 <c>GENERAL</c> 并等待消费者读取完成。</para>
    ///     <para><see langword="true" /> on the slot's first use, with <c>UNDEFINED</c> as the source layout and no prior access to wait for; <see langword="false" /> when reusing the slot, with <c>GENERAL</c> as the source layout and a wait for the consumer's reads.</para>
    /// </param>
    /// <remarks>
    ///     <para>调用方必须在 <c>vkQueueSubmit</c> 的 <c>pNext</c> 链挂载 <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c>，屏障本身不承担跨 API 互斥。</para>
    ///     <para>The caller must mount <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c> on the <c>vkQueueSubmit</c> <c>pNext</c> chain; the barrier itself does not provide cross-API mutual exclusion.</para>
    /// </remarks>
    internal void RecordExternalAcquireBarrier(VkCommandBuffer cmd, VkImage image, bool firstUse)
    {
        RecordQueueFamilyBarrier(cmd, image,
                                 firstUse ? VkPipelineStageFlags.BottomOfPipe : VkPipelineStageFlags.TopOfPipe,
                                 firstUse ? VkAccessFlags.None : VkAccessFlags.MemoryRead,
                                 VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                                 firstUse ? VkImageLayout.Undefined : VkImageLayout.General, VkImageLayout.General,
                                 VulkanApi.VK_QUEUE_FAMILY_EXTERNAL, _context.GraphicsQueueFamily);
    }

    /// <summary>
    ///     <para>在 Stage 6 渲染通道之外录制外部共享图像的所有权释放屏障：把队列族所有权归还外部消费者，图像保持 <c>GENERAL</c> 布局。</para>
    ///     <para>Records the ownership-release barrier of an external shared image outside the Stage 6 render pass: it returns queue-family ownership to the external consumer while the image stays in <c>GENERAL</c>.</para>
    /// </summary>
    /// <param name="cmd">
    ///     <para>处于录制状态的命令缓冲。</para>
    ///     <para>Command buffer currently in recording state.</para>
    /// </param>
    /// <param name="image">
    ///     <para>本帧已写入完成的共享槽位图像。</para>
    ///     <para>Shared slot image already written this frame.</para>
    /// </param>
    internal void RecordExternalReleaseBarrier(VkCommandBuffer cmd, VkImage image)
    {
        RecordQueueFamilyBarrier(cmd, image,
                                 VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                                 VkPipelineStageFlags.BottomOfPipe, VkAccessFlags.None,
                                 VkImageLayout.General, VkImageLayout.General,
                                 _context.GraphicsQueueFamily, VulkanApi.VK_QUEUE_FAMILY_EXTERNAL);
    }

    // 队列族所有权移交屏障：与同族布局转换共用附件范围，只替换队列族索引。
    private void RecordQueueFamilyBarrier(
        VkCommandBuffer cmd, VkImage image, VkPipelineStageFlags srcStage, VkAccessFlags srcAccess,
        VkPipelineStageFlags dstStage, VkAccessFlags dstAccess, VkImageLayout oldLayout, VkImageLayout newLayout,
        uint srcQueueFamilyIndex, uint dstQueueFamilyIndex)
    {
        Span<VkImageMemoryBarrier> barriers = stackalloc VkImageMemoryBarrier[1];
        barriers[0] = new VkImageMemoryBarrier
        {
            srcAccessMask = srcAccess,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = srcQueueFamilyIndex,
            dstQueueFamilyIndex = dstQueueFamilyIndex,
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

    // 呈现管线绑定两个描述符集：set 0 为当前帧槽的缩放输出，set 1 为常驻的蓝噪声抖动查找表。
    private void BindPresentDescriptors(VkCommandBuffer cmd, int frameSlot)
    {
        _deviceApi.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, _presentPipeline);

        Span<VkDescriptorSet> descriptorSets = stackalloc VkDescriptorSet[2];
        descriptorSets[0] = _texturePool.GetTargetDescriptor(frameSlot);
        descriptorSets[1] = _blueNoiseTexture!.DescriptorSet;

        _deviceApi.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, _presentPipelineLayout, 0, descriptorSets);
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

    private VkPipelineLayout CreatePipelineLayout(
        VkDescriptorSetLayout setLayout0, VkDescriptorSetLayout setLayout1, uint pushConstantSize)
    {
        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[2];
        setLayouts[0] = setLayout0;
        setLayouts[1] = setLayout1;

        VkPushConstantRange pushConstantRange = new()
        {
            stageFlags = VkShaderStageFlags.Fragment,
            offset = 0,
            size = pushConstantSize,
        };

        VkPipelineLayoutCreateInfo createInfo = new()
        {
            setLayoutCount = 2,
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

    // 与 yuv_to_rgb.frag 的同名 Push Constant 块逐分量对应，共 104 字节（4 × vec4 + 5 × ivec4 + vec2）。
    // 亮度采样模式与色度解耦：LumaMode 2 时 binding 0 已被渲染器换成 LUMA 输出的归一化浮点纹理，并按 LumaOffsetUv 修正坐标。
    [StructLayout(LayoutKind.Sequential)]
    private struct YuvToRgbPushConstants
    {
        public Vector4 Row0AndScale;    // xyz = 矩阵第 0 行，w = 样本缩放系数
        public Vector4 Row1;            // xyz = 矩阵第 1 行，w 保留为 0
        public Vector4 Row2;            // xyz = 矩阵第 2 行，w 保留为 0
        public Vector4 YuvOffset;       // xyz = (yOffset, cOffset, cOffset)，w 保留为 0
        public int LumaWidth;           // 亮度平面宽度（像素）
        public int LumaHeight;          // 亮度平面高度（像素）
        public int ChromaWidth;         // 色度平面宽度（像素）
        public int ChromaHeight;        // 色度平面高度（像素）
        public int LayoutMode;          // 0 = 三平面 planar / 1 = 双平面 semi-planar
        public int Packed16Fallback;    // 0 = 原生 / 1 = R8G8 回退
        public int ManualChroma;        // 0 = 硬件线性色度 / 1 = 手动双线性色度
        public int LumaMode;            // 0 = 直读原生平面 / 1 = 直读打包字节 / 2 = 采样 LUMA hook 输出
        public Vector2 LumaOffsetUv;    // LUMA 输出的归一化偏移修正
    }

    // 与 luma_normalize.frag 的同名 Push Constant 块逐分量对应，共 16 字节（ivec2 + float + int）。
    [StructLayout(LayoutKind.Sequential)]
    private struct LumaNormalizePushConstants
    {
        public int PlaneWidth;      // 原始亮度平面宽度（像素）
        public int PlaneHeight;     // 原始亮度平面高度（像素）
        public float SampleScale;   // 码值归一化系数，与 StagingFrameUploader 的 lumaSampleScale 一致
        public int PackedMode;      // 0 = 原生单通道（R8/R16 UNORM），1 = R8G8 UNORM 打包高低字节
    }

    // 与 deband.frag 的同名 Push Constant 块逐分量对应，共 32 字节（vec2 × 2 + float × 2 + int + uint）。
    [StructLayout(LayoutKind.Sequential)]
    private struct DebandPushConstants
    {
        public Vector2 SrcSize;       // 源纹理宽度、高度（像素）
        public Vector2 InvSrcSize;    // 源纹理宽、高的倒数
        public float Threshold;       // 归一化保边阈值
        public float Range;           // 首轮基础采样半径（源像素单位）
        public int Iterations;        // 单 Pass 内的多半径采样轮数
        public uint Seed;             // 空间哈希种子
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
        public Vector2 SourceOffsetUv;  // MAIN 阶段 //!OFFSET 的归一化反向修正，未挂载时为 0
        public Vector2 Reserved4;
    }

    // 与 present_video.frag 的同名 Push Constant 块逐分量对应，共 16 字节（float + int × 3）。
    [StructLayout(LayoutKind.Sequential)]
    private struct PresentPushConstants
    {
        public float DitherScale;     // 抖动量化步长：8-bit UNORM 为 1.0 / 255.0，10-bit 为 1.0 / 1023.0
        public int DitherEnabled;     // 0 = 关闭 / 1 = 启用蓝噪声抖动
        public int Reserved0;         // 保留为 0
        public int Reserved1;         // 保留为 0
    }
}
