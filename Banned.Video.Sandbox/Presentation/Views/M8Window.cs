using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Banned.Video.Avalonia.Models;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Presentation.Controls;
using Banned.Video.Sandbox.Services.M8;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Services;
using System.Diagnostics;
using System.Text.Json;

namespace Banned.Video.Sandbox.Presentation.Views;

/// <summary>
///     <para>用真实时钟播放本地视频，按会话和帧号确认合成交付。</para>
///     <para>Plays local video in real time and confirms composition delivery by session and frame.</para>
/// </summary>
internal sealed class M8Window : Window, IVideoFrameTick
{
    private readonly Stopwatch _active = Stopwatch.StartNew();
    private readonly M8RunArguments _arguments;
    private readonly VideoView _view = new();
    private readonly M8PixelEvidenceScene? _pixelScene;
    private readonly VulkanRenderEngine _engine = new();
    private readonly DispatcherTimer _watchdog = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly PlaybackCoreOptions _options = new() { DeliveryConfirmation = PlaybackDeliveryConfirmation.Presented };
    private VideoPlaybackSession? _session;
    private PixelRect? _selectedBounds;
    private double _selectedScale;
    private PixelRect? _actualBounds;
    private double _actualScale;
    private M8ValidationCounts? _validation;
    private bool _suspended;
    private VideoFrameStamp? _pending;
    private TimeSpan _pendingSince;
    private TimeSpan _firstDeliveredAt;
    private bool? _pixelEvidencePassed;
    private string? _pixelEvidenceFailure;
    private VideoPresentationPath _submittedPath;
    private VideoPresentationPath _lastPath;
    private long _firstDelivered = -1;
    private long _lastDelivered = -1;
    private long _submitted;
    private long _gpuRejected;
    private long _shared;
    private long _readbacks;
    private long _skipped;
    private int _suspensions;
    private bool _stopping;
    private bool _canClose;
    private string? _failure;

    /// <summary>
    ///     <para>构造未显示的播放窗口，保留当前输入焦点。</para>
    ///     <para>Creates a hidden playback window that preserves input focus.</para>
    /// </summary>
    internal M8Window(M8RunArguments arguments)
    {
        _arguments = arguments;
        Title = "Banned.Video · M8";
        Width = 960;
        Height = 540;
        ShowActivated = false;
        if (arguments.PixelEvidence) _pixelScene = new M8PixelEvidenceScene(_view);
        Content = (Control?)_pixelScene ?? _view;
        Opened += StartPlayback;
        Closing += OnWindowClosing;
        _watchdog.Tick += (_, _) =>
        {
            CheckProgress();
            CapturePixelEvidence();
        };
    }

    /// <summary>
    ///     <para>显示前完成唯一选屏，失败时只写报告。</para>
    ///     <para>Requires a unique screen before display and only reports a failed selection.</para>
    /// </summary>
    internal bool TryPrepare()
    {
        if (_pixelScene is not null && !OperatingSystem.IsWindows())
        {
            _failure = "Pixel evidence requires Windows desktop capture.";
            _active.Stop();
            _engine.Dispose();
            WriteReport(M8EntryPoint.ArgumentsRejectedExitCode);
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

        _failure = failure;
        _active.Stop();
        _engine.Dispose();
        WriteReport(M8EntryPoint.ArgumentsRejectedExitCode);
        return false;
    }

    /// <summary>
    ///     <para>启动共享合成并在提交每帧前设置样本宽高比。</para>
    ///     <para>Starts composition and sets the sample aspect ratio before each submission.</para>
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
            CheckProgress();
            if (_stopping) return;
            _engine.Initialize();
            if (_pixelScene is not null)
                _engine.RenderOptions = _engine.RenderOptions with { DebandEnabled = false, DitherEnabled = false };
            CheckProgress();
            if (_stopping) return;
            _view.PresentationMode = VideoPresentationMode.SharedComposition;
            _view.ForceCompatibility = _arguments.ForceReadback;
            _view.FrameTick = this;
            _view.Engine = _engine;
            _session = VideoPlaybackSession.Create(_arguments.InputPath, _engine, new SystemPlaybackClock(), _options,
                                                   frame => _engine.SetSampleAspectRatio(frame.SarNumerator, frame.SarDenominator, frame.Color.ChromaLocation));
            if (_suspended) _session.Core.Suspend();
            CheckProgress();
            if (_stopping) return;
            _watchdog.Start();
        }
        catch (Exception error)
        {
            Stop(error.Message);
        }
    }

    /// <summary>
    ///     <para>窗口移动或缩放变化后重新确认实际显示器。</para>
    ///     <para>Rechecks the actual display after a move or scale change.</para>
    /// </summary>
    private void OnScreenChanged(object? sender, EventArgs e)
    {
        if (!_stopping && !_suspended) CheckScreen();
    }

    /// <summary>
    ///     <para>记录原生窗口所在屏幕，拒绝偏离选屏时的物理边界或缩放。</para>
    ///     <para>Records the native window's display and rejects deviations from the selected bounds or scale.</para>
    /// </summary>
    private bool CheckScreen()
    {
        try
        {
            var screen = Screens.ScreenFromTopLevel(this);
            _actualBounds = screen?.Bounds;
            _actualScale = screen?.Scaling ?? 0;
            if (_actualBounds is null || !double.IsFinite(_actualScale) || _actualScale <= 0)
                Stop("Cannot determine the window display.");
            else if (_selectedBounds is { } bounds && (!bounds.Equals(_actualBounds.Value) || _selectedScale != _actualScale))
                Stop($"Window redirected from {bounds} @{_selectedScale} to {_actualBounds} @{_actualScale}.");
        }
        catch (Exception error)
        {
            Stop(error.Message);
        }

        return !_stopping;
    }

    /// <summary>
    ///     <para>只根据窗口状态冻结播放，焦点变化不影响时钟。</para>
    ///     <para>Freezes playback by window state independently of focus.</para>
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && _arguments is not null) UpdateSuspension();
    }

    /// <summary>
    ///     <para>同步暂停和恢复媒体时间、超时计时和渲染节拍。</para>
    ///     <para>Suspends and resumes media time, timeout accounting and rendering together.</para>
    /// </summary>
    private void UpdateSuspension()
    {
        if (_stopping) return;
        bool minimized = WindowState == WindowState.Minimized;
        if (minimized == _suspended) return;
        _suspended = minimized;
        if (minimized)
        {
            _suspensions++;
            _active.Stop();
            _session?.Core.Suspend();
        }
        else
        {
            _active.Start();
            if (!CheckScreen()) return;
            _session?.Core.Resume();
        }

        _view.SetRenderPaused(minimized);
    }

    /// <summary>
    ///     <para>即使交付期间没有新节拍，仍检查单帧与总时限。</para>
    ///     <para>Checks frame and run deadlines even without render ticks during delivery.</para>
    /// </summary>
    private void CheckProgress()
    {
        if (_stopping) return;
        if (_pending is { } stamp && (_active.Elapsed - _pendingSince).Ticks >= _options.DeliveryTimeoutTicks)
            Stop($"Delivery timeout for frame {stamp.FrameIndex}.");
        else if (_active.ElapsedMilliseconds >= (_arguments.TimeoutMilliseconds ?? M8Arguments.DefaultTimeoutMilliseconds))
            Stop($"Playback timeout. {_view.LastPresentationError}".TrimEnd());
        else if (_session?.Core.State == PlaybackState.Faulted)
            Stop(_session.Core.Statistics.Fault?.Message ?? "Playback fault.");
    }

    /// <summary>
    ///     <para>等待首帧交付后让桌面合成稳定，仅在显式取证模式采集一次。</para>
    ///     <para>Lets desktop composition settle after the first delivery and captures once in explicit evidence mode.</para>
    /// </summary>
    private void CapturePixelEvidence()
    {
        if (_pixelScene is null ||
            _stopping ||
            _suspended ||
            _pixelEvidencePassed.HasValue ||
            _firstDelivered < 0 ||
            _active.Elapsed - _firstDeliveredAt < TimeSpan.FromSeconds(1) ||
            !CheckScreen() ||
            _actualBounds is not { } screen)
            return;

        try
        {
            _pixelEvidencePassed = _pixelScene.Capture(screen);
            if (_pixelEvidencePassed == false)
                _pixelEvidenceFailure = "Foreground video, overlay, or rounded clip pixels differ from the reference.";
        }
        catch (Exception error)
        {
            _pixelEvidencePassed = false;
            _pixelEvidenceFailure = error.Message;
        }
    }

    /// <summary>
    ///     <para>记录未渲染节拍，调度失效时终止。</para>
    ///     <para>Counts skipped ticks and stops on scheduler failure.</para>
    /// </summary>
    void IVideoFrameTick.OnTickSkipped(VideoTickSkipReason reason)
    {
        _skipped++;
        if (reason == VideoTickSkipReason.SchedulingFailed) Stop("Render scheduling failed.");
    }

    /// <summary>
    ///     <para>每次只接受一个在途帧，末帧交付后继续推进至保持结束。</para>
    ///     <para>Accepts one frame at a time and advances through the final hold after delivery.</para>
    /// </summary>
    bool IVideoFrameTick.BeforeRender(out VideoFrameStamp stamp)
    {
        stamp = default;
        if (_stopping || !_active.IsRunning || _pending.HasValue || _session is null) return false;
        CheckProgress();
        if (_stopping) return false;
        PlaybackTickResult tick = _session.Core.Tick();
        switch (tick.Kind)
        {
            case PlaybackTickKind.FrameSubmitted:
                stamp = new VideoFrameStamp(_session.SessionId, tick.FrameIndex);
                _pending = stamp;
                _pendingSince = _active.Elapsed;
                _submittedPath = VideoPresentationPath.None;
                return true;
            case PlaybackTickKind.Ended:
                if (!CheckScreen()) break;
                _active.Stop();
                CheckProgress();
                if (!_stopping) Stop(null);
                break;
            case PlaybackTickKind.Canceled:
            case PlaybackTickKind.Faulted:
                Stop(tick.Fault?.Message ?? tick.Kind.ToString());
                break;
        }

        return false;
    }

    /// <summary>
    ///     <para>关联实际 GPU 提交与当前帧。</para>
    ///     <para>Associates GPU submission with the current frame.</para>
    /// </summary>
    void IVideoFrameTick.OnSubmitted(VideoFrameStamp stamp, VideoPresentationPath path)
    {
        if (_stopping || _pending != stamp || _submittedPath != VideoPresentationPath.None) return;
        _submittedPath = path;
        _submitted++;
    }

    /// <summary>
    ///     <para>先登记回读，再以宿主交付确认呈现，避免末帧终态吞掉回读记录。</para>
    ///     <para>Records readback before presentation so the terminal transition preserves the final readback.</para>
    /// </summary>
    void IVideoFrameTick.OnDelivered(VideoFrameStamp stamp, VideoPresentationPath path)
    {
        if (_stopping || _pending != stamp || _session is null) return;
        CheckProgress();
        if (_stopping) return;
        bool readback = path == VideoPresentationPath.CpuReadback;
        if (stamp.FrameIndex <= _lastDelivered ||
            path != _submittedPath ||
            (!readback && (_arguments.ForceReadback || path != VideoPresentationPath.GpuShared)) ||
            (readback && !_session.Core.NotifyReadback(stamp.SessionId, stamp.FrameIndex)) ||
            !_session.Core.NotifyPresented(stamp.SessionId, stamp.FrameIndex))
        {
            Stop($"Invalid delivery for frame {stamp.FrameIndex} via {path}.");
            return;
        }

        if (readback) _readbacks++;
        else _shared++;
        if (_firstDelivered < 0)
        {
            _firstDelivered = stamp.FrameIndex;
            if (_pixelScene is not null) _firstDeliveredAt = _active.Elapsed;
        }
        _lastDelivered = stamp.FrameIndex;
        _lastPath = path;
        _pending = null;
    }

    /// <summary>
    ///     <para>通知播放核心当前暂存帧在 GPU 提交前被拒绝，并解除在途跟踪。</para>
    ///     <para>Notifies playback that the current staged frame was rejected before GPU submission and clears in-flight tracking.</para>
    /// </summary>
    void IVideoFrameTick.OnRejected(VideoFrameStamp stamp, string reason)
    {
        if (_stopping || _pending != stamp || _session is null) return;
        if (_submittedPath != VideoPresentationPath.None ||
            !_session.Core.NotifyRejected(stamp.SessionId, stamp.FrameIndex, reason))
        {
            Stop($"Invalid rejection for frame {stamp.FrameIndex}: {reason}");
            return;
        }

        _gpuRejected++;
        _pending = null;
        CheckProgress();
    }

    /// <summary>
    ///     <para>仅接受当前在途帧的失败。</para>
    ///     <para>Accepts failures only for the current in-flight frame.</para>
    /// </summary>
    void IVideoFrameTick.OnFailed(VideoFrameStamp stamp, string reason)
    {
        if (_pending == stamp) Stop(reason);
    }

    /// <summary>
    ///     <para>拦截首次关闭，保留原生窗口直至排空完成。</para>
    ///     <para>Defers the first close to keep the native window alive through teardown.</para>
    /// </summary>
    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_canClose) return;
        e.Cancel = true;
        Stop("Canceled by window close.");
    }

    /// <summary>
    ///     <para>退出当前渲染回调后异步回收会话，确认目标分离后释放引擎。</para>
    ///     <para>Releases the session outside the render callback and disposes the engine after confirmed detachment.</para>
    /// </summary>
    private async void Stop(string? failure)
    {
        if (_stopping) return;
        _stopping = true;
        _failure = failure;
        _watchdog.Stop();
        _active.Stop();
        PositionChanged -= OnScreenChanged;
        ScalingChanged -= OnScreenChanged;
        _view.SetRenderPaused(true);
        await Dispatcher.Yield();

        _view.FrameTick = null;
        TimeSpan limit = TimeSpan.FromSeconds(15);
        try
        {
            if (_session is not null)
            {
                _session.Cancel();
                await _session.DisposeAsync().AsTask().WaitAsync(limit);
            }
        }
        catch (Exception error)
        {
            _failure = $"{_failure} Session cleanup: {error.Message}";
        }

        CaptureValidation();
        try
        {
            await _view.BeginShutdownDrain().WaitAsync(limit);
            if (_engine.IsSharedTargetAttached || _engine.IsReadbackTargetAttached)
                throw new InvalidOperationException("Composition target still attached.");

            CaptureValidation();
            await Task.Run(_engine.Dispose).WaitAsync(limit);
            CaptureValidation();
            if (_engine.IsInitialized) _failure ??= "Engine disposal incomplete.";
        }
        catch (Exception error)
        {
            _failure = $"{_failure} Engine cleanup: {error.Message}";
            _view.AbandonForProcessExit();
        }

        PlaybackStatistics stats = _session?.Core.Statistics ?? default;
#if DEBUG
        if (_validation is not { ValidationEnabled: true }) _failure ??= "Vulkan validation disabled in Debug.";
#endif
        if (_validation is not { Errors: 0, Warnings: 0 })
            _failure ??= "Vulkan validation reported errors or warnings.";

        // 允许变帧率短片跳过迟到帧，但单次交付无法证明多帧播放。
        if (stats.FramesRead > 1 && stats.PresentedFrames < 2)
            _failure ??= "Multiple frames decoded but fewer than two distinct frames delivered.";

        // GPU 拒帧已经计入 Playback 暂存成功数，只有暂存拒帧需要另加。
        long stagingRejected = stats.RejectedFrames - _gpuRejected;
        if (_session?.Core.State != PlaybackState.Ended ||
            !stats.ProducerCompleted ||
            stats.Fault is not null ||
            stats.FramesRead <= 0 ||
            stats.FramesRead != stats.FramesEnqueued ||
            stagingRejected < 0 ||
            stats.FramesRead != stats.LateSkippedFrames + stats.SubmittedFrames + stagingRejected ||
            stats.LastFrameIndex != stats.FramesRead - 1 ||
            stats.UnpresentedReplacedFrames != 0 ||
            stats.QueueDepth != 0 ||
            _pending.HasValue ||
            !stats.LastFrameSubmitted ||
            stats.TerminalNotifications != 1 ||
            stats.OutstandingReferences != 0 ||
            stats.ProducerHeldReferences != 0 ||
            stats.ConsumerHeldReferences != 0 ||
            stats.CleanupFault is not null ||
            !stats.LastFrameConfirmed ||
            _lastDelivered < 0 ||
            _lastDelivered != stats.LastFrameIndex ||
            _submitted + _gpuRejected != stats.SubmittedFrames ||
            _submitted != stats.PresentedFrames ||
            _submitted != _shared + _readbacks ||
            _readbacks != stats.ReadbackFrames)
            _failure ??= stats.CleanupFault?.Message ?? stats.Fault?.Message ?? "Incomplete delivery or teardown.";

        if (!_arguments.MeetsSharedExpectation(_shared, _readbacks))
            _failure ??= $"Expected only GpuShared deliveries, got {_shared} shared and {_readbacks} readback.";
        if (_pixelScene is not null && _pixelEvidencePassed != true)
            _failure ??= _pixelEvidenceFailure ?? "Playback ended before foreground pixel evidence was captured.";

        WriteReport(_failure is null ? M8EntryPoint.PassExitCode : M8EntryPoint.RunFailedExitCode);
        _canClose = true;
        Close();
    }

    /// <summary>
    ///     <para>保存最近一次串行读取的验证层计数，清理超时后不再访问引擎。</para>
    ///     <para>Keeps the latest serialized validation snapshot without touching the engine after a cleanup timeout.</para>
    /// </summary>
    private void CaptureValidation()
    {
        var diagnostics = _engine.Diagnostics;
        _validation = new M8ValidationCounts(diagnostics.ValidationEnabled, diagnostics.ValidationErrorCount,
                                             diagnostics.ValidationWarningCount, diagnostics.LastError);
    }

    /// <summary>
    ///     <para>独占创建终态报告，写入失败时保留非零退出码。</para>
    ///     <para>Creates a new terminal report and preserves a nonzero exit code on write failure.</para>
    /// </summary>
    private void WriteReport(int exitCode)
    {
        try
        {
            PlaybackStatistics stats = _session?.Core.Statistics ?? default;
            using var stream = new FileStream(_arguments.ReportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            json.WriteString("mode", "window");
            json.WriteBoolean("audioOutputOpened", false);
            json.WriteString("input", _arguments.InputPath);
            json.WriteString("screen", _arguments.ScreenSelector);
            json.WriteString("actualScreenBounds", _actualBounds?.ToString());
            if (_actualBounds.HasValue && double.IsFinite(_actualScale)) json.WriteNumber("actualScreenScale", _actualScale);
            else json.WriteNull("actualScreenScale");
            if (_validation is { } validation)
            {
                json.WriteBoolean("validationEnabled", validation.ValidationEnabled);
                json.WriteNumber("validationErrorCount", validation.Errors);
                json.WriteNumber("validationWarningCount", validation.Warnings);
                json.WriteString("lastEngineError", validation.LastError);
            }
            json.WriteBoolean("forceReadback", _arguments.ForceReadback);
            json.WriteBoolean("expectShared", _arguments.ExpectShared);
            if (_pixelScene is not null)
            {
                if (_pixelEvidencePassed is { } passed) json.WriteBoolean("pixelEvidencePassed", passed);
                else json.WriteNull("pixelEvidencePassed");
                json.WriteString("pixelEvidenceFailure", _pixelEvidenceFailure);
                _pixelScene.WriteEvidence(json);
            }
            json.WriteNumber("timeoutMilliseconds", _arguments.TimeoutMilliseconds ?? M8Arguments.DefaultTimeoutMilliseconds);
            json.WriteNumber("activeMilliseconds", _active.ElapsedMilliseconds);
            json.WriteNumber("suspensions", _suspensions);
            json.WriteNumber("sessionId", _session?.SessionId ?? 0);
            json.WriteString("state", _session?.Core.State.ToString() ?? "NotStarted");
            json.WriteString("presentationPath", _lastPath.ToString());
            json.WriteString("lastSubmittedPath", _submittedPath.ToString());
            json.WriteNumber("firstDeliveredFrameIndex", _firstDelivered);
            json.WriteNumber("lastDeliveredFrameIndex", _lastDelivered);
            json.WriteNumber("lastFrameIndex", _session is null ? -1 : stats.LastFrameIndex);
            json.WriteNumber("pendingFrameIndex", _pending?.FrameIndex ?? -1);
            json.WriteBoolean("lastFrameConfirmed", stats.LastFrameConfirmed);
            json.WriteNumber("framesRead", stats.FramesRead);
            json.WriteNumber("framesEnqueued", stats.FramesEnqueued);
            json.WriteNumber("unpresentedReplacedFrames", stats.UnpresentedReplacedFrames);
            json.WriteNumber("peakQueueDepth", stats.PeakQueueDepth);
            json.WriteBoolean("producerCompleted", stats.ProducerCompleted);
            json.WriteBoolean("lastFrameSubmitted", stats.LastFrameSubmitted);
            json.WriteNumber("lateSkippedFrames", stats.LateSkippedFrames);
            json.WriteNumber("rejectedFrames", stats.RejectedFrames);
            json.WriteNumber("stagingRejectedFrames", stats.RejectedFrames - _gpuRejected);
            json.WriteNumber("gpuRejectedFrames", _gpuRejected);
            json.WriteNumber("skippedTicks", _skipped);
            json.WriteNumber("submittedFrames", stats.SubmittedFrames);
            json.WriteNumber("gpuSubmittedFrames", _submitted);
            json.WriteNumber("presentedFrames", stats.PresentedFrames);
            json.WriteNumber("sharedFrames", _shared);
            json.WriteNumber("readbackFrames", stats.ReadbackFrames);
            json.WriteNumber("outstandingReferences", stats.OutstandingReferences);
            json.WriteNumber("producerHeldReferences", stats.ProducerHeldReferences);
            json.WriteNumber("consumerHeldReferences", stats.ConsumerHeldReferences);
            json.WriteNumber("queueDepth", stats.QueueDepth);
            json.WriteNumber("terminalNotifications", stats.TerminalNotifications);
            json.WriteString("failure", _failure);
            json.WriteString("cleanupFault", stats.CleanupFault?.Message);
            json.WriteNumber("exitCode", exitCode);
            json.WriteEndObject();
            Program.SelfTestExitCode = exitCode;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            Program.SelfTestExitCode = M8EntryPoint.RunFailedExitCode;
        }
    }
}
