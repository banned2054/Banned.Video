using Android.Util;
using Avalonia.Threading;
using Banned.Video.FFmpeg.Models;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Android.Services.M9;
using Banned.Video.Vulkan.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Banned.Video.Sandbox.Android.Presentation.Controls;

internal sealed partial class PlaybackPage
{
    private static readonly long AndroidAudioClockTimeoutTicks = TimeSpan.FromMilliseconds(1000).Ticks;
    private AvPlaybackSession? _avSession;
    private volatile AAudioOutput? _audioOutput;
    private SystemPlaybackClock? _audioClock;
    private AndroidAudioSessionPolicy? _audioPolicy;
    private WeakReference<PlaybackActivity>? _boundActivity;
    private bool _audioBound;
    private bool _audioBindFailed;
    private long _audioTickCount, _audioTickTotalTicks, _audioTickMaxTicks, _audioQueryCount;
    private double _audioQueryTotalMs, _audioQueryMaxMs;

    /// <summary>
    ///     <para>当前活跃会话的唯一编号；无活跃会话时为空。</para>
    ///     <para>Unique identifier of the active playback session, or null when idle.</para>
    /// </summary>
    private long? ActiveSessionId => _session?.SessionId ?? _avSession?.SessionId;

    /// <summary>
    ///     <para>是否存在活跃的视频或双轨会话。</para>
    ///     <para>Whether either a video-only or dual-track session is currently active.</para>
    /// </summary>
    private bool HasActiveSession => _session is not null || _avSession is not null;

    /// <summary>
    ///     <para>当前活跃会话的生命周期状态。</para>
    ///     <para>Lifecycle state of the active playback session.</para>
    /// </summary>
    private PlaybackState? ActiveSessionState => _session?.Core.State ?? _avSession?.State;

    /// <summary>
    ///     <para>当前活跃会话是否尚未完成。</para>
    ///     <para>Whether the active playback session has not yet completed.</para>
    /// </summary>
    private bool IsActiveSessionRunning =>
        _session is { Completion.IsCompleted: false } || _avSession is { Completion.IsCompleted: false };

    /// <summary>
    ///     <para>双轨有音轨模式下当前是否处于策略阻塞或暂停状态。</para>
    ///     <para>Whether dual-track audio playback is currently blocked or paused by session policy.</para>
    /// </summary>
    private bool IsAudioPlaybackBlocked =>
        _avSession is { HasAudio: true } && _audioPolicy is { Decision.ShouldPlay: false };

    /// <summary>
    ///     <para>在 opt-in 音频模式下建立并打开双轨会话，保留 AAudio 输出与策略对象等待协调器就绪后绑定宿主。</para>
    ///     <para>Creates and opens the dual-track session in opt-in audio mode, deferring host binding until the coordinator is committed.</para>
    /// </summary>
    private async Task<bool> StartAudioSessionAsync(
        string path, VulkanRenderEngine engine, TaskCompletionSource<string> stop)
    {
#if M85_ACCEPTANCE
        if (PlaybackActivity.SoakSeconds > 0)
            Log.Warn(LogTag, "SoakSeconds ignored when audio=true.");
#endif
        var clock = new SystemPlaybackClock();
        _audioClock = clock;
        _audioPolicy = new AndroidAudioSessionPolicy();
        _audioPolicy.SetPlayIntent(true);
        _audioOutput = null;
        _boundActivity = null;
        _audioBound = false;
        _audioBindFailed = false;
        _audioTickCount = _audioTickTotalTicks = _audioTickMaxTicks = _audioQueryCount = 0;
        _audioQueryTotalMs = _audioQueryMaxMs = 0;
        // 移动 GPU/Skia 冷启动首帧初始化可能阻塞 UI 线程 350–620 ms，适度放宽采样间隔并保留真实设备卡死超时。
        var audioOptions = new PlaybackCoreOptions
        {
            QueueCapacity = _options.QueueCapacity,
            DeliveryConfirmation = _options.DeliveryConfirmation,
            DeliveryTimeoutTicks = _options.DeliveryTimeoutTicks,
            AudioClockTimeoutTicks = AndroidAudioClockTimeoutTicks
        };
        _avSession = AvPlaybackSession.Create(
            path,
            engine,
            () => _audioOutput = new AAudioOutput(clock),
            clock,
            audioOptions,
            beforeSubmit: frame => engine.SetSampleAspectRatio(
                frame.SarNumerator, frame.SarDenominator, frame.Color.ChromaLocation));

        Task<MediaTrackSnapshot> opening = _avSession.OpeningAsync();
        await Task.WhenAny(opening, stop.Task);
        if (stop.Task.IsCompleted)
        {
            _ = opening.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }
        await opening;
        Log.Info(LogTag, $"Start session={_avSession.SessionId} file={path} audio={_avSession.HasAudio} audioTrack={_avSession.SelectedAudioIndex}");
        return true;
    }

    /// <summary>
    ///     <para>在 UI 线程节拍中确保有音轨会话已绑定宿主焦点后才允许推进；绑定失败时终止会话避免每帧重试。</para>
    ///     <para>Ensures host focus is bound on the UI thread before ticking an audio session, failing the stop signal rather than retrying every frame.</para>
    /// </summary>
    private bool TryBindAudioSession()
    {
        if (_avSession is null || !_avSession.HasAudio || _audioBound) return true;
        if (_audioBindFailed) return false;
        if (_avSession.AudioCoordinator is not { } coordinator) return true;
        if (_audioPolicy is null || !_attached || !_resumed || !IsLoaded || !_audioPolicy.WantsPlay ||
            _audioOutput is not { IsOpen: true } output)
            return false;

        MediaTrackInfo? selected = FindSelectedAudioTrack(_avSession);
        if (selected is null)
        {
            _audioBindFailed = true;
            Log.Error(LogTag, $"AudioBindFailed session={_avSession.SessionId} missing track={_avSession.SelectedAudioIndex}");
            _stop?.TrySetResult("AudioBindFailed");
            return false;
        }

        try
        {
            if (PlaybackActivity.TryBindM9AudioSession(
                    this, selected, _audioPolicy, coordinator, output, ApplyAudioPolicy, out PlaybackActivity? boundActivity))
            {
                _boundActivity = new WeakReference<PlaybackActivity>(boundActivity!);
                _audioBound = true;
                Log.Info(LogTag, $"AudioBound session={_avSession.SessionId} track={selected.Index} format={_avSession.NegotiatedAudioFormat}");
                return true;
            }

            _audioBindFailed = true;
            Log.Error(LogTag, $"AudioBindFailed session={_avSession.SessionId} host activity unavailable.");
            _stop?.TrySetResult("AudioBindFailed");
            return false;
        }
        catch (Exception error)
        {
            _audioBindFailed = true;
            Log.Error(LogTag, $"AudioBindFailed session={_avSession.SessionId} {error}");
            _stop?.TrySetResult($"AudioBindFailed error={error.Message}");
            return false;
        }
    }

    /// <summary>
    ///     <para>统一应用音频会话策略：先冻结/解冻解复用包队列，再同步协调器与输出增益/静音，并在 UI 线程对齐暂停态与计时器。</para>
    ///     <para>Applies audio session policy uniformly: freezes/unfreezes packet queues first, then syncs coordinator and output gain/mute, and aligns UI state and clock on the UI thread.</para>
    /// </summary>
    private void ApplyAudioPolicy()
    {
        AvPlaybackSession? session = _avSession;
        AndroidAudioSessionPolicy? policy = _audioPolicy;
        if (session is null || policy is null) return;

        AndroidAudioDecision decision = policy.Decision;
        // 先同步包队列停滞冻结态，再由策略还原协调器独立的 paused/blocked 状态与 AAudio 增益/静音。
        session.SetPaused(!decision.ShouldPlay);
        if (session.AudioCoordinator is { } coordinator && _audioOutput is { IsOpen: true } output)
            policy.ApplyTo(coordinator, output);

        if (Dispatcher.UIThread.CheckAccess())
            SyncAudioPolicyUi(policy, decision);
        else
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_avSession, session) && ReferenceEquals(_audioPolicy, policy))
                    SyncAudioPolicyUi(policy, policy.Decision);
            });
    }

    /// <summary>
    ///     <para>在 UI 线程同步暂停按钮文案、暂停标志与进度计时器。</para>
    ///     <para>Synchronizes pause caption, pause flag and progress clock on the UI thread.</para>
    /// </summary>
    private void SyncAudioPolicyUi(AndroidAudioSessionPolicy policy, AndroidAudioDecision decision)
    {
        if (!policy.WantsPlay)
        {
            _paused = true;
            _caption.Text = "Resume";
        }
        else
        {
            _paused = false;
            _caption.Text = "Pause";
        }

        if (decision.ShouldPlay) _clock.Start();
        else _clock.Stop();
    }

    /// <summary>
    ///     <para>按 SelectedAudioIndex 精确查找已选中的音轨元数据，避免盲取首条音轨或产生 LINQ 分配。</para>
    ///     <para>Locates the selected audio track metadata by SelectedAudioIndex without taking the first audio track or allocating via LINQ.</para>
    /// </summary>
    private static MediaTrackInfo? FindSelectedAudioTrack(AvPlaybackSession session)
    {
        int selectedIndex = session.SelectedAudioIndex;
        IReadOnlyList<MediaTrackInfo>? tracks = session.Tracks?.Tracks;
        if (selectedIndex < 0 || tracks is null) return null;
        for (int i = 0; i < tracks.Count; i++)
        {
            MediaTrackInfo track = tracks[i];
            if (track.Kind == MediaTrackKind.Audio && track.Index == selectedIndex) return track;
        }
        return null;
    }

    /// <summary>
    ///     <para>将触控暂停/恢复同步至当前视频或双轨会话；耳机拔出态拒绝误恢复，失焦恢复时经绑定活动重新申请焦点。</para>
    ///     <para>Applies touch pause/resume to the active session, refusing resume while noisy-unplugged and reacquiring focus via the bound activity when needed.</para>
    /// </summary>
    private void ApplyTouchPause(bool paused)
    {
        if (_session is not null)
        {
            _paused = paused;
            if (_paused)
            {
                _session.Core.Suspend();
                _clock.Stop();
            }
            else
            {
                _session.Core.Resume();
                _clock.Start();
            }
            _caption.Text = _paused ? "Resume" : "Pause";
            return;
        }

        if (_avSession is null) return;
        if (!_avSession.HasAudio || _audioPolicy is null)
        {
            _paused = paused;
            if (_paused) _clock.Stop();
            else _clock.Start();
            _avSession.SetPaused(_paused);
            _caption.Text = _paused ? "Resume" : "Pause";
            return;
        }

        if (!paused && _audioPolicy.Route == AndroidRouteState.NoisyUnplugged)
        {
            _paused = true;
            _caption.Text = "Resume";
            _clock.Stop();
            return;
        }

        if (paused)
        {
            _audioPolicy.SetPlayIntent(false);
            ApplyAudioPolicy();
            return;
        }

        _audioPolicy.SetPlayIntent(true);
        if (_audioBound && _audioPolicy.Focus != AndroidAudioFocusState.Granted && ReacquireAudioFocus())
            return;
        ApplyAudioPolicy();
    }

    /// <summary>
    ///     <para>通过绑定时持有的活动弱引用重新申请音频焦点，避免依赖易被重建覆写的全局当前活动引用。</para>
    ///     <para>Reacquires audio focus through the bound activity weak reference instead of relying on a mutable global current activity.</para>
    /// </summary>
    private bool ReacquireAudioFocus() =>
        _boundActivity is { } weak &&
        weak.TryGetTarget(out PlaybackActivity? activity) &&
        activity.ReacquireAudioFocusIfBound(this);

    /// <summary>
    ///     <para>同步解除宿主音频焦点与广播接收器绑定；必须在关闭会话与 AAudio 输出前调用。</para>
    ///     <para>Synchronously unbinds host audio focus and broadcast receivers; must run before closing the session and AAudio output.</para>
    /// </summary>
    private void UnbindAudioSession()
    {
        if (_boundActivity is { } weak)
        {
            _boundActivity = null;
            if (weak.TryGetTarget(out PlaybackActivity? activity))
                activity.UnbindM9AudioSessionIfBound(this);
        }
        else
        {
            PlaybackActivity.UnbindM9AudioSessionIfCurrent(this);
        }
        _audioBound = false;
    }

    /// <summary>
    ///     <para>释放双轨会话并核对终态、清理故障、残留帧引用、调度队列与视频桥接队列深度。</para>
    ///     <para>Disposes the dual-track session and checks completion, cleanup faults, outstanding references, scheduler queue and video bridge depth.</para>
    /// </summary>
    private async Task<bool> DisposeAudioSessionAsync()
    {
        AvPlaybackSession session = _avSession!;
        if (session.State == PlaybackState.Faulted) LogAudioClockDiagnostic(session);
        LogAudioOutputSummary(session);
        await session.DisposeAsync();
        Report("Terminal");
        if (!session.Completion.IsCompleted)
            throw new InvalidOperationException("Session still running. Engine retained.");

        PlaybackStatistics stats = session.Statistics;
        if (stats.CleanupFault is not null ||
            stats.Fault?.Stage == PlaybackFaultStage.Cleanup ||
            stats.OutstandingReferences != 0 ||
            stats.QueueDepth != 0 ||
            session.VideoBridgeQueuedCount != 0)
        {
            Log.Error(LogTag, $"Session cleanup failed session={session.SessionId} Session cleanup incomplete.");
            return false;
        }
        return true;
    }

    /// <summary>
    ///     <para>仅在会话故障退出时输出一次 AAudio 时钟与快照诊断，绝不逐帧刷屏。</para>
    ///     <para>Logs a single AAudio clock and snapshot diagnostic line only on faulted session exit.</para>
    /// </summary>
    private void LogAudioClockDiagnostic(AvPlaybackSession session)
    {
        AAudioOutput? output = _audioOutput;
        AudioPositionSnapshot snap = output is not null ? output.LastPositionSnapshot : default;
        long nowTicks = _audioClock?.Now ?? 0;
        double ageMs = (nowTicks - snap.SampledAtClockTicks) / (double)TimeSpan.TicksPerMillisecond;
        Log.Warn(LogTag,
            $"AudioClockDiag session={session.SessionId} clockState={session.AudioCoordinator?.ClockState} " +
            $"lastReliability={snap.Reliability} lastSource={snap.Source} pos={snap.Position} " +
            $"sampledAtTicks={snap.SampledAtClockTicks} nowTicks={nowTicks} ageMs={ageMs:F1} failureKind={output?.FailureKind}");
    }

    /// <summary>
    ///     <para>推进双轨会话节拍并以零分配标量累计单拍耗时与设备位置查询耗时。</para>
    ///     <para>Advances the dual-track session tick and accumulates tick and device query timings with zero allocations.</para>
    /// </summary>
    private PlaybackTickResult TickAudioSession()
    {
        long start = Stopwatch.GetTimestamp();
        PlaybackTickResult result = _avSession!.Tick(out double queryMs);
        long elapsed = Stopwatch.GetTimestamp() - start;
        _audioTickCount++;
        _audioTickTotalTicks += elapsed;
        if (elapsed > _audioTickMaxTicks) _audioTickMaxTicks = elapsed;
        if (!double.IsNaN(queryMs))
        {
            _audioQueryCount++;
            _audioQueryTotalMs += queryMs;
            if (queryMs > _audioQueryMaxMs) _audioQueryMaxMs = queryMs;
        }
        return result;
    }

    /// <summary>
    ///     <para>在会话退出时输出一次 AAudio 欠载、暂停、消费帧数与节拍/查询耗时摘要。</para>
    ///     <para>Logs a single summary of AAudio underruns, pauses, frame counts and tick/query timings at session exit.</para>
    /// </summary>
    private void LogAudioOutputSummary(AvPlaybackSession session)
    {
        if (_audioOutput is not { } output) return;
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        double avgTickMs = _audioTickCount > 0 ? _audioTickTotalTicks * ticksToMs / _audioTickCount : 0;
        double maxTickMs = _audioTickMaxTicks * ticksToMs;
        double avgQueryMs = _audioQueryCount > 0 ? _audioQueryTotalMs / _audioQueryCount : 0;
        AudioCoordinatorTimingDiagnostics timing = session.AudioCoordinator?.GetTimingDiagnostics() ?? default;
        double lockWaitMs = timing.TickCalls > 0 ? timing.TickLockWaitTicks * ticksToMs / timing.TickCalls : 0;
        double sampleMs = timing.TickCalls > 0 ? timing.TickSampleTicks * ticksToMs / timing.TickCalls : 0;
        double pumpMs = timing.TickCalls > 0 ? timing.TickPumpTicks * ticksToMs / timing.TickCalls : 0;
        double videoMs = timing.TickCalls > 0 ? timing.TickVideoTicks * ticksToMs / timing.TickCalls : 0;
        double twHoldMs = timing.TryWriteCalls > 0 ? timing.TryWriteHoldTicks * ticksToMs / timing.TryWriteCalls : 0;
        double twSampleMs = timing.TryWriteSamples > 0 ? timing.TryWriteSampleTicks * ticksToMs / timing.TryWriteSamples : 0;
        var aaudioTiming = output.GetTimingSummary();
        Log.Info(LogTag,
            $"AudioSummary session={session.SessionId} audioUnder={output.UnderrunFrames} " +
            $"audioPauses={output.PauseCount} audioConsumed={output.ConsumedFrames} audioSubmitted={output.SubmittedFrames} " +
            $"audioCap={output.StreamCapacityFrames} audioBurst={output.BurstFrames} audioChunk={output.PumpChunkFrames} " +
            $"audioMaxBuffered={output.MaxBufferedInDeviceFrames} " +
            $"avgTickMs={avgTickMs:F2} maxTickMs={maxTickMs:F2} avgQueryMs={avgQueryMs:F2} maxQueryMs={_audioQueryMaxMs:F2} queries={_audioQueryCount} " +
            $"lockWaitMs={lockWaitMs:F2} sampleMs={sampleMs:F2} pumpMs={pumpMs:F2} videoMs={videoMs:F2} " +
            $"tryWrites={timing.TryWriteCalls} twSamples={timing.TryWriteSamples} twZero={timing.TryWriteZeroCalls} " +
            $"twHoldMs={twHoldMs:F2} twSampleMs={twSampleMs:F2} " +
            $"wrAvgMs={aaudioTiming.WriteAvgMs:F2} wrMaxMs={aaudioTiming.WriteMaxMs:F2} " +
            $"nsAvgMs={aaudioTiming.NativeSampleAvgMs:F2} nsMaxMs={aaudioTiming.NativeSampleMaxMs:F2} " +
            $"invAvgMs={aaudioTiming.InvokeWaitAvgMs:F2} invMaxMs={aaudioTiming.InvokeWaitMaxMs:F2}");
    }

    /// <summary>
    ///     <para>在引擎释放完成后清空双轨会话与音频宿主对象引用。</para>
    ///     <para>Clears dual-track session and audio host references after engine disposal completes.</para>
    /// </summary>
    private void ClearAudioSessionReferences()
    {
        _avSession = null;
        _audioOutput = null;
        _audioClock = null;
        _audioPolicy = null;
        _boundActivity = null;
        _audioBound = false;
        _audioBindFailed = false;
        _audioTickCount = _audioTickTotalTicks = _audioTickMaxTicks = _audioQueryCount = 0;
        _audioQueryTotalMs = _audioQueryMaxMs = 0;
    }

    /// <summary>
    ///     <para>向当前活跃会话上报回读完成。</para>
    ///     <para>Reports readback completion to the active session.</para>
    /// </summary>
    private bool NotifyActiveReadback(long sessionId, long frameIndex) =>
        _session is not null
            ? _session.Core.NotifyReadback(sessionId, frameIndex)
            : _avSession!.NotifyReadback(sessionId, frameIndex);

    /// <summary>
    ///     <para>向当前活跃会话上报帧已呈现。</para>
    ///     <para>Reports frame presentation confirmation to the active session.</para>
    /// </summary>
    private bool NotifyActivePresented(long sessionId, long frameIndex) =>
        _session is not null
            ? _session.Core.NotifyPresented(sessionId, frameIndex)
            : _avSession!.NotifyPresented(sessionId, frameIndex);

    /// <summary>
    ///     <para>向当前活跃会话上报帧被呈现端拒绝。</para>
    ///     <para>Reports frame rejection to the active session.</para>
    /// </summary>
    private bool NotifyActiveRejected(long sessionId, long frameIndex, string reason) =>
        _session is not null
            ? _session.Core.NotifyRejected(sessionId, frameIndex, reason)
            : _avSession!.NotifyRejected(sessionId, frameIndex, reason);
}
