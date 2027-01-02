using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Banned.Video.Avalonia.Models;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Banned.Video.Sandbox")]
[assembly: InternalsVisibleTo("Banned.Video.Tests")]

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>按物理像素尺寸驱动视频呈现。默认在视觉树中合成，优先使用共享纹理，不能共享时使用离屏回读位图。</para>
///     <para>Drives video presentation in physical pixels. By default, composes in the visual tree using shared textures or an offscreen readback bitmap.</para>
/// </summary>
/// <remarks>
///     <para>只有显式选择直出时才创建原生子窗口。调用方保有引擎所有权，释放前须等待 <see cref="DetachEngineAsync"/> 成功。</para>
///     <para>Only explicit direct presentation creates a native child window. The caller owns the engine and must await successful <see cref="DetachEngineAsync"/> before disposal.</para>
/// </remarks>
public sealed partial class VideoView : Panel
{
    // 预热帧数：跳过首帧管道建立、着色器与交换链首次提交造成的瞬时分配。
    private const int WarmupFrameCount = 120;

    // 合成附着失败后的重试间隔（以渲染节拍计），避免失败时每帧重复探测。
    private const int SharedAttachRetryInterval = 60;

    // 外部引擎没有新输入通知。连续拒帧时逐步拉开重试间隔，最多等待约四分之一秒。
    private const int MaxDirectRetrySkips = 15;

    private static readonly TimeSpan RenderInterval = TimeSpan.FromMilliseconds(16);

    private readonly DispatcherTimer _renderTimer;
    private readonly EventHandler _renderTickHandler;
    private readonly EventHandler _scalingChangedHandler;
    private DirectSwapchainHost? _directHost;

    private readonly SharedCompositionHost _shared;

    private Task? _directDetachDrain;
    private Task? _processExitDrain;
    private IVideoRenderEngine? _engine;
    private TopLevel? _topLevel;
    private VideoPresentationMode _presentationMode = VideoPresentationMode.SharedComposition;
    private int _pixelWidth;
    private int _pixelHeight;
    private int _sharedPixelWidth;
    private int _sharedPixelHeight;
    private int _warmupFrames;
    private int _sharedAttachSkips;
    private int _directRetrySkips;
    private int _directRetryDelay;
    private nint _surfaceHwnd;
    private bool _surfaceAttached;
    private bool _inVisualTree;
    private bool _renderPaused;
    private bool _scheduleFailed;
    private bool _switchingMode;

    private bool _shuttingDown;
    private string? _lastError;

    private IVideoFrameTick? _frameTick;
    private VideoFrameStamp? _pendingFrame;
    private Task<bool>? _sharedDelivery;
    private long _lastRenderTimerTimestamp;
    private long _lastRenderTimerGapTicks = -1;


    /// <summary>
    ///     <para>初始化帧调度定时器与共享合成宿主，并一次性创建所有回调委托，避免帧热路径产生闭包分配。</para>
    ///     <para>Initializes the frame scheduling timer and the shared composition host, creating every callback delegate once to keep the per-frame hot path free of closure allocations.</para>
    /// </summary>
    public VideoView()
    {
        _renderTickHandler     = OnRenderTick;
        _scalingChangedHandler = OnScalingChanged;
        _shared                = new SharedCompositionHost(this);

        _renderTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = RenderInterval };
        _renderTimer.Tick += _renderTickHandler;
    }

    /// <summary>
    ///     <para>获取或设置绑定的视频渲染引擎实例；变更或置空时先分离已附着的共享合成目标。</para>
    ///     <para>Gets or sets the bound video rendering engine instance; any change or reset detaches the attached shared composition target first.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         变更引擎不会自动分离旧引擎的直出表面，调用方仍需按原有顺序显式调用 <see cref="IVideoRenderEngine.DetachSurface" />。
    ///         共享目标的分离可能异步收尾，排空确认前不会附着共享或直出目标。
    ///     </para>
    ///     <para>
    ///         Changing the engine does not detach the previous engine's direct surface; callers still call
    ///         <see cref="IVideoRenderEngine.DetachSurface" /> explicitly. Shared detachment may finish asynchronously,
    ///         and presentation stays detached until that drain is confirmed.
    ///     </para>
    /// </remarks>
    public IVideoRenderEngine? Engine
    {
        get => _engine;
        set
        {
            if (_processExitDrain is not null ||
                ReferenceEquals(_engine, value) ||
                (_shuttingDown && value is not null)) return;

            Task drain = DetachComposition();
            ResetNegotiation();
            ResetAllocationStatistics();
            _surfaceAttached   = false;
            _surfaceHwnd       = nint.Zero;
            _pixelWidth        = 0;
            _pixelHeight       = 0;
            _sharedPixelWidth  = 0;
            _sharedPixelHeight = 0;
            _engine            = value;

            if (value is null) return;

            _scheduleFailed = false;
            if (_inVisualTree && !_renderPaused) _renderTimer.Start();

            if (_directDetachDrain is { IsCompletedSuccessfully: true }) _directDetachDrain = null;
            if (_presentationMode == VideoPresentationMode.DirectSwapchain && _directHost is null)
                _ = ReattachDirectAfterDrainAsync(value, drain);
        }
    }

    /// <summary>
    ///     <para>在 UI 线程分离呈现目标并解除引擎绑定，返回可等待的排空任务。</para>
    ///     <para>Detaches the presentation targets and unbinds the engine on the UI thread, returning a task for the drain.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         由应用持有引擎时，须在 <see cref="Window.Closing" /> 中等待任务成功后才能释放引擎。
    ///         等待期间保持窗口与 UI 调度可用。任务失败时，应用仍持有引擎，未确认可安全释放的资源保留原有归属。
    ///     </para>
    ///     <para>
    ///         When the application owns the engine, await successful completion in <see cref="Window.Closing" /> before disposing it.
    ///         Keep the window and UI dispatcher available while awaiting. On failure, the application retains ownership of the engine,
    ///         and resources whose safe release could not be confirmed stay with their current owners.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     <para>当前分离任务。重新绑定前重复调用返回同一个任务。</para>
    ///     <para>The current detach task. Repeated calls before rebinding return the same task.</para>
    /// </returns>
    public Task DetachEngineAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_processExitDrain is { } abandoned) return abandoned;

        DetachEngineSurface(unbindEngine: true);
        Task sharedDrain = DetachComposition();
        return JoinAndroidCleanup(_directDetachDrain ?? sharedDrain);
    }

    /// <summary>
    ///     <para>获取或设置呈现模式；默认合成，直出仅在受支持的宿主显式启用。切换幂等，相同模式或切换进行中的重入请求直接忽略。</para>
    ///     <para>Gets or sets the presentation mode, defaulting to composition with direct presentation opt-in on supported hosts. Switching is idempotent, and requests for the same mode or re-entrant requests during a switch are ignored.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         必须在 UI 线程设置。切换模式会分离旧目标，排空成功后再启用新路径。合成失败不会自动切换到直出。
    ///     </para>
    ///     <para>
    ///         Set on the UI thread. Switching detaches the old target and waits for a successful drain. Composition failures never switch to direct mode.
    ///     </para>
    /// </remarks>
    public VideoPresentationMode PresentationMode
    {
        get => _presentationMode;
        set
        {
            if (value == _presentationMode || _switchingMode || _shuttingDown) return;
            if (value is not (VideoPresentationMode.DirectSwapchain or VideoPresentationMode.SharedComposition)) return;

            _switchingMode = true;
            try
            {
                SwitchPresentationMode(value);
            }
            catch (Exception exception)
            {
                // 模式切换属于 UI 交互路径：失败只记录，不向宿主抛出，也不自动回退。
                _lastError = exception.GetType().Name + ": " + exception.Message;
                Debug.WriteLine($"[VideoView] 切换呈现模式失败: {_lastError}");
            }
            finally
            {
                _switchingMode = false;
            }
        }
    }

    /// <summary>
    ///     <para>获取共享纹理或回读位图是否已附着。</para>
    ///     <para>Gets whether a shared texture or readback bitmap is attached.</para>
    /// </summary>
    internal bool IsCompositionAttached => _android?.Size is not null || _shared.IsAttached || _bitmap is not null;

    /// <summary>
    ///     <para>获取直出交换链当前附着的 Win32 子窗口句柄，未附着时为零。</para>
    ///     <para>Gets the Win32 child window handle attached to the direct swapchain, or zero when detached.</para>
    /// </summary>
    internal nint DirectSurfaceHwnd => _surfaceHwnd;

    /// <summary>
    ///     <para>获取最近一次共享合成或帧调度失败的可读描述；没有失败时为 <see langword="null" />。</para>
    ///     <para>Gets a readable description of the latest shared composition or frame scheduling failure, or <see langword="null" /> when none occurred.</para>
    /// </summary>
    internal string? LastPresentationError => _directDetachDrain?.Exception?.GetBaseException().Message ??
                                              CompositionDrain.Exception?.GetBaseException().Message ??
                                              (CompositionDrain.IsCanceled ? "合成目标排空已取消。" : null) ??
                                              _lastError ?? (_fallbackReason is null ? _shared.LastError : null);

    /// <summary>
    ///     <para>获取已成功交付给合成器的共享帧数量。</para>
    ///     <para>Gets the number of shared frames successfully delivered to the compositor.</para>
    /// </summary>
    internal long SharedFramesDelivered => _shared.FramesDelivered + _androidDelivered;

    /// <summary>
    ///     <para>获取共享提交路径累计分配的字节数，包含 <c>UpdateWithKeyedMutexAsync</c> 与其延续注册；仅用于诊断，不参与零分配考核。</para>
    ///     <para>Gets the cumulative bytes allocated by the shared submission path, including <c>UpdateWithKeyedMutexAsync</c> and continuation registration; diagnostics only and never part of the zero-allocation budget.</para>
    /// </summary>
    internal long SharedUpdateAllocations => _shared.UpdateAllocations;

    /// <summary>
    ///     <para>获取当前已导入合成器的共享纹理槽位数量。</para>
    ///     <para>Gets the number of shared texture slots currently imported into the compositor.</para>
    /// </summary>
    internal int SharedSlotCount => _android?.Size is not null ? AndroidCompositionHost.Count : _shared.SlotCount;

    /// <summary>
    ///     <para>设置当前激活的外部 mpv <c>.hook</c> 着色器列表；传空集合表示清除。</para>
    ///     <para>Sets the active external mpv <c>.hook</c> shaders; an empty collection clears them.</para>
    /// </summary>
    /// <param name="shaders">
    ///     <para>按加载顺序排列的着色器模型；控件只把引用转发给已绑定的引擎，不解析文件也不保留列表。</para>
    ///     <para>Shader models in load order; the control only forwards the references to the bound engine without parsing files or retaining the list.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         引擎尚未绑定时调用会被忽略而不缓存，因为沙盒总是在设置引擎之后才加载脚本；
    ///         需要更早下发的外部调用方应自行在绑定 <see cref="Engine" /> 后重新调用。
    ///     </para>
    ///     <para>
    ///         Calls are ignored rather than cached while no engine is bound, because the sandbox always assigns the engine before
    ///         loading shaders; external callers that need to apply shaders earlier must call again after assigning <see cref="Engine" />.
    ///     </para>
    /// </remarks>
    public void SetHookShaders(IReadOnlyList<MpvHookShader> shaders)
    {
        Engine?.SetHookShaders(shaders);
    }

    /// <summary>
    ///     <para>获取或设置渲染节拍钩子。钩子在现有的 16 ms 帧调度节拍内被调用；未设置时控件的调度与呈现行为不变。</para>
    ///     <para>Gets or sets the render tick hook. The hook is called within the existing 16 ms frame scheduling cadence; scheduling and presentation stay unchanged while it is unset.</para>
    /// </summary>
    /// <remarks>
    ///     <para>在 UI 线程更换钩子时结束旧帧跟踪。</para>
    ///     <para>Replacing the hook on the UI thread ends tracking of the previous frame.</para>
    /// </remarks>
    internal IVideoFrameTick? FrameTick
    {
        get => _frameTick;
        set
        {
            if (ReferenceEquals(value, _frameTick)) return;
            FailFrame("帧调度钩子已更换。");
            _compositionFrame = ReadbackPending ? CompositionFrame.DiscardReadback : CompositionFrame.None;
            _frameTick = value;
        }
    }

    /// <summary>
    ///     <para>供共享路径在注册消费前绑定当前帧。</para>
    ///     <para>Identifies the current frame before shared consumption is registered.</para>
    /// </summary>
    internal VideoFrameStamp? PendingFrame => _pendingFrame;

    /// <summary>
    ///     <para>只在没有在途帧时取帧，忙时重试原帧。</para>
    ///     <para>Requests a frame only when idle and retries the same frame when busy.</para>
    /// </summary>
    internal bool PrepareFrame()
    {
        if (_frameTick is null) return true;
        if (_sharedDelivery is not null) return false;
        if (_pendingFrame.HasValue) return true;
        if (!_frameTick.BeforeRender(out VideoFrameStamp stamp)) return false;
        // 暂存的新帧可能被拒绝，届时引擎仍保留上一帧。
        _compositionFrameBeforePending = _compositionFrame;
        _compositionFrame = CompositionFrame.None;
        _pendingFrame = stamp;
        return true;
    }

    /// <summary>
    ///     <para>通知当前帧已提交。</para>
    ///     <para>Reports submission of the current frame.</para>
    /// </summary>
    private void SubmitFrame(VideoPresentationPath path)
    {
        if (_pendingFrame is { } stamp) _frameTick?.OnSubmitted(stamp, path);
    }

    /// <summary>
    ///     <para>交付前清除跟踪状态，避免重复通知。</para>
    ///     <para>Clears tracking before reporting delivery to prevent duplicate notifications.</para>
    /// </summary>
    private void DeliverFrame(VideoPresentationPath path)
    {
        if (_pendingFrame is not { } stamp) return;
        _pendingFrame = null;
        _sharedDelivery = null;
        _frameTick?.OnDelivered(stamp, path);
    }

    /// <summary>
    ///     <para>终止当前帧并忽略其后续消费结果。</para>
    ///     <para>Ends the current frame and ignores any later consumption result.</para>
    /// </summary>
    internal void FailFrame(string reason)
    {
        if (_pendingFrame is not { } stamp) return;
        _pendingFrame = null;
        _sharedDelivery = null;
        _frameTick?.OnFailed(stamp, reason);
    }

    /// <summary>
    ///     <para>结束被引擎拒绝的源帧跟踪，允许下一拍取新帧。</para>
    ///     <para>Stops tracking a source frame rejected by the engine so the next tick can request new input.</para>
    /// </summary>
    internal void RejectSourceFrame(string reason)
    {
        if (_pendingFrame is not { } stamp) return;
        _pendingFrame = null;
        _compositionFrame = _compositionFrameBeforePending;
        _frameTick?.OnRejected(stamp, reason);
    }

    /// <summary>
    ///     <para>获取最近一帧渲染调用在当前线程分配的字节数；直出模式统计 <see cref="IVideoRenderEngine.RenderFrame" />，共享模式统计 <see cref="ISharedTextureRenderEngine.RenderSharedFrame" />。</para>
    ///     <para>Gets the number of bytes allocated on the current thread by the most recent render call; the direct mode measures <see cref="IVideoRenderEngine.RenderFrame" /> while the shared mode measures <see cref="ISharedTextureRenderEngine.RenderSharedFrame" />.</para>
    /// </summary>
    internal long AllocatedBytesLastFrame { get; private set; }

    /// <summary>
    ///     <para>获取最近一次预热结束以来、尺寸稳定期间观测到的单帧最大分配字节数；附着或重建呈现目标的帧不计入统计。</para>
    ///     <para>Gets the maximum per-frame allocation in bytes observed since the latest warm-up completed while the target size stayed stable; frames that attach or rebuild the presentation target are excluded.</para>
    /// </summary>
    internal long MaxAllocatedBytesSteadyState { get; private set; }

    /// <summary>
    ///     <para>获取预热完成后已参与分配统计的热路径帧数。</para>
    ///     <para>Gets the number of hot-path frames sampled for allocation statistics after warm-up completed.</para>
    /// </summary>
    internal int SteadyStateFrames { get; private set; }

    /// <summary>
    ///     <para>获取当前实例配置的渲染定时器间隔（默认 16 ms）。</para>
    ///     <para>Gets the configured render timer interval for this instance (defaults to 16 ms).</para>
    /// </summary>
    internal TimeSpan RenderIntervalSetting => _renderTimer.Interval;

    /// <summary>
    ///     <para>在 UI 线程调整当前实例的内部帧调度定时器间隔；不新建定时器、不修改优先级、不影响其他实例。</para>
    ///     <para>Sets the internal render timer interval for this instance on the UI thread without creating another timer, changing priority or affecting other instances.</para>
    /// </summary>
    internal void SetRenderInterval(TimeSpan interval)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "Render interval must be positive.");
        _renderTimer.Interval = interval;
        ResetRenderTimerGapBaseline();
    }

    /// <summary>
    ///     <para>消耗最近一次自动定时器回调的原始间隔（毫秒）；尚无新间隔或手动单步渲染时返回假。</para>
    ///     <para>Consumes the latest raw automatic timer callback interval in milliseconds, returning false when unavailable or after manual single-frame rendering.</para>
    /// </summary>
    internal bool TryConsumeRenderTimerGapMs(out double gapMs)
    {
        long ticks = _lastRenderTimerGapTicks;
        if (ticks < 0)
        {
            gapMs = double.NaN;
            return false;
        }
        _lastRenderTimerGapTicks = -1;
        gapMs = ticks * 1000.0 / Stopwatch.Frequency;
        return true;
    }

    /// <summary>
    ///     <para>重置底层渲染定时器原始间隔的采样基准。</para>
    ///     <para>Resets the raw render timer interval sampling baseline.</para>
    /// </summary>
    private void ResetRenderTimerGapBaseline()
    {
        _lastRenderTimerTimestamp = 0;
        _lastRenderTimerGapTicks = -1;
    }

    /// <summary>
    ///     <para>暂停或恢复内部帧调度定时器，供沙盒自动化自检在单步呈现期间冻结后台帧推进。</para>
    ///     <para>Pauses or resumes the internal frame scheduling timer so sandbox self-tests can freeze background frame advancement during single-step presentation.</para>
    /// </summary>
    /// <param name="paused">
    ///     <para>为 <see langword="true" /> 时停止自动帧调度，为 <see langword="false" /> 且控件仍在可视树内时恢复调度。</para>
    ///     <para><see langword="true" /> stops automatic frame scheduling; <see langword="false" /> resumes scheduling when the control is attached to the visual tree.</para>
    /// </param>
    internal void SetRenderPaused(bool paused)
    {
        _renderPaused = paused;
        ResetRenderTimerGapBaseline();
        if (paused)
        {
            _renderTimer.Stop();
        }
        else if (_inVisualTree && !_scheduleFailed && !_shuttingDown)
        {
            _renderTimer.Start();
        }
    }

    /// <summary>
    ///     <para>在 UI 线程同步推进并呈现单帧，供自动化自检配合 <see cref="SetRenderPaused" /> 精确控制奇偶帧提交；共享模式下同样走一次共享节拍。</para>
    ///     <para>Advances and presents a single frame synchronously on the UI thread, paired with <see cref="SetRenderPaused" /> for deterministic odd/even frame verification in self-tests; the shared mode runs one shared cadence as well.</para>
    /// </summary>
    internal void RenderSingleFrame() => OnRenderTick(null, EventArgs.Empty);

    /// <summary>
    ///     <para>进入可视树后订阅 DPI 变化并启动帧调度定时器。</para>
    ///     <para>Subscribes to DPI changes and starts the frame scheduling timer after entering the visual tree.</para>
    /// </summary>
    /// <param name="e">
    ///     <para>可视树附加事件参数。</para>
    ///     <para>Visual tree attachment event arguments.</para>
    /// </param>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_shuttingDown) return;

        _inVisualTree   = true;
        _scheduleFailed = false;
        _lastError      = null;
        ResetRenderTimerGapBaseline();
        EnsureTopLevel();

        if (_presentationMode == VideoPresentationMode.DirectSwapchain && _directHost is null)
            _ = ReattachDirectAfterDrainAsync(_engine, DetachComposition());

        if (!_renderPaused && !_shuttingDown) _renderTimer.Start();
    }

    /// <summary>
    ///     <para>离开可视树时停止帧调度，分离直出表面并启动共享排空，随后取消 DPI 订阅。</para>
    ///     <para>Stops scheduling, detaches the direct surface, begins draining the shared target, and unsubscribes from DPI changes.</para>
    /// </summary>
    /// <param name="e">
    ///     <para>可视树分离事件参数。</para>
    ///     <para>Visual tree detachment event arguments.</para>
    /// </param>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _inVisualTree = false;
        _renderTimer.Stop();
        ResetRenderTimerGapBaseline();
        if (_processExitDrain is null)
        {
            DetachEngineSurface();
            _ = DetachComposition();
            ResetNegotiation();
        }

        _sharedPixelWidth  = 0;
        _sharedPixelHeight = 0;

        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged -= _scalingChangedHandler;
            _topLevel                  = null;
        }

        _frameTick?.OnTickSkipped(VideoTickSkipReason.NotAttached);
        base.OnDetachedFromVisualTree(e);
    }

    // 切换呈现模式；调用方已经通过 _switchingMode 阻止重入。
    private void SwitchPresentationMode(VideoPresentationMode mode)
    {
        _presentationMode = mode;

        ResetAllocationStatistics();
        ResetNegotiation();
        _scheduleFailed = false;
        if (_inVisualTree && !_renderPaused) _renderTimer.Start();

        if (mode == VideoPresentationMode.SharedComposition)
        {
            DetachEngineSurface();
            if (_directHost is { } host)
            {
                host.HandleDestroyed = null;
                Children.Remove(host);
                _directHost = null;
            }

            return;
        }

        Task drain = DetachComposition();
        if (!_inVisualTree && IsPresentationDrainConfirmed) CreateDirectHost();
        else _ = ReattachDirectAfterDrainAsync(_engine, drain);
    }

    /// <summary>
    ///     <para>仅在明确请求且支持直出的平台创建原生宿主。</para>
    ///     <para>Creates the native host only on an explicit request on a supported platform.</para>
    /// </summary>
    private void CreateDirectHost()
    {
        if (!OperatingSystem.IsWindows())
        {
            _lastError = "当前平台未提供直出宿主。";
            return;
        }

        _directHost = new DirectSwapchainHost { HandleDestroyed = OnDirectHandleDestroyed };
        Children.Add(_directHost);
    }

    /// <summary>
    ///     <para>排空后仅处理仍属于当前绑定的直出请求。</para>
    ///     <para>After draining, honors only a direct request that still belongs to this binding.</para>
    /// </summary>
    private async Task ReattachDirectAfterDrainAsync(IVideoRenderEngine? engine, Task drain)
    {
        try
        {
            await drain.ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_shuttingDown ||
                    _presentationMode != VideoPresentationMode.DirectSwapchain ||
                    !ReferenceEquals(_engine, engine) ||
                    !ReferenceEquals(CompositionDrain, drain) ||
                    !IsPresentationDrainConfirmed ||
                    _directHost is not null) return;

                CreateDirectHost();
            }, DispatcherPriority.Background);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[VideoView] 合成排空或重挂直出失败: {exception.Message}");
        }
    }

    // 原生子窗口销毁后句柄不再有效：图形后端持有的表面必须先分离，尺寸缓存也要失效。
    private void OnDirectHandleDestroyed()
    {
        if (_processExitDrain is null) DetachEngineSurface();
    }

    // 帧热路径：除错误分支外不得产生托管分配；计时器与委托均已提前创建。
    // 渲染节拍钩子只在已设置时被调用；未设置时各分支的判断顺序与返回时机不变。
    private void OnRenderTick(object? sender, EventArgs e)
    {
        // 仅记录自动定时器回调的原始间隔；手动 RenderSingleFrame() 传入 sender=null 不计入。
        if (ReferenceEquals(sender, _renderTimer))
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastRenderTimerTimestamp != 0)
                _lastRenderTimerGapTicks = now - _lastRenderTimerTimestamp;
            _lastRenderTimerTimestamp = now;
        }

        if (!_inVisualTree || _scheduleFailed || _shuttingDown || !IsPresentationDrainConfirmed)
        {
            if (_frameTick is { } tick) tick.OnTickSkipped(GetTickSkipReason());
            return;
        }

        IVideoRenderEngine? engine = _engine;
        if (engine is null || !engine.IsInitialized)
        {
            if (_frameTick is { } tick) tick.OnTickSkipped(VideoTickSkipReason.NoEngine);
            return;
        }

        TopLevel? topLevel = EnsureTopLevel();
        if (topLevel is null || !topLevel.IsVisible || !IsEffectivelyVisible)
        {
            if (_frameTick is { } tick) tick.OnTickSkipped(VideoTickSkipReason.NotVisible);
            return;
        }
        if (topLevel is Window { WindowState: WindowState.Minimized })
        {
            ResetRenderTimerGapBaseline();
            if (_frameTick is { } tick) tick.OnTickSkipped(VideoTickSkipReason.Minimized);
            return;
        }

        double scaling = topLevel.RenderScaling;
        int width      = (int)Math.Round(Bounds.Width * scaling);
        int height     = (int)Math.Round(Bounds.Height * scaling);
        if (width <= 0 || height <= 0)
        {
            if (_frameTick is { } tick) tick.OnTickSkipped(VideoTickSkipReason.NoSize);
            return;
        }

        if (_presentationMode == VideoPresentationMode.SharedComposition)
            OnSharedTick(engine, width, height);
        else
            OnDirectTick(engine, width, height);
    }

    // 与节拍入口首个早退条件的短路顺序一致：取第一个成立的分支作为跳过原因，排空未确认排在最后。
    private VideoTickSkipReason GetTickSkipReason()
    {
        if (!_inVisualTree) return VideoTickSkipReason.NotAttached;
        if (_scheduleFailed) return VideoTickSkipReason.SchedulingFailed;
        if (_shuttingDown) return VideoTickSkipReason.ShuttingDown;
        return VideoTickSkipReason.DrainUnconfirmed;
    }

    private void OnDirectTick(IVideoRenderEngine engine, int width, int height)
    {
        if (_directHost is not { HasHandle: true }) return;
        if (!TrySyncSurfaceSize(engine, width, height, out bool surfaceChanged)) return;
        if (surfaceChanged) ResetAllocationStatistics();
        if (_directRetrySkips > 0)
        {
            _directRetrySkips--;
            return;
        }

        if (!PrepareFrame()) return;

        // Attach 或 Resize 后的首帧在 RenderFrame 内重建 Swapchain、纹理池与 Framebuffer，其分配不属于热路径：
        // 该帧不测量，渲染后重新进入预热，避免重建分配的峰值永久粘住 max。
        var submission = engine as IDirectFrameSubmission;
        long presentedBefore = submission?.PresentedFrameCount ?? 0;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            engine.RenderFrame();
        }
        catch (Exception exception) when (exception is FrameRejectedException ||
                                          (submission is null && exception is NotSupportedException or ArgumentException))
        {
            if (exception is FrameRejectedException) RejectSourceFrame(exception.Message);
            else FailFrame(exception.Message);
            // 内置引擎隔离坏帧并静默等待。外部引擎按公开契约重试，首次拒帧的下一拍仍可立即恢复。
            ResetAllocationStatistics();
            if (submission is null)
            {
                _directRetrySkips = _directRetryDelay;
                _directRetryDelay = Math.Min(MaxDirectRetrySkips, _directRetryDelay * 2 + 1);
            }
            return;
        }
        catch (Exception exception)
        {
            FailScheduling(exception);
            return;
        }

        _directRetryDelay = 0;
        if (submission is null)
        {
            FailFrame("直出引擎不提供呈现计数。");
            return;
        }
        if (submission.PresentedFrameCount <= presentedBefore) return;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        SubmitFrame(VideoPresentationPath.DirectSwapchain);
        DeliverFrame(VideoPresentationPath.DirectSwapchain);
        if (surfaceChanged) return;
        AllocatedBytesLastFrame = allocated;
        RecordSteadyStateSample(AllocatedBytesLastFrame);
    }

    private void RecordSteadyStateSample(long allocated)
    {
        if (_warmupFrames < WarmupFrameCount)
        {
            _warmupFrames++;
            return;
        }

        SteadyStateFrames++;
        if (allocated > MaxAllocatedBytesSteadyState)
        {
            MaxAllocatedBytesSteadyState = allocated;
        }
    }

    // 尺寸同步只在实际像素尺寸变化时触发 AttachSurface/Resize；surfaceChanged 表示本 tick 已请求表面建立或重建。
    // 原生窗口句柄变化必然意味着旧表面已失效，即使物理尺寸相同也必须重新附着。
    private bool TrySyncSurfaceSize(IVideoRenderEngine engine, int width, int height, out bool surfaceChanged)
    {
        surfaceChanged = false;
        if (_directHost is null) return false;

        if (_surfaceAttached && _surfaceHwnd == _directHost.Hwnd && width == _pixelWidth && height == _pixelHeight) return true;

        nint hwnd = _directHost.Hwnd;
        if (hwnd == nint.Zero) return false;

        try
        {
            if (!_surfaceAttached || _surfaceHwnd != hwnd)
            {
                engine.AttachSurface(NativeSurfaceHandle.FromWin32(hwnd, _directHost.HInstance), width, height);
                _directRetrySkips = 0;
                _directRetryDelay = 0;
                _surfaceAttached = true;
                _surfaceHwnd     = hwnd;
                _generation++;
            }
            else
            {
                engine.Resize(width, height);
            }

            _pixelWidth    = width;
            _pixelHeight   = height;
            surfaceChanged = true;
            return true;
        }
        catch (Exception exception)
        {
            FailScheduling(exception);
            return false;
        }
    }

    // 缓存 TopLevel 并只订阅一次 ScalingChanged；已在缓存时不会重复查找视觉树。
    private TopLevel? EnsureTopLevel()
    {
        TopLevel? topLevel = _topLevel ?? TopLevel.GetTopLevel(this);
        if (topLevel is null) return null;

        if (!ReferenceEquals(topLevel, _topLevel))
        {
            if (_topLevel is not null)
            {
                _topLevel.ScalingChanged -= _scalingChangedHandler;
            }

            _topLevel                = topLevel;
            topLevel.ScalingChanged += _scalingChangedHandler;
        }

        return topLevel;
    }

    // DPI 变化后强制下一次 tick 重新提交尺寸：即使逻辑 Bounds 尚未刷新，物理像素映射也已改变。
    private void OnScalingChanged(object? sender, EventArgs e)
    {
        _pixelWidth  = 0;
        _pixelHeight = 0;
    }

    // 两种目标互斥，任何未确认的分离都阻止后续呈现。
    private bool IsPresentationDrainConfirmed =>
        _directDetachDrain is not { IsCompletedSuccessfully: false } && CompositionDrain.IsCompletedSuccessfully;

    // 只分离控件实际附着过的直出表面，避免触碰仍由共享宿主管理的目标。
    private void DetachEngineSurface(bool unbindEngine = false)
    {
        IVideoRenderEngine? engine = _surfaceAttached ? _engine : null;
        if (engine is not null) FailFrame("直出表面已分离。");
        _surfaceAttached = false;
        _surfaceHwnd     = nint.Zero;
        _pixelWidth      = 0;
        _pixelHeight     = 0;

        if (engine is null)
        {
            if (unbindEngine) Engine = null;
            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _directDetachDrain = completion.Task;
        if (unbindEngine) Engine = null;

        try
        {
            engine.DetachSurface();
            if (!unbindEngine) _directDetachDrain = null;
            completion.SetResult();
        }
        catch (Exception exception)
        {
            // 原生控件销毁路径不抛异常，保留失败任务供显式分离观察。
            completion.SetException(exception);
            _ = completion.Task.Exception;
            _lastError = exception.GetType().Name + ": " + exception.Message;
            Debug.WriteLine($"[VideoView] 分离呈现表面失败: {_lastError}");
        }
    }

    /// <summary>
    ///     <para>终止呈现调度并返回引擎分离任务，供正常关窗流程等待。</para>
    ///     <para>Ends presentation scheduling and returns the engine detach task for the normal window close.</para>
    /// </summary>
    internal Task BeginShutdownDrain()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_processExitDrain is { } abandoned) return abandoned;

        _shuttingDown = true;
        SetRenderPaused(true);
        Task drain = DetachEngineAsync();
        _shared.Dispose();
        return drain;
    }

    /// <summary>
    ///     <para>终止进程时停止调度和新清理，未确认释放的资源交由进程退出回收。</para>
    ///     <para>Stops scheduling and any new teardown on process exit, leaving unconfirmed resources for process cleanup.</para>
    /// </summary>
    internal void AbandonForProcessExit()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_processExitDrain is not null) return;

        _shuttingDown = true;
        SetRenderPaused(true);
        FailFrame("呈现已停止。");
        Task sharedDrain = _shared.AbandonForProcessExit();
        if (_android is not null || _androidDrain is not null) sharedDrain = DrainAndroid();
        if (_readback is not null || _readbackDrain is not null)
            sharedDrain = _readbackDrain ?? Task.FromCanceled(new CancellationToken(canceled: true));
        _processExitDrain = JoinAndroidCleanup(_directDetachDrain ??
                            (_surfaceAttached ? Task.FromCanceled(new CancellationToken(canceled: true)) : sharedDrain));
    }

    private void FailScheduling(Exception exception)
    {
        _scheduleFailed = true;
        FailFrame(exception.Message);
        _frameTick?.OnTickSkipped(VideoTickSkipReason.SchedulingFailed);
        _renderTimer.Stop();
        _lastError = exception.GetType().Name + ": " + exception.Message;
        Debug.WriteLine($"[VideoView] 帧调度失败，已停止计时器: {_lastError}");
    }

    private void ResetAllocationStatistics()
    {
        _warmupFrames                = 0;
        SteadyStateFrames            = 0;
        MaxAllocatedBytesSteadyState = 0;
        AllocatedBytesLastFrame      = 0;
    }
}
