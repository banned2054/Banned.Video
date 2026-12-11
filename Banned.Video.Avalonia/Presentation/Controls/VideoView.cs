using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Banned.Video.Sandbox")]
[assembly: InternalsVisibleTo("Banned.Video.Tests")]

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>Avalonia 视频呈现宿主控件：把物理像素尺寸与 DPI 变化桥接到渲染引擎，并以固定节拍驱动整帧渲染；可在直出交换链与共享显存合成两种呈现模式间切换。</para>
///     <para>Avalonia video presentation host control that bridges physical pixel size and DPI changes to the render engine and drives whole-frame rendering on a fixed cadence, switching between direct swapchain and shared-memory composition presentation.</para>
/// </summary>
/// <remarks>
///     <para>
///         直出模式下控件内含一个原生子窗口宿主，控件拥有窗口句柄、引擎拥有图形 API 对象；离开可视树或销毁原生控件时先分离呈现表面。
///         共享模式下原生子窗口整体移出视觉树，渲染结果经共享纹理导入合成器视觉层，因此不再创建任何 HWND。
///         帧回调在 UI 线程执行，除诊断统计外不产生每帧托管分配。
///     </para>
///     <para>
///         In direct mode the control hosts a native child window: the control owns the window handle while the engine owns graphics API
///         objects, and the presentation surface is detached before leaving the visual tree or destroying the native control. In shared
///         mode the native child window is removed from the visual tree entirely and rendered output reaches the compositor visual layer
///         through shared textures, so no HWND exists. Frame callbacks run on the UI thread without per-frame managed allocations apart
///         from diagnostics counters.
///     </para>
/// </remarks>
public sealed class VideoView : Panel
{
    // 预热帧数：跳过首帧管道建立、着色器与交换链首次提交造成的瞬时分配。
    private const int WarmupFrameCount = 120;

    // 合成附着失败后的重试间隔（以渲染节拍计），避免失败时每帧重复探测。
    private const int SharedAttachRetryInterval = 60;

    private static readonly TimeSpan RenderInterval = TimeSpan.FromMilliseconds(16);

    private readonly DispatcherTimer _renderTimer;
    private readonly EventHandler _renderTickHandler;
    private readonly EventHandler _scalingChangedHandler;
    private readonly DirectSwapchainHost _directHost;

    private readonly SharedCompositionHost _shared;

    private Task? _directDetachDrain;
    private Task? _processExitDrain;
    private IVideoRenderEngine? _engine;
    private TopLevel? _topLevel;
    private VideoPresentationMode _presentationMode = VideoPresentationMode.DirectSwapchain;
    private int _pixelWidth;
    private int _pixelHeight;
    private int _sharedPixelWidth;
    private int _sharedPixelHeight;
    private int _warmupFrames;
    private int _sharedAttachSkips;
    private nint _surfaceHwnd;
    private bool _surfaceAttached;
    private bool _inVisualTree;
    private bool _renderPaused;
    private bool _scheduleFailed;
    private bool _switchingMode;

    private bool _shuttingDown;
    private string? _lastError;

    /// <summary>
    ///     <para>初始化帧调度定时器、直出原生子窗口宿主与共享合成宿主，并一次性创建所有回调委托，避免帧热路径产生闭包分配。</para>
    ///     <para>Initializes the frame scheduling timer, the direct native child window host, and the shared composition host, creating every callback delegate once to keep the per-frame hot path free of closure allocations.</para>
    /// </summary>
    public VideoView()
    {
        _renderTickHandler     = OnRenderTick;
        _scalingChangedHandler = OnScalingChanged;
        _shared                = new SharedCompositionHost(this);
        _directHost            = new DirectSwapchainHost { HandleDestroyed = OnDirectHandleDestroyed };

        Children.Add(_directHost);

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

            Task drain = _shared.Detach();
            _surfaceAttached   = false;
            _surfaceHwnd       = nint.Zero;
            _pixelWidth        = 0;
            _pixelHeight       = 0;
            _sharedPixelWidth  = 0;
            _sharedPixelHeight = 0;
            _sharedAttachSkips = 0;
            _engine            = value;

            if (value is null)
            {
                _shared.ResetInterop();
                return;
            }

            if (_directDetachDrain is { IsCompletedSuccessfully: true }) _directDetachDrain = null;
            if (_presentationMode == VideoPresentationMode.DirectSwapchain && !Children.Contains(_directHost))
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
        Task sharedDrain = _shared.Detach();
        return _directDetachDrain ?? sharedDrain;
    }

    /// <summary>
    ///     <para>获取或设置呈现模式；默认直出交换链。切换幂等，相同模式或切换进行中的重入请求直接忽略。</para>
    ///     <para>Gets or sets the presentation mode, defaulting to the direct swapchain. Switching is idempotent, and requests for the same mode or re-entrant requests during a switch are ignored.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         必须在 UI 线程设置。切到共享合成时立即移出原生子窗口并分离直出表面；切回直出时重新挂载原生子窗口，
    ///         等待一次 Background 优先级回调以避开 <see cref="NativeControlHost" /> 的排队销毁。附着失败只记录状态，不抛异常也不自动回退。
    ///     </para>
    ///     <para>
    ///         Must be set on the UI thread. Switching to shared composition immediately removes the native child window and detaches the
    ///         direct surface; switching back re-adds the native child window after one Background-priority callback so
    ///         <see cref="NativeControlHost" />'s queued destruction has run. Attach failures only record state and never throw or auto-revert.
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
    ///     <para>获取共享合成视觉层当前是否已成功挂载。</para>
    ///     <para>Gets whether the shared composition visual layer is currently attached.</para>
    /// </summary>
    internal bool IsCompositionAttached => _shared.IsAttached;

    /// <summary>
    ///     <para>获取直出交换链当前附着的 Win32 子窗口句柄，未附着时为零。</para>
    ///     <para>Gets the Win32 child window handle attached to the direct swapchain, or zero when detached.</para>
    /// </summary>
    internal nint DirectSurfaceHwnd => _surfaceHwnd;

    /// <summary>
    ///     <para>获取最近一次共享合成或帧调度失败的可读描述；没有失败时为 <see langword="null" />。</para>
    ///     <para>Gets a readable description of the latest shared composition or frame scheduling failure, or <see langword="null" /> when none occurred.</para>
    /// </summary>
    internal string? LastPresentationError => string.IsNullOrEmpty(_shared.LastError) ? _lastError : _shared.LastError;

    /// <summary>
    ///     <para>获取最近一次帧调度失败的原因；仅在调度停止时非空。</para>
    ///     <para>Gets the reason of the latest frame scheduling failure; only non-null while scheduling is stopped.</para>
    /// </summary>
    internal string? SchedulingError => _lastError;

    /// <summary>
    ///     <para>获取最近一次共享合成附着失败的原因分类。</para>
    ///     <para>Gets the reason classification of the latest shared composition attach failure.</para>
    /// </summary>
    internal SharedCompositionFailureKind CompositionFailure => _shared.Failure;

    /// <summary>
    ///     <para>获取已成功交付给合成器的共享帧数量。</para>
    ///     <para>Gets the number of shared frames successfully delivered to the compositor.</para>
    /// </summary>
    internal long SharedFramesDelivered => _shared.FramesDelivered;

    /// <summary>
    ///     <para>获取共享提交路径累计分配的字节数，包含 <c>UpdateWithKeyedMutexAsync</c> 与其延续注册；仅用于诊断，不参与零分配考核。</para>
    ///     <para>Gets the cumulative bytes allocated by the shared submission path, including <c>UpdateWithKeyedMutexAsync</c> and continuation registration; diagnostics only and never part of the zero-allocation budget.</para>
    /// </summary>
    internal long SharedUpdateAllocations => _shared.UpdateAllocations;

    /// <summary>
    ///     <para>获取当前绑定的引擎以共享纹理能力接口呈现的视图；引擎不支持该能力时为 <see langword="null" />。</para>
    ///     <para>Gets the bound engine seen through the shared texture capability interface, or <see langword="null" /> when it does not implement that capability.</para>
    /// </summary>
    internal ISharedTextureRenderEngine? SharedEngine => _engine as ISharedTextureRenderEngine;

    /// <summary>
    ///     <para>获取当前已导入合成器的共享纹理槽位数量。</para>
    ///     <para>Gets the number of shared texture slots currently imported into the compositor.</para>
    /// </summary>
    internal int SharedSlotCount => _shared.SlotCount;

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
    ///     <para>进入可视树后订阅 DPI 变化并启动帧调度定时器；共享模式下额外排队一次附着尝试，确保 <c>Compositor</c> 已可用。</para>
    ///     <para>Subscribes to DPI changes and starts the frame scheduling timer after entering the visual tree; in shared mode it additionally queues one attach attempt so the <c>Compositor</c> is already available.</para>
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
        EnsureTopLevel();

        if (_presentationMode == VideoPresentationMode.SharedComposition)
        {
            Dispatcher.UIThread.Post(OnAttachSharedRequested, DispatcherPriority.Background);
        }
        else if (!Children.Contains(_directHost))
        {
            _ = ReattachDirectAfterDrainAsync(_engine, _shared.Detach());
        }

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
        if (_processExitDrain is null)
        {
            DetachEngineSurface();
            _ = _shared.Detach();
            _shared.ResetInterop();
        }

        _sharedPixelWidth  = 0;
        _sharedPixelHeight = 0;

        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged -= _scalingChangedHandler;
            _topLevel                  = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    // 切换呈现模式；调用方已经通过 _switchingMode 阻止重入。
    private void SwitchPresentationMode(VideoPresentationMode mode)
    {
        _presentationMode = mode;

        // 两种模式的呈现目标不同，切换后必须重新预热，避免旧模式的重建分配粘在新模式的 max 上。
        ResetAllocationStatistics();

        if (mode == VideoPresentationMode.SharedComposition)
        {
            // 共享模式不允许任何 HWND 参与，先摘除原生子窗口再分离直出表面；销毁动作由移除操作排队完成。
            if (Children.Contains(_directHost)) Children.Remove(_directHost);
            DetachEngineSurface();

            if (!_inVisualTree || !IsPresentationDrainConfirmed) return;
            if (!TryGetTargetSize(out int width, out int height)) return;
            if (_engine is not ISharedTextureRenderEngine sharedEngine) return;

            if (_shared.TryAttach(sharedEngine, width, height))
            {
                _sharedPixelWidth  = width;
                _sharedPixelHeight = height;
            }

            return;
        }

        Task drain = _shared.Detach();
        _sharedPixelWidth  = 0;
        _sharedPixelHeight = 0;
        _sharedAttachSkips = 0;
        _ = ReattachDirectAfterDrainAsync(_engine, drain);
    }

    private async Task ReattachDirectAfterDrainAsync(IVideoRenderEngine? engine, Task drain)
    {
        try
        {
            await drain.ConfigureAwait(false);
            // 让 NativeControlHost 在 Background 队列中先完成旧子窗口的销毁。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_shuttingDown ||
                    !_inVisualTree ||
                    _presentationMode != VideoPresentationMode.DirectSwapchain ||
                    !ReferenceEquals(_engine, engine) ||
                    !ReferenceEquals(_shared.DrainAsync(), drain) ||
                    !IsPresentationDrainConfirmed ||
                    Children.Contains(_directHost))
                {
                    return;
                }

                Children.Add(_directHost);
            }, DispatcherPriority.Background);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[VideoView] 共享排空或重挂直出失败: {exception.Message}");
        }
    }

    // 附着后由 Background 回调再尝试一次，此时 ElementVisual 的 Compositor 已就绪。
    private void OnAttachSharedRequested()
    {
        if (_shuttingDown || !_inVisualTree || _presentationMode != VideoPresentationMode.SharedComposition) return;
        if (_shared.IsAttached || !IsPresentationDrainConfirmed) return;
        if (_engine is not ISharedTextureRenderEngine sharedEngine) return;
        if (!TryGetTargetSize(out int width, out int height)) return;

        if (_shared.TryAttach(sharedEngine, width, height))
        {
            _sharedPixelWidth  = width;
            _sharedPixelHeight = height;
            _sharedAttachSkips = 0;
        }
    }

    // 原生子窗口销毁后句柄不再有效：图形后端持有的表面必须先分离，尺寸缓存也要失效。
    private void OnDirectHandleDestroyed()
    {
        if (_processExitDrain is null) DetachEngineSurface();
    }

    // 帧热路径：除错误分支外不得产生托管分配；计时器与委托均已提前创建。
    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (!_inVisualTree || _scheduleFailed || _shuttingDown || !IsPresentationDrainConfirmed) return;

        IVideoRenderEngine? engine = _engine;
        if (engine is null || !engine.IsInitialized) return;

        TopLevel? topLevel = EnsureTopLevel();
        if (topLevel is null || !topLevel.IsVisible) return;
        if (topLevel is Window { WindowState: WindowState.Minimized }) return;

        double scaling = topLevel.RenderScaling;
        int width      = (int)Math.Round(Bounds.Width * scaling);
        int height     = (int)Math.Round(Bounds.Height * scaling);
        if (width <= 0 || height <= 0) return;

        if (_presentationMode == VideoPresentationMode.SharedComposition)
        {
            OnSharedTick(engine, width, height);
            return;
        }

        OnDirectTick(engine, width, height);
    }

    private void OnDirectTick(IVideoRenderEngine engine, int width, int height)
    {
        if (!_directHost.HasHandle) return;
        if (!TrySyncSurfaceSize(engine, width, height, out bool surfaceChanged)) return;

        // Attach 或 Resize 后的首帧在 RenderFrame 内重建 Swapchain、纹理池与 Framebuffer，其分配不属于热路径：
        // 该帧不测量，渲染后重新进入预热，避免重建分配的峰值永久粘住 max。
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            engine.RenderFrame();
        }
        catch (Exception exception)
        {
            FailScheduling(exception);
            return;
        }

        if (surfaceChanged)
        {
            ResetAllocationStatistics();
            return;
        }

        AllocatedBytesLastFrame = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        RecordSteadyStateSample(AllocatedBytesLastFrame);
    }

    // 共享节拍：未附着时按退避间隔重试，尺寸变化时整体重建，再把引擎产出的帧交给合成器。
    private void OnSharedTick(IVideoRenderEngine engine, int width, int height)
    {
        bool rebuilt = false;

        if (!_shared.IsAttached)
        {
            // 未附着成功属于正常重试路径；互操作仍在获取或元素视觉尚未建立时同样按正常节拍继续尝试，
            // 只有真实失败才进入长退避，避免每帧重复探测合成器能力。
            SharedCompositionFailureKind failure = _shared.Failure;
            if (failure is not (SharedCompositionFailureKind.None or SharedCompositionFailureKind.InteropUnavailable) &&
                ++_sharedAttachSkips < SharedAttachRetryInterval)
            {
                return;
            }

            _sharedAttachSkips = 0;
            if (engine is not ISharedTextureRenderEngine sharedEngine) return;
            if (!_shared.TryAttach(sharedEngine, width, height)) return;

            _sharedPixelWidth  = width;
            _sharedPixelHeight = height;
            rebuilt            = true;
        }
        else if (width != _sharedPixelWidth || height != _sharedPixelHeight)
        {
            _shared.Resize(width, height);
            if (!_shared.IsAttached) return;

            _sharedPixelWidth  = width;
            _sharedPixelHeight = height;
            rebuilt            = true;
        }

        // 只有真正交付给合成器的帧才参与采样：跳帧同样会分配 0 B，若照常计入就会把"引擎停帧"伪装成 0 B/frame 完美稳态。
        bool delivered = _shared.RenderFrame();
        long allocated = _shared.LastRenderAllocationBytes;

        if (rebuilt)
        {
            // 重建帧包含纹理环、导入对象与视觉层的建立分配，不参与热路径统计。
            ResetAllocationStatistics();
            return;
        }

        // 引擎或合成器进入停止态时结束本次附着，由下一轮的退避分支重新建立。
        if (_shared.Failure != SharedCompositionFailureKind.None)
        {
            _ = _shared.Detach();
            return;
        }

        // 导入尚未完成、槽位占满或引擎未产出共享帧时跳过本帧，不污染统计。
        if (!delivered || allocated < 0) return;

        AllocatedBytesLastFrame = allocated;
        RecordSteadyStateSample(allocated);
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

        if (_surfaceAttached && _surfaceHwnd == _directHost.Hwnd && width == _pixelWidth && height == _pixelHeight) return true;

        nint hwnd = _directHost.Hwnd;
        if (hwnd == nint.Zero) return false;

        try
        {
            if (!_surfaceAttached || _surfaceHwnd != hwnd)
            {
                engine.AttachSurface(NativeSurfaceHandle.FromWin32(hwnd, _directHost.HInstance), width, height);
                _surfaceAttached = true;
                _surfaceHwnd     = hwnd;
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

    // 读取当前目标物理像素尺寸；尚无可用的 TopLevel 或尺寸为 0 时返回 false。
    private bool TryGetTargetSize(out int width, out int height)
    {
        width  = 0;
        height = 0;

        TopLevel? topLevel = EnsureTopLevel();
        if (topLevel is null) return false;

        double scaling = topLevel.RenderScaling;
        width  = (int)Math.Round(Bounds.Width * scaling);
        height = (int)Math.Round(Bounds.Height * scaling);
        return width > 0 && height > 0;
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
        _directDetachDrain is not { IsCompletedSuccessfully: false } && _shared.DrainAsync().IsCompletedSuccessfully;

    // 只分离控件实际附着过的直出表面，避免触碰仍由共享宿主管理的目标。
    private void DetachEngineSurface(bool unbindEngine = false)
    {
        IVideoRenderEngine? engine = _surfaceAttached ? _engine : null;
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
        Task sharedDrain = _shared.AbandonForProcessExit();
        _processExitDrain = _directDetachDrain ??
                            (_surfaceAttached ? Task.FromCanceled(new CancellationToken(canceled: true)) : sharedDrain);
    }

    private void FailScheduling(Exception exception)
    {
        _scheduleFailed = true;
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
