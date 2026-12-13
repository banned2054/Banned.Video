using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using System.Buffers.Binary;
using System.Diagnostics;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>共享显存合成不可用的原因分类，供宿主决定提示文案或回退策略。</para>
///     <para>Classification of why shared-memory composition is unavailable, used by hosts to choose a message or fallback policy.</para>
/// </summary>
internal enum SharedCompositionFailureKind
{
    /// <summary>
    ///     <para>未发生失败，或尚无失败记录。</para>
    ///     <para>No failure occurred or none has been recorded yet.</para>
    /// </summary>
    None = 0,

    /// <summary>
    ///     <para>无法从合成器取得 GPU 互操作对象。</para>
    ///     <para>The GPU interop object could not be obtained from the compositor.</para>
    /// </summary>
    InteropUnavailable = 1,

    /// <summary>
    ///     <para>合成器不支持 D3D11 NT 共享句柄导入。</para>
    ///     <para>The compositor cannot import D3D11 NT shared handles.</para>
    /// </summary>
    HandleTypeUnsupported = 2,

    /// <summary>
    ///     <para>合成器不支持 KeyedMutex 同步。</para>
    ///     <para>The compositor does not support KeyedMutex synchronization.</para>
    /// </summary>
    SyncUnsupported = 3,

    /// <summary>
    ///     <para>无法取得或匹配合成器使用的物理适配器标识。</para>
    ///     <para>The adapter identity used by the compositor is missing or cannot be matched.</para>
    /// </summary>
    AdapterMismatch = 4,

    /// <summary>
    ///     <para>渲染引擎拒绝附着共享纹理呈现目标。</para>
    ///     <para>The render engine refused to attach the shared texture presentation target.</para>
    /// </summary>
    TargetAttachFailed = 5,

    /// <summary>
    ///     <para>把导出的纹理句柄导入合成器失败。</para>
    ///     <para>Importing the exported texture handles into the compositor failed.</para>
    /// </summary>
    ImportFailed = 6,

    /// <summary>
    ///     <para>合成器 GPU 上下文已丢失，当前导入对象不可再用。</para>
    ///     <para>The compositor GPU context was lost and the current imported objects are no longer usable.</para>
    /// </summary>
    ContextLost = 7,

    /// <summary>
    ///     <para>引擎连续多帧未产出共享帧，已停止渲染或设备已不可用。</para>
    ///     <para>The engine produced no shared frame for several consecutive ticks, so rendering has stalled or the device is unusable.</para>
    /// </summary>
    EngineStalled = 8,

    /// <summary>
    ///     <para>正在等待控件视觉、互操作探测或槽位导入。</para>
    ///     <para>Waiting for the control visual, interop negotiation, or slot imports.</para>
    /// </summary>
    NotReady,

    /// <summary>
    ///     <para>后端不能导出协商的图像和同步组合。</para>
    ///     <para>The backend cannot export the negotiated image and synchronization pair.</para>
    /// </summary>
    ExportUnsupported,

    /// <summary>
    ///     <para>引擎探测共享能力时发生错误，不能据此降级。</para>
    ///     <para>The engine failed to probe sharing support. This does not permit fallback.</para>
    /// </summary>
    ExportProbeFailed,

    /// <summary>
    ///     <para>合成器明确不支持导入协商的纹理。</para>
    ///     <para>The compositor explicitly rejected the negotiated texture as unsupported.</para>
    /// </summary>
    ImportUnsupported,

    /// <summary>
    ///     <para>纹理导入已取消，排空后重新协商。</para>
    ///     <para>Texture import was canceled. Renegotiate after draining.</para>
    /// </summary>
    ImportCanceled,
}

/// <summary>
///     <para>共享显存合成呈现的宿主状态机：负责 GPU 互操作探测、共享目标附着、槽位导入、逐帧提交与排空。</para>
///     <para>Host state machine for shared-memory composition presentation, owning GPU interop probing, shared target attachment, slot import, per-frame submission, and draining.</para>
/// </summary>
/// <remarks>
///     <para>
///         <see cref="TryAttach" />、<see cref="Resize" />、<see cref="Detach" /> 与 <see cref="Dispose" /> 必须在 UI 线程调用；
///         <see cref="RenderFrame" /> 也只由 UI 线程的渲染节拍调用。提交完成的延续运行在渲染线程，只调用线程安全的
///         <see cref="ISharedTextureRenderEngine.CompleteSharedFrame" /> 与 <see cref="Interlocked" />，不触碰任何 Avalonia 对象。
///     </para>
///     <para>
///         <see cref="TryAttach" />, <see cref="Resize" />, <see cref="Detach" />, and <see cref="Dispose" /> must be called on the UI thread;
///         <see cref="RenderFrame" /> is also invoked only from the UI-thread rendering cadence. Completion continuations run on the render
///         thread and only call the thread-safe <see cref="ISharedTextureRenderEngine.CompleteSharedFrame" /> and <see cref="Interlocked" />,
///         never touching Avalonia objects.
///     </para>
///     <para>
///         本类型不关闭任何原生纹理句柄：句柄归渲染引擎所有，导入对象只用 <c>DisposeAsync</c> 排队释放，Avalonia 保证该任务
///         排在 <c>ImportCompleted</c> 与更早已提交的合成任务之后。引擎侧资源由 <see cref="ISharedTextureRenderEngine.DetachSharedTargetAsync" />
///         按槽位交还协议自行排空。
///     </para>
///     <para>
///         This type never closes native texture handles: they belong to the render engine, and imported objects are released only through the
///         queued <c>DisposeAsync</c>, which Avalonia orders after <c>ImportCompleted</c> and any earlier submission job. Engine-side
///         resources are drained by <see cref="ISharedTextureRenderEngine.DetachSharedTargetAsync" /> following the slot hand-back protocol.
///     </para>
/// </remarks>
internal sealed class SharedCompositionHost : IDisposable
{
    private const int SlotBufferCount = 3;

    // 只有引擎提供提交诊断且连续跳帧原因不明时，才应用停帧阈值。
    private const int StallFrameMargin = 8;

    private const int StallFrameThreshold = 3 * SlotBufferCount + StallFrameMargin;

    private const string HandleType = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle;

    private readonly Control _owner;

    private Attachment? _attachment;
    private Task _lastConfirmedDrain = Task.CompletedTask;
    private Task? _processExitDrain;
    private Compositor? _compositor;
    private ICompositionGpuInterop? _interop;
    private Compositor? _pendingCompositor;
    private SharedCompositionFailureKind _failure;
    private string? _lastError;
    private long _framesDelivered;
    private long _updateAllocations;
    private long _lastRenderAllocationBytes;
    private long _framesSkipped;
    private int _framesHeld;
    private TaskCompletionSource? _returnGate;
    private long _continuationFailures;
    private long _reportedContinuationFailures;
    private int _interopVersion;
    private bool _interopPending;
    private bool _interopMissing;
    private bool _faulted;
    private bool _stalled;
    private bool _disposed;
    private int _consecutiveInvalidFrames;

    /// <summary>
    ///     <para>创建共享合成宿主；构造期间不访问 Avalonia 对象，所有附着动作推迟到 <see cref="TryAttach" />。</para>
    ///     <para>Creates the shared composition host; construction touches no Avalonia objects and every attach action is deferred to <see cref="TryAttach" />.</para>
    /// </summary>
    /// <param name="owner">
    ///     <para>承载合成视觉层的控件，同时提供逻辑尺寸。</para>
    ///     <para>The control hosting the composition visual layer and providing the logical size.</para>
    /// </param>
    internal SharedCompositionHost(Control owner) => _owner = owner;

    /// <summary>
    ///     <para>获取合成视觉层是否已挂载到控件上。</para>
    ///     <para>Gets whether the composition visual layer is currently attached to the control.</para>
    /// </summary>
    internal bool IsAttached => _attachment is { Ready: true, Drain: null };

    /// <summary>
    ///     <para>获取当前共享目标的实际像素尺寸，包含尚在导入的目标。</para>
    ///     <para>Gets the actual pixel size of the current shared target, including a pending import.</para>
    /// </summary>
    internal PixelSize? TargetSize => _attachment is { Drain: null } target ? new PixelSize(target.Width, target.Height) : null;

    /// <summary>
    ///     <para>获取最近一次失败的原因；成功附着后复位为 <see cref="SharedCompositionFailureKind.None" />。</para>
    ///     <para>Gets the reason of the latest failure, reset to <see cref="SharedCompositionFailureKind.None" /> after a successful attach.</para>
    /// </summary>
    internal SharedCompositionFailureKind Failure => _failure;

    /// <summary>
    ///     <para>仅对指定物理尺寸有效的共享拒绝。宿主能力不足时为空。</para>
    ///     <para>Gets the physical size of a request-specific rejection, or null for a host capability mismatch.</para>
    /// </summary>
    internal PixelSize? RejectedTargetSize { get; private set; }

    /// <summary>
    ///     <para>获取最近一次失败或排空异常的可读描述。</para>
    ///     <para>Gets a readable description of the latest failure or drain exception.</para>
    /// </summary>
    internal string? LastError => DrainAsync().Exception?.GetBaseException().Message ?? _lastError;

    /// <summary>
    ///     <para>获取已成功提交给合成器的帧数。</para>
    ///     <para>Gets the number of frames successfully submitted to the compositor.</para>
    /// </summary>
    internal long FramesDelivered => Interlocked.Read(ref _framesDelivered);

    /// <summary>
    ///     <para>获取共享提交路径累计分配的字节数。</para>
    ///     <para>Gets the cumulative bytes allocated by the shared submission path.</para>
    /// </summary>
    internal long UpdateAllocations => Interlocked.Read(ref _updateAllocations);

    /// <summary>
    ///     <para>获取最近一帧渲染调用分配的字节数。</para>
    ///     <para>Gets the bytes allocated by the most recent render call.</para>
    /// </summary>
    internal long LastRenderAllocationBytes => _lastRenderAllocationBytes;

    /// <summary>
    ///     <para>获取当前导入的槽位数量。</para>
    ///     <para>Gets the number of currently imported slots.</para>
    /// </summary>
    internal int SlotCount => IsAttached ? _attachment!.ImportedCount : 0;

    /// <summary>
    ///     <para>已核实的共享设备标识。</para>
    ///     <para>The verified shared adapter identity.</para>
    /// </summary>
    internal GpuAdapterIdentity Adapter => IsAttached ? _attachment!.Adapter : default;

    /// <summary>
    ///     <para>仅在已确认共享能力不足时允许兼容合成。</para>
    ///     <para>Allows bitmap composition only for a confirmed lack of sharing support.</para>
    /// </summary>
    internal bool CanFallBack => _failure is SharedCompositionFailureKind.InteropUnavailable
        or SharedCompositionFailureKind.HandleTypeUnsupported or SharedCompositionFailureKind.SyncUnsupported
        or SharedCompositionFailureKind.AdapterMismatch or SharedCompositionFailureKind.ExportUnsupported
        or SharedCompositionFailureKind.ImportUnsupported;

    /// <summary>
    ///     <para>仅在原合成器和已取得的互操作对象仍有效时复用降级结论。软件宿主无需重复请求互操作。</para>
    ///     <para>Reuses fallback only for the original compositor and a still valid interop, without reprobes on software hosts.</para>
    /// </summary>
    internal bool IsFallbackCurrent =>
        (_interopMissing || _interop is { IsLost: false }) &&
        ReferenceEquals(_compositor, ElementComposition.GetElementVisual(_owner)?.Compositor);

    /// <summary>
    ///     <para>引擎没有给出有效令牌的累计次数。</para>
    ///     <para>Counts calls that produced no valid token.</para>
    /// </summary>
    internal long FramesSkipped => _framesSkipped;

    /// <summary>
    ///     <para>合成器已消费但由测试暂缓归还的令牌数。</para>
    ///     <para>Counts tokens consumed by the compositor but held for testing.</para>
    /// </summary>
    internal int FramesHeld => Volatile.Read(ref _framesHeld);

    /// <summary>
    ///     <para>暂缓归还本次附着的令牌，排空时自动解除。</para>
    ///     <para>Defers returning tokens for this attachment until released or drained.</para>
    /// </summary>
    internal bool HoldFrames
    {
        get => _returnGate is not null;
        set
        {
            if (value) _returnGate ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            else Interlocked.Exchange(ref _returnGate, null)?.TrySetResult();
        }
    }

    /// <summary>
    ///     <para>附着共享目标并把每个槽位导入合成器；成功返回 <see langword="true" />，任何一步失败都回滚并返回 <see langword="false" />。</para>
    ///     <para>Attaches the shared target and imports every slot into the compositor; returns <see langword="true" /> on success and rolls back with <see langword="false" /> on any failure.</para>
    /// </summary>
    /// <param name="engine">
    ///     <para>提供共享纹理槽位并接收消费完成通知的引擎。</para>
    ///     <para>The engine providing shared texture slots and receiving consumption completion notices.</para>
    /// </param>
    /// <param name="pixelWidth">
    ///     <para>目标物理宽度，必须为正。</para>
    ///     <para>Target physical width; must be positive.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>目标物理高度，必须为正。</para>
    ///     <para>Target physical height; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>附着并完成全部槽位导入时为 <see langword="true" />；任何一步失败都会回滚并返回 <see langword="false" />，不抛异常。</para>
    ///     <para><see langword="true" /> when the target is attached and every slot is imported; any failing step rolls back and returns <see langword="false" /> without throwing.</para>
    /// </returns>
    internal bool TryAttach(ISharedTextureRenderEngine engine, int pixelWidth, int pixelHeight)
    {
        if (_disposed || pixelWidth <= 0 || pixelHeight <= 0) return false;
        if (MatchesAttachment(engine, pixelWidth, pixelHeight)) return TryPublish(_attachment!);
        if (!Detach().IsCompletedSuccessfully) return false;

        try
        {
            Compositor? compositor = ElementComposition.GetElementVisual(_owner)?.Compositor;
            if (compositor is null) return WaitForHost();

            ICompositionGpuInterop? interop = EnsureInterop(compositor);
            if (interop is null) return _interopMissing ? false : WaitForHost();

            bool supported = ContainsOrdinal(interop.SupportedImageHandleTypes, HandleType);
            var sync = supported ? interop.GetSynchronizationCapabilities(HandleType) : default;
            if (!TryNegotiate(engine, supported, sync, supported ? interop.DeviceLuid : null, out var adapter)) return false;

            var request = new SharedTextureTargetRequest(pixelWidth, pixelHeight,
                                                         SharedTexturePixelFormat.B8G8R8A8UNorm,
                                                         SharedTextureHandleKind.D3D11NtHandle,
                                                         SharedTextureSyncKind.Win32KeyedMutex,
                                                         adapter, SlotBufferCount);
            return TryAttachTarget(engine, request, export => ImportImage(interop, export), compositor);
        }
        catch (Exception exception)
        {
            return Fail(SharedCompositionFailureKind.ContextLost, Describe(exception));
        }
    }

    /// <summary>
    ///     <para>附着已协商的目标，将每个导入对象随即交给本次附着管理。</para>
    ///     <para>Attaches the negotiated target and puts each imported image under this attachment's ownership.</para>
    /// </summary>
    internal bool TryAttachTarget(
        ISharedTextureRenderEngine engine, SharedTextureTargetRequest request,
        Func<SharedTextureSlotExport, ICompositionImportedGpuImage> importImage, Compositor? compositor = null,
        Func<ICompositionImportedGpuImage, uint, uint, Task>? updateImage = null)
    {
        if (_disposed) return false;
        if (MatchesAttachment(engine, request.PixelWidth, request.PixelHeight)) return TryPublish(_attachment!);
        if (!Detach().IsCompletedSuccessfully) return false;

        // 已存在但无宿主归属的目标不能接管，尤其不能复用尺寸、设备或消费者状态未知的槽位。
        if (engine.IsSharedTargetAttached)
            return Fail(SharedCompositionFailureKind.TargetAttachFailed, "引擎已持有其他共享目标，无法导入。");

        var attachment = new Attachment(engine, request, compositor) { UpdateImage = updateImage };
        _attachment = attachment;
        bool targetAttached = false;
        SharedCompositionFailureKind failure = SharedCompositionFailureKind.TargetAttachFailed;
        try
        {
            engine.AttachSharedTarget(request);
            targetAttached = true;

            IReadOnlyList<SharedTextureSlotExport> exports = engine.GetSharedTextureSlots();
            failure = SharedCompositionFailureKind.ImportFailed;
            if (exports.Count != request.BufferCount) throw new InvalidOperationException("共享纹理槽位数量与协商不符。");
            attachment.Slots = new SlotEntry?[exports.Count];
            attachment.ImportOrder = new int[exports.Count];
            for (int i = 0; i < exports.Count; i++)
            {
                SharedTextureSlotExport export = exports[i];
                if (!export.IsValid ||
                    export.HandleKind != request.PreferredHandleKind ||
                    export.Format != request.Format ||
                    export.PixelWidth != request.PixelWidth ||
                    export.PixelHeight != request.PixelHeight)
                    throw new InvalidOperationException("共享纹理句柄、尺寸或格式与协商不符。");

                if ((uint)export.SlotIndex >= (uint)attachment.Slots.Length || attachment.Slots[export.SlotIndex] is not null)
                    throw new InvalidOperationException($"引擎导出的槽位索引无效或重复：{export.SlotIndex}。");

                var entry = new SlotEntry
                {
                    Completion = new SlotCompletion(this),
                    AcquireKey = export.ConsumerAcquireKey,
                    ReleaseKey = export.ConsumerReleaseKey,
                };
                attachment.Slots[export.SlotIndex] = entry;
                entry.Image = importImage(export);
                attachment.ImportOrder[attachment.ImportedCount++] = export.SlotIndex;
            }

            return TryPublish(attachment);
        }
        catch (Exception exception)
        {
            PixelSize? rejectedSize = null;
            if (failure == SharedCompositionFailureKind.ImportFailed) failure = ClassifyImportFailure(exception);
            else if (!targetAttached && exception is NotSupportedException)
            {
                failure = SharedCompositionFailureKind.ExportUnsupported;
                // 外部引擎无法标记具体的尺寸错误，附着拒绝只能对当前请求生效。
                if (exception is SharedTextureSizeUnsupportedException || engine is not ISharedTextureProbe)
                    rejectedSize = new PixelSize(request.PixelWidth, request.PixelHeight);
            }

            Fail(failure, Describe(exception), rejectedSize);
            if (targetAttached || engine.IsSharedTargetAttached)
                _ = Detach();
            else
                _attachment = null;

            return false;
        }
    }

    private bool MatchesAttachment(ISharedTextureRenderEngine engine, int width, int height) =>
        _attachment is { Drain: null } attachment &&
        ReferenceEquals(attachment.Engine, engine) && attachment.Width == width && attachment.Height == height;

    /// <summary>
    ///     <para>校验宿主能力，后端在附着时按同一 LUID 选取物理设备。</para>
    ///     <para>Checks host capabilities. The backend selects a physical device by this LUID on attachment.</para>
    /// </summary>
    internal bool TryNegotiate(ISharedTextureRenderEngine engine, bool handleSupported,
                               CompositionGpuImportedImageSynchronizationCapabilities sync,
                               byte[]? bytes, out GpuAdapterIdentity adapter)
    {
        adapter = default;
        if (!handleSupported)
            return Fail(SharedCompositionFailureKind.HandleTypeUnsupported, $"合成器不支持 {HandleType} 共享纹理句柄。");
        if ((sync & CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex) == 0)
            return Fail(SharedCompositionFailureKind.SyncUnsupported, $"合成器不支持 KeyedMutex 同步（实际为 {sync}）。");

        ulong luid = bytes is { Length: sizeof(ulong) } ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        if (luid == 0)
            return Fail(SharedCompositionFailureKind.AdapterMismatch, "合成器未提供有效的设备 LUID。");

        const SharedTextureHandleKind handleKind = SharedTextureHandleKind.D3D11NtHandle;
        const SharedTextureSyncKind syncKind = SharedTextureSyncKind.Win32KeyedMutex;
        string? error = null;
        bool supported = engine is ISharedTextureProbe probe
            ? probe.ProbeSharedTexture(handleKind, syncKind, out error)
            : engine.IsSharedTextureSupported(handleKind, syncKind);
        if (error is not null) return Fail(SharedCompositionFailureKind.ExportProbeFailed, error);
        if (!supported)
            return Fail(SharedCompositionFailureKind.ExportUnsupported, "引擎不支持共享纹理与 KeyedMutex 组合。");

        adapter = GpuAdapterIdentity.FromLuid(luid);
        return true;
    }

    /// <summary>
    ///     <para>区分异步准备与确定的能力缺失。</para>
    ///     <para>Distinguishes asynchronous preparation from a known capability mismatch.</para>
    /// </summary>
    private bool WaitForHost()
    {
        _failure = SharedCompositionFailureKind.NotReady;
        _lastError = null;
        return false;
    }

    /// <summary>
    ///     <para>全部导入任务成功后才把视觉层交给控件。</para>
    ///     <para>Publishes the visual only after all imports have succeeded.</para>
    /// </summary>
    private bool TryPublish(Attachment attachment)
    {
        if (attachment.Ready) return true;
        try
        {
            if (_interop is { IsLost: true })
            {
                _ = Detach();
                return Fail(SharedCompositionFailureKind.ContextLost, "导入时合成器上下文已丢失。");
            }

            _faulted = false;
            if (!ImportsReady(attachment.Slots))
            {
                if (!_faulted) return WaitForHost();
                _ = Detach();
                return false;
            }

            if (attachment.Compositor is { } compositor)
            {
                attachment.Surface = compositor.CreateDrawingSurface();
                attachment.UpdateImage = attachment.Surface.UpdateWithKeyedMutexAsync;
                attachment.Visual = compositor.CreateSurfaceVisual();
                attachment.Visual.Surface = attachment.Surface;
                attachment.Visual.Size = GetLogicalSize(attachment.Width, attachment.Height);
                ElementComposition.SetElementChildVisual(_owner, attachment.Visual);
            }

            attachment.Ready = true;
            _stalled = false;
            _consecutiveInvalidFrames = 0;
            _reportedContinuationFailures = Interlocked.Read(ref _continuationFailures);
            RejectedTargetSize = null;
            _failure = SharedCompositionFailureKind.None;
            _lastError = null;
            return true;
        }
        catch (Exception exception)
        {
            _ = Detach();
            return Fail(ClassifyImportFailure(exception), Describe(exception));
        }
    }

    private static ICompositionImportedGpuImage ImportImage(ICompositionGpuInterop interop, SharedTextureSlotExport export)
    {
        var properties = new PlatformGraphicsExternalImageProperties
        {
            Width         = export.PixelWidth,
            Height        = export.PixelHeight,
            Format        = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm,
            TopLeftOrigin = true,
        };
        return interop.ImportImage(new PlatformHandle(export.TextureHandle, HandleType), properties);
    }

    /// <summary>
    ///     <para>按新尺寸重建共享目标；尺寸未变化时直接返回。</para>
    ///     <para>Rebuilds the shared target at the new size, returning immediately when the size is unchanged.</para>
    /// </summary>
    /// <param name="pixelWidth">
    ///     <para>新的物理宽度；非正时忽略本次请求。</para>
    ///     <para>The new physical width; a non-positive value makes the request a no-op.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>新的物理高度；非正时忽略本次请求。</para>
    ///     <para>The new physical height; a non-positive value makes the request a no-op.</para>
    /// </param>
    /// <returns>
    ///     <para>尺寸已生效时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the size has taken effect.</para>
    /// </returns>
    internal bool Resize(int pixelWidth, int pixelHeight)
    {
        return _attachment is { Ready: true, Drain: null } attachment &&
               TryAttach(attachment.Engine, pixelWidth, pixelHeight);
    }

    /// <summary>
    ///     <para>从引擎取一帧并提交到合成器；无空闲槽位或尚未就绪时安全跳过，绝不阻塞或抛异常。</para>
    ///     <para>Renders one frame from the engine and submits it to the compositor; safely skips when no slot is free or the host is not ready, never blocking or throwing.</para>
    /// </summary>
    /// <returns>
    ///     <para>本次确实提交成功时为 <see langword="true" />；跳帧或失败时为 <see langword="false" />。</para>
    ///     <para><see langword="true" /> when a frame was really submitted; <see langword="false" /> when the frame was skipped or failed.</para>
    /// </returns>
    internal bool RenderFrame(VideoView? view = null)
    {
        if (_disposed ||
            _faulted ||
            _stalled ||
            _attachment is not { Ready: true, Drain: null, UpdateImage: { } updateImage } attachment)
        {
            return false;
        }

        ISharedTextureRenderEngine engine = attachment.Engine;
        ReportContinuationFailures(attachment.Slots);
        if (_interop is { IsLost: true })
            return Fail(SharedCompositionFailureKind.ContextLost, "合成器 GPU 上下文已丢失。");
        if (_faulted || !ImportsReady(attachment.Slots)) return false;

        SyncVisualSize(attachment.Visual);
        bool redraw = false;
        if (view is not null && !view.PrepareCompositionFrame(out redraw)) return false;

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var submission = engine as ISharedFrameSubmission;
        SharedTextureFrameToken token;
        var skipReason = SharedFrameSkipReason.None;
        try
        {
            token = submission is not null
                ? submission.RenderSharedFrame(out skipReason)
                : engine.RenderSharedFrame();
        }
        catch (Exception exception)
        {
            _faulted   = true;
            _failure   = SharedCompositionFailureKind.ContextLost;
            _lastError = Describe(exception);
            Debug.WriteLine($"[SharedCompositionHost] 渲染共享帧失败: {_lastError}");
            return false;
        }

        _lastRenderAllocationBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        if (!token.IsValid)
        {
            _framesSkipped++;
            if (skipReason == SharedFrameSkipReason.FrameRejected)
            {
                if (redraw) view!.FinishSharedRedraw(false);
                else view?.RejectSourceFrame("共享引擎拒绝了源帧。");
            }
            // 公开契约允许 GPU 忙时返回无效令牌。没有提交诊断时，即使消费者已归还也不能据此判停。
            if (submission is null ||
                skipReason is SharedFrameSkipReason.GpuBusy or SharedFrameSkipReason.FrameRejected ||
                AllSlotsPending(attachment.Slots))
            {
                _consecutiveInvalidFrames = 0;
                return false;
            }

            if (++_consecutiveInvalidFrames > StallFrameThreshold) MarkStalled();
            return false;
        }

        _consecutiveInvalidFrames = 0;

        SlotEntry?[] slots = attachment.Slots;
        if ((uint)token.SlotIndex >= (uint)slots.Length)
        {
            return RejectFrame(attachment, token, "引擎返回的共享槽位索引越界。");
        }

        SlotEntry? entry = slots[token.SlotIndex];
        SlotCompletion? completion = entry?.Completion;
        if (entry?.Image is null || completion is null)
        {
            return RejectFrame(attachment, token, "引擎返回了尚未导入的共享槽位。");
        }

        VideoFrameStamp? stamp = view?.PendingFrame;
        Task<bool> consumption;
        long updateBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            // 消费者侧键值原样转发：访问前等待 AcquireKey 归还，访问后以 ReleaseKey 释放给下一方。
            Task update = updateImage(entry.Image, (uint)entry.AcquireKey, (uint)entry.ReleaseKey);
            consumption = TrackConsumption(token, update, redraw);
        }
        catch (Exception exception)
        {
            return RejectFrame(attachment, token, Describe(exception));
        }

        _updateAllocations += GC.GetAllocatedBytesForCurrentThread() - updateBefore;
        if (redraw) view!.FinishSharedRedraw(true);
        else if (stamp.HasValue) view!.TrackSharedDelivery(stamp.Value, consumption);
        return true;
    }

    /// <summary>
    ///     <para>检查所有槽位是否仍在等待消费者归还。</para>
    ///     <para>Checks whether all slots are still awaiting consumer return.</para>
    /// </summary>
    private static bool AllSlotsPending(SlotEntry?[] slots)
    {
        foreach (SlotEntry? slot in slots)
        {
            if (slot?.Completion?.Pending is not { IsCompleted: false }) return false;
        }

        return slots.Length > 0;
    }

    /// <summary>
    ///     <para>绑定令牌与原附着。排空等待交还回调本身，而非仅等待合成器完成。</para>
    ///     <para>Binds a token to its original attachment. Draining waits for the return callback itself.</para>
    /// </summary>
    internal Task<bool> TrackConsumption(SharedTextureFrameToken token, Task update, bool redraw = false)
    {
        Attachment attachment = _attachment!;
        SlotCompletion completion = attachment.Slots[token.SlotIndex]!.Completion!;
        if (_returnGate is { } gate) update = DeferReturnAsync(update, gate.Task);
        completion.Engine  = attachment.Engine;
        completion.Redraw  = redraw;
        completion.Token   = token;
        completion.Failure = null;
        Task<bool> pending = update.ContinueWith(static (task, state) => OnUpdateCompleted(task, (SlotCompletion)state!),
                                                 completion,
                                                 CancellationToken.None,
                                                 TaskContinuationOptions.ExecuteSynchronously,
                                                 TaskScheduler.Default);
        completion.Pending = pending;
        return pending;
    }

    /// <summary>
    ///     <para>在消费者成功完成后暂停令牌交还，供沙盒验证槽位耗尽。</para>
    ///     <para>Pauses token return after successful consumption for slot exhaustion tests.</para>
    /// </summary>
    private async Task DeferReturnAsync(Task update, Task gate)
    {
        await update.ConfigureAwait(false);
        Interlocked.Increment(ref _framesHeld);
        await gate.ConfigureAwait(false);
        Interlocked.Decrement(ref _framesHeld);
    }

    /// <summary>
    ///     <para>停止本次附着并启动排空；重复调用返回同一任务，任务成功后才可重挂或销毁引擎。</para>
    ///     <para>Stops and drains this attachment. Repeated calls return the same task, which must succeed before reattaching or disposing the engine.</para>
    /// </summary>
    internal Task Detach()
    {
        if (_processExitDrain is { } abandoned) return abandoned;
        if (_attachment is not { } attachment) return _lastConfirmedDrain;
        if (attachment.Drain is { } existing) return existing.Task;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        attachment.Drain = completion;
        HoldFrames = false;
        _ = DrainAttachmentAsync(attachment, completion);
        return completion.Task;
    }

    /// <summary>
    ///     <para>获取本次分离的排空任务；尚未分离时返回最近一次确认成功的任务。</para>
    ///     <para>Gets the drain task for this detach, or the latest confirmed task before detach starts.</para>
    /// </summary>
    internal Task DrainAsync() => _processExitDrain ?? _attachment?.Drain?.Task ?? _lastConfirmedDrain;

    /// <summary>
    ///     <para>让后续附着重新探测合成互操作；当前排空仍使用本次附着自己的合成器。</para>
    ///     <para>Clears the interop cache for future attachments while the current drain keeps its own compositor.</para>
    /// </summary>
    internal void ResetInterop()
    {
        _interopVersion++;
        _interopPending = false;
        _interopMissing = false;
        _pendingCompositor = null;
        _interop = null;
        _compositor = null;
        RejectedTargetSize = null;
        _failure = SharedCompositionFailureKind.None;
        _lastError = null;
    }

    /// <summary>
    ///     <para>停止宿主并启动当前排空，保留其任务供调用方等待。</para>
    ///     <para>Stops the host and starts the current drain, retaining its task for callers to await.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = Detach();
        ResetInterop();
    }

    /// <summary>
    ///     <para>终止进程时停止附着和后续清理阶段，保留已经开始的排空任务。</para>
    ///     <para>Stops attachment and any new teardown stages on process exit, retaining any drain already started.</para>
    /// </summary>
    internal Task AbandonForProcessExit()
    {
        if (_processExitDrain is { } abandoned) return abandoned;

        _disposed = true;
        _processExitDrain = _attachment is { Drain: null }
            ? Task.FromCanceled(new CancellationToken(canceled: true))
            : DrainAsync();
        ResetInterop();
        return _processExitDrain;
    }

    private async Task DrainAttachmentAsync(Attachment attachment, TaskCompletionSource completion)
    {
        string stage = "摘除视觉层";
        try
        {
            if (attachment.Visual is { } visual && ReferenceEquals(ElementComposition.GetElementChildVisual(_owner), visual))
                ElementComposition.SetElementChildVisual(_owner, null);

            stage = "等待在途帧归还";
            var updates = new List<Task>();
            foreach (SlotEntry? slot in attachment.Slots)
            {
                if (slot?.Completion?.Pending is { IsCompletedSuccessfully: false } pending)
                    updates.Add(pending);
            }

            if (updates.Count > 0) await Task.WhenAll(updates).ConfigureAwait(false);
            if (attachment.ReturnFailure is { } failure) throw failure;

            stage = "释放导入纹理";
            Task? release = Dispatcher.UIThread.CheckAccess()
                ? ReleaseConsumerImages(attachment)
                : await Dispatcher.UIThread.InvokeAsync<Task?>(() => ReleaseConsumerImages(attachment), DispatcherPriority.Normal);
            if (release is null)
            {
                completion.SetCanceled();
                return;
            }

            await release.ConfigureAwait(false);

            stage = "分离引擎目标";
            Task? detach = Dispatcher.UIThread.CheckAccess()
                ? DetachEngineTarget(attachment)
                : await Dispatcher.UIThread.InvokeAsync<Task?>(() => DetachEngineTarget(attachment), DispatcherPriority.Normal);
            if (detach is null)
            {
                completion.SetCanceled();
                return;
            }

            await detach.ConfigureAwait(false);

            if (Dispatcher.UIThread.CheckAccess())
                ConfirmDrain(completion);
            else
                await Dispatcher.UIThread.InvokeAsync(() => ConfirmDrain(completion), DispatcherPriority.Normal);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[SharedCompositionHost] 排空未确认（{stage}）：{Describe(exception)}");
            completion.TrySetException(exception);
            _ = completion.Task.Exception;
        }
    }

    // 在 UI 线程发起释放并请求本次附着的合成器处理队列。任一释放失败都保留目标。
    private Task? ReleaseConsumerImages(Attachment attachment)
    {
        if (_processExitDrain is not null) return null;

        var releases = new List<Task>();
        for (int i = attachment.ImportedCount - 1; i >= 0; i--)
        {
            SlotEntry? slot = attachment.Slots[attachment.ImportOrder[i]];
            if (slot?.Image is not { } image) continue;

            try
            {
                ValueTask disposal = image.DisposeAsync();
                if (!disposal.IsCompletedSuccessfully) releases.Add(disposal.AsTask());
            }
            catch (Exception exception)
            {
                releases.Add(Task.FromException(exception));
            }
        }

        if (releases.Count == 0) return Task.CompletedTask;
        try
        {
            _ = attachment.Compositor?.RequestCommitAsync();
        }
        catch (Exception exception)
        {
            releases.Add(Task.FromException(exception));
        }

        return Task.WhenAll(releases);
    }

    private Task? DetachEngineTarget(Attachment attachment)
    {
        if (_processExitDrain is not null) return null;

        attachment.Surface?.Dispose();
        return attachment.Engine.DetachSharedTargetAsync();
    }

    private void ConfirmDrain(TaskCompletionSource completion)
    {
        _lastConfirmedDrain = completion.Task;
        _attachment = null;
        completion.SetResult();
    }

    // 取 Compositor 的 GPU 互操作；每次 TryGetCompositionGpuInterop 都会新建实例，因此必须缓存。
    private ICompositionGpuInterop? EnsureInterop(Compositor compositor)
    {
        if (_interop is { } cached)
        {
            if (ReferenceEquals(_compositor, compositor) && !cached.IsLost) return cached;

            _interop      = null;
            _compositor   = null;
        }

        if (_interopPending)
        {
            if (ReferenceEquals(_pendingCompositor, compositor)) return null;

            // 目标 Compositor 已变化：作废旧请求，按新实例重新获取。
            _interopVersion++;
            _interopPending    = false;
            _pendingCompositor = null;
        }

        // 同一 Compositor 已确认不提供互操作时不再重复探测，避免逐帧新建探测任务。
        if (_interopMissing && ReferenceEquals(_compositor, compositor)) return null;

        BeginInteropAcquisition(compositor);
        return null;
    }

    // 互操作获取是异步的：结果统一回投 UI 线程落盘，避免跨线程访问 Avalonia 对象。
    private void BeginInteropAcquisition(Compositor compositor)
    {
        int version = ++_interopVersion;
        _interopMissing    = false;
        _interopPending    = true;
        _pendingCompositor = compositor;

        _ = AcquireInteropAsync(compositor, version);
    }

    private async Task AcquireInteropAsync(Compositor compositor, int version)
    {
        ICompositionGpuInterop? interop = null;
        string? error = null;

        try
        {
            interop = await compositor.TryGetCompositionGpuInterop().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            error = Describe(exception);
        }

        try
        {
            Dispatcher.UIThread.Post(() => ApplyInteropResult(version, compositor, interop, error),
                                     DispatcherPriority.Background);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[SharedCompositionHost] 回投互操作结果失败: {Describe(exception)}");
        }
    }

    private void ApplyInteropResult(int version, Compositor compositor, ICompositionGpuInterop? interop, string? error)
    {
        if (version != _interopVersion) return;

        _interopPending    = false;
        _pendingCompositor = null;

        if (error is not null || interop is { IsLost: true })
        {
            _interop        = null;
            _compositor     = null;
            _interopMissing = false;
            Fail(SharedCompositionFailureKind.ContextLost, error ?? "合成器 GPU 上下文已丢失。");
            return;
        }

        if (interop is null)
        {
            // 该 Compositor 明确不提供互操作：缓存结论，避免每帧重复探测。
            _compositor     = compositor;
            _interop        = null;
            _interopMissing = true;
            Fail(SharedCompositionFailureKind.InteropUnavailable, "合成器未提供 GPU 互操作。");
            return;
        }

        _interop        = interop;
        _compositor     = compositor;
        _interopMissing = false;
    }

    /// <summary>
    ///     <para>仅将明确不支持的导入归为能力缺失，取消及资源错误均保留重试机会。</para>
    ///     <para>Treats only explicitly unsupported imports as missing capabilities, allowing retries after cancellation or resource errors.</para>
    /// </summary>
    private static SharedCompositionFailureKind ClassifyImportFailure(Exception exception) => exception switch
    {
        NotSupportedException      => SharedCompositionFailureKind.ImportUnsupported,
        OperationCanceledException => SharedCompositionFailureKind.ImportCanceled,
        _                          => SharedCompositionFailureKind.ImportFailed,
    };

    // 导入仍在渲染线程排队时不能提交：UpdateWithKeyedMutexAsync 会因导入未完成而抛异常。
    private bool ImportsReady(SlotEntry?[] slots)
    {
        bool ready = true;
        for (int i = 0; i < slots.Length; i++)
        {
            ICompositionImportedGpuImage? image = slots[i]?.Image;
            if (image is null) continue;

            Task import = image.ImportCompleted;
            if (!import.IsCompleted)
            {
                ready = false;
                continue;
            }

            if (!import.IsCompletedSuccessfully)
            {
                _faulted = true;
                Exception error = import.Exception?.GetBaseException() ?? new TaskCanceledException(import);
                return Fail(image.IsLost ? SharedCompositionFailureKind.ContextLost : ClassifyImportFailure(error), Describe(error));
            }

            if (image.IsLost)
            {
                _faulted = true;
                return Fail(SharedCompositionFailureKind.ContextLost, "合成器已丢失导入的共享纹理。");
            }
        }

        return ready;
    }

    // 逻辑尺寸变化（例如 DPI 变化而物理像素不变）时只同步视觉层尺寸，不重建纹理。
    private void SyncVisualSize(CompositionSurfaceVisual? visual)
    {
        if (visual is null) return;

        double width  = _owner.Bounds.Width;
        double height = _owner.Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var size = new Vector(width, height);
        if (visual.Size != size) visual.Size = size;
    }

    private Vector GetLogicalSize(int pixelWidth, int pixelHeight)
    {
        double width  = _owner.Bounds.Width;
        double height = _owner.Bounds.Height;
        if (width <= 0) width = pixelWidth;
        if (height <= 0) height = pixelHeight;
        return new Vector(width, height);
    }

    /// <summary>
    ///     <para>消费与槽位归还均成功时才返回成功，不访问 UI 对象。</para>
    ///     <para>Reports success only after consumption and slot return, without accessing UI objects.</para>
    /// </summary>
    private static bool OnUpdateCompleted(Task task, SlotCompletion completion)
    {
        ISharedTextureRenderEngine? engine = completion.Engine;
        SharedTextureFrameToken token      = completion.Token;
        bool redraw = completion.Redraw;
        completion.Engine = null;
        completion.Token  = default;

        if (engine is null) return false;

        bool succeeded = task.Status == TaskStatus.RanToCompletion;
        if (!succeeded) completion.Failure = task.Exception?.GetBaseException();

        try
        {
            engine.CompleteSharedFrame(token, succeeded);
        }
        catch (Exception exception)
        {
            completion.Failure = exception;
            Interlocked.Increment(ref completion.Host._continuationFailures);
            throw;
        }

        if (succeeded)
        {
            if (!redraw) Interlocked.Increment(ref completion.Host._framesDelivered);
            return true;
        }

        Interlocked.Increment(ref completion.Host._continuationFailures);
        return false;
    }

    // UI 线程把渲染线程记录到的提交失败转换为停止态；失败对象在 Interlocked 全栅栏之后读取。
    private void ReportContinuationFailures(SlotEntry?[] slots)
    {
        long failures = Interlocked.Read(ref _continuationFailures);
        if (failures == _reportedContinuationFailures) return;

        _reportedContinuationFailures = failures;
        _faulted                      = true;
        _failure                      = SharedCompositionFailureKind.ContextLost;

        string? message = null;
        for (int i = 0; i < slots.Length; i++)
        {
            SlotCompletion? completion = slots[i]?.Completion;
            if (completion?.Failure is not { } exception) continue;

            completion.Failure = null;
            message ??= Describe(exception);
        }

        _lastError = message ?? "合成提交未完成。";
    }

    /// <summary>
    ///     <para>退回未提交的帧。若令牌归还本身失败，保持该目标隔离。</para>
    ///     <para>Returns an unsubmitted frame and quarantines the target if the return itself fails.</para>
    /// </summary>
    private bool RejectFrame(Attachment attachment, SharedTextureFrameToken token, string reason)
    {
        _faulted = true;
        try
        {
            attachment.Engine.CompleteSharedFrame(token, false);
        }
        catch (Exception exception)
        {
            attachment.ReturnFailure = exception;
            reason += $" 交还槽位失败: {Describe(exception)}";
        }

        return Fail(SharedCompositionFailureKind.ContextLost, reason);
    }

    private bool Fail(SharedCompositionFailureKind kind, string message, PixelSize? rejectedSize = null)
    {
        RejectedTargetSize = rejectedSize;
        _failure   = kind;
        _lastError = message;
        Debug.WriteLine($"[SharedCompositionHost] 合成呈现失败 ({kind}): {message}");
        return false;
    }

    // 引擎连续多帧未产出共享帧：转入停止态，停止后续 RenderSharedFrame 调用，交宿主按失败退避重新附着。
    private void MarkStalled()
    {
        _stalled   = true;
        _failure   = SharedCompositionFailureKind.EngineStalled;
        _lastError = $"引擎连续 {_consecutiveInvalidFrames} 帧未能产出共享帧（可能已停止渲染）。";
        Debug.WriteLine($"[SharedCompositionHost] 合成呈现停止: {_lastError}");
    }

    private static string Describe(Exception exception) => exception.GetType().Name + ": " + exception.Message;

    private static bool ContainsOrdinal(IReadOnlyList<string>? values, string expected)
    {
        if (values is null) return false;

        for (int i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i], expected, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private sealed class Attachment(ISharedTextureRenderEngine engine, SharedTextureTargetRequest request, Compositor? compositor)
    {
        public readonly ISharedTextureRenderEngine Engine = engine;
        public readonly int Width = request.PixelWidth;
        public readonly int Height = request.PixelHeight;
        public readonly GpuAdapterIdentity Adapter = request.PreferredAdapter;
        public readonly Compositor? Compositor = compositor;
        public CompositionDrawingSurface? Surface;
        public Func<ICompositionImportedGpuImage, uint, uint, Task>? UpdateImage;
        public CompositionSurfaceVisual? Visual;
        public SlotEntry?[] Slots = [];
        public int[] ImportOrder = [];
        public int ImportedCount;
        public bool Ready;
        public Exception? ReturnFailure;
        public TaskCompletionSource? Drain;
    }

    private sealed class SlotEntry
    {
        public ICompositionImportedGpuImage? Image;
        public SlotCompletion? Completion;
        public int AcquireKey;
        public int ReleaseKey;
    }

    private sealed class SlotCompletion
    {
        public readonly SharedCompositionHost Host;
        public ISharedTextureRenderEngine? Engine;
        public SharedTextureFrameToken Token;
        public bool Redraw;
        public Exception? Failure;

        // 本次提交对应的合成器任务；排空时等它结束才能确认 Avalonia 已不再持有导入对象。
        public Task? Pending;

        public SlotCompletion(SharedCompositionHost host)
        {
            Host = host;
        }
    }
}
