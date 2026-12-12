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
    ///         稳态零托管堆分配：命令缓冲、槽位 Fence 与 Keyed Mutex 键全部来自预分配对象或栈上局部变量。帧资源维护
    ///         （上传器重建、hook 建图）若需重建会等待设备空闲，属于非稳态路径。
    ///     </para>
    ///     <para>
    ///         Steady state allocates nothing on the managed heap: command buffers, slot fences, and keyed mutex keys come from preallocated
    ///         objects or stack locals. Frame-resource maintenance (uploader rebuild, hook graph build) waits for device idle when a rebuild is
    ///         needed and belongs to non-steady paths.
    ///     </para>
    /// </remarks>
    public SharedTextureFrameToken RenderSharedFrame()
    {
        if (_sharedDetachTask is { IsCompleted: false }) return SharedTextureFrameToken.Invalid;
        if (_disposed || _frameFailed || !IsSharedTargetAttached) return SharedTextureFrameToken.Invalid;

        VulkanSharedTextureTarget target = _sharedTarget!;
        VulkanRenderer? renderer = _renderer;
        if (renderer is null) return SharedTextureFrameToken.Invalid;

        // 外部着色器快照在这里交给渲染器：只比较引用，世代未变时不触发任何重建。
        renderer.SetHookShaders(Volatile.Read(ref _hookSnapshot));

        if (_context.IsDeviceUnusable)
        {
            _frameFailed = true;
            return SharedTextureFrameToken.Invalid;
        }

        SharedTextureFrameToken token = target.TryAcquireFreeSlot();
        if (!token.IsValid) return SharedTextureFrameToken.Invalid;

        int slot = token.SlotIndex;

        // 空闲槽位理论上对应已完成的 GPU 工作，仍做非阻塞复核：消费者归还早于驱动发信号时不得覆写在途图像。
        if (!IsSharedSlotGpuIdle(slot))
        {
            target.AbandonAcquire(token);
            return SharedTextureFrameToken.Invalid;
        }

        bool firstUse = !_sharedSlotSubmitted[slot];

        try
        {
            EnsureFrameGpuResources(renderer);
        }
        catch (Exception exception)
        {
            // 维护段已回滚并写入诊断（非帧级失败同时置位 _frameFailed）；共享路径运行在 UI 节拍上，不向宿主抛异常。
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkSharedDeviceLost();
            target.AbandonAcquire(token);
            return SharedTextureFrameToken.Invalid;
        }

        VkCommandBuffer commandBuffer = _sharedCommandBuffers[slot];
        VkDeviceApi deviceApi = _context.DeviceApi;

        VkResult recordResult = deviceApi.vkResetCommandBuffer(commandBuffer, VkCommandBufferResetFlags.None);
        if (recordResult == VkResult.Success)
            recordResult = deviceApi.vkBeginCommandBuffer(commandBuffer, VkCommandBufferUsageFlags.OneTimeSubmit);

        if (recordResult != VkResult.Success)
        {
            // 尚未更新上传与布局状态，非设备丢失错误可在下一帧重试。
            target.AbandonAcquire(token);
            if (recordResult == VkResult.ErrorDeviceLost) FailFrame(recordResult, "重置共享呈现命令缓冲");
            else _lastError = $"重置共享呈现命令缓冲失败：{recordResult}。";
            return SharedTextureFrameToken.Invalid;
        }

        VkImage slotImage = target.GetSlotImage(slot);
        VkExtent2D extent = new(target.Width, target.Height);

        try
        {
            // 在 RenderPass 外执行队列族所有权移交。
            renderer.RecordExternalAcquireBarrier(commandBuffer, slotImage, firstUse);

            if (_uploader.HasSubmittedFrame)
            {
                // 纹理池只有两个帧槽，环槽位以奇偶映射到帧槽；呈现 Framebuffer 仍按环槽位索引。
                UploadFrameBinding binding = _uploader.RecordUploadIfNeeded(commandBuffer, slot & 1);
                renderer.Render(commandBuffer, slot & 1, extent, (uint)slot, in binding, _renderOptions);
            }
            else
            {
                renderer.RenderEmpty(commandBuffer, extent, (uint)slot);
            }

            renderer.RecordExternalReleaseBarrier(commandBuffer, slotImage);
        }
        catch (Exception exception)
        {
            // 录制时已更新上传世代和图像布局簿记。未提交的命令不能使 GPU 状态跟进，须重新附着重建这些资源。
            _frameFailed = true;
            _lastError = exception.Message;
            if (exception is VkException { Result: VkResult.ErrorDeviceLost }) MarkSharedDeviceLost();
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
        VkFence fence = _sharedSlotFences[slot];
        // 若复用最后一次提交的 Fence，前面的状态检查已确认该提交及更早的队列工作完成。
        if (_sharedLastSubmittedFence == fence) _sharedLastSubmittedFence = VkFence.Null;
        VkResult fenceResult = deviceApi.vkResetFences(fence);
        if (fenceResult != VkResult.Success)
        {
            // 重置失败后 Fence 状态不确定，槽位无法再安全复用，按致命错误锁死等待宿主重新附着。
            target.AbandonAcquire(token);
            FailFrame(fenceResult, "重置共享槽位 Fence");
            return SharedTextureFrameToken.Invalid;
        }

        VkDeviceMemory slotMemory = target.GetSlotMemory(slot);

        // 引擎侧键值与消费者侧相反：获取 0 等待消费者归还，释放 1 移交给下一方；全部取自栈上局部变量，不产生托管分配。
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

        VkResult submitResult = deviceApi.vkQueueSubmit(_context.GraphicsQueue, submitInfo, fence);
        if (submitResult != VkResult.Success)
        {
            // 内存分配失败保证提交不改变资源状态。其他未知结果须保留 Fence 供分离确认。
            if (submitResult is not (VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorDeviceLost))
                _sharedLastSubmittedFence = fence;

            target.AbandonAcquire(token);
            FailFrame(submitResult, "提交共享呈现命令");
            return SharedTextureFrameToken.Invalid;
        }

        _sharedLastSubmittedFence = fence;
        target.MarkSubmitted(token);
        _sharedSlotSubmitted[slot] = true;
        Interlocked.Increment(ref _sharedFrameCount);
        return token;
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
        if (target is null || !token.IsValid) return;

        // 世代已过期的令牌按契约忽略；只有当前世代的失败归还才需要记录诊断。
        if (target.CompleteFrame(token, succeeded) && !succeeded) Volatile.Write(ref _lastError, ConsumerFrameFailedMessage);
    }

    private void EnsureInitializedForShared(GpuAdapterIdentity preferredAdapter)
    {
        Initialize();

        // 已有逻辑设备不满足共享要求（缺扩展、LUID 不匹配或已不可用）时必须先释放设备侧资源再整体重建。
        if (_context.HasDevice && !_context.IsDeviceCompatibleForShared(preferredAdapter))
        {
            ReleasePresentationResources();
            _context.DestroyDevice();
        }

        if (!_context.HasDevice) _context.InitializeDeviceWithoutSurface(preferredAdapter, requireKeyedMutex: true);
    }

    private void ThrowIfSharedDetachPending()
    {
        if (_sharedDetachTask is { IsCompleted: false })
            throw new InvalidOperationException("共享纹理目标正在分离，请等待分离任务完成。");
    }

    private void BeginSharedDetach()
    {
        _frameFailed = true;
        RequireSharedConsumersReturned();
    }

    private void RequireSharedConsumersReturned()
    {
        if (_sharedTarget is not { HasOutstandingConsumers: true }) return;

        _lastError = "仍有消费者持有共享纹理帧令牌。";
        throw new InvalidOperationException(_lastError);
    }

    private VkResult WaitForSharedSubmissions()
    {
        if (_sharedDeviceLost) return VkResult.ErrorDeviceLost;
        if (!_context.HasDevice) return VkResult.ErrorInitializationFailed;

        VkDeviceApi deviceApi = _context.DeviceApi;
        if (_sharedLastSubmittedFence.IsNotNull)
            return deviceApi.vkWaitForFences(_sharedLastSubmittedFence, true, SharedFenceTimeoutNanoseconds);

        // 正常设备上没有未确认的共享提交。设备仅被标记不可用时，仍须取得明确的终态。
        if (!_context.IsDeviceUnusable) return VkResult.Success;
        return deviceApi.vkGetFenceStatus(_sharedSlotFences[0]) == VkResult.ErrorDeviceLost
            ? VkResult.ErrorDeviceLost
            : VkResult.ErrorUnknown;
    }

    private void FinishSharedDetach(VkResult waitResult, bool disposing = false)
    {
        if (waitResult != VkResult.Success)
        {
            FailFrame(waitResult, "等待共享呈现提交完成以分离目标");
            if (waitResult != VkResult.ErrorDeviceLost) throw new InvalidOperationException(_lastError);
        }

        ReleaseSharedTargetResources();
        if (disposing || _context.IsDeviceUnusable) _context.DestroyDevice(completionConfirmed: true);

        _frameFailed = false;
        _recreateRequested = false;
        _hasPendingResize = false;
        _newSwapchainAwaitingFirstPresent = false;
    }

    private void ReleaseSharedTargetResources()
    {
        // 呈现 Framebuffer 引用槽位视图，必须先于纹理环释放；上传器只解除设备绑定，CPU 暂存帧保留。
        DestroySharedSyncObjects();
        _uploader.DetachDevice();
        _renderer?.Dispose();
        _renderer = null;

        _sharedTarget?.Dispose();
        _sharedTarget = null;
        _sharedSlotSubmitted = Array.Empty<bool>();
        _sharedAdapter = GpuAdapterIdentity.Any;
        _sharedDeviceLost = false;
    }

    // 纹理池按两个帧槽（奇偶）组织上传资源，因此环槽位复用前必须确认同奇偶槽位的 GPU 工作都已完成，
    // 否则新的 CPU 暂存写入会与旧提交仍在读取的 Staging 缓冲冲突。
    private bool IsSharedSlotGpuIdle(int slot)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;
        int parity = slot & 1;

        for (int i = 0; i < _sharedSlotFences.Length; i++)
        {
            if ((i & 1) != parity) continue;

            VkResult fenceResult = deviceApi.vkGetFenceStatus(_sharedSlotFences[i]);
            if (fenceResult == VkResult.Success) continue;

            // 未完成只是本帧跳帧；其他结果（含设备丢失）说明完成态不可信，必须停止共享帧调度。
            if (fenceResult != VkResult.NotReady) FailFrame(fenceResult, "查询共享槽位 Fence 状态");
            return false;
        }

        return true;
    }

    // 逐槽 Fence 初始为已信号，使首次获取无需等待；命令池支持重置单条命令缓冲，避免每次录制重建池。
    private void CreateSharedSyncObjects(int slotCount)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;

        VkCommandPoolCreateInfo poolInfo = new()
        {
            flags = VkCommandPoolCreateFlags.ResetCommandBuffer,
            queueFamilyIndex = _context.GraphicsQueueFamily,
        };

        VulkanApi.CheckResult(deviceApi.vkCreateCommandPool(in poolInfo, out VkCommandPool pool), "创建共享呈现命令池失败。");
        _sharedCommandPool = pool;

        // 先登记容器再填充句柄：任一步失败时统一销毁路径都能按 IsNotNull 回收已建成的部分。
        VkCommandBuffer[] commandBuffers = new VkCommandBuffer[slotCount];
        VkFence[] fences = new VkFence[slotCount];
        _sharedCommandBuffers = commandBuffers;
        _sharedSlotFences = fences;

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
                VulkanApi.CheckResult(deviceApi.vkAllocateCommandBuffers(&allocateInfo, buffers), "分配共享呈现命令缓冲失败。");
            }

            VkFenceCreateInfo fenceInfo = new() { flags = VkFenceCreateFlags.Signaled };

            for (int i = 0; i < slotCount; i++)
            {
                VkFence fence = VkFence.Null;
                VulkanApi.CheckResult(deviceApi.vkCreateFence(in fenceInfo, out fence), "创建共享槽位 Fence 失败。");
                fences[i] = fence;
            }
        }
        catch
        {
            DestroySharedSyncObjects();
            throw;
        }
    }

    private void DestroySharedSyncObjects()
    {
        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            for (int i = 0; i < _sharedSlotFences.Length; i++)
            {
                if (_sharedSlotFences[i].IsNotNull) deviceApi.vkDestroyFence(_sharedSlotFences[i]);
            }

            // 命令缓冲由命令池统一回收；此时没有待完成的 GPU 提交。
            if (_sharedCommandPool.IsNotNull) deviceApi.vkDestroyCommandPool(_sharedCommandPool);
        }

        _sharedSlotFences = Array.Empty<VkFence>();
        _sharedCommandBuffers = Array.Empty<VkCommandBuffer>();
        _sharedCommandPool = VkCommandPool.Null;
        _sharedLastSubmittedFence = VkFence.Null;
    }

    private void MarkSharedDeviceLost()
    {
        _frameFailed = true;
        _sharedDeviceLost = true;
        _context.MarkDeviceUnusable();
    }
}
