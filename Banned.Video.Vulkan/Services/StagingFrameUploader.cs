using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Models;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>管理视频帧的 CPU 紧凑暂存、双帧槽持久映射 Staging 缓冲、YUV 平面纹理及按世代跳过上传。</para>
///     <para>Manages compact CPU frame staging, two-slot persistently mapped staging buffers, YUV plane textures, and generation-based upload skipping.</para>
/// </summary>
/// <remarks>
///     <para>
///         CPU 暂存数据与 GPU 资源生命周期完全分离：<see cref="SubmitFrame" /> 可在表面附着前或分离期间安全调用；
///         <see cref="ReleaseGpuResources" /> 仅销毁 Vulkan 侧资源并保留最新提交帧，以便重新附着表面后自动恢复画面。
///         热路径（稳态 <see cref="SubmitFrame" /> 与 <see cref="RecordUploadIfNeeded" />）严格零托管堆分配。
///     </para>
///     <para>
///         CPU staging data and GPU resource lifetimes are decoupled: <see cref="SubmitFrame" /> may be called safely before
///         a surface is attached or while detached, and <see cref="ReleaseGpuResources" /> releases only Vulkan-side resources
///         while retaining the latest submitted frame so rendering recovers automatically after reattachment. Hot paths
///         (steady-state <see cref="SubmitFrame" /> and <see cref="RecordUploadIfNeeded" />) perform zero managed heap allocations.
///     </para>
/// </remarks>
internal sealed unsafe class StagingFrameUploader : IDisposable
{
    /// <summary>
    ///     <para>帧槽数量，与帧同步层保持一致。</para>
    ///     <para>Number of frame slots, matching the frame synchronization layer.</para>
    /// </summary>
    internal const int FrameSlotCount = 2;

    private const int MaxPlaneCount = 3;
    private const int TotalPlaneSlots = FrameSlotCount * MaxPlaneCount;

    private const string UploadPathNone = "n/a";
    private const string UploadPathR8 = "R8_UNORM";
    private const string UploadPathR16 = "R16_UNORM";
    private const string UploadPathR16ManualChroma = "R16_UNORM (manual chroma)";
    private const string UploadPathR8G8Fallback = "R8G8_UNORM fallback";
    private const string UploadPathR8G8FallbackForced = "R8G8_UNORM fallback (forced)";

    private readonly int[] _submittedPlaneOffsets = new int[MaxPlaneCount];
    private readonly ulong[] _uploadedGeneration = new ulong[FrameSlotCount];
    private readonly VkBuffer[] _slotStagingBuffers = new VkBuffer[FrameSlotCount];
    private readonly VkDeviceMemory[] _slotStagingMemories = new VkDeviceMemory[FrameSlotCount];
    private readonly nint[] _slotMappedPtrs = new nint[FrameSlotCount];
    private readonly ulong[] _slotStagingSizes = new ulong[FrameSlotCount];
    private readonly VkDescriptorSet[] _slotDescriptorSets = new VkDescriptorSet[FrameSlotCount];

    private readonly VkImage[] _planeImages = new VkImage[TotalPlaneSlots];
    private readonly VkDeviceMemory[] _planeMemories = new VkDeviceMemory[TotalPlaneSlots];
    private readonly VkImageView[] _planeViews = new VkImageView[TotalPlaneSlots];
    private readonly VkImageLayout[] _planeLayouts = new VkImageLayout[TotalPlaneSlots];
    private readonly uint[] _gpuPlaneWidths = new uint[MaxPlaneCount];
    private readonly uint[] _gpuPlaneHeights = new uint[MaxPlaneCount];

    private VulkanContext? _context;
    private VkDescriptorSetLayout _yuvDescriptorSetLayout = VkDescriptorSetLayout.Null;
    private VkDescriptorPool _descriptorPool = VkDescriptorPool.Null;
    private VkSampler _linearSampler = VkSampler.Null;
    private VkSampler _nearestSampler = VkSampler.Null;

    private byte[] _cpuStagingBuffer = Array.Empty<byte>();
    private VideoFrameDescriptor _submittedDescriptor;
    private YuvToRgbTransform _submittedTransform;
    private int _submittedTotalBytes;
    private ulong _submittedGeneration;
    private bool _hasSubmittedFrame;

    private int _gpuWidth;
    private int _gpuHeight;
    private PixelFormat _gpuFormat;
    private int _gpuPlaneCount;
    private bool _gpuPackedFallback;
    private bool _gpuManualChroma;
    private bool _gpuResourcesCreated;
    private bool _disposed;

    /// <summary>
    ///     <para>构造与渲染引擎共享 <see cref="VulkanContext" /> 的上传器实例；此时不创建任何 GPU 资源。</para>
    ///     <para>Constructs an uploader instance referencing the engine's <see cref="VulkanContext" /> without creating any GPU resources yet.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>渲染引擎持有的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context owned by the render engine.</para>
    /// </param>
    internal StagingFrameUploader(VulkanContext context)
    {
        _context = context;
        ResetPlaneLayouts();
    }

    /// <summary>
    ///     <para>获取或设置是否强制在 10-bit 像素格式下使用 <c>R8G8_UNORM</c> / <c>R8G8B8A8_UNORM</c> 字节打包回退路径。</para>
    ///     <para>Gets or sets whether 10-bit pixel formats are forced onto the <c>R8G8_UNORM</c> / <c>R8G8B8A8_UNORM</c> byte-packed fallback path.</para>
    /// </summary>
    internal bool ForcePacked10BitFallback { get; set; }

    /// <summary>
    ///     <para>获取是否已至少提交过一帧有效的视频数据。</para>
    ///     <para>Gets whether at least one valid video frame has been submitted.</para>
    /// </summary>
    internal bool HasSubmittedFrame => _hasSubmittedFrame;

    /// <summary>
    ///     <para>获取最近一次提交的视频帧元数据描述。</para>
    ///     <para>Gets the metadata descriptor of the most recently submitted video frame.</para>
    /// </summary>
    internal VideoFrameDescriptor SubmittedDescriptor => _submittedDescriptor;

    /// <summary>
    ///     <para>获取当前生效的上传路径静态描述字符串（零分配）。</para>
    ///     <para>Gets the static description string of the active upload path (zero-allocation).</para>
    /// </summary>
    internal string ActiveUploadPath => ResolveActiveUploadPath();

    /// <summary>
    ///     <para>校验并将 CPU 侧视频帧剥离行尾填充后拷入内部紧凑暂存缓冲；可在附着表面前或分离期间调用。</para>
    ///     <para>Validates a CPU-side video frame and copies its active rows into internal compact staging storage; safe to call before surface attachment or while detached.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>待提交的视频帧数据视图；方法返回后不保留任何指向调用方内存的引用。</para>
    ///     <para>Video frame data view to submit; no reference to caller memory is retained after return.</para>
    /// </param>
    internal void SubmitFrame(VideoFrameData frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame.Validate();

        VideoFrameDescriptor descriptor = frame.Descriptor;
        int planeCount = descriptor.PlaneCount;

        Span<int> offsets = stackalloc int[MaxPlaneCount];
        Span<int> compactSizes = stackalloc int[MaxPlaneCount];
        int runningOffset = 0;

        for (int i = 0; i < planeCount; i++)
        {
            if (i > 0) runningOffset = Align16(runningOffset);

            int planeSize = descriptor.GetCompactPlaneSize(i);
            offsets[i] = runningOffset;
            compactSizes[i] = planeSize;
            runningOffset = checked(runningOffset + planeSize);
        }

        int totalBytes = runningOffset;
        if (_cpuStagingBuffer.Length < totalBytes) _cpuStagingBuffer = new byte[totalBytes];

        for (int i = 0; i < planeCount; i++)
        {
            VideoFramePlane plane = frame.GetPlane(i);
            int rowBytes = descriptor.GetPlaneRowBytes(i);
            int planeHeight = descriptor.GetPlaneHeight(i);

            ColorPipelineMath.CopyPlaneCompact(
                plane.Data,
                plane.Stride,
                _cpuStagingBuffer.AsSpan(offsets[i], compactSizes[i]),
                rowBytes,
                planeHeight);
        }

        for (int i = 0; i < MaxPlaneCount; i++) _submittedPlaneOffsets[i] = i < planeCount ? offsets[i] : 0;

        _submittedDescriptor = descriptor;
        _submittedTransform = ColorPipelineMath.ComputeYuvToRgbMatrix(
            descriptor.ColorMatrix, descriptor.ColorRange, descriptor.BitDepth);
        _submittedTotalBytes = totalBytes;
        _hasSubmittedFrame = true;
        _submittedGeneration++;
    }

    /// <summary>
    ///     <para>在逻辑设备与渲染器就绪后绑定上下文及 YUV 描述符集布局，准备按需创建 GPU 上传资源。</para>
    ///     <para>Binds the context and YUV descriptor set layout once the logical device and renderer are ready, preparing GPU upload resources for on-demand creation.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a created logical device.</para>
    /// </param>
    /// <param name="yuvDescriptorSetLayout">
    ///     <para>YUV 转换管线使用的三平面描述符集布局。</para>
    ///     <para>Three-plane descriptor set layout used by the YUV conversion pipeline.</para>
    /// </param>
    internal void AttachDevice(VulkanContext context, VkDescriptorSetLayout yuvDescriptorSetLayout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ReleaseGpuResources();
        _context = context;
        _yuvDescriptorSetLayout = yuvDescriptorSetLayout;
    }

    /// <summary>
    ///     <para>释放全部 Vulkan 侧上传资源并解除对逻辑设备上下文与 YUV 描述符集布局的引用，同时保留 CPU 暂存帧与提交世代。</para>
    ///     <para>Releases all Vulkan-side upload resources and clears the references to the logical device context and YUV descriptor set layout while retaining the CPU staging frame and submitted generation.</para>
    /// </summary>
    /// <remarks>
    ///     <para>应在销毁渲染器或分离表面前且 GPU 空闲时调用；重复调用是幂等的。</para>
    ///     <para>Call before destroying the renderer or detaching a surface while the GPU is idle; repeated calls are idempotent.</para>
    /// </remarks>
    internal void DetachDevice()
    {
        ReleaseGpuResources();
        _context = null;
        _yuvDescriptorSetLayout = VkDescriptorSetLayout.Null;
    }

    /// <summary>
    ///     <para>判断当前已提交帧与设备配置是否需要在录制命令前重建两槽 Staging 缓冲与平面纹理。</para>
    ///     <para>Determines whether the submitted frame and device configuration require rebuilding the two-slot staging buffers and plane textures before command recording.</para>
    /// </summary>
    /// <returns>
    ///     <para>需要重建时返回 <see langword="true" />；尚未提交帧或现有资源兼容时返回 <see langword="false" />。</para>
    ///     <para><see langword="true" /> if GPU resources must be rebuilt; <see langword="false" /> if no frame is submitted or existing resources match.</para>
    /// </returns>
    internal bool NeedsGpuRebuild()
    {
        if (!_hasSubmittedFrame || _context is null || !_context.HasDevice || _yuvDescriptorSetLayout.IsNull) return false;
        if (!_gpuResourcesCreated) return true;

        ResolvePathFlags(_submittedDescriptor, out bool usePackedFallback, out bool useManualChroma);
        return _gpuWidth != _submittedDescriptor.Width ||
               _gpuHeight != _submittedDescriptor.Height ||
               _gpuFormat != _submittedDescriptor.PixelFormat ||
               _gpuPackedFallback != usePackedFallback ||
               _gpuManualChroma != useManualChroma;
    }

    /// <summary>
    ///     <para>按当前提交帧的尺寸、格式与回退策略重建两槽持久映射 Staging 缓冲、平面纹理、采样器与描述符集。</para>
    ///     <para>Rebuilds the two-slot persistently mapped staging buffers, plane textures, samplers, and descriptor sets for the submitted frame's dimensions, format, and fallback mode.</para>
    /// </summary>
    /// <remarks>
    ///     <para>调用方必须在调用前确保 GPU 空闲（例如调用 <c>vkDeviceWaitIdle</c>），严禁在命令缓冲录制期间调用。</para>
    ///     <para>The caller must ensure the GPU is idle before calling (for example via <c>vkDeviceWaitIdle</c>); never invoke during command buffer recording.</para>
    /// </remarks>
    internal void RebuildGpuResources()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_context is null || !_context.HasDevice)
            throw new InvalidOperationException("逻辑设备尚未就绪，无法重建帧上传 GPU 资源。");

        if (_yuvDescriptorSetLayout.IsNull)
            throw new InvalidOperationException("尚未绑定 YUV 描述符集布局，无法重建帧上传 GPU 资源。");

        if (!_hasSubmittedFrame)
            throw new InvalidOperationException("尚无已提交的视频帧，无法重建帧上传 GPU 资源。");

        ReleaseGpuResources();

        VideoFrameDescriptor desc = _submittedDescriptor;
        int planeCount = desc.PlaneCount;
        ResolvePathFlags(desc, out bool usePackedFallback, out bool useManualChroma);

        Span<VkFormat> planeFormats = stackalloc VkFormat[MaxPlaneCount];
        Span<uint> planeWidths = stackalloc uint[MaxPlaneCount];
        Span<uint> planeHeights = stackalloc uint[MaxPlaneCount];

        ResolvePlaneSpecs(desc, usePackedFallback, planeFormats, planeWidths, planeHeights);

        for (int p = 0; p < planeCount; p++)
        {
            ValidatePlaneImageFormat(planeFormats[p], planeWidths[p], planeHeights[p]);
        }

        VkDeviceApi deviceApi = _context.DeviceApi;
        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(
            _context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        try
        {
            _linearSampler = CreateSampler(deviceApi, VkFilter.Linear);
            _nearestSampler = CreateSampler(deviceApi, VkFilter.Nearest);
            CreateDescriptorPool(deviceApi);

            VkSampler lumaSampler = _nearestSampler;
            VkSampler chromaSampler = usePackedFallback || useManualChroma ? _nearestSampler : _linearSampler;

            ulong stagingSize = (ulong)_submittedTotalBytes;

            for (int slot = 0; slot < FrameSlotCount; slot++)
            {
                CreateStagingBuffer(deviceApi, memoryProperties, stagingSize, slot);

                for (int p = 0; p < planeCount; p++)
                {
                    int idx = PlaneIndex(slot, p);
                    VkImage image = CreatePlaneImage(deviceApi, planeFormats[p], planeWidths[p], planeHeights[p]);
                    _planeImages[idx] = image;
                    _planeMemories[idx] = AllocateAndBindImageMemory(deviceApi, image, memoryProperties);
                    _planeViews[idx] = CreatePlaneImageView(deviceApi, image, planeFormats[p]);
                    _planeLayouts[idx] = VkImageLayout.Undefined;
                }

                _slotDescriptorSets[slot] = AllocateDescriptorSet(deviceApi);
                WriteSlotDescriptors(deviceApi, slot, planeCount, lumaSampler, chromaSampler);
                _uploadedGeneration[slot] = 0;
            }
        }
        catch
        {
            ReleaseGpuResources();
            throw;
        }

        _gpuWidth = desc.Width;
        _gpuHeight = desc.Height;
        _gpuFormat = desc.PixelFormat;
        _gpuPlaneCount = planeCount;
        for (int p = 0; p < MaxPlaneCount; p++)
        {
            _gpuPlaneWidths[p] = p < planeCount ? planeWidths[p] : 0;
            _gpuPlaneHeights[p] = p < planeCount ? planeHeights[p] : 0;
        }

        _gpuPackedFallback = usePackedFallback;
        _gpuManualChroma = useManualChroma;
        _gpuResourcesCreated = true;
    }

    /// <summary>
    ///     <para>若当前帧槽的已上传世代落后于最新提交世代，则拷贝 CPU 暂存数据到 Staging 缓冲并录制平面纹理上传命令与布局屏障；随后返回本帧绑定信息。</para>
    ///     <para>Copies CPU staging data into the slot's staging buffer and records plane texture uploads and layout barriers when the slot lags behind the latest submitted generation, then returns the frame binding.</para>
    /// </summary>
    /// <param name="cmd">
    ///     <para>已开始录制的命令缓冲。</para>
    ///     <para>Command buffer currently in recording state.</para>
    /// </param>
    /// <param name="slot">
    ///     <para>帧槽索引（0 或 1）。</para>
    ///     <para>Frame slot index (0 or 1).</para>
    /// </param>
    /// <returns>
    ///     <para>供渲染器执行 YUV 到 RGB 转换所需的描述符集与转换参数快照。</para>
    ///     <para>Descriptor set and conversion parameter snapshot required by the renderer for YUV-to-RGB conversion.</para>
    /// </returns>
    internal UploadFrameBinding RecordUploadIfNeeded(VkCommandBuffer cmd, int slot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if ((uint)slot >= FrameSlotCount)
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "帧槽索引超出范围。");

        if (!_gpuResourcesCreated || _context is null || !_context.HasDevice)
            throw new InvalidOperationException("帧上传 GPU 资源尚未建立，无法录制上传命令。");

        if (_uploadedGeneration[slot] != _submittedGeneration)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            fixed (byte* src = _cpuStagingBuffer)
            {
                Buffer.MemoryCopy(src, (void*)_slotMappedPtrs[slot], _slotStagingSizes[slot], (ulong)_submittedTotalBytes);
            }

            VkBuffer stagingBuffer = _slotStagingBuffers[slot];

            for (int p = 0; p < _gpuPlaneCount; p++)
            {
                int idx = PlaneIndex(slot, p);
                VkImage image = _planeImages[idx];
                VkImageLayout oldLayout = _planeLayouts[idx];

                VkPipelineStageFlags srcStage;
                VkAccessFlags srcAccess;
                if (oldLayout == VkImageLayout.ShaderReadOnlyOptimal)
                {
                    srcStage = VkPipelineStageFlags.FragmentShader;
                    srcAccess = VkAccessFlags.ShaderRead;
                }
                else
                {
                    srcStage = VkPipelineStageFlags.TopOfPipe;
                    srcAccess = VkAccessFlags.None;
                }

                RecordImageBarrier(deviceApi, cmd, image, srcStage, srcAccess,
                                   VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite,
                                   oldLayout, VkImageLayout.TransferDstOptimal);

                VkBufferImageCopy region = new()
                {
                    bufferOffset = (ulong)_submittedPlaneOffsets[p],
                    bufferRowLength = 0,
                    bufferImageHeight = 0,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    imageOffset = default,
                    imageExtent = new VkExtent3D(_gpuPlaneWidths[p], _gpuPlaneHeights[p], 1),
                };

                deviceApi.vkCmdCopyBufferToImage(
                    cmd, stagingBuffer, image, VkImageLayout.TransferDstOptimal, 1, &region);

                RecordImageBarrier(deviceApi, cmd, image,
                                   VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite,
                                   VkPipelineStageFlags.FragmentShader, VkAccessFlags.ShaderRead,
                                   VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal);

                _planeLayouts[idx] = VkImageLayout.ShaderReadOnlyOptimal;
            }

            _uploadedGeneration[slot] = _submittedGeneration;
        }

        float sampleScale = ComputeSampleScale(_submittedDescriptor.PixelFormat, _gpuPackedFallback);
        return new UploadFrameBinding(
            _slotDescriptorSets[slot],
            _submittedDescriptor,
            _submittedTransform,
            _gpuPackedFallback,
            _gpuManualChroma,
            sampleScale);
    }

    /// <summary>
    ///     <para>释放全部 Vulkan 侧上传资源，但保留 CPU 紧凑暂存帧与提交世代，以便重新附着表面后自动恢复渲染。</para>
    ///     <para>Releases all Vulkan-side upload resources while preserving the CPU compact staging frame and generation so rendering recovers automatically after surface reattachment.</para>
    /// </summary>
    /// <remarks>
    ///     <para>调用方必须先保证 GPU 空闲；重复调用是幂等的。</para>
    ///     <para>The caller must ensure the GPU is idle first; repeated calls are idempotent.</para>
    /// </remarks>
    internal void ReleaseGpuResources()
    {
        if (_context is not null && _context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            if (_descriptorPool.IsNotNull)
            {
                deviceApi.vkDestroyDescriptorPool(_descriptorPool);
                _descriptorPool = VkDescriptorPool.Null;
            }

            if (_linearSampler.IsNotNull)
            {
                deviceApi.vkDestroySampler(_linearSampler);
                _linearSampler = VkSampler.Null;
            }

            if (_nearestSampler.IsNotNull)
            {
                deviceApi.vkDestroySampler(_nearestSampler);
                _nearestSampler = VkSampler.Null;
            }

            for (int i = 0; i < TotalPlaneSlots; i++)
            {
                if (_planeViews[i].IsNotNull) deviceApi.vkDestroyImageView(_planeViews[i]);
                if (_planeImages[i].IsNotNull) deviceApi.vkDestroyImage(_planeImages[i]);
                if (_planeMemories[i].IsNotNull) deviceApi.vkFreeMemory(_planeMemories[i]);
            }

            for (int slot = 0; slot < FrameSlotCount; slot++)
            {
                if (_slotMappedPtrs[slot] != nint.Zero && _slotStagingMemories[slot].IsNotNull)
                {
                    deviceApi.vkUnmapMemory(_slotStagingMemories[slot]);
                }

                if (_slotStagingBuffers[slot].IsNotNull) deviceApi.vkDestroyBuffer(_slotStagingBuffers[slot]);
                if (_slotStagingMemories[slot].IsNotNull) deviceApi.vkFreeMemory(_slotStagingMemories[slot]);
            }
        }

        _descriptorPool = VkDescriptorPool.Null;
        _linearSampler = VkSampler.Null;
        _nearestSampler = VkSampler.Null;

        Array.Clear(_planeViews);
        Array.Clear(_planeImages);
        Array.Clear(_planeMemories);
        Array.Clear(_slotStagingBuffers);
        Array.Clear(_slotStagingMemories);
        Array.Clear(_slotMappedPtrs);
        Array.Clear(_slotStagingSizes);
        Array.Clear(_slotDescriptorSets);
        Array.Clear(_uploadedGeneration);
        Array.Clear(_gpuPlaneWidths);
        Array.Clear(_gpuPlaneHeights);
        ResetPlaneLayouts();

        _gpuWidth = 0;
        _gpuHeight = 0;
        _gpuPlaneCount = 0;
        _gpuPackedFallback = false;
        _gpuManualChroma = false;
        _gpuResourcesCreated = false;
    }

    /// <summary>
    ///     <para>释放 GPU 上传资源并清空 CPU 暂存缓冲。</para>
    ///     <para>Releases GPU upload resources and clears the CPU staging buffer.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DetachDevice();

        _cpuStagingBuffer = Array.Empty<byte>();
        _submittedTotalBytes = 0;
        _hasSubmittedFrame = false;
    }

    private string ResolveActiveUploadPath()
    {
        if (!_hasSubmittedFrame) return UploadPathNone;
        if (_submittedDescriptor.BitDepth == 8) return UploadPathR8;
        if (ForcePacked10BitFallback) return UploadPathR8G8FallbackForced;

        // 与实际建链共用同一判断，保证诊断字符串不会与真实上传路径背离。
        ResolvePathFlags(_submittedDescriptor, out bool usePackedFallback, out bool useManualChroma);
        if (usePackedFallback) return UploadPathR8G8Fallback;
        return useManualChroma ? UploadPathR16ManualChroma : UploadPathR16;
    }

    // 按像素格式决定 10-bit 帧能否走原生 16-bit 路径：Yuv420P10Le 的三个平面都是 R16_UNORM，
    // P010 的交错色度平面另需 R16G16_UNORM。着色器以整帧单一开关解包，任一所需格式缺失时整帧回退。
    private void ResolvePathFlags(
        VideoFrameDescriptor descriptor, out bool usePackedFallback, out bool useManualChroma)
    {
        VulkanContext? context = _context;
        bool is10Bit = descriptor.BitDepth == 10;
        bool chromaUsesR16G16 = descriptor.PixelFormat == PixelFormat.P010;

        bool nativeSupported = context is not null &&
                               context.NativeR16UnormTextureSupported &&
                               (!chromaUsesR16G16 || context.NativeR16G16UnormTextureSupported);

        usePackedFallback = is10Bit && (ForcePacked10BitFallback || !nativeSupported);

        // 原生 10-bit 色度只有在该帧色度平面实际使用的格式支持硬件线性过滤时才交给 sampler 插值，
        // 否则改由着色器逐点解包后手动双线性插值；回退路径必须先解包字节，同样走手动插值。
        bool chromaLinearSupported = context is not null &&
                                     (chromaUsesR16G16
                                         ? context.NativeR16G16UnormLinearFilterSupported
                                         : context.NativeR16UnormLinearFilterSupported);

        useManualChroma = is10Bit && (usePackedFallback || !chromaLinearSupported);
    }

    private static void ResolvePlaneSpecs(
        VideoFrameDescriptor desc, bool usePackedFallback,
        Span<VkFormat> formats, Span<uint> widths, Span<uint> heights)
    {
        uint lumaW = (uint)desc.Width;
        uint lumaH = (uint)desc.Height;
        uint chromaW = (uint)desc.ChromaWidth;
        uint chromaH = (uint)desc.ChromaHeight;

        switch (desc.PixelFormat)
        {
            case PixelFormat.Yuv420P:
                formats[0] = VkFormat.R8Unorm;
                formats[1] = VkFormat.R8Unorm;
                formats[2] = VkFormat.R8Unorm;
                widths[0] = lumaW;
                heights[0] = lumaH;
                widths[1] = chromaW;
                heights[1] = chromaH;
                widths[2] = chromaW;
                heights[2] = chromaH;
                break;

            case PixelFormat.Nv12:
                formats[0] = VkFormat.R8Unorm;
                formats[1] = VkFormat.R8G8Unorm;
                widths[0] = lumaW;
                heights[0] = lumaH;
                widths[1] = chromaW;
                heights[1] = chromaH;
                break;

            case PixelFormat.Yuv420P10Le:
                VkFormat format10 = usePackedFallback ? VkFormat.R8G8Unorm : VkFormat.R16Unorm;
                formats[0] = format10;
                formats[1] = format10;
                formats[2] = format10;
                widths[0] = lumaW;
                heights[0] = lumaH;
                widths[1] = chromaW;
                heights[1] = chromaH;
                widths[2] = chromaW;
                heights[2] = chromaH;
                break;

            case PixelFormat.P010:
                formats[0] = usePackedFallback ? VkFormat.R8G8Unorm : VkFormat.R16Unorm;
                formats[1] = usePackedFallback ? VkFormat.R8G8B8A8Unorm : VkFormat.R16G16Unorm;
                widths[0] = lumaW;
                heights[0] = lumaH;
                widths[1] = chromaW;
                heights[1] = chromaH;
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(desc), desc.PixelFormat, "未定义的像素格式。");
        }
    }

    private static float ComputeSampleScale(PixelFormat format, bool usePackedFallback) => format switch
    {
        PixelFormat.Yuv420P or PixelFormat.Nv12 => 1.0f,
        PixelFormat.Yuv420P10Le                 => usePackedFallback ? 1.0f / 1023.0f : 65535.0f / 1023.0f,
        PixelFormat.P010                        => usePackedFallback ? 1.0f / 65472.0f : 65535.0f / 65472.0f,
        _                                       => throw new ArgumentOutOfRangeException(nameof(format), format, "未定义的像素格式。"),
    };

    private static int Align16(int size) => checked((size + 15) & ~15);

    private static int PlaneIndex(int slot, int plane) => slot * MaxPlaneCount + plane;

    private void ResetPlaneLayouts()
    {
        for (int i = 0; i < _planeLayouts.Length; i++) _planeLayouts[i] = VkImageLayout.Undefined;
    }

    private void ValidatePlaneImageFormat(VkFormat format, uint width, uint height)
    {
        VkResult result = _context!.InstanceApi.vkGetPhysicalDeviceImageFormatProperties(
            _context.PhysicalDevice, format, VkImageType.Image2D, VkImageTiling.Optimal,
            VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled, VkImageCreateFlags.None,
            out VkImageFormatProperties properties);

        if (result != VkResult.Success)
            throw new NotSupportedException($"物理设备不支持平面纹理格式 {format}（TransferDst|Sampled）：{result}。");

        if (width > properties.maxExtent.width || height > properties.maxExtent.height)
        {
            throw new NotSupportedException(
                $"平面纹理尺寸 {width}x{height} 超过设备上限 {properties.maxExtent.width}x{properties.maxExtent.height}。");
        }
    }

    private void CreateDescriptorPool(VkDeviceApi deviceApi)
    {
        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[1];
        poolSizes[0] = new VkDescriptorPoolSize(VkDescriptorType.CombinedImageSampler, TotalPlaneSlots);

        VkDescriptorPoolCreateInfo createInfo = new()
        {
            maxSets = FrameSlotCount,
            poolSizeCount = 1,
            pPoolSizes = poolSizes,
        };

        VkResult result = deviceApi.vkCreateDescriptorPool(in createInfo, out _descriptorPool);
        VulkanApi.CheckResult(result, "创建帧上传描述符池失败。");
    }

    private void CreateStagingBuffer(
        VkDeviceApi deviceApi, VkPhysicalDeviceMemoryProperties memoryProperties, ulong size, int slot)
    {
        VkBufferCreateInfo bufferInfo = new()
        {
            size = size,
            usage = VkBufferUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateBuffer(in bufferInfo, out VkBuffer buffer), "创建帧上传 Staging 缓冲失败。");
        _slotStagingBuffers[slot] = buffer;

        deviceApi.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements requirements);
        uint memoryTypeIndex = FindMemoryType(
            requirements.memoryTypeBits,
            VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
            memoryProperties);

        VkMemoryAllocateInfo allocateInfo = new()
        {
            allocationSize = requirements.size,
            memoryTypeIndex = memoryTypeIndex,
        };

        VulkanApi.CheckResult(deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory), "分配 Staging 缓冲内存失败。");
        _slotStagingMemories[slot] = memory;

        VulkanApi.CheckResult(deviceApi.vkBindBufferMemory(buffer, memory, 0), "绑定 Staging 缓冲内存失败。");

        void* mapped = null;
        VulkanApi.CheckResult(
            deviceApi.vkMapMemory(memory, 0, size, VkMemoryMapFlags.None, &mapped), "持久映射 Staging 缓冲内存失败。");

        _slotMappedPtrs[slot] = (nint)mapped;
        _slotStagingSizes[slot] = size;
    }

    private static VkImage CreatePlaneImage(VkDeviceApi deviceApi, VkFormat format, uint width, uint height)
    {
        VkImageCreateInfo createInfo = new()
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(width, height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateImage(in createInfo, out VkImage image), $"创建平面纹理图像（{format}）失败。");
        return image;
    }

    private static VkDeviceMemory AllocateAndBindImageMemory(
        VkDeviceApi deviceApi, VkImage image, VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        deviceApi.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
        uint memoryTypeIndex = FindMemoryType(
            requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal, memoryProperties);

        VkMemoryAllocateInfo allocateInfo = new()
        {
            allocationSize = requirements.size,
            memoryTypeIndex = memoryTypeIndex,
        };

        VulkanApi.CheckResult(deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory), "为平面纹理分配设备内存失败。");

        VkResult bindResult = deviceApi.vkBindImageMemory(image, memory, 0);
        if (bindResult != VkResult.Success)
        {
            deviceApi.vkFreeMemory(memory);
            VulkanApi.CheckResult(bindResult, "绑定平面纹理内存失败。");
        }

        return memory;
    }

    private static VkImageView CreatePlaneImageView(VkDeviceApi deviceApi, VkImage image, VkFormat format)
    {
        VkImageSubresourceRange range = new(VkImageAspectFlags.Color, 0, 1, 0, 1);

        VkImageViewCreateInfo createInfo = new()
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            components = VkComponentMapping.Identity,
            subresourceRange = range,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateImageView(in createInfo, out VkImageView view), $"创建平面纹理视图（{format}）失败。");
        return view;
    }

    private static VkSampler CreateSampler(VkDeviceApi deviceApi, VkFilter filter)
    {
        VkSamplerMipmapMode mipmapMode = filter == VkFilter.Linear
            ? VkSamplerMipmapMode.Linear
            : VkSamplerMipmapMode.Nearest;

        VkSamplerCreateInfo createInfo = new()
        {
            magFilter = filter,
            minFilter = filter,
            mipmapMode = mipmapMode,
            addressModeU = VkSamplerAddressMode.ClampToEdge,
            addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge,
            mipLodBias = 0f,
            anisotropyEnable = false,
            maxAnisotropy = 1f,
            compareEnable = false,
            compareOp = VkCompareOp.Always,
            minLod = 0f,
            maxLod = 0f,
            borderColor = VkBorderColor.FloatOpaqueBlack,
            unnormalizedCoordinates = false,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateSampler(in createInfo, out VkSampler sampler), "创建帧平面采样器失败。");
        return sampler;
    }

    private VkDescriptorSet AllocateDescriptorSet(VkDeviceApi deviceApi)
    {
        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[1];
        setLayouts[0] = _yuvDescriptorSetLayout;

        VkDescriptorSetAllocateInfo allocateInfo = new()
        {
            descriptorPool = _descriptorPool,
            descriptorSetCount = 1,
            pSetLayouts = setLayouts,
        };

        VulkanApi.CheckResult(
            deviceApi.vkAllocateDescriptorSets(in allocateInfo, out VkDescriptorSet descriptorSet),
            "分配帧上传描述符集失败。");
        return descriptorSet;
    }

    private void WriteSlotDescriptors(
        VkDeviceApi deviceApi, int slot, int planeCount, VkSampler lumaSampler, VkSampler chromaSampler)
    {
        VkImageView plane0View = _planeViews[PlaneIndex(slot, 0)];
        VkImageView plane1View = _planeViews[PlaneIndex(slot, 1)];

        // 双平面格式（NV12/P010）下 binding = 2 复用平面 1 视图与采样器，保证描述符集静态有效。
        VkImageView plane2View = planeCount == 3 ? _planeViews[PlaneIndex(slot, 2)] : plane1View;

        VkDescriptorImageInfo* imageInfos = stackalloc VkDescriptorImageInfo[MaxPlaneCount];
        imageInfos[0] = new VkDescriptorImageInfo
        {
            sampler = lumaSampler,
            imageView = plane0View,
            imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        imageInfos[1] = new VkDescriptorImageInfo
        {
            sampler = chromaSampler,
            imageView = plane1View,
            imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        imageInfos[2] = new VkDescriptorImageInfo
        {
            sampler = chromaSampler,
            imageView = plane2View,
            imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[MaxPlaneCount];
        for (uint binding = 0; binding < MaxPlaneCount; binding++)
        {
            writes[binding] = new VkWriteDescriptorSet
            {
                dstSet = _slotDescriptorSets[slot],
                dstBinding = binding,
                dstArrayElement = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &imageInfos[binding],
            };
        }

        deviceApi.vkUpdateDescriptorSets(MaxPlaneCount, writes, 0, null);
    }

    private static uint FindMemoryType(
        uint memoryTypeBits, VkMemoryPropertyFlags requiredFlags, VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) == 0) continue;
            if ((memoryProperties.memoryTypes[i].propertyFlags & requiredFlags) == requiredFlags) return (uint)i;
        }

        throw new NotSupportedException($"未找到满足内存属性 {requiredFlags} 的 Vulkan 内存类型。");
    }

    private static void RecordImageBarrier(
        VkDeviceApi deviceApi, VkCommandBuffer cmd, VkImage image,
        VkPipelineStageFlags srcStage, VkAccessFlags srcAccess,
        VkPipelineStageFlags dstStage, VkAccessFlags dstAccess,
        VkImageLayout oldLayout, VkImageLayout newLayout)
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

        deviceApi.vkCmdPipelineBarrier(cmd, srcStage, dstStage, VkDependencyFlags.None,
                                       Span<VkMemoryBarrier>.Empty, Span<VkBufferMemoryBarrier>.Empty, barriers);
    }
}
