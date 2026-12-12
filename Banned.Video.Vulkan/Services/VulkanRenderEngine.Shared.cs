using Banned.Video.Core.Models;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Utils;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

public sealed unsafe partial class VulkanRenderEngine
{
    private const string ConsumerFrameFailedMessage = "UI 合成器未能完成共享纹理帧的提交，该槽位已停止复用。";
    private const uint SharedMutexTimeoutMilliseconds = 100;
    private const ulong SharedFenceTimeoutNanoseconds = 2_000_000_000;

    private VulkanSharedTextureTarget? _sharedTarget;
    private VkFence[] _sharedSlotFences = Array.Empty<VkFence>();
    private VkCommandPool _sharedCommandPool = VkCommandPool.Null;
    private VkCommandBuffer[] _sharedCommandBuffers = Array.Empty<VkCommandBuffer>();
    private bool[] _sharedSlotSubmitted = Array.Empty<bool>();
    private VkFence _sharedLastSubmittedFence;
    private Task? _sharedDetachTask;
    private bool _sharedDeviceLost;
    private GpuAdapterIdentity _sharedAdapter;
    private long _sharedFrameCount;

    // 每附着一次共享目标就取一个新值作为新环的起始世代，使旧附着的在途令牌无法匹配到新环。
    private long _sharedGenerationSeed;

    /// <summary>
    ///     <para>获取当前是否已附着共享纹理呈现目标。</para>
    ///     <para>Gets whether a shared texture presentation target is currently attached.</para>
    /// </summary>
    public bool IsSharedTargetAttached => _sharedTarget is { IsCreated: true };

    /// <summary>
    ///     <para>获取已提交到共享纹理槽位的累计帧数；跳帧与提交失败不计入。</para>
    ///     <para>Gets the cumulative number of frames submitted into shared texture slots; skipped frames and failed submissions are excluded.</para>
    /// </summary>
    public long SharedFrameCount => Volatile.Read(ref _sharedFrameCount);

    /// <summary>
    ///     <para>查询当前平台与驱动是否支持指定的共享句柄与同步类型组合；查询不抛异常，也不分配大对象。</para>
    ///     <para>Queries whether the current platform and driver support the specified shared handle and sync kind combination; the query neither throws nor allocates large objects.</para>
    /// </summary>
    /// <param name="handleKind">
    ///     <para>待查询的共享句柄类型；<see cref="SharedTextureHandleKind.None" /> 表示默认的 D3D11 NT 句柄。</para>
    ///     <para>Shared handle kind to query; <see cref="SharedTextureHandleKind.None" /> means the default D3D11 NT handle.</para>
    /// </param>
    /// <param name="syncKind">
    ///     <para>待查询的同步类型；<see cref="SharedTextureSyncKind.None" /> 表示默认的 Win32 Keyed Mutex。</para>
    ///     <para>Synchronization kind to query; <see cref="SharedTextureSyncKind.None" /> means the default Win32 keyed mutex.</para>
    /// </param>
    /// <returns>
    ///     <para>存在同时具备图形队列与外部内存、Keyed Mutex 扩展的候选物理设备，且本平台可加载 D3D11/DXGI 时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when a candidate physical device provides a graphics queue plus the external memory and keyed mutex extensions and D3D11/DXGI are loadable on this platform.</para>
    /// </returns>
    public bool IsSharedTextureSupported(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind)
    {
        if (_disposed) return false;
        if (handleKind is not (SharedTextureHandleKind.None or SharedTextureHandleKind.D3D11NtHandle)) return false;
        if (syncKind is not (SharedTextureSyncKind.None or SharedTextureSyncKind.Win32KeyedMutex)) return false;
        if (!D3D11TextureSharing.IsAvailable) return false;

        // 能力查询是宿主可随时调用的探测入口：扩展枚举失败按"不支持"回答，不把驱动的 VkResult 变成宿主侧异常。
        try
        {
            return _context.CanUseSharedTextures;
        }
        catch (VkException)
        {
            return false;
        }
    }

    /// <summary>
    ///     <para>按请求附着共享纹理呈现目标：按需建立共享兼容逻辑设备，创建纹理环、Stage 6 目标资源与逐槽同步对象。</para>
    ///     <para>Attaches a shared texture presentation target from the request, creating a shared-compatible logical device when needed plus the texture ring, Stage 6 target resources, and per-slot synchronization objects.</para>
    /// </summary>
    /// <param name="request">
    ///     <para>目标尺寸、格式、首选句柄与同步类型、首选适配器及缓冲环大小。</para>
    ///     <para>Target size, format, preferred handle and sync kinds, preferred adapter, and ring size.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         宿主的 CPU 暂存帧、渲染选项与 <c>.hook</c> 快照在附着与分离期间保持不变，切回直出模式后可立即继续渲染。
    ///         任一创建步骤失败都会先释放已建成的半成品再抛出，不泄漏句柄。
    ///     </para>
    ///     <para>
    ///         The host's CPU staging frame, render options, and <c>.hook</c> snapshot survive attaching and detaching, so switching back
    ///         to direct mode resumes rendering immediately. Any failing creation step releases the partial resources before throwing.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="request" /> 未通过 <see cref="SharedTextureTargetRequest.Validate" />。</para>
    ///     <para><paramref name="request" /> fails <see cref="SharedTextureTargetRequest.Validate" />.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>共享目标已附着，或直出表面仍处于附着状态。</para>
    ///     <para>A shared target is already attached, or a direct surface is still attached.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>当前平台、驱动或适配器无法满足请求的句柄与同步组合。</para>
    ///     <para>The current platform, driver, or adapter cannot satisfy the requested handle and sync combination.</para>
    /// </exception>
    public void AttachSharedTarget(SharedTextureTargetRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfSharedDetachPending();
        request.Validate();

        if (_sharedTarget is not null)
            throw new InvalidOperationException("共享纹理目标已附着，请先调用 DetachSharedTarget。");

        if (_surface.IsNotNull)
            throw new InvalidOperationException("直出表面仍处于附着状态，请先调用 DetachSurface 再附着共享纹理目标。");

        EnsureInitializedForShared(request.PreferredAdapter);

        // 请求未指定适配器时由上下文报告当前物理设备，再作为合成器侧同一适配器的校验输入。
        GpuAdapterIdentity targetAdapter = request.PreferredAdapter.IsAny
            ? _context.GetDeviceAdapterIdentity()
            : request.PreferredAdapter;

        VulkanSharedTextureTarget? target = null;
        VulkanRenderer? renderer = null;

        try
        {
            target = new VulkanSharedTextureTarget(_context);

            // 世代号跨目标单调递增：上一个环可能在途持有旧令牌，新环必须从更大的世代起步才不会撞号。
            long initialGeneration = Math.Max(1, Interlocked.Increment(ref _sharedGenerationSeed));
            target.Create(request, targetAdapter, initialGeneration);

            VkImageView[] views = new VkImageView[target.SlotCount];
            for (int i = 0; i < views.Length; i++) views[i] = target.GetSlotView(i);

            renderer = new VulkanRenderer(_context, swapchain: null);
            renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));
            renderer.CreateTargetResources(target.VkTargetFormat,
                                           new VkExtent2D(target.Width, target.Height),
                                           views,
                                           external: true);

            // 蓝噪声抖动查找表每次附着只上传一次；渲染器已就地登记，失败时由下面的回滚路径销毁。
            renderer.UploadStaticResources();

            _uploader.AttachDevice(_context, renderer.YuvDescriptorSetLayout);
            CreateSharedSyncObjects(target.SlotCount);

            bool[] slotSubmitted = new bool[target.SlotCount];
            _renderer = renderer;
            _sharedTarget = target;
            _sharedAdapter = targetAdapter;
            _sharedSlotSubmitted = slotSubmitted;
            _frameFailed = false;
            _recreateRequested = false;
            _hasPendingResize = false;
            _newSwapchainAwaitingFirstPresent = false;
        }
        catch
        {
            // 半成品按"同步对象 → 上传器绑定 → 渲染器 → 纹理环"的逆序释放，再复位字段供宿主重试。
            DestroySharedSyncObjects();
            _uploader.DetachDevice();
            renderer?.Dispose();
            target?.Dispose();

            _renderer = null;
            _sharedTarget = null;
            _sharedSlotSubmitted = Array.Empty<bool>();
            _sharedAdapter = GpuAdapterIdentity.Any;
            throw;
        }
    }

    /// <summary>
    ///     <para>按新的物理像素尺寸重建共享纹理环与 Stage 6 目标资源，并递增帧令牌世代。</para>
    ///     <para>Rebuilds the shared texture ring and Stage 6 target resources at the new physical pixel size and advances the frame token generation.</para>
    /// </summary>
    /// <param name="pixelWidth">
    ///     <para>新的目标物理宽度（像素）；非正时直接忽略。</para>
    ///     <para>New physical target width in pixels; non-positive values are ignored.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>新的目标物理高度（像素）；非正时直接忽略。</para>
    ///     <para>New physical target height in pixels; non-positive values are ignored.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>尚未附着共享目标、分离正在进行，或仍有消费者持有帧令牌。</para>
    ///     <para>No shared target is attached, detach is in progress, or consumers still hold frame tokens.</para>
    /// </exception>
    public void ResizeSharedTarget(int pixelWidth, int pixelHeight)
    {
        if (_disposed) return;
        ThrowIfSharedDetachPending();
        if (!IsSharedTargetAttached)
            throw new InvalidOperationException("尚未附着共享纹理目标，不能调整共享目标尺寸。");

        // 宿主最小化时会以 0×0 调用本方法，这里直接忽略，避免把纹理环置于非法尺寸。
        if (pixelWidth <= 0 || pixelHeight <= 0) return;

        VulkanSharedTextureTarget target = _sharedTarget!;
        if ((uint)pixelWidth == target.Width && (uint)pixelHeight == target.Height) return;

        VulkanRenderer renderer = _renderer ?? throw new InvalidOperationException("共享渲染器尚未建立，不能调整共享目标尺寸。");
        RequireSharedConsumersReturned();

        VkResult waitResult = WaitForSharedSubmissions();
        if (waitResult != VkResult.Success) FailFrameAndThrow(waitResult, "等待共享呈现提交完成以调整尺寸");
        if (_context.IsDeviceUnusable) throw new InvalidOperationException("逻辑设备已不可用，须重新附着共享目标。");

        VulkanSharedTextureTarget? replacement = null;

        try
        {
            long nextGeneration = Interlocked.Increment(ref _sharedGenerationSeed);
            replacement = target.CreateResized(pixelWidth, pixelHeight, _sharedAdapter, nextGeneration);

            VkImageView[] views = new VkImageView[replacement.SlotCount];
            for (int i = 0; i < views.Length; i++) views[i] = replacement.GetSlotView(i);

            renderer.CreateTargetResources(replacement.VkTargetFormat,
                                           new VkExtent2D(replacement.Width, replacement.Height), views, external: true);
        }
        catch (Exception exception)
        {
            replacement?.Dispose();
            _lastError = exception.Message;
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkSharedDeviceLost();
            throw;
        }

        // 渲染器已切换帧缓冲，旧视图可释放。所有消费者已归还，回调只能忽略旧世代的令牌。
        _sharedTarget = replacement;
        Array.Clear(_sharedSlotSubmitted);
        target.Dispose();
    }

    /// <summary>
    ///     <para>分离共享纹理呈现目标并释放纹理环、导出句柄与逐槽同步对象；CPU 暂存帧、渲染选项与 <c>.hook</c> 快照保留。</para>
    ///     <para>Detaches the shared texture presentation target and releases the ring, exported handles, and per-slot synchronization objects while keeping the CPU staging frame, render options, and <c>.hook</c> snapshot.</para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <para>分离正在进行、还有消费者持有帧令牌，或 GPU 工作未确认终结。引擎保留共享目标及其资源。</para>
    ///     <para>Detach is in progress, consumers still hold frame tokens, or GPU completion is unconfirmed. The engine retains the shared target and its resources.</para>
    /// </exception>
    public void DetachSharedTarget()
    {
        ThrowIfSharedDetachPending();
        if (_sharedTarget is null) return;

        BeginSharedDetach();
        FinishSharedDetach(WaitForSharedSubmissions());
    }

    /// <summary>
    ///     <para>异步等待共享提交完成再分离目标。必须先归还全部帧令牌并释放导入图像。</para>
    ///     <para>Waits asynchronously for shared submissions to finish before detaching. Return all frame tokens and release imported images first.</para>
    /// </summary>
    /// <remarks>
    ///     <para>在渲染与目标管理的串行调用路径上发起。若有同步上下文，则在该上下文释放资源。分离期间的重复调用共用同一任务。</para>
    ///     <para>Start on the serial rendering and target-management path. Cleanup runs on the calling synchronization context when available. Repeated calls during a detach share its task.</para>
    /// </remarks>
    public Task DetachSharedTargetAsync()
    {
        if (_sharedDetachTask is { IsCompleted: false } pending) return pending;
        if (_sharedTarget is null) return Task.CompletedTask;

        BeginSharedDetach();
        TaskScheduler scheduler = SynchronizationContext.Current is null
            ? TaskScheduler.Default
            : TaskScheduler.FromCurrentSynchronizationContext();

        _sharedDetachTask = Task.Run(WaitForSharedSubmissions).ContinueWith(
            wait => FinishSharedDetach(wait.GetAwaiter().GetResult()), CancellationToken.None, TaskContinuationOptions.None, scheduler);
        return _sharedDetachTask;
    }

    /// <summary>
    ///     <para>获取本次附着导出的全部槽位描述，供宿主在合成器中各导入一次；未附着时返回空数组。</para>
    ///     <para>Gets the slot descriptions exported by the current attach so the host can import each once; returns an empty array when detached.</para>
    /// </summary>
    /// <returns>
    ///     <para>按槽位索引排列的导出槽位只读列表。</para>
    ///     <para>A read-only list of exported slots ordered by slot index.</para>
    /// </returns>
    public IReadOnlyList<SharedTextureSlotExport> GetSharedTextureSlots()
    {
        ThrowIfSharedDetachPending();
        VulkanSharedTextureTarget? target = _sharedTarget;
        return target is { IsCreated: true } ? target.GetSlotExports() : Array.Empty<SharedTextureSlotExport>();
    }
}
