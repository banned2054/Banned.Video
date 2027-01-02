using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Banned.Video.Avalonia.Models;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M8;
using Banned.Video.Sandbox.Services.M9;
using Banned.Video.Sandbox.Services.M9.Windows;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Services;
using System.Diagnostics;

namespace Banned.Video.Sandbox.Presentation.Views;

/// <summary>
///     <para>M9 Windows 桌面有声播放窗口：通过 <see cref="AvPlaybackSession" /> 驱动双轨播放、共享合成呈现、有界软件调度偏差统计与终态报告输出。</para>
///     <para>M9 Windows desktop playback window driving <see cref="AvPlaybackSession" />, shared composition presentation, bounded software skew tracking and terminal JSON reporting.</para>
/// </summary>
internal sealed class M9Window : Window, IVideoFrameTick
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NoProgressTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RequestedRenderInterval = TimeSpan.FromMilliseconds(8);

    private readonly M9PlaybackRun _run;
    private readonly M9PlayArguments _arguments;
    private readonly VideoView _view = new();
    private readonly VulkanRenderEngine _engine = new();
    private readonly DispatcherTimer _monitor = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly PlaybackCoreOptions _options = new() { QueueCapacity = 6, DeliveryConfirmation = PlaybackDeliveryConfirmation.Presented };
    private readonly Stopwatch _runWatch = Stopwatch.StartNew();
    private readonly Stopwatch _playingWatch = new();
    private readonly Stopwatch _progressWatch = new();
    private readonly Stopwatch _pendingWatch = new();

    private AvPlaybackSession? _session;
    private PixelRect? _selectedBounds;
    private double _selectedScale;
    private PixelRect? _actualBounds;
    private double _actualScale;
    private M8ValidationCounts? _validation;
    private M9VideoSummary? _firstVideo;
    private VideoFrameStamp? _pending;
    private bool _pendingHasTargetMediaTicks;
    private long _pendingTargetMediaTicks;
    private long? _pendingRawPts;
    private long? _lastSubmittedRawPts;
    private long _pendingSubmitTimestamp;
    private double _pendingDueToSubmitMs = double.NaN;
    private double _pendingTickGapMs = double.NaN;
    private double _pendingAudioQueryMs = double.NaN;
    private long _lastTickTimestamp;
    private long _lastLateSkippedTotal;
    private VideoPresentationPath _submittedPath;
    private VideoPresentationPath _lastPath;
    private long _nativeBaseline;
    private long _inputFileBytes;
    private long? _firstFrameRelativeTicks;
    private long? _firstPresentedAtMs;
    private long? _audioEofAtMs;
    private long? _videoEofAtMs;
    private long _lastConfirmed = -1;
    private long _submitted;
    private long _confirmed;
    private long _shared;
    private long _readbacks;
    private long _gpuRejected;
    private long _suspensions;
    private long _lastAudioConfirmed;
    private bool _effectivePlaybackStarted;
    private bool _suspended;
    private bool _stopping;
    private bool _canClose;
    private M9TerminalKind _terminal = M9TerminalKind.Faulted;
    private string? _failureStage;
    private string? _failure;

    /// <summary>
    ///     <para>构造未显示的 M9 播放窗口，保留当前输入焦点。</para>
    ///     <para>Creates a hidden M9 playback window that preserves input focus.</para>
    /// </summary>
    internal M9Window(M9PlayArguments arguments)
    {
        _arguments = arguments;
        _run = new M9PlaybackRun(arguments);
        Title = "Banned.Video · M9";
        Width = 960;
        Height = 540;
        ShowActivated = false;
        // 仅在 M9 播放窗口实例上调整渲染定时器间隔为 8 ms，不改变 VideoView 默认 16 ms 行为。
        _view.SetRenderInterval(RequestedRenderInterval);
        Content = _view;
        Opened += StartPlayback;
        Closing += OnWindowClosing;
        _monitor.Tick += (_, _) => CheckHealthAndLimits();
    }

    /// <summary>
    ///     <para>显示前完成唯一选屏与输入文件大小读取；失败时写出参数错误报告并返回假。</para>
    ///     <para>Performs unique screen selection and input size check before display, writing an argument-error report on failure.</para>
    /// </summary>
    internal bool TryPrepare()
    {
        try
        {
            _inputFileBytes = new FileInfo(_arguments.InputPath).Length;
        }
        catch (Exception error)
        {
            AbortBeforeShow("Input", error.Message);
            return false;
        }

        if (_arguments.ScreenSelector is not { } selector) return true;
        if (SelfTestScreens.TrySelectScreen(Screens, selector, out var screen, out string failure))
        {
            PixelRect area = screen.WorkingArea;
            if (area.Width > 0 && area.Height > 0 && screen.Scaling > 0 && double.IsFinite(screen.Scaling))
            {
                _selectedBounds = screen.Bounds;
                _selectedScale = screen.Scaling;
                Width = Math.Min(Width, area.Width / screen.Scaling);
                Height = Math.Min(Height, area.Height / screen.Scaling);
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = area.CenterRect(new PixelRect(PixelSize.FromSize(new Size(Width, Height), screen.Scaling))).Position;
                return true;
            }
            failure = "Invalid screen working area or scale.";
        }

        AbortBeforeShow("ScreenSelection", failure);
        return false;
    }

    /// <summary>
    ///     <para>窗口显示前失败时清理引擎并写出退出码 2 的报告。</para>
    ///     <para>Disposes the engine and writes an exit-code-2 report when preparation fails before display.</para>
    /// </summary>
    private void AbortBeforeShow(string stage, string message)
    {
        _terminal = M9TerminalKind.Faulted;
        _failureStage = stage;
        _failure = message;
        _runWatch.Stop();
        _engine.Dispose();
        WriteReport(M9PlaybackRun.ArgumentsRejectedExitCode, workersExited: true);
    }

    /// <summary>
    ///     <para>窗口打开后初始化渲染引擎、共享合成宿主与双轨播放会话。</para>
    ///     <para>Initializes the render engine, shared composition host and dual-track session on window open.</para>
    /// </summary>
    private void StartPlayback(object? sender, EventArgs e)
    {
        if (_stopping) return;
        try
        {
            PositionChanged += OnScreenChanged;
            ScalingChanged += OnScreenChanged;
            UpdateSuspension();
            if (!CheckScreen()) return;
            _engine.Initialize();
            _view.PresentationMode = VideoPresentationMode.SharedComposition;
            _view.ForceCompatibility = _arguments.ForceReadback;
            _view.FrameTick = this;
            _view.Engine = _engine;
            _nativeBaseline = MediaNativeObjectTracker.LiveCount;
            var clock = new SystemPlaybackClock();
            _session = AvPlaybackSession.Create(
                _arguments.InputPath,
                _engine,
                () => _run.CreateAudioOutput(clock),
                clock,
                _options,
                M9PlaybackRun.RequestedAudioFormat,
                OnBeforeSubmitFrame,
                routeHandler: _run.RouteHost);
            if (_suspended) _session.SetPaused(true);
            _progressWatch.Start();
            _monitor.Start();
        }
        catch (Exception error)
        {
            Stop(M9TerminalKind.Faulted, "Startup", error.Message);
        }
    }

    /// <summary>
    ///     <para>同步提交每帧前更新样本宽高比，并记录首帧视频参数与当前帧原始 PTS 供软件偏差统计。</para>
    ///     <para>Updates sample aspect ratio before submission and records first-frame metadata and raw PTS for skew tracking.</para>
    /// </summary>
    private void OnBeforeSubmitFrame(DecodedVideoFrame frame)
    {
        _engine.SetSampleAspectRatio(frame.SarNumerator, frame.SarDenominator, frame.Color.ChromaLocation);
        _lastSubmittedRawPts = frame.RawPts != long.MinValue ? frame.RawPts : null;
        if (_firstVideo is null)
        {
            int bitDepth = frame.PixelFormat is MediaPixelFormat.Yuv420P10Le or MediaPixelFormat.P010 ? 10 : 8;
            _firstVideo = new M9VideoSummary(
                frame.Width,
                frame.Height,
                frame.PixelFormat.ToString(),
                bitDepth,
                frame.Color.Matrix.Value.ToString() ?? "Unknown",
                frame.Color.Primaries.Value.ToString() ?? "Unknown",
                frame.Color.Transfer.Value.ToString() ?? "Unknown",
                frame.Color.Range.Value.ToString() ?? "Unknown",
                frame.NominalRateNumerator,
                frame.NominalRateDenominator,
                frame.TimeBaseNumerator,
                frame.TimeBaseDenominator,
                frame.RawPts);
        }
    }

    /// <summary>
    ///     <para>窗口移动或缩放变化后重新校验屏幕边界与缩放。</para>
    ///     <para>Rechecks actual screen bounds and scaling after window move or DPI change.</para>
    /// </summary>
    private void OnScreenChanged(object? sender, EventArgs e)
    {
        if (!_stopping && !_suspended) CheckScreen();
    }

    /// <summary>
    ///     <para>确认窗口仍在预期物理屏幕边界与缩放上。</para>
    ///     <para>Verifies the window remains on the selected physical screen bounds and scale.</para>
    /// </summary>
    private bool CheckScreen()
    {
        try
        {
            var screen = Screens.ScreenFromTopLevel(this);
            _actualBounds = screen?.Bounds;
            _actualScale = screen?.Scaling ?? 0;
            if (_actualBounds is null || !double.IsFinite(_actualScale) || _actualScale <= 0)
                Stop(M9TerminalKind.Faulted, "Screen", "Cannot determine the window display.");
            else if (_selectedBounds is { } bounds && (!bounds.Equals(_actualBounds.Value) || _selectedScale != _actualScale))
                Stop(M9TerminalKind.Faulted, "Screen", $"Window redirected from {bounds} @{_selectedScale} to {_actualBounds} @{_actualScale}.");
        }
        catch (Exception error)
        {
            Stop(M9TerminalKind.Faulted, "Screen", error.Message);
        }
        return !_stopping;
    }

    /// <summary>
    ///     <para>仅在最小化状态变化时同步暂停或恢复播放与计时。</para>
    ///     <para>Synchronizes playback pause and timers only on window minimized state changes.</para>
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && _arguments is not null) UpdateSuspension();
    }

    /// <summary>
    ///     <para>最小化时暂停会话、播放时长、单帧交付与无进展计时，恢复时同步续播；任何异常统一路由至停止流程。</para>
    ///     <para>Suspends the session, playing duration, delivery and stall timers while minimized, resuming on restore and routing any error to Stop.</para>
    /// </summary>
    private void UpdateSuspension()
    {
        if (_stopping) return;
        bool minimized = WindowState == WindowState.Minimized;
        if (minimized == _suspended) return;
        _suspended = minimized;
        try
        {
            if (minimized)
            {
                _suspensions++;
                _playingWatch.Stop();
                _progressWatch.Stop();
                _pendingWatch.Stop();
                _session?.SetPaused(true);
            }
            else
            {
                if (_effectivePlaybackStarted) _playingWatch.Start();
                _progressWatch.Start();
                if (_pending.HasValue) _pendingWatch.Start();
                // 最小化恢复时重置节拍基准，避免把暂停时长计入 tickGapMs。
                _lastTickTimestamp = 0;
                if (!CheckScreen()) return;
                _session?.SetPaused(false);
            }
            _view.SetRenderPaused(minimized);
        }
        catch (Exception error)
        {
            Stop(M9TerminalKind.Faulted, "PauseResume", error.Message);
        }
    }

    /// <summary>
    ///     <para>检查启动超时、单帧交付超时、无进展停滞超时与用户指定的时长限制；不对整片施加短时总看门狗。</para>
    ///     <para>Checks startup timeout, per-frame delivery timeout, stall timeout and configured duration limit without imposing a short whole-movie watchdog.</para>
    /// </summary>
    private void CheckHealthAndLimits()
    {
        if (_stopping || _suspended || _session is null) return;
        if (_session.State == PlaybackState.Faulted)
        {
            Stop(M9TerminalKind.Faulted, _session.Statistics.Fault?.Stage.ToString() ?? "Playback",
                 _session.Statistics.Fault?.Message ?? "Playback fault.");
            return;
        }

        if (_session.AudioCoordinator is { } coord)
        {
            if (coord.AudioEnded && !_audioEofAtMs.HasValue) _audioEofAtMs = _runWatch.ElapsedMilliseconds;
            if (coord.ConfirmedFrames > _lastAudioConfirmed)
            {
                _lastAudioConfirmed = coord.ConfirmedFrames;
                _progressWatch.Restart();
                MarkEffectivePlaybackStarted();
            }
        }
        if (_session.VideoCore is { VideoCompleted: true } && !_videoEofAtMs.HasValue)
            _videoEofAtMs = _runWatch.ElapsedMilliseconds;

        if (_pending is { } stamp && _pendingWatch.Elapsed.Ticks >= _options.DeliveryTimeoutTicks)
        {
            Stop(M9TerminalKind.Faulted, "DeliveryTimeout", $"Delivery timeout for frame {stamp.FrameIndex}.");
            return;
        }
        if (!_effectivePlaybackStarted)
        {
            if (_progressWatch.Elapsed >= StartupTimeout)
                Stop(M9TerminalKind.Faulted, "StartupTimeout", "Timed out waiting for playback to start.");
            return;
        }
        if (_run.ReachedDurationLimit(_playingWatch.ElapsedMilliseconds))
        {
            Stop(M9TerminalKind.DurationLimit, null, null);
            return;
        }
        if (_progressWatch.Elapsed >= NoProgressTimeout)
            Stop(M9TerminalKind.Faulted, "NoProgressTimeout", "No confirmed video or audio progress within timeout.");
    }

    /// <summary>
    ///     <para>标记有效播放开始并启动 --duration-ms 计时器。</para>
    ///     <para>Marks effective playback start and starts the --duration-ms timer.</para>
    /// </summary>
    private void MarkEffectivePlaybackStarted()
    {
        if (_effectivePlaybackStarted) return;
        _effectivePlaybackStarted = true;
        if (!_suspended) _playingWatch.Start();
    }

    /// <summary>
    ///     <para>调度器失效时终止播放。</para>
    ///     <para>Stops playback if render scheduling fails.</para>
    /// </summary>
    void IVideoFrameTick.OnTickSkipped(VideoTickSkipReason reason)
    {
        if (reason == VideoTickSkipReason.SchedulingFailed)
            Stop(M9TerminalKind.Faulted, "RenderScheduling", "Render scheduling failed.");
    }

    /// <summary>
    ///     <para>推进会话节拍、记录软件调度偏差并检查自然结束或故障。</para>
    ///     <para>Advances the session tick, records software scheduling skew and handles natural end or faults.</para>
    /// </summary>
    bool IVideoFrameTick.BeforeRender(out VideoFrameStamp stamp)
    {
        stamp = default;
        if (_stopping || _suspended || _pending.HasValue || _session is null) return false;
        CheckHealthAndLimits();
        if (_stopping) return false;

        long tickNow = Stopwatch.GetTimestamp();
        double tickGapMs = _lastTickTimestamp != 0
            ? (tickNow - _lastTickTimestamp) * 1000.0 / Stopwatch.Frequency
            : double.NaN;
        _lastTickTimestamp = tickNow;

        PlaybackTickResult tick = _session.Tick(out double tickAudioQueryMs);
        double renderTimerGapMs = _view.TryConsumeRenderTimerGapMs(out double rawGapMs) ? rawGapMs : double.NaN;
        _run.Diagnostics.RecordTick(tickGapMs, tickAudioQueryMs, renderTimerGapMs);
        switch (tick.Kind)
        {
            case PlaybackTickKind.FrameSubmitted:
                stamp = new VideoFrameStamp(_session.SessionId, tick.FrameIndex);
                _pending = stamp;
                _pendingHasTargetMediaTicks = _session.TryGetSubmittedTargetMediaTicks(tick.FrameIndex, out _pendingTargetMediaTicks);
                _pendingRawPts = _lastSubmittedRawPts;
                _pendingSubmitTimestamp = Stopwatch.GetTimestamp();
                _pendingTickGapMs = tickGapMs;
                _pendingAudioQueryMs = tickAudioQueryMs;
                _pendingWatch.Restart();
                _submittedPath = VideoPresentationPath.None;
                RecordSubmittedDiagnostic(tick.FrameIndex, tickGapMs, tickAudioQueryMs);
                return true;
            case PlaybackTickKind.Ended:
                if (CheckScreen()) Stop(M9TerminalKind.NaturalEnd, null, null);
                break;
            case PlaybackTickKind.Canceled:
                Stop(M9TerminalKind.Canceled, "Playback", "Playback canceled.");
                break;
            case PlaybackTickKind.Faulted:
                Stop(M9TerminalKind.Faulted, tick.Fault?.Stage.ToString() ?? "Playback", tick.Fault?.Message ?? "Playback fault.");
                break;
        }
        return false;
    }

    /// <summary>
    ///     <para>记录帧提交瞬间的无副作用调度诊断（使用只读窥视媒体时间与实际采样耗时，绝不推进时钟）。</para>
    ///     <para>Records side-effect-free frame-submit diagnostics using peeked media time and real device query latency without advancing the clock.</para>
    /// </summary>
    private void RecordSubmittedDiagnostic(long frameIndex, double tickGapMs, double audioQueryMs)
    {
        long? audioTicks = null;
        double dueToSubmitMs = double.NaN;
        if (_session?.AudioCoordinator is { } coord && _pendingHasTargetMediaTicks &&
            coord.TryPeekMediaTicks(out long mediaTicks, out AudioClockState state) &&
            state == AudioClockState.Running)
        {
            audioTicks = mediaTicks;
            dueToSubmitMs = (mediaTicks - _pendingTargetMediaTicks) / (double)TimeSpan.TicksPerMillisecond;
        }
        _pendingDueToSubmitMs = dueToSubmitMs;
        long lateTotal = _session?.Statistics.LateSkippedFrames ?? _lastLateSkippedTotal;
        long lateDelta = lateTotal - _lastLateSkippedTotal;
        _lastLateSkippedTotal = lateTotal;
        _run.Diagnostics.Record(
            new M9DiagEvent(
                _pendingSubmitTimestamp,
                M9DiagEventKind.Submitted,
                frameIndex,
                _pendingRawPts,
                _pendingHasTargetMediaTicks ? _pendingTargetMediaTicks : null,
                audioTicks,
                tickGapMs,
                dueToSubmitMs,
                double.NaN,
                double.NaN,
                audioQueryMs,
                lateDelta,
                M9DiagPath.None),
            _runWatch.ElapsedMilliseconds,
            lateTotal);
    }

    /// <summary>
    ///     <para>仅在呈现确认成功后使用无副作用时钟快照记录软件调度偏差与分段诊断，并与 sync 有效样本判定保持严格一致。</para>
    ///     <para>Computes and records software scheduling skew and diagnostics after confirmation using side-effect-free clock peek, matching the exact sync valid-sample filter.</para>
    /// </summary>
    private void RecordSchedulingSkew(long frameIndex, long targetMediaTicks, bool hasTargetMediaTicks, VideoPresentationPath path)
    {
        long nowTs = Stopwatch.GetTimestamp();
        double submitToDeliveredMs = _pendingSubmitTimestamp != 0
            ? (nowTs - _pendingSubmitTimestamp) * 1000.0 / Stopwatch.Frequency
            : double.NaN;
        double audioQueryMs = _pendingAudioQueryMs;
        long? audioTicks = null;
        double skewMs = double.NaN;
        bool isValidSyncSample = false;

        if (_session?.AudioCoordinator is { } coord && hasTargetMediaTicks)
        {
            _firstFrameRelativeTicks ??= targetMediaTicks;
            bool valid = coord.TryPeekMediaTicks(out long audioMediaTicks, out AudioClockState clockState);
            if (valid)
            {
                audioTicks = audioMediaTicks;
                skewMs = (audioMediaTicks - targetMediaTicks) / (double)TimeSpan.TicksPerMillisecond;
            }
            double mediaTimeMs = targetMediaTicks / (double)TimeSpan.TicksPerMillisecond;
            isValidSyncSample = _run.Sync.Record(skewMs, mediaTimeMs, clockState, valid, _suspended);
        }

        long lateTotal = _session?.Statistics.LateSkippedFrames ?? _lastLateSkippedTotal;
        long lateDelta = lateTotal - _lastLateSkippedTotal;
        _lastLateSkippedTotal = lateTotal;
        _run.Diagnostics.Record(
            new M9DiagEvent(
                nowTs,
                M9DiagEventKind.Delivered,
                frameIndex,
                _pendingRawPts,
                hasTargetMediaTicks ? targetMediaTicks : null,
                audioTicks,
                _pendingTickGapMs,
                _pendingDueToSubmitMs,
                submitToDeliveredMs,
                skewMs,
                audioQueryMs,
                lateDelta,
                MapDiagPath(path)),
            _runWatch.ElapsedMilliseconds,
            lateTotal,
            isValidSyncSample);
    }

    /// <summary>
    ///     <para>将呈现路径映射为无 UI 依赖的轻量诊断枚举。</para>
    ///     <para>Maps presentation path to the UI-free lightweight diagnostic enum.</para>
    /// </summary>
    private static M9DiagPath MapDiagPath(VideoPresentationPath path) => path switch
    {
        VideoPresentationPath.GpuShared => M9DiagPath.GpuShared,
        VideoPresentationPath.CpuReadback => M9DiagPath.CpuReadback,
        _ => M9DiagPath.None
    };

    /// <summary>
    ///     <para>向环形缓冲追加一条轻量生命周期事件（零堆分配）。</para>
    ///     <para>Appends a lightweight lifecycle event to the diagnostic ring buffer without heap allocations.</para>
    /// </summary>
    private void RecordLifecycleEvent(M9DiagEventKind kind, long frameIndex = -1) =>
        _run.Diagnostics.Record(
            new M9DiagEvent(
                Stopwatch.GetTimestamp(), kind, frameIndex, null, null, null,
                double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, 0, M9DiagPath.None),
            _runWatch.ElapsedMilliseconds,
            _lastLateSkippedTotal);

    /// <summary>
    ///     <para>记录实际 GPU 提交路径。</para>
    ///     <para>Records the actual GPU submission path.</para>
    /// </summary>
    void IVideoFrameTick.OnSubmitted(VideoFrameStamp stamp, VideoPresentationPath path)
    {
        if (_stopping || _pending != stamp || _submittedPath != VideoPresentationPath.None) return;
        _submittedPath = path;
        _submitted++;
    }

    /// <summary>
    ///     <para>确认呈现交付，推进有效播放计时并检查 --max-frames 上限。</para>
    ///     <para>Confirms presentation delivery, advances effective playback timing and checks the --max-frames limit.</para>
    /// </summary>
    void IVideoFrameTick.OnDelivered(VideoFrameStamp stamp, VideoPresentationPath path)
    {
        if (_stopping || _pending != stamp || _session is null) return;
        bool readback = path == VideoPresentationPath.CpuReadback;
        if (stamp.FrameIndex <= _lastConfirmed ||
            path != _submittedPath ||
            (!readback && (_arguments.ForceReadback || path != VideoPresentationPath.GpuShared)) ||
            (readback && !_session.NotifyReadback(stamp.SessionId, stamp.FrameIndex)) ||
            !_session.NotifyPresented(stamp.SessionId, stamp.FrameIndex))
        {
            Stop(M9TerminalKind.Faulted, "Delivery", $"Invalid delivery for frame {stamp.FrameIndex} via {path}.");
            return;
        }

        long targetMediaTicks = _pendingTargetMediaTicks;
        bool hasTargetMediaTicks = _pendingHasTargetMediaTicks;
        if (readback) _readbacks++;
        else _shared++;
        _confirmed++;
        _lastConfirmed = stamp.FrameIndex;
        _lastPath = path;
        _pending = null;
        _pendingHasTargetMediaTicks = false;
        _pendingWatch.Reset();
        RecordSchedulingSkew(stamp.FrameIndex, targetMediaTicks, hasTargetMediaTicks, path);
        _progressWatch.Restart();
        if (!_firstPresentedAtMs.HasValue) _firstPresentedAtMs = _runWatch.ElapsedMilliseconds;
        MarkEffectivePlaybackStarted();

        if (_run.ReachedFrameLimit(_confirmed))
            Stop(M9TerminalKind.FrameLimit, null, null);
    }

    /// <summary>
    ///     <para>记录 GPU 提交前拒帧并释放当前在途跟踪（拒帧不计入同步偏差有效样本）。</para>
    ///     <para>Records pre-submit GPU rejection and clears in-flight tracking without recording a skew sample.</para>
    /// </summary>
    void IVideoFrameTick.OnRejected(VideoFrameStamp stamp, string reason)
    {
        if (_stopping || _pending != stamp || _session is null) return;
        if (_submittedPath != VideoPresentationPath.None || !_session.NotifyRejected(stamp.SessionId, stamp.FrameIndex, reason))
        {
            Stop(M9TerminalKind.Faulted, "Reject", $"Invalid rejection for frame {stamp.FrameIndex}: {reason}");
            return;
        }
        _gpuRejected++;
        RecordLifecycleEvent(M9DiagEventKind.Rejected, stamp.FrameIndex);
        _pending = null;
        _pendingHasTargetMediaTicks = false;
        _pendingWatch.Reset();
    }

    /// <summary>
    ///     <para>仅接受当前在途帧的呈现失败。</para>
    ///     <para>Accepts presentation failure only for the current in-flight frame.</para>
    /// </summary>
    void IVideoFrameTick.OnFailed(VideoFrameStamp stamp, string reason)
    {
        if (_pending == stamp)
        {
            RecordLifecycleEvent(M9DiagEventKind.Failed, stamp.FrameIndex);
            _pendingHasTargetMediaTicks = false;
            _pendingWatch.Reset();
            Stop(M9TerminalKind.Faulted, "Present", reason);
        }
    }

    /// <summary>
    ///     <para>拦截用户关窗，完成异步排空、资源回收与终态报告后再关闭窗口（正常回收退出码为 3）。</para>
    ///     <para>Intercepts user window close to complete async teardown and report writing before closing (exit code 3 when clean).</para>
    /// </summary>
    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_canClose) return;
        e.Cancel = true;
        Stop(M9TerminalKind.WindowClosed, null, null);
    }

    /// <summary>
    ///     <para>异步停止会话、分离合成目标、释放引擎、核对验证层与清理计数并写出终态报告。</para>
    ///     <para>Asynchronously disposes the session, detaches composition, disposes the engine, checks validation/cleanup invariants and writes the terminal report.</para>
    /// </summary>
    private async void Stop(M9TerminalKind terminal, string? stage, string? failure)
    {
        if (_stopping) return;
        _stopping = true;
        RecordLifecycleEvent(M9DiagEventKind.StopRequested);
        _terminal = terminal;
        _failureStage = stage;
        _failure = failure;
        _monitor.Stop();
        _playingWatch.Stop();
        _progressWatch.Stop();
        _pendingWatch.Stop();
        PositionChanged -= OnScreenChanged;
        ScalingChanged -= OnScreenChanged;
        _view.SetRenderPaused(true);
        await Dispatcher.Yield();

        TimeSpan limit = TimeSpan.FromSeconds(15);
        bool workersExited = true;
        await M9PlaybackRun.RunShutdownSequenceAsync(
            _terminal,
            _arguments.Muted,
            _failure,
            gracefulFadeOutAsync: async () =>
            {
                if (_session is null) return;
                AudioGracefulStopOutcome outcome = await _session.GracefulStopAudioAsync(timeoutMs: 400);
                if (M9PlaybackRun.IsGracefulFadeOutFailure(outcome))
                {
                    _failureStage ??= "AudioFadeOut";
                    _failure = CombineFailure(_failure, $"Graceful audio fade-out failed ({outcome}).");
                }
                RecordLifecycleEvent(M9DiagEventKind.GracefulStopDone);
            },
            disposeSessionAsync: async () =>
            {
                if (_session is null) return;
                _session.Cancel();
                bool sessionDisposed = false;
                const int maxCloseAttempts = 3;
                for (int attempt = 1; attempt <= maxCloseAttempts; attempt++)
                {
                    Task disposeTask = _session.DisposeAsync().AsTask();
                    try
                    {
                        await disposeTask.WaitAsync(limit);
                        workersExited = true;
                        sessionDisposed = true;
                        break;
                    }
                    catch (TimeoutException error)
                    {
                        // 仅当 disposeTask 自身因设备关闭超时而 Faulted 时才可重试；外层 WaitAsync 超时保留原在途任务，禁止重叠关闭。
                        workersExited = false;
                        bool isInternalCloseTimeout = disposeTask.IsFaulted && IsCloseTimeout(disposeTask.Exception);
                        if (!isInternalCloseTimeout || attempt == maxCloseAttempts)
                        {
                            _failureStage ??= "SessionCleanup";
                            _failure = CombineFailure(_failure, $"Session cleanup timeout (attempt {attempt}/{maxCloseAttempts}): {error.Message}");
                            break;
                        }
                    }
                    catch (Exception error)
                    {
                        workersExited = false;
                        _failureStage ??= "SessionCleanup";
                        _failure = CombineFailure(_failure, $"Session cleanup: {error.Message}");
                        break;
                    }
                }
                RecordLifecycleEvent(sessionDisposed ? M9DiagEventKind.SessionDisposed : M9DiagEventKind.SessionDisposeFailed);
            },
            drainAndDetachPresentationAsync: async () =>
            {
                CaptureValidation();
                try
                {
                    await _view.BeginShutdownDrain().WaitAsync(limit);
                    if (_engine.IsSharedTargetAttached || _engine.IsReadbackTargetAttached)
                        throw new InvalidOperationException("Composition target still attached.");
                    CaptureValidation();
                    RecordLifecycleEvent(M9DiagEventKind.VisualDetached);
                    return true;
                }
                catch (Exception error)
                {
                    _failureStage ??= "EngineCleanup";
                    _failure = CombineFailure(_failure, $"Presentation drain: {error.Message}");
                    _view.AbandonForProcessExit();
                    return false;
                }
            },
            clearFrameTick: () =>
            {
                _view.FrameTick = null;
                RecordLifecycleEvent(M9DiagEventKind.FrameTickCleared);
            },
            disposeEngineAsync: async () =>
            {
                try
                {
                    await Task.Run(_engine.Dispose).WaitAsync(limit);
                    CaptureValidation();
                    if (_engine.IsInitialized) _failure = CombineFailure(_failure, "Engine disposal incomplete.");
                }
                catch (Exception error)
                {
                    _failureStage ??= "EngineCleanup";
                    _failure = CombineFailure(_failure, $"Engine cleanup: {error.Message}");
                }
            },
            stopRouteRecoveryAsync: async () =>
            {
                if (_session is null) return true;
                try
                {
                    await _session.StopRouteRecoveryAsync().AsTask().WaitAsync(limit);
                    return true;
                }
                catch (Exception error)
                {
                    workersExited = false;
                    _session.Cancel();
                    _failureStage ??= "RouteStop";
                    _failure = CombineFailure(_failure, $"Route stop: {error.Message}");
                    return false;
                }
            });

        VerifyInvariants(workersExited);
        int exitCode = M9PlaybackRun.ResolveExitCode(_terminal, _failure);
        WriteReport(exitCode, workersExited);
        _canClose = true;
        Close();
    }

    /// <summary>
    ///     <para>核对会话故障优先权、验证层、共享预期、清理故障与原生对象泄漏。</para>
    ///     <para>Checks session fault precedence, Vulkan validation, shared expectations, cleanup faults and native object leaks.</para>
    /// </summary>
    private void VerifyInvariants(bool workersExited)
    {
        if (_session is not null)
        {
            PlaybackStatistics stats = _session.Statistics;
            if (stats.Fault is not null || _session.State == PlaybackState.Faulted || _session.Completion.IsFaulted)
            {
                // 播放故障优先级高于达限或关窗，绝不允许带故障退出 0 或 3。
                _terminal = M9TerminalKind.Faulted;
                _failureStage = stats.Fault?.Stage.ToString() ?? _failureStage ?? "Playback";
                string message = stats.Fault?.Message ?? _session.Completion.Exception?.GetBaseException().Message ?? "Playback faulted.";
                _failure = CombineFailure(_failure, message);
            }
            if (stats.CleanupFault is not null)
            {
                _failureStage ??= "Cleanup";
                _failure = CombineFailure(_failure, stats.CleanupFault.Message);
            }
            if (stats.OutstandingReferences != 0 || stats.QueueDepth != 0 || _session.VideoBridgeQueuedCount != 0)
            {
                _failureStage ??= "Cleanup";
                _failure = CombineFailure(_failure, "Residual video frames remained after shutdown.");
            }
        }
#if DEBUG
        if (_validation is not { ValidationEnabled: true })
        {
            _failureStage ??= "Validation";
            _failure = CombineFailure(_failure, "Vulkan validation disabled in Debug.");
        }
#endif
        if (_validation is not { Errors: 0, Warnings: 0 })
        {
            _failureStage ??= "Validation";
            _failure = CombineFailure(_failure, "Vulkan validation reported errors or warnings.");
        }
        if (!workersExited || MediaNativeObjectTracker.LiveCount != _nativeBaseline)
        {
            _failureStage ??= "Cleanup";
            _failure = CombineFailure(_failure, $"Native object leak detected (delta={MediaNativeObjectTracker.LiveCount - _nativeBaseline}).");
        }
        if (_terminal != M9TerminalKind.WindowClosed && !_arguments.MeetsSharedExpectation(_shared, _readbacks))
        {
            _failureStage ??= "Presentation";
            _failure = CombineFailure(_failure, $"Expected only GpuShared deliveries, got {_shared} shared and {_readbacks} readback.");
        }
    }

    /// <summary>
    ///     <para>判断聚合异常是否由设备关闭超时（<see cref="TimeoutException" />）引起。</para>
    ///     <para>Checks whether an aggregate exception contains an internal device close <see cref="TimeoutException" />.</para>
    /// </summary>
    private static bool IsCloseTimeout(AggregateException? exception)
    {
        if (exception is null) return false;
        foreach (Exception inner in exception.Flatten().InnerExceptions)
        {
            if (inner is TimeoutException) return true;
        }
        return false;
    }

    /// <summary>
    ///     <para>合并已有故障说明与新增故障信息，保留首个非空根因。</para>
    ///     <para>Combines an existing failure message with a new detail while preserving the first root cause.</para>
    /// </summary>
    private static string CombineFailure(string? existing, string detail) =>
        string.IsNullOrWhiteSpace(existing) ? detail : $"{existing} | {detail}";

    /// <summary>
    ///     <para>采集最近一次串行读取的 Vulkan 验证层诊断计数。</para>
    ///     <para>Captures the latest serialized Vulkan validation diagnostic counts.</para>
    /// </summary>
    private void CaptureValidation()
    {
        var d = _engine.Diagnostics;
        _validation = new M8ValidationCounts(d.ValidationEnabled, d.ValidationErrorCount, d.ValidationWarningCount, d.LastError);
    }

    /// <summary>
    ///     <para>组装完整托管报告数据并经 <see cref="M9ReportWriter" /> 独占写出。</para>
    ///     <para>Assembles complete report data and writes it exclusively through <see cref="M9ReportWriter" />.</para>
    /// </summary>
    private void WriteReport(int exitCode, bool workersExited)
    {
        PlaybackStatistics stats = _session?.Statistics ?? default;
        AudioPlaybackCoordinator<DecodedVideoFrame>? coord = _session?.AudioCoordinator;
        WasapiOutputDiagnostics? outputDiag = _run.AudioOutput?.GetDiagnostics();
        WasapiRouteDiagnostics routeDiag = _run.RouteHost.GetDiagnostics();
        AudioFormat? negotiated = _session?.NegotiatedAudioFormat ?? outputDiag?.NegotiatedFormat;
        FFmpeg.Services.AudioSourceInfo? audioSource = _session?.AudioSource;
        bool? sampleRateConverted = audioSource is { SampleRate: int srcRate } && negotiated is { } negRate
            ? srcRate != negRate.SampleRate
            : null;
        bool? channelConverted = audioSource is { Channels: int srcCh, ChannelLayout: string srcLayout } && negotiated is { } negCh
            ? srcCh != negCh.Channels ||
              !string.Equals(srcLayout, negCh.ChannelLayout.ToString(), StringComparison.OrdinalIgnoreCase)
            : null;
        bool? sampleFormatConverted = audioSource is { NormalizedEncoding: string srcFmt } && negotiated is { } negFmt
            ? !string.Equals(srcFmt, negFmt.SampleFormat.ToString(), StringComparison.OrdinalIgnoreCase)
            : null;
        bool? planarToInterleavedConverted = audioSource is { IsPlanar: bool isPlanar } && negotiated is { } negInterleaved
            ? isPlanar && negInterleaved.IsInterleaved
            : null;

        var data = new M9ReportData
        {
            Arguments = _arguments,
            InputFileBytes = _inputFileBytes,
            Tracks = _session?.Tracks,
            SelectedAudioIndex = _session?.SelectedAudioIndex ?? -1,
            RejectedAudioCandidates = _session?.RejectedAudioCandidates ?? [],
            Video = _firstVideo,
            AudioSource = audioSource,
            RequestedAudioFormat = M9PlaybackRun.RequestedAudioFormat,
            NegotiatedAudioFormat = negotiated,
            SampleRateConverted = sampleRateConverted,
            ChannelDownmixedOrConverted = channelConverted,
            SampleFormatConverted = sampleFormatConverted,
            PlanarToInterleavedConverted = planarToInterleavedConverted,
            AudioFormatChangeCount = _session?.AudioFormatChangeCount ?? 0,
            AudioTimestampReanchorCount = _session?.AudioTimestampReanchorCount ?? 0,
            AudioMaxTimestampResidualMs = _session?.AudioMaxTimestampResidualMs ?? 0.0,
            AudioInsertedSilenceFrames = coord?.InsertedSilenceFrames ?? 0,
            AudioSkippedOverlapFrames = coord?.SkippedOverlapFrames ?? 0,
            FirstAudioBlockTicks = _session?.FirstAudioBlockTicks,
            FirstAudioRelativeTicks = _session?.FirstAudioRelativeTicks,
            OriginTicks = _session?.OriginTicks,
            OriginEstimated = _session?.IsOriginEstimated ?? false,
            OriginDiagnostic = _session?.OriginDiagnostic,
            EarlierPtsAfterStartCount = _session?.EarlierPtsAfterStartCount ?? 0,
            OriginCommitReason = _session?.OriginCommitReason ?? OriginCommitReason.None,
            StagedVideoFramesAtCommit = _session?.StagedVideoFramesAtCommit ?? 0,
            StagedAudioBlocksAtCommit = _session?.StagedAudioBlocksAtCommit ?? 0,
            VideoPtsObservedAtCommit = _session?.VideoPtsObservedAtCommit ?? false,
            AudioPtsObservedAtCommit = _session?.AudioPtsObservedAtCommit ?? false,
            OriginVerifiedAfterStartup = _session?.OriginVerifiedAfterStartup ?? false,
            FirstFrameRelativeTicks = _firstFrameRelativeTicks,
            FirstPresentedAtMs = _firstPresentedAtMs,
            EffectivePlayingMs = _playingWatch.ElapsedMilliseconds,
            AudioEofAtMs = _audioEofAtMs,
            VideoEofAtMs = _videoEofAtMs,
            ActualScreenBounds = _actualBounds?.ToString(),
            ActualScreenScale = _actualBounds.HasValue && double.IsFinite(_actualScale) ? _actualScale : null,
            PresentationPath = _lastPath.ToString(),
            RequestedRenderIntervalMs = _view.RenderIntervalSetting.TotalMilliseconds,
            SubmittedFrames = _submitted,
            ConfirmedFrames = _confirmed,
            SharedFrames = _shared,
            ReadbackFrames = _readbacks,
            LateSkippedFrames = stats.LateSkippedFrames,
            RejectedFrames = stats.RejectedFrames,
            GpuRejectedFrames = _gpuRejected,
            LastConfirmedFrameIndex = _lastConfirmed,
            Suspensions = _suspensions,
            Output = outputDiag,
            RouteRecoveryCount = routeDiag.RecoveryCount,
            LastRouteReason = routeDiag.LastReason.ToString(),
            LastRouteHResult = routeDiag.LastReason != AudioRouteReason.None ? routeDiag.LastHResult : null,
            RouteFailureDetail = routeDiag.FailureDetail,
            ConfirmedContentFrames = coord?.ConfirmedFrames ?? 0,
            ClockState = coord?.ClockState.ToString() ?? (_session?.HasAudio == true ? "NotStarted" : "MonotonicVideoOnly"),
            Sync = _run.Sync.Summarize(),
            Diagnostics = _run.Diagnostics.Summarize(),
            PeakVideoQueueDepth = stats.PeakQueueDepth,
            FinalVideoQueueDepth = stats.QueueDepth,
            FinalVideoBridgeDepth = _session?.VideoBridgeQueuedCount ?? 0,
            OutstandingReferences = stats.OutstandingReferences,
            WorkersExited = workersExited,
            NativeObjectDelta = MediaNativeObjectTracker.LiveCount - _nativeBaseline,
            ValidationEnabled = _validation?.ValidationEnabled ?? false,
            ValidationErrorCount = _validation?.Errors ?? 0,
            ValidationWarningCount = _validation?.Warnings ?? 0,
            CleanupFault = stats.CleanupFault?.Message,
            TerminalKind = _terminal,
            ExitCode = exitCode,
            FailureStage = _failureStage,
            Failure = _failure
        };

        if (M9ReportWriter.TryWrite(_arguments.ReportPath, data, out string? writeError))
        {
            Program.SelfTestExitCode = exitCode;
        }
        else
        {
            Console.Error.WriteLine(writeError);
            Program.SelfTestExitCode = M9PlaybackRun.RunFailedExitCode;
        }
    }
}
