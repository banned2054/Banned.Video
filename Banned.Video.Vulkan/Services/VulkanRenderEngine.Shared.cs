using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Utils;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

public sealed unsafe partial class VulkanRenderEngine : ISharedTextureProbe, ISharedFrameSubmission
{
    private const string ConsumerFrameFailedMessage = "UI 合成器未能完成共享纹理帧的提交，该槽位已停止复用。";
    private const uint SharedMutexTimeoutMilliseconds = 100;
    private const ulong OffscreenFenceTimeoutNanoseconds = 2_000_000_000;

    private VulkanSharedTextureTarget? _sharedTarget;
    private VkFence[] _offscreenSlotFences = Array.Empty<VkFence>();
    private VkCommandPool _offscreenCommandPool = VkCommandPool.Null;
    private VkCommandBuffer[] _offscreenCommandBuffers = Array.Empty<VkCommandBuffer>();
    private bool[] _sharedSlotSubmitted = Array.Empty<bool>();
    private VkFence _offscreenLastSubmittedFence;
    private Task? _offscreenDetachTask;
    private bool _offscreenDeviceLost;
    private GpuAdapterIdentity _sharedAdapter;
    private long _sharedFrameCount;

    // 每附着一次共享目标就取一个新值作为新环的起始世代，使旧附着的在途令牌无法匹配到新环。
    private long _sharedGenerationSeed;

    private readonly Func<bool>? _probeSharedExtensions;

    /// <summary>
    ///     <para>通过指定的共享扩展探测器构造引擎，允许独立验证驱动失败路径。</para>
    ///     <para>Constructs the engine with a shared extension probe for isolated driver failure checks.</para>
    /// </summary>
    internal VulkanRenderEngine(Func<bool> probeSharedExtensions) : this() => _probeSharedExtensions = probeSharedExtensions;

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
    ///     <para>待查询的共享句柄类型；<see cref="SharedTextureHandleKind.None" /> 使用平台默认值。</para>
    ///     <para>Shared handle kind to query. <see cref="SharedTextureHandleKind.None" /> uses the platform default.</para>
    /// </param>
    /// <param name="syncKind">
    ///     <para>待查询的同步类型；<see cref="SharedTextureSyncKind.None" /> 使用平台默认值。</para>
    ///     <para>Synchronization kind to query. <see cref="SharedTextureSyncKind.None" /> uses the platform default.</para>
    /// </param>
    /// <returns>
    ///     <para>存在支持所请求共享方式和同步能力的图形设备时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when a graphics device supports the requested sharing and synchronization capabilities.</para>
    /// </returns>
    public bool IsSharedTextureSupported(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind) =>
        ProbeSharedTexture(handleKind, syncKind, out _);

    /// <inheritdoc />
    bool ISharedTextureProbe.ProbeSharedTexture(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind, out string? error) =>
        ProbeSharedTexture(handleKind, syncKind, out error);

    /// <summary>
    ///     <para>共享公开查询和内部协商的判据，保留扩展枚举的非能力错误。</para>
    ///     <para>Uses the same criteria for public queries and internal negotiation, preserving non-capability enumeration errors.</para>
    /// </summary>
    private bool ProbeSharedTexture(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind, out string? error)
    {
        error = null;
        if (_disposed) return false;
        bool supportedKinds = VulkanSharedTextureTarget.SupportsKinds(handleKind, syncKind) ||
                              (_probeSharedExtensions is not null && VulkanSharedTextureTarget.IsKeyedMutexKindPair(handleKind, syncKind));
        if (!supportedKinds) return false;

        try
        {
            return _probeSharedExtensions?.Invoke() ??
                   ((VulkanContext.SupportsPosixFdSharing || D3D11TextureSharing.IsAvailable) && _context.CanUseSharedTextures);
        }
        catch (VkException exception)
        {
            if (!VulkanContext.IsUnsupportedCapability(exception.Result))
                error = $"共享纹理能力探测失败（{exception.Result}）：{exception.Message}";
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
    public void AttachSharedTarget(SharedTextureTargetRequest request) => AttachSharedTargetCore(request, android: false);

    /// <summary>
    ///     <para>为公开共享请求或内部 Android 目标建立呈现资源。</para>
    ///     <para>Creates presentation resources for public sharing requests or internal Android targets.</para>
    /// </summary>
    private void AttachSharedTargetCore(SharedTextureTargetRequest request, bool android)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfOffscreenDetachPending();
        if (!android) request.Validate();

        if (HasOffscreenTarget)
            throw new InvalidOperationException("离屏呈现目标已附着，请先分离。");

        if (_surface.IsNotNull)
            throw new InvalidOperationException("直出表面仍处于附着状态，请先调用 DetachSurface 再附着共享纹理目标。");

        if (!android && !VulkanSharedTextureTarget.SupportsKinds(request.PreferredHandleKind, request.PreferredSyncKind))
            throw new NotSupportedException($"当前平台不支持共享组合 {request.PreferredHandleKind} / {request.PreferredSyncKind}。");

        if (android)
        {
            Initialize();
            if (_context.HasDevice)
            {
                ReleasePresentationResources();
                _context.DestroyDevice();
            }
            _context.InitializeDeviceWithoutSurface(default, shared: false, android: true);
        }
        else EnsureInitializedForShared(request.PreferredAdapter);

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
            if (android) target.CreateAndroid(request, initialGeneration);
            else target.Create(request, targetAdapter, initialGeneration);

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
            CreateOffscreenSyncObjects(target.SlotCount);

            bool[] slotSubmitted = new bool[target.SlotCount];
            _renderer = renderer;
            _sharedTarget = target;
            _sharedAdapter = targetAdapter;
            _sharedSlotSubmitted = slotSubmitted;
            ResetFrameStateForAttachment();
            _recreateRequested = false;
            _hasPendingResize = false;
            _newSwapchainAwaitingFirstPresent = false;
        }
        catch (Exception exception)
        {
            // 半成品按"同步对象 → 上传器绑定 → 渲染器 → 纹理环"的逆序释放，再复位字段供宿主重试。
            DestroyOffscreenSyncObjects();
            _uploader.DetachDevice();
            renderer?.Dispose();
            target?.Dispose();

            _renderer = null;
            _sharedTarget = null;
            _sharedSlotSubmitted = Array.Empty<bool>();
            _sharedAdapter = GpuAdapterIdentity.Any;
            _lastError = exception.Message;
            if (exception is VkException error)
            {
                if (error.Result == VkResult.ErrorDeviceLost) _context.MarkDeviceUnusable();
                if (VulkanContext.IsUnsupportedCapability(error.Result))
                    throw new NotSupportedException($"设备不支持共享纹理导入：{error.Result}。", error);
            }

            throw;
        }
    }

    /// <inheritdoc />
    void ISharedTextureRenderEngine.ResizeSharedTarget(int pixelWidth, int pixelHeight)
    {
        // 接口要求拒绝非正尺寸，具体类仍兼容宿主最小化时的零尺寸通知。
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelHeight);
        ResizeSharedTarget(pixelWidth, pixelHeight);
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
        ThrowIfOffscreenDetachPending();
        if (!IsSharedTargetAttached)
            throw new InvalidOperationException("尚未附着共享纹理目标，不能调整共享目标尺寸。");

        // 宿主最小化时会以 0×0 调用本方法，这里直接忽略，避免把纹理环置于非法尺寸。
        if (pixelWidth <= 0 || pixelHeight <= 0) return;

        VulkanSharedTextureTarget target = _sharedTarget!;
        if ((uint)pixelWidth == target.Width && (uint)pixelHeight == target.Height) return;
        if (target.UsesAndroid) throw new InvalidOperationException("Android 共享目标须分离后重新附着。");

        VulkanRenderer renderer = _renderer ?? throw new InvalidOperationException("共享渲染器尚未建立，不能调整共享目标尺寸。");
        RequireSharedConsumersReturned();

        VkResult waitResult = WaitForOffscreenSubmissions();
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
            if (exception is VkException { Result: VkResult.ErrorDeviceLost })
            {
                _lastError = exception.Message;
                MarkOffscreenDeviceLost();
            }
            else _frameError = exception.Message;
            throw;
        }

        PublishResizedSharedTarget(target, replacement, renderer.HookCompilerError);
    }

    /// <summary>
    ///     <para>帧缓冲切换成功后发布新纹理环。只重置目标相关的错误，源帧拒绝诊断保留。</para>
    ///     <para>Publishes the replacement ring after switching framebuffers. Resets target errors while retaining source rejection diagnostics.</para>
    /// </summary>
    private void PublishResizedSharedTarget(VulkanSharedTextureTarget target, VulkanSharedTextureTarget replacement, string? compilerError)
    {
        _sharedTarget = replacement;
        ResetTargetFrameState();
        _frameError = _rejectedFrameError ?? compilerError;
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
        ThrowIfOffscreenDetachPending();
        if (_sharedTarget is null) return;

        BeginOffscreenDetach();
        FinishOffscreenDetach(WaitForOffscreenDetach());
    }

    /// <summary>
    ///     <para>异步等待共享提交完成再分离目标。必须先归还全部帧令牌并释放导入图像。</para>
    ///     <para>Waits asynchronously for shared submissions to finish before detaching. Return all frame tokens and release imported images first.</para>
    /// </summary>
    /// <remarks>
    ///     <para>在渲染与目标管理的串行调用路径上发起。若有同步上下文，则在该上下文释放资源。分离期间的重复调用共用同一任务。</para>
    ///     <para>Start on the serial rendering and target-management path. Cleanup runs on the calling synchronization context when available. Repeated calls during a detach share its task.</para>
    /// </remarks>
    public Task DetachSharedTargetAsync() => DetachOffscreenTargetAsync(readback: false);

    /// <summary>
    ///     <para>串行停止离屏提交，在工作线程等待最后的 Fence，回到调用上下文释放资源。</para>
    ///     <para>Stops offscreen submissions, waits for the last fence on a worker and releases resources on the calling context.</para>
    /// </summary>
    private Task DetachOffscreenTargetAsync(bool readback)
    {
        if (_offscreenDetachTask is { IsCompleted: false } pending) return pending;
        if (readback ? _readbackTarget is null : _sharedTarget is null) return Task.CompletedTask;

        BeginOffscreenDetach();
        TaskScheduler scheduler = SynchronizationContext.Current is null
            ? TaskScheduler.Default
            : TaskScheduler.FromCurrentSynchronizationContext();

        _offscreenDetachTask = Task.Run(WaitForOffscreenDetach).ContinueWith(
            wait => FinishOffscreenDetach(wait.GetAwaiter().GetResult()), CancellationToken.None, TaskContinuationOptions.None, scheduler);
        return _offscreenDetachTask;
    }

    /// <summary>
    ///     <para>获取本次附着导出的全部槽位描述，供宿主在合成器中各导入一次；未附着时返回空数组。</para>
    ///     <para>Gets the slot descriptions exported by the current attach so the host can import each once; returns an empty array when detached.</para>
    /// </summary>
    /// <returns>
    ///     <para>按槽位索引排列的导出槽位只读列表。</para>
    ///     <para>A read-only list of exported slots ordered by slot index.</para>
    /// </returns>
    /// <remarks>
    ///     <para>每次调用导出独立的 POSIX FD。调用方须关闭未通过成功导入移交给消费者的 FD。</para>
    ///     <para>Each call exports independent POSIX FDs. The caller must close any FDs not transferred by successful import.</para>
    /// </remarks>
    public IReadOnlyList<SharedTextureSlotExport> GetSharedTextureSlots()
    {
        ThrowIfOffscreenDetachPending();
        VulkanSharedTextureTarget? target = _sharedTarget;
        return target is { IsCreated: true } ? target.GetSlotExports() : Array.Empty<SharedTextureSlotExport>();
    }

    /// <summary>
    ///     <para>录制并提交一帧到空闲共享槽位；没有空闲槽位、设备不可用或早期录制失败时返回 <see cref="SharedTextureFrameToken.Invalid" /> 并跳帧。</para>
    ///     <para>Records and submits one frame into a free shared slot; returns <see cref="SharedTextureFrameToken.Invalid" /> and skips the frame when no slot is free, the device is unusable, or early recording fails.</para>
    /// </summary>
    /// <returns>
    ///     <para>指向被写入槽位的有效令牌，或表示跳帧的 <see cref="SharedTextureFrameToken.Invalid" />。</para>
    ///     <para>A valid token pointing at the written slot, or <see cref="SharedTextureFrameToken.Invalid" /> when the frame is skipped.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         稳态零托管堆分配：命令缓冲、槽位 Fence 与提交同步参数全部来自预分配对象或栈上局部变量。帧资源维护
    ///         （上传器重建、hook 建图）若需重建会等待设备空闲，属于非稳态路径。
    ///     </para>
    ///     <para>
    ///         Steady state allocates nothing on the managed heap: command buffers, slot fences, and submission synchronization arguments come from preallocated
    ///         objects or stack locals. Frame-resource maintenance (uploader rebuild, hook graph build) waits for device idle when a rebuild is
    ///         needed and belongs to non-steady paths.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     <para>尚未附着共享目标。</para>
    ///     <para>No shared target is attached.</para>
    /// </exception>
    public SharedTextureFrameToken RenderSharedFrame()
    {
        if (!IsSharedTargetAttached)
            throw new InvalidOperationException("尚未附着共享纹理目标，不能提交共享帧。");

        return RenderSharedFrameCore(out _);
    }

    /// <inheritdoc />
    SharedTextureFrameToken ISharedFrameSubmission.RenderSharedFrame(out SharedFrameSkipReason skipReason) =>
        RenderSharedFrameCore(out skipReason);

    /// <summary>
    ///     <para>共享两种提交入口，仅报告本次提交的跳帧原因。</para>
    ///     <para>Serves both submission entry points and reports the skip reason for this call only.</para>
    /// </summary>
    private SharedTextureFrameToken RenderSharedFrameCore(out SharedFrameSkipReason skipReason)
    {
        skipReason = SharedFrameSkipReason.None;
        if (_offscreenDetachTask is { IsCompleted: false }) return SharedTextureFrameToken.Invalid;
        if (_disposed || _frameFailed || !IsSharedTargetAttached) return SharedTextureFrameToken.Invalid;

        if (_context.IsDeviceUnusable)
        {
            _frameFailed = true;
            return SharedTextureFrameToken.Invalid;
        }

        // 同一坏帧只尝试重建一次，等待新提交期间不占用槽位。
        if (_waitingForNewFrame)
        {
            skipReason = SharedFrameSkipReason.FrameRejected;
            return SharedTextureFrameToken.Invalid;
        }

        VulkanSharedTextureTarget target = _sharedTarget!;
        VulkanRenderer? renderer = _renderer;
        if (renderer is null) return SharedTextureFrameToken.Invalid;

        // 外部着色器快照在这里交给渲染器：只比较引用，世代未变时不触发任何重建。
        renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));

        SharedTextureFrameToken token;
        int attempts = target.UsesAndroid ? target.SlotCount : 1;
        while (true)
        {
            token = target.TryAcquireFreeSlot();
            if (!token.IsValid)
            {
                if (target.UsesAndroid && !target.HasConsumerFailure) skipReason = SharedFrameSkipReason.GpuBusy;
                return SharedTextureFrameToken.Invalid;
            }

            // 三个输出槽共用两套上传资源。消费者可能提前归还，轮转时尝试另一套空闲资源。
            VkResult status = GetSharedSlotGpuStatus(token.SlotIndex);
            if (status == VkResult.Success) break;

            target.AbandonAcquire(token);
            if (status == VkResult.NotReady && --attempts > 0) continue;
            if (status == VkResult.NotReady) skipReason = SharedFrameSkipReason.GpuBusy;
            else FailFrame(status, "查询共享槽位 Fence 状态");
            return SharedTextureFrameToken.Invalid;
        }

        int slot = token.SlotIndex;
        bool firstUse = !_sharedSlotSubmitted[slot];
        bool usesPosixFd = target.UsesPosixFd;

        try
        {
            if (!TryEnsureFrameGpuResources(renderer))
            {
                target.AbandonAcquire(token);
                // 本拍拒帧与下一拍能否重绘旧画面无关。
                if (!_frameFailed) skipReason = SharedFrameSkipReason.FrameRejected;
                return SharedTextureFrameToken.Invalid;
            }
        }
        catch (Exception exception)
        {
            // 维护段已回滚并写入诊断（非帧级失败同时置位 _frameFailed）；共享路径运行在 UI 节拍上，不向宿主抛异常。
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkOffscreenDeviceLost();
            target.AbandonAcquire(token);
            return SharedTextureFrameToken.Invalid;
        }

        VkCommandBuffer commandBuffer = _offscreenCommandBuffers[slot];
        VkDeviceApi deviceApi = _context.DeviceApi;

        VkResult recordResult = deviceApi.vkResetCommandBuffer(commandBuffer, VkCommandBufferResetFlags.None);
        if (recordResult == VkResult.Success)
            recordResult = deviceApi.vkBeginCommandBuffer(commandBuffer, VkCommandBufferUsageFlags.OneTimeSubmit);

        if (recordResult != VkResult.Success)
        {
            // 尚未更新上传与布局状态，非设备丢失错误可在下一帧重试。
            target.AbandonAcquire(token);
            if (recordResult == VkResult.ErrorDeviceLost) FailFrame(recordResult, "重置共享呈现命令缓冲");
            else _frameError = $"重置共享呈现命令缓冲失败：{recordResult}。";
            return SharedTextureFrameToken.Invalid;
        }

        VkImage slotImage = target.GetSlotImage(slot);
        VkExtent2D extent = new(target.Width, target.Height);
        int uploadCopies = 0;

        try
        {
            if (usesPosixFd)
            {
                if (!firstUse) RecordPosixFdOwnershipBarrier(deviceApi, commandBuffer, slotImage, acquire: true);

                VulkanImageOperations.RecordImageBarrier(deviceApi, commandBuffer, slotImage,
                                                         firstUse ? VkPipelineStageFlags.TopOfPipe : VkPipelineStageFlags.AllCommands,
                                                         VkAccessFlags.None,
                                                         VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                                                         firstUse ? VkImageLayout.Undefined : VulkanSharedTextureTarget.PosixFdImageLayout,
                                                         VkImageLayout.General);
            }
            else
            {
                renderer.RecordExternalAcquireBarrier(commandBuffer, slotImage, firstUse, target.UsesAndroid);
            }

            if (_uploader.HasSubmittedFrame)
            {
                // 纹理池只有两个帧槽，环槽位以奇偶映射到帧槽；呈现 Framebuffer 仍按环槽位索引。
                UploadFrameBinding binding = _uploader.RecordUploadIfNeeded(commandBuffer, slot & 1, out uploadCopies);
                renderer.Render(commandBuffer, slot & 1, extent, (uint)slot, in binding, _renderOptions);
            }
            else
            {
                renderer.RenderEmpty(commandBuffer, extent, (uint)slot);
            }

            if (usesPosixFd)
            {
                // 外部渲染通道结束于 General，先在本队列转换，再按导出布局移交所有权。
                VulkanImageOperations.RecordImageBarrier(deviceApi, commandBuffer, slotImage,
                                                         VkPipelineStageFlags.ColorAttachmentOutput, VkAccessFlags.ColorAttachmentWrite,
                                                         VkPipelineStageFlags.AllCommands, VkAccessFlags.None,
                                                         VkImageLayout.General, VulkanSharedTextureTarget.PosixFdImageLayout);
                RecordPosixFdOwnershipBarrier(deviceApi, commandBuffer, slotImage, acquire: false);
            }
            else
            {
                renderer.RecordExternalReleaseBarrier(commandBuffer, slotImage, target.UsesAndroid);
            }
        }
        catch (Exception exception)
        {
            // 录制时已更新上传世代和图像布局簿记。未提交的命令不能使 GPU 状态跟进，须重新附着重建这些资源。
            _frameFailed = true;
            _lastError = exception.Message;
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkOffscreenDeviceLost();
            target.AbandonAcquire(token);
            return SharedTextureFrameToken.Invalid;
        }

        recordResult = deviceApi.vkEndCommandBuffer(commandBuffer);
        if (recordResult != VkResult.Success)
        {
            target.AbandonAcquire(token);
            FailFrame(recordResult, "结束共享呈现命令录制");
            return SharedTextureFrameToken.Invalid;
        }

        // Fence 紧邻提交前重置：录制失败时该槽 Fence 保持已信号状态，槽位可安全重试。
        VkFence fence = _offscreenSlotFences[slot];
        // 若复用最后一次提交的 Fence，前面的状态检查已确认该提交及更早的队列工作完成。
        if (_offscreenLastSubmittedFence == fence) _offscreenLastSubmittedFence = VkFence.Null;
        VkResult fenceResult = deviceApi.vkResetFences(fence);
        if (fenceResult != VkResult.Success)
        {
            // 重置失败后 Fence 状态不确定，槽位无法再安全复用，按致命错误锁死等待宿主重新附着。
            target.AbandonAcquire(token);
            FailFrame(fenceResult, "重置共享槽位 Fence");
            return SharedTextureFrameToken.Invalid;
        }

        if (target.UsesAndroid)
        {
            VkResult import = target.ImportDoneFence(slot, out firstUse);
            if (import != VkResult.Success)
            {
                target.AbandonAcquire(token);
                FailFrame(import, "导入 Android 消费栅栏");
                return SharedTextureFrameToken.Invalid;
            }
        }

        VkResult submitResult = usesPosixFd || target.UsesAndroid
            ? SubmitPosixFdFrame(deviceApi, commandBuffer, fence, target, slot, firstUse)
            : SubmitKeyedMutexFrame(deviceApi, commandBuffer, fence, target.GetSlotMemory(slot));

        if (submitResult != VkResult.Success)
        {
            // 内存分配失败保证提交不改变资源状态。其他未知结果须保留 Fence 供分离确认。
            if (submitResult is not (VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorDeviceLost))
                _offscreenLastSubmittedFence = fence;

            target.AbandonAcquire(token);
            FailFrame(submitResult, "提交共享呈现命令");
            return SharedTextureFrameToken.Invalid;
        }

        RecordSubmittedCopies(uploadCopies, 0);
        _offscreenLastSubmittedFence = fence;
        target.MarkSubmitted(token);
        if (target.UsesAndroid) target.PublishAndroid(slot);
        _sharedSlotSubmitted[slot] = true;
        RecordSuccessfulFrame(renderer.HookCompilerError);
        Interlocked.Increment(ref _sharedFrameCount);
        return token;
    }

    /// <summary>
    ///     <para>在导出布局下移交 POSIX FD 图像的队列族所有权。</para>
    ///     <para>Transfers queue family ownership of a POSIX FD image in its exported layout.</para>
    /// </summary>
    private void RecordPosixFdOwnershipBarrier(VkDeviceApi deviceApi, VkCommandBuffer commandBuffer, VkImage image, bool acquire)
    {
        Span<VkImageMemoryBarrier> barriers = stackalloc VkImageMemoryBarrier[1];
        barriers[0] = new VkImageMemoryBarrier
        {
            srcAccessMask = acquire ? VkAccessFlags.None : VkAccessFlags.MemoryWrite,
            dstAccessMask = acquire ? VkAccessFlags.MemoryRead | VkAccessFlags.MemoryWrite : VkAccessFlags.None,
            oldLayout = VulkanSharedTextureTarget.PosixFdImageLayout,
            newLayout = VulkanSharedTextureTarget.PosixFdImageLayout,
            srcQueueFamilyIndex = acquire ? VulkanApi.VK_QUEUE_FAMILY_EXTERNAL : _context.GraphicsQueueFamily,
            dstQueueFamilyIndex = acquire ? _context.GraphicsQueueFamily : VulkanApi.VK_QUEUE_FAMILY_EXTERNAL,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };

        deviceApi.vkCmdPipelineBarrier(commandBuffer,
                                       acquire ? VkPipelineStageFlags.TopOfPipe : VkPipelineStageFlags.AllCommands,
                                       acquire ? VkPipelineStageFlags.AllCommands : VkPipelineStageFlags.BottomOfPipe,
                                       VkDependencyFlags.None, Span<VkMemoryBarrier>.Empty, Span<VkBufferMemoryBarrier>.Empty, barriers);
    }

    /// <summary>
    ///     <para>提交 POSIX FD 槽位，首轮只发出渲染完成信号，复用时先等待消费者归还。</para>
    ///     <para>Submits a POSIX FD slot, signaling render completion and waiting for consumer return on reuse.</para>
    /// </summary>
    private VkResult SubmitPosixFdFrame(
        VkDeviceApi deviceApi, VkCommandBuffer commandBuffer, VkFence fence, VulkanSharedTextureTarget target, int slot, bool firstUse)
    {
        target.GetSlotSemaphores(slot, out VkSemaphore renderComplete, out VkSemaphore consumerDone);
        VkPipelineStageFlags waitStage = VkPipelineStageFlags.AllCommands;
        VkSubmitInfo submitInfo = new()
        {
            waitSemaphoreCount = firstUse ? 0u : 1u,
            pWaitSemaphores = firstUse ? null : &consumerDone,
            pWaitDstStageMask = firstUse ? null : &waitStage,
            commandBufferCount = 1,
            pCommandBuffers = &commandBuffer,
            signalSemaphoreCount = 1,
            pSignalSemaphores = &renderComplete,
        };

        return deviceApi.vkQueueSubmit(_context.GraphicsQueue, submitInfo, fence);
    }

    /// <summary>
    ///     <para>通过 Keyed Mutex 获取并交还 Windows 共享槽位。</para>
    ///     <para>Acquires and returns the Windows shared slot through its keyed mutex.</para>
    /// </summary>
    private VkResult SubmitKeyedMutexFrame(VkDeviceApi deviceApi, VkCommandBuffer commandBuffer, VkFence fence, VkDeviceMemory slotMemory)
    {
        // 获取键 0 等待消费者归还，释放键 1 移交给消费者。
        ulong acquireKey = VulkanSharedTextureTarget.EngineAcquireKey;
        ulong releaseKey = VulkanSharedTextureTarget.EngineReleaseKey;
        uint acquireTimeout = SharedMutexTimeoutMilliseconds;

        VkWin32KeyedMutexAcquireReleaseInfoKHR keyedMutex = new()
        {
            acquireCount = 1,
            pAcquireSyncs = &slotMemory,
            pAcquireKeys = &acquireKey,
            pAcquireTimeouts = &acquireTimeout,
            releaseCount = 1,
            pReleaseSyncs = &slotMemory,
            pReleaseKeys = &releaseKey,
        };

        VkSubmitInfo submitInfo = new()
        {
            pNext = &keyedMutex,
            commandBufferCount = 1,
            pCommandBuffers = &commandBuffer,
        };

        return deviceApi.vkQueueSubmit(_context.GraphicsQueue, submitInfo, fence);
    }

    /// <summary>
    ///     <para>通知引擎消费者已结束对令牌所指共享槽位的使用；可从任意线程调用，不阻塞、不等待、不分配。</para>
    ///     <para>Notifies the engine that the consumer finished the slot of the token; may be called from any thread without blocking, waiting, or allocating.</para>
    /// </summary>
    /// <param name="token">
    ///     <para><see cref="RenderSharedFrame" /> 返回的帧令牌。</para>
    ///     <para>Frame token returned by <see cref="RenderSharedFrame" />.</para>
    /// </param>
    /// <param name="succeeded">
    ///     <para>消费者是否成功完成该帧。失败通知归还令牌，并禁用该槽位。</para>
    ///     <para>Whether the consumer completed the frame successfully. A failure returns the token and disables the slot.</para>
    /// </param>
    public void CompleteSharedFrame(SharedTextureFrameToken token, bool succeeded)
    {
        VulkanSharedTextureTarget? target = _sharedTarget;
        if (target is null || target.UsesAndroid || !token.IsValid) return;

        // 消费失败只隔离所属纹理环的槽位，旧回调不得覆盖新目标或设备的诊断。
        target.CompleteFrame(token, succeeded);
    }

    private void EnsureInitializedForShared(GpuAdapterIdentity preferredAdapter)
    {
        Initialize();

        // 扩展、适配器或设备状态不满足共享要求时，先释放设备侧资源再重建。
        if (_context.HasDevice && !_context.IsDeviceCompatibleForShared(preferredAdapter))
        {
            ReleasePresentationResources();
            _context.DestroyDevice();
        }

        if (!_context.HasDevice) _context.InitializeDeviceWithoutSurface(preferredAdapter, shared: true);
    }

    /// <summary>
    ///     <para>获取是否有共享或回读目标占用离屏提交资源。</para>
    ///     <para>Gets whether a shared or readback target owns the offscreen submission resources.</para>
    /// </summary>
    private bool HasOffscreenTarget => _sharedTarget is not null || _readbackTarget is not null;

    /// <summary>
    ///     <para>排空完成前禁止修改目标或销毁设备。</para>
    ///     <para>Prevents target mutation or device destruction during a drain.</para>
    /// </summary>
    private void ThrowIfOffscreenDetachPending()
    {
        if (_offscreenDetachTask is { IsCompleted: false })
            throw new InvalidOperationException("离屏呈现目标正在分离，请等待分离任务完成。");
    }

    /// <summary>
    ///     <para>停止新提交并确认共享消费者均已归还令牌。</para>
    ///     <para>Stops new submissions and checks that all shared consumer tokens have been returned.</para>
    /// </summary>
    private void BeginOffscreenDetach()
    {
        _frameFailed = true;
        if (_sharedTarget is { UsesAndroid: true } target) target.RevokeAndroid();
        RequireSharedConsumersReturned();
    }

    private void RequireSharedConsumersReturned()
    {
        if (_sharedTarget is not { HasOutstandingConsumers: true }) return;

        _frameError = "仍有消费者持有共享纹理帧令牌。";
        throw new InvalidOperationException(_frameError);
    }

    /// <summary>
    ///     <para>仅分离时排空外部消费者。即使 Vulkan 设备丢失也须确认消费完成。</para>
    ///     <para>Drains external consumers only on detach, even if the Vulkan device was lost.</para>
    /// </summary>
    private VkResult WaitForOffscreenDetach()
    {
        if (_sharedTarget is { UsesAndroid: true } target) target.DrainAndroid();
        return WaitForOffscreenSubmissions();
    }

    /// <summary>
    ///     <para>有界等待最后一次离屏提交。没有在途工作且设备正常时直接返回。</para>
    ///     <para>Waits with a timeout for the last offscreen submission. Returns immediately on a healthy idle device.</para>
    /// </summary>
    private VkResult WaitForOffscreenSubmissions()
    {
        if (_offscreenDeviceLost) return VkResult.ErrorDeviceLost;
        if (!_context.HasDevice) return VkResult.ErrorInitializationFailed;

        VkDeviceApi deviceApi = _context.DeviceApi;
        if (_offscreenLastSubmittedFence.IsNotNull)
            return deviceApi.vkWaitForFences(_offscreenLastSubmittedFence, true, OffscreenFenceTimeoutNanoseconds);

        // 正常设备上没有未确认的离屏提交。设备仅被标记不可用时，仍须取得明确的终态。
        if (!_context.IsDeviceUnusable) return VkResult.Success;
        return deviceApi.vkGetFenceStatus(_offscreenSlotFences[0]) == VkResult.ErrorDeviceLost
            ? VkResult.ErrorDeviceLost
            : VkResult.ErrorUnknown;
    }

    /// <summary>
    ///     <para>只在提交完成或确认设备丢失时释放资源，其他结果保留所有权以待重试。</para>
    ///     <para>Releases resources only on completion or confirmed device loss, retaining ownership for retries otherwise.</para>
    /// </summary>
    private void FinishOffscreenDetach(VkResult waitResult, bool disposing = false)
    {
        if (waitResult != VkResult.Success)
        {
            FailFrame(waitResult, "等待离屏提交完成以分离目标");
            if (waitResult != VkResult.ErrorDeviceLost) throw new InvalidOperationException(_lastError);
        }

        ReleaseOffscreenTargetResources();
        if (disposing || _context.IsDeviceUnusable) _context.DestroyDevice(completionConfirmed: true);

        _frameFailed = false;
        _recreateRequested = false;
        _hasPendingResize = false;
        _newSwapchainAwaitingFirstPresent = false;
    }

    /// <summary>
    ///     <para>逆序释放离屏呈现资源，保留主机暂存帧和着色器快照。</para>
    ///     <para>Releases offscreen resources in reverse order while preserving the staged frame and shader snapshot.</para>
    /// </summary>
    private void ReleaseOffscreenTargetResources()
    {
        // 呈现 Framebuffer 引用槽位视图，必须先于纹理环释放；上传器只解除设备绑定，CPU 暂存帧保留。
        DestroyOffscreenSyncObjects();
        _uploader.DetachDevice();
        _renderer?.Dispose();
        _renderer = null;

        _readbackTarget?.Dispose();
        _readbackTarget = null;
        _sharedTarget?.Dispose();
        _sharedTarget = null;
        _frameError = null;
        _sharedSlotSubmitted = Array.Empty<bool>();
        _sharedAdapter = GpuAdapterIdentity.Any;
        _offscreenDeviceLost = false;
    }

    /// <summary>
    ///     <para>查询同奇偶槽位的 Fence，避免覆写 GPU 仍在读取的上传缓冲。</para>
    ///     <para>Checks fences of slots with matching parity to avoid overwriting upload data still in use by the GPU.</para>
    /// </summary>
    private VkResult GetSharedSlotGpuStatus(int slot)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;
        int parity = slot & 1;

        for (int i = 0; i < _offscreenSlotFences.Length; i++)
        {
            if ((i & 1) != parity) continue;

            VkResult fenceResult = deviceApi.vkGetFenceStatus(_offscreenSlotFences[i]);
            if (fenceResult != VkResult.Success) return fenceResult;
        }

        return VkResult.Success;
    }

    /// <summary>
    ///     <para>按槽位分配可重置的命令缓冲和初始已发信号的 Fence。</para>
    ///     <para>Allocates resettable command buffers and initially signaled fences per slot.</para>
    /// </summary>
    private void CreateOffscreenSyncObjects(int slotCount)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        VkCommandPoolCreateInfo poolInfo = new()
        {
            flags = VkCommandPoolCreateFlags.ResetCommandBuffer,
            queueFamilyIndex = _context.GraphicsQueueFamily,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateCommandPool(in poolInfo, out VkCommandPool pool), "创建离屏呈现命令池失败。");
        _offscreenCommandPool = pool;

        // 先登记容器再填充句柄：任一步失败时统一销毁路径都能按 IsNotNull 回收已建成的部分。
        VkCommandBuffer[] commandBuffers = new VkCommandBuffer[slotCount];
        VkFence[] fences = new VkFence[slotCount];
        _offscreenCommandBuffers = commandBuffers;
        _offscreenSlotFences = fences;

        try
        {
            VkCommandBufferAllocateInfo allocateInfo = new()
            {
                commandPool = pool,
                level = VkCommandBufferLevel.Primary,
                commandBufferCount = (uint)slotCount,
            };

            fixed (VkCommandBuffer* buffers = commandBuffers)
            {
                VulkanApi.CheckResult(deviceApi.vkAllocateCommandBuffers(&allocateInfo, buffers), "分配离屏呈现命令缓冲失败。");
            }

            VkFenceCreateInfo fenceInfo = new() { flags = VkFenceCreateFlags.Signaled };

            for (int i = 0; i < slotCount; i++)
            {
                VkFence fence = VkFence.Null;
                VulkanApi.CheckResult(deviceApi.vkCreateFence(in fenceInfo, out fence), "创建离屏槽位 Fence 失败。");
                fences[i] = fence;
            }
        }
        catch
        {
            DestroyOffscreenSyncObjects();
            throw;
        }
    }

    /// <summary>
    ///     <para>回收离屏命令池与各槽位的 Fence，清除提交记录。</para>
    ///     <para>Reclaims the offscreen command pool and slot fences and clears the submission record.</para>
    /// </summary>
    private void DestroyOffscreenSyncObjects()
    {
        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            for (int i = 0; i < _offscreenSlotFences.Length; i++)
            {
                if (_offscreenSlotFences[i].IsNotNull) deviceApi.vkDestroyFence(_offscreenSlotFences[i]);
            }

            // 命令缓冲由命令池统一回收；此时没有待完成的 GPU 提交。
            if (_offscreenCommandPool.IsNotNull) deviceApi.vkDestroyCommandPool(_offscreenCommandPool);
        }

        _offscreenSlotFences = Array.Empty<VkFence>();
        _offscreenCommandBuffers = Array.Empty<VkCommandBuffer>();
        _offscreenCommandPool = VkCommandPool.Null;
        _offscreenLastSubmittedFence = VkFence.Null;
    }

    /// <summary>
    ///     <para>记录已确认的设备丢失，停止提交并禁止复用设备。</para>
    ///     <para>Records confirmed device loss, stopping submissions and preventing device reuse.</para>
    /// </summary>
    private void MarkOffscreenDeviceLost()
    {
        _frameFailed = true;
        _offscreenDeviceLost = true;
        _context.MarkDeviceUnusable();
    }
}
