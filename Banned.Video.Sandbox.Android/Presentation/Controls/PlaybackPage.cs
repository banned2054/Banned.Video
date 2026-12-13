using Android.Util;
using Avalonia.Controls;
using Avalonia.Threading;
using Banned.Video.Avalonia.Models;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Playback;
using Banned.Video.Playback.Services;
using Banned.Video.Vulkan.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace Banned.Video.Sandbox.Android.Presentation.Controls;

/// <summary>
///     <para>仅在已附着且位于前台时播放本地样本。</para>
///     <para>Plays the local sample only while attached and in the foreground.</para>
/// </summary>
internal sealed class PlaybackPage : Border, IVideoFrameTick
{
    private const string LogTag = "BannedM8";
    private static readonly object SampleLock = new();
    private static Task<string>? _sample;
    private readonly VideoView _view = new();
    private readonly PlaybackCoreOptions _options = new() { DeliveryConfirmation = PlaybackDeliveryConfirmation.Presented };
    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _monitor = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _attached;
    private bool _resumed;
    private TaskCompletionSource<string>? _requested;
    private Task _drain = Task.CompletedTask;
    private bool _cleanupFailed;
    private TaskCompletionSource<string>? _stop;
    private VideoPlaybackSession? _session;
    private VideoFrameStamp? _pending;
    private TimeSpan _pendingSince;
    private VideoPresentationPath _submittedPath;
    private VideoPresentationPath _path;
    private long _first;
    private long _last;
    private long _accepted;

    /// <summary>
    ///     <para>绑定可视树生命周期和进度采样。</para>
    ///     <para>Connects visual tree lifetime and progress sampling.</para>
    /// </summary>
    internal PlaybackPage()
    {
        Child = _view;
        AttachedToVisualTree += (_, _) => UpdateActivity("Attach", attached: true);
        DetachedFromVisualTree += (_, _) => UpdateActivity("Detach", attached: false);
        _monitor.Tick += (_, _) =>
        {
            Report("Progress");
            if (_pending.HasValue && (_clock.Elapsed - _pendingSince).Ticks >= _options.DeliveryTimeoutTicks)
                _stop?.TrySetResult($"DeliveryTimeout frame={_pending.Value.FrameIndex}");
            else if (_clock.Elapsed >= TimeSpan.FromSeconds(120))
                _stop?.TrySetResult($"Timeout error={_view.LastPresentationError}");
            else if (_session?.Core.State == PlaybackState.Faulted)
                _stop?.TrySetResult("Faulted");
        };
    }

    /// <summary>
    ///     <para>同步活动的前台状态。</para>
    ///     <para>Updates the activity foreground state.</para>
    /// </summary>
    internal void SetResumed(bool resumed) => UpdateActivity(resumed ? "Resume" : "Pause", resumed: resumed);

    /// <summary>
    ///     <para>串行排空旧会话，忽略排空期间失效的启动请求。</para>
    ///     <para>Serializes cleanup and skips starts invalidated during a drain.</para>
    /// </summary>
    private void UpdateActivity(string reason, bool? attached = null, bool? resumed = null)
    {
        _attached = attached ?? _attached;
        _resumed = resumed ?? _resumed;
        Log.Info(LogTag, $"{reason} session={_session?.SessionId} attached={_attached} resumed={_resumed}");
        if (!_attached || !_resumed)
        {
            // 解除 FrameTick 可能同步触发 OnFailed，先保留生命周期停止原因。
            _requested?.TrySetResult(reason);
            _requested = null;
            _view.SetRenderPaused(true);
            _view.FrameTick = null;
            return;
        }

        if (_requested is not null) return;
        _requested = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _drain = PlayAsync(_drain, _requested);
    }

    /// <summary>
    ///     <para>各页面共享复制任务，失败后由下次请求重试。</para>
    ///     <para>Shares the copy task across pages and retries on the next request after failure.</para>
    /// </summary>
    private static Task<string> GetSampleAsync()
    {
        lock (SampleLock)
        {
            if (_sample is null or { IsFaulted: true } or { IsCanceled: true })
                _sample = Task.Run(CopySample);
            return _sample;
        }
    }

    /// <summary>
    ///     <para>复制样本供解码器按路径打开。</para>
    ///     <para>Copies the asset for path-based decoding.</para>
    /// </summary>
    private static string CopySample()
    {
        var context = global::Android.App.Application.Context;
        string path = Path.Combine(context.FilesDir!.AbsolutePath, "sample.mkv");
        using var input = context.Assets!.Open("sample.mkv");
        using var output = File.Create(path);
        input.CopyTo(output);
        return path;
    }

    /// <summary>
    ///     <para>等待节拍或生命周期请求结束，随后排空并释放。</para>
    ///     <para>Waits for a tick or lifecycle stop, then drains and disposes resources.</para>
    /// </summary>
    private async Task PlayAsync(Task previous, TaskCompletionSource<string> stop)
    {
        await previous;
        if (stop.Task.IsCompleted) return;
        if (_cleanupFailed)
        {
            Log.Error(LogTag, "Restart blocked after cleanup failure.");
            return;
        }
        // 旧视图清除 FrameTick 时仍可能回调 OnFailed，排空后才切换回调所属会话。
        _stop = stop;
        var engine = new VulkanRenderEngine();
        try
        {
            string path = await GetSampleAsync();
            if (stop.Task.IsCompleted) return;
            _first = _last = -1;
            _accepted = 0;
            _pending = null;
            _path = VideoPresentationPath.None;
            engine.Initialize();
            _session = VideoPlaybackSession.Create(path, engine, new SystemPlaybackClock(), _options, frame =>
                engine.SetSampleAspectRatio(frame.SarNumerator, frame.SarDenominator, frame.Color.ChromaLocation));
            _view.FrameTick = this;
            _view.Engine = engine;
            _view.SetRenderPaused(false);
            _clock.Restart();
            _monitor.Start();
            Log.Info(LogTag, $"Start session={_session.SessionId} file={path}");
            string reason = await stop.Task;
            Report($"Stop reason={reason}");
        }
        catch (Exception error)
        {
            Log.Error(LogTag, $"Playback failed {error}");
        }
        finally
        {
            _monitor.Stop();
            _view.SetRenderPaused(true);
            _view.FrameTick = null;
            Task cleanup = CleanupAsync(engine);
            try
            {
                await cleanup.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException error)
            {
                _cleanupFailed = true;
                string stage = _session is { Completion.IsCompleted: false } ? "Session" : "Engine";
                Log.Error(LogTag, $"{stage} cleanup failed session={_session?.SessionId} {error}");
                await cleanup;
            }
            _stop = null;
        }
    }

    /// <summary>
    ///     <para>持有本轮资源，直至会话和呈现目标排空后释放引擎。</para>
    ///     <para>Owns the engine until the session and presentation target drain, then disposes it.</para>
    /// </summary>
    private async Task CleanupAsync(VulkanRenderEngine engine)
    {
        string stage = "Session";
        try
        {
            if (_session is not null)
            {
                await _session.DisposeAsync();
                Report("Terminal");
                if (!_session.Completion.IsCompleted)
                    throw new InvalidOperationException("Session still running. Engine retained.");

                var stats = _session.Core.Statistics;
                if (stats.CleanupFault is not null ||
                    stats.Fault?.Stage == PlaybackFaultStage.Cleanup ||
                    stats.OutstandingReferences != 0 ||
                    stats.QueueDepth != 0)
                {
                    _cleanupFailed = true;
                    Log.Error(LogTag, $"Session cleanup failed session={_session.SessionId} Session cleanup incomplete.");
                }
            }

            stage = "Engine";
            await _view.DetachEngineAsync();
            if (_view.IsCompositionAttached || engine.IsSharedTargetAttached || engine.IsReadbackTargetAttached)
                throw new InvalidOperationException("Composition target still attached.");
            await Task.Run(engine.Dispose);
            if (engine.IsInitialized) throw new InvalidOperationException("Engine disposal incomplete.");
            string result = _cleanupFailed ? "CleanupFailed" : "Drained";
            Log.Info(LogTag, $"{result} session={_session?.SessionId} attached={_view.IsCompositionAttached} disposed={!engine.IsInitialized}");
            _session = null;
        }
        catch (Exception error)
        {
            _cleanupFailed = true;
            Log.Error(LogTag, $"{stage} cleanup failed session={_session?.SessionId} {error}");
        }
    }

    /// <summary>
    ///     <para>记录解码、交付与资源归还的同一份快照。</para>
    ///     <para>Logs a snapshot of decoding, delivery and reference ownership.</para>
    /// </summary>
    private void Report(string stage)
    {
        if (_session is null) return;
        var core = _session.Core;
        var s = core.Statistics;
        Log.Info(LogTag, $"{stage} session={_session.SessionId} ms={_clock.ElapsedMilliseconds} state={core.State} path={_path} " +
                      $"read={s.FramesRead} enqueued={s.FramesEnqueued} skipped={s.LateSkippedFrames} rejected={s.RejectedFrames} " +
                      $"submitted={s.SubmittedFrames} accepted={_accepted} delivered={s.PresentedFrames} readback={s.ReadbackFrames} " +
                      $"first={_first} last={_last} sourceLast={s.LastFrameIndex} confirmed={s.LastFrameConfirmed} " +
                      $"queue={s.QueueDepth}/{s.QueueCapacity} peak={s.PeakQueueDepth} refs={s.OutstandingReferences} " +
                      $"producerDone={s.ProducerCompleted} notifications={s.TerminalNotifications} fault={s.Fault?.Message} cleanup={s.CleanupFault?.Message}");
    }

    /// <inheritdoc />
    bool IVideoFrameTick.BeforeRender(out VideoFrameStamp stamp)
    {
        stamp = default;
        if (_stop is null || _stop.Task.IsCompleted || _pending.HasValue || _session is null) return false;
        var tick = _session.Core.Tick();
        if (tick.Kind == PlaybackTickKind.FrameSubmitted)
        {
            stamp = new VideoFrameStamp(_session.SessionId, tick.FrameIndex);
            _pending = stamp;
            _pendingSince = _clock.Elapsed;
            _submittedPath = VideoPresentationPath.None;
            return true;
        }

        if (tick.Kind is PlaybackTickKind.Ended or PlaybackTickKind.Canceled or PlaybackTickKind.Faulted)
            _stop.TrySetResult(tick.Kind.ToString());
        return false;
    }

    /// <inheritdoc />
    void IVideoFrameTick.OnSubmitted(VideoFrameStamp stamp, VideoPresentationPath path)
    {
        if (_pending != stamp || _submittedPath != VideoPresentationPath.None) return;
        _submittedPath = path;
        _accepted++;
    }

    /// <inheritdoc />
    void IVideoFrameTick.OnDelivered(VideoFrameStamp stamp, VideoPresentationPath path)
    {
        if (_pending != stamp || _session is null || _stop is null || _stop.Task.IsCompleted) return;
        if (stamp.FrameIndex <= _last ||
            path != _submittedPath ||
            path is not (VideoPresentationPath.CpuReadback or VideoPresentationPath.GpuShared) ||
            (path == VideoPresentationPath.CpuReadback && !_session.Core.NotifyReadback(stamp.SessionId, stamp.FrameIndex)) ||
            !_session.Core.NotifyPresented(stamp.SessionId, stamp.FrameIndex))
        {
            _stop.TrySetResult($"InvalidDelivery frame={stamp.FrameIndex} path={path}");
            return;
        }

        if (_first < 0) _first = stamp.FrameIndex;
        _last = stamp.FrameIndex;
        _path = path;
        _pending = null;
    }

    /// <inheritdoc />
    void IVideoFrameTick.OnRejected(VideoFrameStamp stamp, string reason)
    {
        if (_pending != stamp || _session is null || _stop is null || _stop.Task.IsCompleted) return;
        if (_submittedPath != VideoPresentationPath.None ||
            !_session.Core.NotifyRejected(stamp.SessionId, stamp.FrameIndex, reason))
        {
            _stop.TrySetResult($"InvalidRejection frame={stamp.FrameIndex} error={reason}");
            return;
        }

        _pending = null;
    }

    /// <inheritdoc />
    void IVideoFrameTick.OnFailed(VideoFrameStamp stamp, string reason)
    {
        if (_pending == stamp) _stop?.TrySetResult($"Failed frame={stamp.FrameIndex} error={reason}");
    }

    /// <inheritdoc />
    void IVideoFrameTick.OnTickSkipped(VideoTickSkipReason reason)
    {
        if (reason == VideoTickSkipReason.SchedulingFailed) _stop?.TrySetResult("SchedulingFailed");
    }
}
