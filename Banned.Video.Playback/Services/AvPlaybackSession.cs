using Banned.Video.Core.Services;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>单次解复用双轨播放会话：统一持有解复用、格式协商、有界视频桥接、音频背压、在途节拍屏障与三态异步关闭顺序。</para>
///     <para>Single-demux dual-track playback session owning demuxing, format negotiation, bounded video bridging, audio backpressure, in-flight tick barrier and three-state async shutdown.</para>
/// </summary>
internal sealed class AvPlaybackSession : IAsyncDisposable
{
    private const long AudioGeneration = 1;
    private const int DefaultVideoQueueCapacity = 6;
    private static readonly AudioFormat DefaultRequestedAudioFormat = new(48000, 2, AudioSampleFormat.Float32);
    private static long s_nextSessionId;

    private readonly long _sessionId = Interlocked.Increment(ref s_nextSessionId);
    private readonly object _gate = new();
    private readonly object _audioWriteGate = new();
    private readonly string _path;
    private readonly Func<IAudioOutput> _audioOutputFactory;
    private readonly IFrameSubmitter<DecodedVideoFrame> _submitter;
    private readonly IPlaybackClock _clock;
    private readonly PlaybackCoreOptions _options;
    private readonly AudioFormat _requestedAudioFormat;
    private readonly MediaAvSource _source;
    private readonly AvVideoFrameSource _videoSource;
    private readonly AvStartupBuffer _startup;
    private readonly IAudioRouteHandler? _routeHandler;
    private readonly Action<AvSessionStage, CancellationToken>? _stageHook;
    private readonly Func<MediaAvOpenInfo, MediaAvOpenInfo>? _openInfoOverride;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<MediaTrackSnapshot> _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _demuxTask;

    private MediaTrackSnapshot? _tracks;
    private MediaAvOpenInfo? _openInfo;
    private long? _firstAudioBlockTicks;
    private IAudioOutput? _audioOutput;
    private AudioFormat? _negotiatedFormat;
    private AudioPlaybackCoordinator<DecodedVideoFrame>? _coordinator;
    private PlaybackCore<DecodedVideoFrame>? _videoCore;
    private AudioResampler? _blockConverter;
    private AudioFormat _blockConverterSrc, _blockConverterDst;
    private byte[]? _blockScratch;
    private AudioBlock? _adaptedSource;
    private AudioBlock? _adaptedBlock;
    private long _adaptedGen;
    private AudioFormat _adaptedFormat;
    private PlaybackFault? _fault;
    private PlaybackFault? _cleanupFault;
    private Task? _cleanupTask;
    private TaskCompletionSource? _ticksDrained;
    private int _activeTicks;
    private bool _hasAudio;
    private bool _audioOutputClosed;
    private bool _committing;
    private bool _started;
    private bool _paused;
    private bool _routeBlocked;
    private bool _stopping;
    private bool _workersJoined;
    private bool _videoCleaned;
    private bool _disposed;

    /// <summary>
    ///     <para>初始化会话状态并在专用长运行线程上启动解复用循环。</para>
    ///     <para>Initializes session state and starts the demux loop on a dedicated long-running thread.</para>
    /// </summary>
    private AvPlaybackSession(
        string path, IVideoRenderEngine engine, Func<IAudioOutput> audioOutputFactory, IPlaybackClock clock,
        PlaybackCoreOptions options, AudioFormat requestedAudioFormat, Action<DecodedVideoFrame>? beforeSubmit,
        PacketLimits? packetLimits, int videoBridgeCapacity, Action<AvSessionStage, CancellationToken>? stageHook,
        Func<MediaAvOpenInfo, MediaAvOpenInfo>? openInfoOverride, IAudioRouteHandler? routeHandler)
    {
        _path = path;
        _audioOutputFactory = audioOutputFactory;
        _submitter = new DecodedFrameSubmitter(engine, beforeSubmit);
        _clock = clock;
        _options = options;
        _requestedAudioFormat = requestedAudioFormat;
        _routeHandler = routeHandler;
        _stageHook = stageHook;
        _openInfoOverride = openInfoOverride;
        _source = new MediaAvSource(packetLimits);
        _videoSource = new AvVideoFrameSource(videoBridgeCapacity);
        _startup = new AvStartupBuffer(videoBridgeCapacity);
        _demuxTask = Task.Factory.StartNew(RunDemux, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    ///     <para>创建并立即在专用解复用线程上启动双轨或无音轨播放会话。</para>
    ///     <para>Creates and immediately starts a dual-track or video-only playback session on a dedicated demux thread.</para>
    /// </summary>
    internal static AvPlaybackSession Create(
        string path, IVideoRenderEngine engine, Func<IAudioOutput> audioOutputFactory, IPlaybackClock clock,
        PlaybackCoreOptions? options = null, AudioFormat? requestedAudioFormat = null,
        Action<DecodedVideoFrame>? beforeSubmit = null, PacketLimits? packetLimits = null,
        int videoBridgeCapacity = AvVideoFrameSource.DefaultCapacity,
        Action<AvSessionStage, CancellationToken>? stageHook = null,
        Func<MediaAvOpenInfo, MediaAvOpenInfo>? openInfoOverride = null,
        IAudioRouteHandler? routeHandler = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(audioOutputFactory);
        ArgumentNullException.ThrowIfNull(clock);
        var resolvedOptions = options ?? new PlaybackCoreOptions { QueueCapacity = DefaultVideoQueueCapacity };
        return new AvPlaybackSession(
            path, engine, audioOutputFactory, clock, resolvedOptions,
            requestedAudioFormat ?? DefaultRequestedAudioFormat, beforeSubmit, packetLimits,
            videoBridgeCapacity, stageHook, openInfoOverride, routeHandler);
    }

    /// <summary>
    ///     <para>跨会话唯一的会话编号。</para>
    ///     <para>Monotonic session identifier unique across sessions.</para>
    /// </summary>
    internal long SessionId => _sessionId;

    /// <summary>
    ///     <para>打开成功后的轨道快照。</para>
    ///     <para>Track snapshot after a successful open.</para>
    /// </summary>
    internal MediaTrackSnapshot? Tracks { get { lock (_gate) return _tracks; } }

    /// <summary>
    ///     <para>会话是否包含已启用的音轨。</para>
    ///     <para>Whether this session has an active audio track.</para>
    /// </summary>
    internal bool HasAudio { get { lock (_gate) return _hasAudio; } }

    /// <summary>
    ///     <para>实际选中的音频流索引；无音轨或尚未打开时为 -1。</para>
    ///     <para>Actually selected audio stream index, or -1 when absent or not yet opened.</para>
    /// </summary>
    internal int SelectedAudioIndex { get { lock (_gate) return _openInfo?.SelectedAudioIndex ?? -1; } }

    /// <summary>
    ///     <para>选流阶段被拒绝的音频候选流列表。</para>
    ///     <para>Audio candidate streams rejected during track selection.</para>
    /// </summary>
    internal IReadOnlyList<MediaTrackRejection> RejectedAudioCandidates
    {
        get { lock (_gate) return _openInfo?.RejectedAudioCandidates ?? []; }
    }

    /// <summary>
    ///     <para>首个实际解码音频帧的源音频格式元数据；尚未解码出帧时为空。</para>
    ///     <para>Source audio format metadata observed on the first decoded audio frame, or null before decoding any frame.</para>
    /// </summary>
    internal AudioSourceInfo? AudioSource => _source.AudioDecodedSourceInfo;

    /// <summary>
    ///     <para>音频解码过程中观察到的动态源格式变化次数。</para>
    ///     <para>Count of dynamic source audio format changes observed during decoding.</para>
    /// </summary>
    internal long AudioFormatChangeCount => _source.AudioFormatChangeCount;

    /// <summary>
    ///     <para>排除首次建锚与格式变化后的纯时间戳重锚次数。</para>
    ///     <para>Count of pure timestamp discontinuity reanchors excluding initial anchoring and format changes.</para>
    /// </summary>
    internal long AudioTimestampReanchorCount => _source.AudioTimestampReanchorCount;

    /// <summary>
    ///     <para>有效输入时间戳相对累计样本期望时间的最大绝对残差（毫秒）。</para>
    ///     <para>Maximum absolute residual in milliseconds between valid input timestamps and expected sample time.</para>
    /// </summary>
    internal double AudioMaxTimestampResidualMs => _source.AudioMaxTimestampResidualTicks / (double)TimeSpan.TicksPerMillisecond;

    /// <summary>
    ///     <para>首块解码音频的绝对起始媒体时间（百纳秒刻度）。</para>
    ///     <para>Absolute start media time of the first decoded audio block in 100 ns ticks.</para>
    /// </summary>
    internal long? FirstAudioBlockTicks { get { lock (_gate) return _firstAudioBlockTicks; } }

    /// <summary>
    ///     <para>首块解码音频相对共同原点的起始时间（百纳秒刻度）。</para>
    ///     <para>Start time of the first decoded audio block relative to the shared origin in 100 ns ticks.</para>
    /// </summary>
    internal long? FirstAudioRelativeTicks
    {
        get
        {
            lock (_gate)
                return _started && _hasAudio && _firstAudioBlockTicks.HasValue
                    ? _firstAudioBlockTicks.Value - _startup.OriginTicks
                    : null;
        }
    }

    /// <summary>
    ///     <para>音频输出协商后的当前有效格式（含路由切换后重协商的格式）；无音轨时为空。</para>
    ///     <para>Active negotiated audio format including any renegotiated format after route recovery, or null when video-only.</para>
    /// </summary>
    internal AudioFormat? NegotiatedAudioFormat
    {
        get
        {
            AudioPlaybackCoordinator<DecodedVideoFrame>? coordinator;
            AudioFormat? negotiated;
            lock (_gate) (coordinator, negotiated) = (_coordinator, _negotiatedFormat);
            return coordinator?.Format ?? negotiated;
        }
    }

    /// <summary>
    ///     <para>双轨模式确立的共同原点（百纳秒刻度）；纯视频或尚未提交启动时为空。</para>
    ///     <para>Shared origin in 100 ns ticks for dual-track mode, or null when video-only or not yet committed.</para>
    /// </summary>
    internal long? OriginTicks { get { lock (_gate) return _started && _hasAudio ? _startup.OriginTicks : null; } }

    /// <summary>
    ///     <para>共同原点是否采用了估计回退或暂存满载提前提交。</para>
    ///     <para>Whether the shared origin used an estimated fallback or a forced commit at staging capacity.</para>
    /// </summary>
    internal bool IsOriginEstimated { get { lock (_gate) return _startup.IsOriginEstimated; } }

    /// <summary>
    ///     <para>启动提交后观察到的早于共同原点的有效时间戳次数。</para>
    ///     <para>Count of valid timestamps observed after startup that precede the committed origin.</para>
    /// </summary>
    internal int EarlierPtsAfterStartCount { get { lock (_gate) return _startup.EarlierPtsAfterStartCount; } }

    /// <summary>
    ///     <para>启动提交后观察到的最早迟到时间戳（百纳秒刻度）。</para>
    ///     <para>Earliest late timestamp observed after startup in 100 ns ticks.</para>
    /// </summary>
    internal long? EarliestLatePtsTicks { get { lock (_gate) return _startup.EarliestLatePtsTicks; } }

    /// <summary>
    ///     <para>共同原点估计或迟到更早时间戳的诊断说明。</para>
    ///     <para>Diagnostic text for estimated origin or late timestamps preceding the origin.</para>
    /// </summary>
    internal string? OriginDiagnostic { get { lock (_gate) return _startup.OriginDiagnostic; } }

    /// <summary>
    ///     <para>共同原点提交原因。</para>
    ///     <para>Reason why the shared origin was committed.</para>
    /// </summary>
    internal OriginCommitReason OriginCommitReason
    {
        get { lock (_gate) return !_started ? OriginCommitReason.None : _hasAudio ? _startup.CommitReason : OriginCommitReason.SingleTrackVideoOnly; }
    }

    /// <summary>
    ///     <para>提交瞬间暂存的视频帧数。</para>
    ///     <para>Number of staged video frames at startup commit.</para>
    /// </summary>
    internal int StagedVideoFramesAtCommit { get { lock (_gate) return _startup.StagedVideoFramesAtCommit; } }

    /// <summary>
    ///     <para>提交瞬间暂存的音频块数。</para>
    ///     <para>Number of staged audio blocks at startup commit.</para>
    /// </summary>
    internal int StagedAudioBlocksAtCommit { get { lock (_gate) return _startup.StagedAudioBlocksAtCommit; } }

    /// <summary>
    ///     <para>提交瞬间是否已观察到真实视频有效时间戳。</para>
    ///     <para>Whether an actual valid video PTS was observed at startup commit.</para>
    /// </summary>
    internal bool VideoPtsObservedAtCommit { get { lock (_gate) return _startup.VideoPtsObservedAtCommit; } }

    /// <summary>
    ///     <para>提交瞬间是否已观察到真实音频有效时间戳。</para>
    ///     <para>Whether an actual valid audio PTS was observed at startup commit.</para>
    /// </summary>
    internal bool AudioPtsObservedAtCommit { get { lock (_gate) return _startup.AudioPtsObservedAtCommit; } }

    /// <summary>
    ///     <para>启动后迟到轨首个真实有效时间到达且未打破原点时为真。</para>
    ///     <para>True when a late-arriving track verified the committed origin after startup without breaking it.</para>
    /// </summary>
    internal bool OriginVerifiedAfterStartup { get { lock (_gate) return _startup.OriginVerifiedAfterStartup; } }

    /// <summary>
    ///     <para>当前音频协调器；纯视频或尚未启动时为空。</para>
    ///     <para>Active audio coordinator, or null when video-only or before startup.</para>
    /// </summary>
    internal AudioPlaybackCoordinator<DecodedVideoFrame>? AudioCoordinator { get { lock (_gate) return _coordinator; } }

    /// <summary>
    ///     <para>当前视频调度核心；尚未启动时为空。</para>
    ///     <para>Active video scheduling core, or null before startup.</para>
    /// </summary>
    internal PlaybackCore<DecodedVideoFrame>? VideoCore { get { lock (_gate) return _videoCore; } }

    /// <summary>
    ///     <para>启动提交时累计成功移交视频桥接源的暂存帧数。</para>
    ///     <para>Cumulative number of staged video frames transferred to the bridge on startup commit.</para>
    /// </summary>
    internal int CommittedStagedVideoFrames { get { lock (_gate) return _startup.CommittedVideoFrames; } }

    /// <summary>
    ///     <para>解复用生产端当前是否阻塞在满包队列等待空间分支。</para>
    ///     <para>Whether the demux producer is currently blocked waiting for space in a full packet queue.</para>
    /// </summary>
    internal bool IsProducerWaitingForSpace => _source.IsProducerWaitingForSpace;

    /// <summary>
    ///     <para>当前滞留在视频桥接通道内的帧数。</para>
    ///     <para>Number of frames currently queued in the video bridge channel.</para>
    /// </summary>
    internal int VideoBridgeQueuedCount => _videoSource.QueuedCount;

    /// <summary>
    ///     <para>当前会话生命周期状态，与故障记录保持一致。</para>
    ///     <para>Current session lifecycle state, kept consistent with recorded faults.</para>
    /// </summary>
    internal PlaybackState State
    {
        get
        {
            lock (_gate)
            {
                if (_fault is not null) return PlaybackState.Faulted;
                if (_videoCore is not null) return _videoCore.State;
                return _stopping ? PlaybackState.Canceled : PlaybackState.Opening;
            }
        }
    }

    /// <summary>
    ///     <para>当前视频调度统计快照，合并会话级首个故障与清理故障。</para>
    ///     <para>Current video scheduling statistics snapshot merged with session-level first fault and cleanup fault.</para>
    /// </summary>
    internal PlaybackStatistics Statistics
    {
        get
        {
            PlaybackCore<DecodedVideoFrame>? core;
            PlaybackFault? fault;
            PlaybackFault? cleanupFault;
            lock (_gate) (core, fault, cleanupFault) = (_videoCore, _fault, _cleanupFault);
            if (core is null) return new PlaybackStatistics { Fault = fault, CleanupFault = cleanupFault };
            PlaybackStatistics coreStats = core.Statistics;
            return coreStats with
            {
                Fault = fault ?? coreStats.Fault,
                CleanupFault = coreStats.CleanupFault ?? cleanupFault
            };
        }
    }

    /// <summary>
    ///     <para>会话进入终态且后台工作退出后完成的任务。</para>
    ///     <para>Task completing once the session reaches a terminal state and background workers exit.</para>
    /// </summary>
    internal Task Completion => _completion.Task;

    /// <summary>
    ///     <para>等待打开及格式协商完成并返回轨道快照。</para>
    ///     <para>Awaits open and format negotiation and returns the track snapshot.</para>
    /// </summary>
    internal Task<MediaTrackSnapshot> OpeningAsync(CancellationToken cancellationToken = default) =>
        _opening.Task.IsCompletedSuccessfully ? _opening.Task : _opening.Task.WaitAsync(cancellationToken);

    /// <summary>
    ///     <para>由呈现线程按节拍推进音频协调与视频调度；受在途计数保护，停止或故障后拒绝新请求。</para>
    ///     <para>Advances audio coordination and video scheduling on the presenter tick under an in-flight barrier, refusing new work once stopping or faulted.</para>
    /// </summary>
    internal PlaybackTickResult Tick() => Tick(out _);

    /// <summary>
    ///     <para>由呈现线程按节拍推进音频协调与视频调度，并输出本次节拍专属的设备位置查询耗时（未查询时为 NaN）。</para>
    ///     <para>Advances audio coordination and video scheduling on the presenter tick and outputs this tick's exclusive device position query duration (NaN when unsampled).</para>
    /// </summary>
    internal PlaybackTickResult Tick(out double audioQueryMs)
    {
        audioQueryMs = double.NaN;
        AudioPlaybackCoordinator<DecodedVideoFrame>? coordinator;
        PlaybackCore<DecodedVideoFrame>? videoCore;
        lock (_gate)
        {
            if (_stopping || _fault is not null) return StoppedTickResultLocked();
            _activeTicks++;
            coordinator = _coordinator;
            videoCore = _videoCore;
        }
        try
        {
            if (coordinator is not null)
            {
                if (_startup.HasPendingAudioFast)
                    PumpStagedAudio(coordinator);
                try
                {
                    return coordinator.Tick(out audioQueryMs);
                }
                catch (Exception error) when (_routeHandler is not null &&
                                              _routeHandler.TryHandleOutputError(coordinator.ActiveGeneration, error))
                {
                    return new PlaybackTickResult(PlaybackTickKind.NoDueFrame, -1, -1, null);
                }
            }
            return videoCore is not null
                ? videoCore.Tick()
                : new PlaybackTickResult(PlaybackTickKind.NoDueFrame, -1, -1, null);
        }
        catch (OperationCanceledException) when (IsStopping())
        {
            lock (_gate) return StoppedTickResultLocked();
        }
        catch (Exception error)
        {
            FailRuntime(PlaybackFaultStage.Internal, error);
            lock (_gate) return StoppedTickResultLocked();
        }
        finally
        {
            TaskCompletionSource? drained = null;
            lock (_gate)
            {
                _activeTicks--;
                if (_activeTicks == 0 && _stopping) drained = _ticksDrained;
            }
            drained?.TrySetResult();
        }
    }

    /// <summary>
    ///     <para>确认指定帧已被呈现；停止或会话号不匹配时返回假。</para>
    ///     <para>Confirms presentation of a frame, returning false when stopping or when the session id mismatches.</para>
    /// </summary>
    internal bool NotifyPresented(long sessionId, long frameIndex) =>
        sessionId == _sessionId && TryGetActiveCore() is { } core && core.NotifyPresented(core.SessionId, frameIndex);

    /// <summary>
    ///     <para>确认指定帧已被回读；停止或会话号不匹配时返回假。</para>
    ///     <para>Confirms readback of a frame, returning false when stopping or when the session id mismatches.</para>
    /// </summary>
    internal bool NotifyReadback(long sessionId, long frameIndex) =>
        sessionId == _sessionId && TryGetActiveCore() is { } core && core.NotifyReadback(core.SessionId, frameIndex);

    /// <summary>
    ///     <para>报告暂存后被宿主拒绝的帧。</para>
    ///     <para>Reports a frame rejected by the host after staging.</para>
    /// </summary>
    internal bool NotifyRejected(long sessionId, long frameIndex, string reason) =>
        sessionId == _sessionId && TryGetActiveCore() is { } core && core.NotifyRejected(core.SessionId, frameIndex, reason);

    /// <summary>
    ///     <para>获取指定最近已提交帧经调度器归一化后的目标媒体时间（百纳秒刻度）。</para>
    ///     <para>Gets the scheduler-normalized target media time in 100 ns ticks for the specified recently submitted frame.</para>
    /// </summary>
    internal bool TryGetSubmittedTargetMediaTicks(long frameIndex, out long targetMediaTicks)
    {
        if (TryGetActiveCore() is { } core)
            return core.TryGetSubmittedTargetMediaTicks(frameIndex, out targetMediaTicks);
        targetMediaTicks = 0;
        return false;
    }

    /// <summary>
    ///     <para>设置暂停意图，合并路由阻塞态冻结解复用包队列停滞计时并转发调度核心或协调器。</para>
    ///     <para>Sets pause intent, combines with route blocking to freeze packet-queue stall timers and forwards to the scheduler or coordinator.</para>
    /// </summary>
    internal void SetPaused(bool paused)
    {
        AudioPlaybackCoordinator<DecodedVideoFrame>? coordinator;
        PlaybackCore<DecodedVideoFrame>? videoCore;
        lock (_gate)
        {
            if (_stopping) return;
            _paused = paused;
            _source.SetPaused(_paused || _routeBlocked);
            (coordinator, videoCore) = (_coordinator, _videoCore);
        }
        if (coordinator is not null) coordinator.SetPaused(paused);
        else if (videoCore is not null)
        {
            if (paused) videoCore.Suspend();
            else videoCore.Resume();
        }
    }

    /// <summary>
    ///     <para>幂等停止路由恢复并等待全部在途恢复续体退出；须在调用 <see cref="GracefulStopAudioAsync" /> 或关闭前执行。</para>
    ///     <para>Idempotently stops route recovery and awaits in-flight continuations before graceful fade-out or shutdown.</para>
    /// </summary>
    internal ValueTask StopRouteRecoveryAsync() =>
        _routeHandler is not null ? _routeHandler.StopAsync() : ValueTask.CompletedTask;

    /// <summary>
    ///     <para>若当前音频输出支持优雅淡出停止，则在取消与销毁会话前以协调器当前有效代次执行有界淡出停流；否则返回未尝试。</para>
    ///     <para>Performs a bounded graceful audio fade-out stop using the active coordinator generation before canceling and disposing the session when supported; otherwise returns NotAttempted.</para>
    /// </summary>
    internal ValueTask<AudioGracefulStopOutcome> GracefulStopAudioAsync(
        int timeoutMs = 400, CancellationToken cancellationToken = default)
    {
        IAudioOutput? output;
        AudioPlaybackCoordinator<DecodedVideoFrame>? coordinator;
        lock (_gate)
        {
            if (!_hasAudio || _audioOutputClosed) return ValueTask.FromResult(AudioGracefulStopOutcome.SkippedNotRunning);
            (output, coordinator) = (_audioOutput, _coordinator);
        }
        long activeGeneration = coordinator?.ActiveGeneration ?? AudioGeneration;
        return output is IGracefulAudioStop graceful
            ? graceful.FadeOutAndStopAsync(activeGeneration, timeoutMs, cancellationToken)
            : ValueTask.FromResult(AudioGracefulStopOutcome.NotAttempted);
    }

    /// <summary>
    ///     <para>非阻塞进入停止状态，取消令牌并中止桥接队列与视频调度。</para>
    ///     <para>Non-blockingly enters stopping state, cancels the shared token and aborts the bridge and video scheduler.</para>
    /// </summary>
    internal void Cancel()
    {
        PlaybackCore<DecodedVideoFrame>? videoCore;
        lock (_gate)
        {
            _stopping = true;
            videoCore = _videoCore;
            Monitor.PulseAll(_gate);
        }
        RequestCancelInternal();
        videoCore?.Cancel();
    }

    /// <summary>
    ///     <para>按固定锁序（先在会话锁外停止路由恢复）异步等待工作线程与在途节拍退出、清理暂存并关闭协调器或输出；关闭超时保留所有权并在再次调用时重试。</para>
    ///     <para>Stops route recovery outside the session lock, then awaits workers and in-flight ticks, cleans staging and closes the coordinator or output, retaining ownership on close timeout for retry.</para>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // 严格遵守 L1/L2 < L4 锁序：必须在获取 _gate 前先停止路由恢复。
        await StopRouteRecoveryAsync().ConfigureAwait(false);
        Task cleanup;
        lock (_gate)
        {
            if (_disposed) return;
            if (_cleanupTask is { IsCompleted: false } inFlight)
            {
                cleanup = inFlight;
            }
            else
            {
                cleanup = CloseAsync();
                if (!cleanup.IsCompleted) _cleanupTask = cleanup;
            }
        }
        await cleanup.ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>在已持有会话锁时返回停止状态，供暂存泵送回调使用。</para>
    ///     <para>Returns stopping state while the session lock is already held for staged pumping callbacks.</para>
    /// </summary>
    private bool IsStoppingLocked() => _stopping;

    /// <summary>
    ///     <para>查询会话是否已进入停止态。</para>
    ///     <para>Checks whether the session has entered stopping state.</para>
    /// </summary>
    private bool IsStopping() { lock (_gate) return _stopping; }

    /// <summary>
    ///     <para>获取未处于停止或故障状态的视频调度核心。</para>
    ///     <para>Returns the active video core when the session is neither stopping nor faulted.</para>
    /// </summary>
    private PlaybackCore<DecodedVideoFrame>? TryGetActiveCore()
    {
        lock (_gate) return _stopping || _fault is not null ? null : _videoCore;
    }

    /// <summary>
    ///     <para>锁内构造停止或故障状态下的节拍结果。</para>
    ///     <para>Builds the stopped or faulted tick result under lock.</para>
    /// </summary>
    private PlaybackTickResult StoppedTickResultLocked() => _fault is not null
        ? new PlaybackTickResult(PlaybackTickKind.Faulted, -1, -1, _fault)
        : new PlaybackTickResult(PlaybackTickKind.Canceled, -1, -1, null);

    /// <summary>
    ///     <para>安全取消内部令牌并中止桥接写入。</para>
    ///     <para>Safely cancels the internal token and aborts bridge writing.</para>
    /// </summary>
    private void RequestCancelInternal()
    {
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
        _videoSource.Abort();
    }

    /// <summary>
    ///     <para>专用解复用线程入口：单次打开、条件协商音频并运行双轨生产。</para>
    ///     <para>Dedicated demux worker entry running single-open negotiation and dual-track production.</para>
    /// </summary>
    private void RunDemux()
    {
        try
        {
            _source.Run(
                _path, AudioGeneration, NegotiateAudio, OnPrepared,
                OnVideoFrame, OnAudioBlock, OnVideoEof, OnAudioEof, _cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            HandleDemuxStopped(null);
            return;
        }
        catch (Exception error)
        {
            HandleDemuxStopped(error);
            return;
        }

        bool noCore;
        lock (_gate) noCore = _videoCore is null;
        if (noCore) HandleDemuxStopped(null);
    }

    /// <summary>
    ///     <para>在专用解复用线程上创建并立即登记音频输出所有权，再异步打开获取协商格式。</para>
    ///     <para>Creates and immediately registers audio output ownership on the demux thread before opening to negotiate the format.</para>
    /// </summary>
    private AudioFormat NegotiateAudio(MediaTrackSnapshot tracks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IAudioOutput output = _audioOutputFactory()
            ?? throw new InvalidOperationException("Audio output factory returned null.");
        // 设备一经创建即登记所有权，确保 OpenAsync 失败、取消或关闭超时后仍可重试关闭。
        lock (_gate)
        {
            _audioOutput = output;
            _audioOutputClosed = false;
            _hasAudio = true;
        }
        AudioFormat negotiated = output.OpenAsync(AudioGeneration, _requestedAudioFormat, token)
            .AsTask().GetAwaiter().GetResult();
        lock (_gate) _negotiatedFormat = negotiated;
        return negotiated;
    }

    /// <summary>
    ///     <para>解复用与选轨完成后记录元数据候选起点；纯视频直接启动，双轨进入有界启动暂存以核对真实首帧与首块。</para>
    ///     <para>Records metadata start candidates after demux open; starts video-only immediately and uses bounded startup staging for dual-track to verify actual first timestamps.</para>
    /// </summary>
    private void OnPrepared(MediaAvOpenInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_openInfoOverride is not null) info = _openInfoOverride(info);
        lock (_gate)
        {
            if (_stopping) throw new OperationCanceledException(token);
            _tracks = info.Tracks;
            _openInfo = info;
            _startup.SetOpenInfo(info);
            _videoSource.SetTrackSnapshot(info.Tracks);
            if (info.SelectedAudioIndex < 0)
            {
                _hasAudio = false;
                _videoCore = new PlaybackCore<DecodedVideoFrame>(_videoSource, _submitter, _clock, _options);
                if (_paused) _videoCore.Suspend();
                _started = true;
                _ = WatchCoreCompletionAsync(_videoCore);
            }
        }
        _opening.TrySetResult(info.Tracks);
        _stageHook?.Invoke(AvSessionStage.Prepared, token);
    }

    /// <summary>
    ///     <para>视频解码回调：未启动时将帧入暂存并移交所有权，移交后发生的启动或音频故障通过会话故障通道传播，绝不向解码循环重抛。</para>
    ///     <para>Video decode callback: stages frames before startup and routes post-transfer startup or audio faults through the session fault channel without rethrowing to the decode loop.</para>
    /// </summary>
    private void OnVideoFrame(DecodedVideoFrame frame, CancellationToken token)
    {
        _stageHook?.Invoke(AvSessionStage.BeforeVideoStage, token);
        bool pushDirectly = false;
        long? ptsTicks = frame.RawPts != long.MinValue ? AvStartupBuffer.VideoPtsToTicks(frame) : null;
        lock (_gate)
        {
            while (_committing && !_stopping) Monitor.Wait(_gate);
            if (_stopping) throw new OperationCanceledException(token);
            if (_started)
            {
                if (_hasAudio && ptsTicks.HasValue) _startup.RecordLateEarlierPts(ptsTicks.Value, "video");
                pushDirectly = true;
            }
            else
            {
                // 帧入暂存后所有权即归本会话，后续任何异常都不得逃逸到 ConsumeVideo 触发二次释放。
                _startup.StageVideo(frame, ptsTicks);
            }
        }
        if (pushDirectly)
        {
            _videoSource.Push(frame, token);
            return;
        }
        TryCommitAndPumpAfterStage(token);
    }

    /// <summary>
    ///     <para>音频解码回调：未启动时暂存音频块并移交所有权，已启动后在当前线程背压重试写入。</para>
    ///     <para>Audio decode callback: stages blocks before startup and writes with backpressure retry on this thread once started.</para>
    /// </summary>
    private void OnAudioBlock(AudioBlock block, bool isEstimated, CancellationToken token)
    {
        _stageHook?.Invoke(AvSessionStage.BeforeAudioStage, token);
        bool staged = false;
        AudioPlaybackCoordinator<DecodedVideoFrame>? coordinator = null;
        lock (_gate)
        {
            while (_committing && !_stopping) Monitor.Wait(_gate);
            if (_stopping) throw new OperationCanceledException(token);
            _firstAudioBlockTicks ??= block.StartMediaTime.Ticks;
            if (!_started)
            {
                _startup.StageAudio(block, isEstimated);
                staged = true;
            }
            else
            {
                if (!isEstimated) _startup.RecordLateEarlierPts(block.StartMediaTime.Ticks, "audio");
                coordinator = _coordinator;
            }
        }
        if (staged)
        {
            TryCommitAndPumpAfterStage(token);
            return;
        }
        using (block)
        {
            if (coordinator is null) return;
            DrainStagedAudioBlocking(coordinator, token);
            for (int offset = 0; offset < block.FrameCount;)
            {
                token.ThrowIfCancellationRequested();
                int accepted = WriteBlockWithRecovery(coordinator, block, offset);
                if (accepted > 0)
                {
                    offset += accepted;
                    continue;
                }
                if (token.WaitHandle.WaitOne(2)) token.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>
    ///     <para>视频解码器正常 EOF：若尚未启动则参与原点提交，否则直接封口视频桥接通道。</para>
    ///     <para>Normal video EOF: participates in startup commit if needed, otherwise completes the video bridge channel.</para>
    /// </summary>
    private void OnVideoEof(CancellationToken token)
    {
        bool completeNow = false;
        lock (_gate)
        {
            while (_committing && !_stopping) Monitor.Wait(_gate);
            if (_stopping) return;
            if (_started) completeNow = true;
            else _startup.MarkVideoEofBeforeStart();
        }
        if (completeNow)
        {
            _videoSource.Complete();
            return;
        }
        TryCommitAndPumpAfterStage(token);
    }

    /// <summary>
    ///     <para>音频解码器排空后正常 EOF：使用读取器内部链接令牌刷完暂存音频并通知协调器结束。</para>
    ///     <para>Normal audio EOF after decoder drain: drains staged audio using the reader's internal linked token and notifies the coordinator.</para>
    /// </summary>
    private void OnAudioEof(CancellationToken token)
    {
        _stageHook?.Invoke(AvSessionStage.BeforeAudioEof, token);
        AudioPlaybackCoordinator<DecodedVideoFrame>? coordinator;
        bool alreadyStarted;
        try
        {
            lock (_gate)
            {
                while (_committing && !_stopping) Monitor.Wait(_gate);
                if (_stopping) return;
                alreadyStarted = _started;
                _startup.MarkAudioEofPending(!alreadyStarted);
                coordinator = alreadyStarted ? _coordinator : null;
            }
            if (!alreadyStarted)
                coordinator = CommitAudioStartupIfReady();
            if (coordinator is null) return;
            if (!alreadyStarted) _stageHook?.Invoke(AvSessionStage.StartupCommitted, token);
            DrainStagedAudioBlocking(coordinator, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            FailRuntime(PlaybackFaultStage.Read, error);
        }
    }

    /// <summary>
    ///     <para>在所有权已移交暂存器后尝试提交启动并推送暂存音频，任何异常走会话故障通道而不外泄。</para>
    ///     <para>Attempts startup commit and staged audio pumping after ownership transfer, routing any failure through the session fault channel.</para>
    /// </summary>
    private void TryCommitAndPumpAfterStage(CancellationToken token)
    {
        try
        {
            AudioPlaybackCoordinator<DecodedVideoFrame>? newlyStarted = CommitAudioStartupIfReady();
            if (newlyStarted is not null)
            {
                _stageHook?.Invoke(AvSessionStage.StartupCommitted, token);
                PumpStagedAudio(newlyStarted);
            }
        }
        catch (Exception error)
        {
            FailRuntime(PlaybackFaultStage.Read, error);
        }
    }

    /// <summary>
    ///     <para>在会话锁外构造协调器并绑定路由宿主（遵守 L2 &lt; L4 锁序），随后回到锁内原子发布会话状态。</para>
    ///     <para>Constructs the coordinator and attaches the route handler outside the session lock (preserving L2 &lt; L4), then publishes session state atomically under lock.</para>
    /// </summary>
    private AudioPlaybackCoordinator<DecodedVideoFrame>? CommitAudioStartupIfReady()
    {
        long originTicks;
        IAudioOutput output;
        AudioFormat negotiated;
        bool paused;
        lock (_gate)
        {
            if (_stopping || _started || _committing || !_startup.CanCommit()) return null;
            _committing = true;
            try
            {
                originTicks = _startup.Commit(_videoSource, _stopping || _cts.IsCancellationRequested);
                output = _audioOutput!;
                negotiated = _negotiatedFormat!.Value;
                paused = _paused;
            }
            catch
            {
                _committing = false;
                Monitor.PulseAll(_gate);
                throw;
            }
        }

        // 在 L4 之外创建协调器并绑定路由宿主，防止 Attach 获取 L2 时与 L4 形成环路。
        AudioPlaybackCoordinator<DecodedVideoFrame>? coordinator = null;
        try
        {
            coordinator = new AudioPlaybackCoordinator<DecodedVideoFrame>(
                output, AudioGeneration, negotiated,
                _videoSource, _submitter, _clock, originTicks, _options, ConvertReplayWindow);
            if (paused) coordinator.SetPaused(true);
            _routeHandler?.Attach(output, coordinator, AudioGeneration, OnRouteBlockedChanged, OnRouteUnrecoverableFault);
        }
        catch
        {
            // Attach 失败时仅取消已构造的视频核心，保留 output 所有权交由 HandleDemuxStopped 统一关闭。
            coordinator?.Video.Cancel();
            lock (_gate)
            {
                _committing = false;
                Monitor.PulseAll(_gate);
            }
            throw;
        }

        bool pausedNow;
        bool stoppingNow;
        lock (_gate)
        {
            _coordinator = coordinator;
            _videoCore = coordinator.Video;
            _started = true;
            _committing = false;
            pausedNow = _paused;
            stoppingNow = _stopping;
            Monitor.PulseAll(_gate);
            _ = WatchCoreCompletionAsync(coordinator.Video);
        }
        if (stoppingNow) coordinator.Video.Cancel();
        else if (pausedNow != paused) coordinator.SetPaused(pausedNow);
        return coordinator;
    }

    /// <summary>
    ///     <para>接收路由阻塞状态变化回调，在会话锁内合并用户暂停与路由阻塞并透传至解复用包队列（L2 &lt; L4 &lt; L6）。</para>
    ///     <para>Handles route blocking state changes under the session lock, combining with user pause and forwarding to packet queues (L2 &lt; L4 &lt; L6).</para>
    /// </summary>
    private void OnRouteBlockedChanged(bool blocked)
    {
        lock (_gate)
        {
            _routeBlocked = blocked;
            _source.SetPaused(_paused || _routeBlocked);
        }
    }

    /// <summary>
    ///     <para>接收路由恢复不可恢复故障回调并转入会话运行时故障通道。</para>
    ///     <para>Receives unrecoverable route failure notifications and routes them into the session fault channel.</para>
    /// </summary>
    private void OnRouteUnrecoverableFault(Exception error) => FailRuntime(PlaybackFaultStage.Read, error);

    /// <summary>
    ///     <para>阻塞排空暂存音频与待发送 EOF，兼容路由恢复期间的代次/格式适配与同步故障兜底。</para>
    ///     <para>Blocks draining staged audio and pending EOF with generation/format adaptation and synchronous route fault fallback.</para>
    /// </summary>
    private void DrainStagedAudioBlocking(AudioPlaybackCoordinator<DecodedVideoFrame> coordinator, CancellationToken token)
    {
        while (!PumpStagedAudio(coordinator))
        {
            token.ThrowIfCancellationRequested();
            if (token.WaitHandle.WaitOne(2)) token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    ///     <para>非阻塞推送暂存音频；仅在退出 L3 音频写入锁后调用路由故障兜底，严守 L2 &lt; L3 锁序。</para>
    ///     <para>Non-blockingly pumps staged audio, invoking route error fallback only after releasing L3 to preserve L2 &lt; L3 ordering.</para>
    /// </summary>
    private bool PumpStagedAudio(AudioPlaybackCoordinator<DecodedVideoFrame> coordinator)
    {
        long failedGen = coordinator.ActiveGeneration;
        try
        {
            return _startup.TryPumpAudio(
                (block, offset) => WriteAdaptedBlockLocked(coordinator, block, offset, out failedGen),
                () => coordinator.TryFinishAudio(coordinator.ActiveGeneration),
                _audioWriteGate, _gate, IsStoppingLocked);
        }
        catch (Exception error) when (_routeHandler is not null && _routeHandler.TryHandleOutputError(failedGen, error))
        {
            return false;
        }
    }

    /// <summary>
    ///     <para>在 L3 内写入单块音频并在退出 L3 后执行路由故障兜底。</para>
    ///     <para>Writes one audio block under L3 and executes route error fallback only after releasing L3.</para>
    /// </summary>
    private int WriteBlockWithRecovery(AudioPlaybackCoordinator<DecodedVideoFrame> coordinator, AudioBlock block, int offset)
    {
        long failedGen = coordinator.ActiveGeneration;
        try
        {
            lock (_audioWriteGate)
                return WriteAdaptedBlockLocked(coordinator, block, offset, out failedGen);
        }
        catch (Exception error) when (_routeHandler is not null && _routeHandler.TryHandleOutputError(failedGen, error))
        {
            return 0;
        }
    }

    /// <summary>
    ///     <para>在 L3 音频写入锁内按协调器当前目标代次与格式适配整块音频并缓存（保留原始 StartMediaTime，避免截断丢帧与重试风暴）。</para>
    ///     <para>Adapts and caches a full audio block under L3 for the active generation and format, preserving the exact StartMediaTime across backpressure retries.</para>
    /// </summary>
    private int WriteAdaptedBlockLocked(
        AudioPlaybackCoordinator<DecodedVideoFrame> coordinator, AudioBlock block, int offset, out long targetGeneration)
    {
        var (activeGen, activeFormat, ready) = coordinator.GetWriteTarget();
        targetGeneration = activeGen;
        if (!ready) return 0;

        if (block.Generation == activeGen && block.Format == activeFormat)
        {
            ClearAdaptedBlockLocked();
            return coordinator.TryWrite(block, offset);
        }

        AudioBlock adapted = GetOrCreateAdaptedBlockLocked(block, activeGen, activeFormat);
        int accepted = coordinator.TryWrite(adapted, offset);
        if (offset + accepted >= block.FrameCount) ClearAdaptedBlockLocked();
        return accepted;
    }

    /// <summary>
    ///     <para>按整块 (source, activeGen, activeFormat) 复用或生成完整适配块，同采样率格式变化严格校验 1:1 帧数。</para>
    ///     <para>Reuses or builds a full adapted block for (source, activeGen, activeFormat), strictly verifying 1:1 frame count on same-rate conversion.</para>
    /// </summary>
    private AudioBlock GetOrCreateAdaptedBlockLocked(AudioBlock block, long activeGen, AudioFormat activeFormat)
    {
        if (_adaptedBlock is not null &&
            ReferenceEquals(_adaptedSource, block) &&
            _adaptedGen == activeGen &&
            _adaptedFormat == activeFormat)
            return _adaptedBlock;

        ClearAdaptedBlockLocked();
        ReadOnlySpan<byte> full = block.GetFrames(0);
        AudioBlock created;
        if (block.Format == activeFormat)
        {
            created = new AudioBlock(activeGen, block.StartMediaTime, activeFormat, full);
        }
        else
        {
            if (block.Format.SampleRate != activeFormat.SampleRate)
                throw new AudioFormatUnavailableException(
                    "Unrecoverable: negotiated format differs and cannot convert the replay window.");

            if (_blockConverter is null || _blockConverterSrc != block.Format || _blockConverterDst != activeFormat)
            {
                _blockConverter?.Dispose();
                _blockConverter = null;
                _blockConverter = new AudioResampler(
                    MediaAvSource.ToPcmFormat(block.Format), MediaAvSource.ToPcmFormat(activeFormat));
                _blockConverterSrc = block.Format;
                _blockConverterDst = activeFormat;
            }

            int totalFrames = block.FrameCount;
            int neededBytes = checked(_blockConverter.Capacity(totalFrames) * activeFormat.BytesPerFrame);
            if (_blockScratch is null || _blockScratch.Length < neededBytes)
                _blockScratch = new byte[neededBytes];
            byte[][] input = [full.ToArray()];
            byte[][] output = [_blockScratch];
            int writtenFrames = _blockConverter.Convert(input, totalFrames, output);
            if (writtenFrames != totalFrames)
                throw new AudioFormatUnavailableException(
                    $"Unrecoverable: same-rate block conversion produced {writtenFrames} frames instead of {totalFrames}.");

            created = new AudioBlock(
                activeGen, block.StartMediaTime, activeFormat, _blockScratch.AsSpan(0, writtenFrames * activeFormat.BytesPerFrame));
        }

        _adaptedSource = block;
        _adaptedBlock = created;
        _adaptedGen = activeGen;
        _adaptedFormat = activeFormat;
        return created;
    }

    /// <summary>
    ///     <para>释放当前缓存的整块适配音频并重置索引字段。</para>
    ///     <para>Disposes the currently cached adapted audio block and resets its cache keys.</para>
    /// </summary>
    private void ClearAdaptedBlockLocked()
    {
        _adaptedBlock?.Dispose();
        _adaptedBlock = null;
        _adaptedSource = null;
        _adaptedGen = 0;
        _adaptedFormat = default;
    }

    /// <summary>
    ///     <para>同采样率 1:1 转换协调器重放窗口，严格校验转换后帧数一致，不符则抛出格式不可用异常。</para>
    ///     <para>Performs 1:1 same-sample-rate conversion of the coordinator replay window, strictly verifying identical frame count.</para>
    /// </summary>
    private static byte[] ConvertReplayWindow(AudioFormat source, AudioFormat destination, ReadOnlyMemory<byte> data)
    {
        if (source.SampleRate != destination.SampleRate)
            throw new AudioFormatUnavailableException(
                "Unrecoverable: negotiated format differs and cannot convert the replay window.");
        int frames = data.Length / source.BytesPerFrame;
        int expectedBytes = checked(frames * destination.BytesPerFrame);
        if (frames == 0) return [];
        using var resampler = new AudioResampler(
            MediaAvSource.ToPcmFormat(source), MediaAvSource.ToPcmFormat(destination));
        byte[][] input = [data.ToArray()];
        byte[][] output = [new byte[checked(resampler.Capacity(frames) * destination.BytesPerFrame)]];
        int converted = resampler.Convert(input, frames, output);
        if (converted != frames)
            throw new AudioFormatUnavailableException(
                $"Unrecoverable: replay window conversion produced {converted} frames instead of {frames}.");
        byte[] result = new byte[expectedBytes];
        output[0].AsSpan(0, expectedBytes).CopyTo(result);
        return result;
    }

    /// <summary>
    ///     <para>处理解复用线程停止、取消或异常，合并已有故障并在未建协调器时关闭已登记的输出。</para>
    ///     <para>Handles demux stop, cancellation or fault, preserving existing faults and closing an unowned registered output.</para>
    /// </summary>
    private void HandleDemuxStopped(Exception? error)
    {
        PlaybackCore<DecodedVideoFrame>? core;
        bool openPending = !_opening.Task.IsCompleted;
        PlaybackFault? fault;
        lock (_gate)
        {
            if (error is not null)
            {
                _stopping = true;
                _fault ??= new PlaybackFault(
                    openPending ? PlaybackFaultStage.Open : PlaybackFaultStage.Read,
                    error.Message, error, 0);
                Monitor.PulseAll(_gate);
            }
            fault = _fault;
            core = _videoCore;
        }
        if (fault is not null)
        {
            RequestCancelInternal();
            _videoSource.Fail(fault);
            core?.Cancel();
        }
        if (core is null)
        {
            try { CloseUnownedOutputAsync().GetAwaiter().GetResult(); }
            catch (Exception closeError)
            {
                lock (_gate) _cleanupFault ??= new PlaybackFault(PlaybackFaultStage.Cleanup, closeError.Message, closeError, 0);
            }
            lock (_gate) _startup.DisposeAll();
            _videoSource.Dispose();
            if (fault is not null) _completion.TrySetException(new PlaybackFaultException(fault));
            else _completion.TrySetCanceled();
        }
        if (openPending)
        {
            _opening.TrySetException(fault is not null
                ? BuildOpenException(error, fault)
                : new MediaPlaybackOpenException(new MediaError(MediaErrorKind.Canceled, "打开在完成之前被取消。")));
        }
    }

    /// <summary>
    ///     <para>记录首个运行时故障并唤醒解复用线程、视频桥接与视频调度核心。</para>
    ///     <para>Records the first runtime fault and wakes demux, the video bridge and the video core.</para>
    /// </summary>
    private void FailRuntime(PlaybackFaultStage stage, Exception error)
    {
        var fault = new PlaybackFault(stage, error.Message, error, 0);
        PlaybackCore<DecodedVideoFrame>? core;
        lock (_gate)
        {
            _stopping = true;
            _fault ??= fault;
            core = _videoCore;
            Monitor.PulseAll(_gate);
        }
        RequestCancelInternal();
        _videoSource.Fail(fault);
        core?.Cancel();
    }

    /// <summary>
    ///     <para>从异常或故障构造结构化打开异常，容忍空异常引用。</para>
    ///     <para>Builds a structured open exception from an exception or fault, tolerating a null exception.</para>
    /// </summary>
    private MediaPlaybackOpenException BuildOpenException(Exception? error, PlaybackFault? fault)
    {
        if (error is MediaPlaybackOpenException openError) return openError;
        string message = error?.Message ?? fault?.Message ?? "打开媒体失败。";
        if (_source.OpenError.Kind != MediaErrorKind.None) return new MediaPlaybackOpenException(_source.OpenError);
        if (_source.AudioFailure != MediaErrorKind.None) return new MediaPlaybackOpenException(new MediaError(_source.AudioFailure, message));
        return new MediaPlaybackOpenException(new MediaError(MediaErrorKind.Unknown, message));
    }

    /// <summary>
    ///     <para>监听视频调度核心完成，等待解复用与解码线程退出后发布统一终态。</para>
    ///     <para>Observes video core completion and publishes the unified terminal outcome after workers exit.</para>
    /// </summary>
    private async Task WatchCoreCompletionAsync(PlaybackCore<DecodedVideoFrame> core)
    {
        try { await core.Completion.ConfigureAwait(false); }
        catch { }
        if (!core.Completion.IsCompletedSuccessfully) RequestCancelInternal();
        await _demuxTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        PlaybackFault? sessionFault;
        lock (_gate) sessionFault = _fault;
        if (sessionFault is not null) _completion.TrySetException(new PlaybackFaultException(sessionFault));
        else if (core.Completion.IsCompletedSuccessfully) _completion.TrySetResult();
        else if (core.Completion.IsCanceled) _completion.TrySetCanceled();
        else _completion.TrySetException(core.Completion.Exception!.InnerExceptions);
    }

    /// <summary>
    ///     <para>关闭尚未移交给协调器的已登记音频输出；超时或失败时保留所有权以允许重试。</para>
    ///     <para>Closes a registered audio output not yet owned by a coordinator, retaining ownership on timeout or failure for retry.</para>
    /// </summary>
    private async Task CloseUnownedOutputAsync()
    {
        IAudioOutput? output;
        lock (_gate)
        {
            if (_coordinator is not null || _audioOutputClosed || _audioOutput is null) return;
            output = _audioOutput;
        }
        await output.CloseAsync(AudioGeneration).ConfigureAwait(false);
        lock (_gate) _audioOutputClosed = true;
    }

    /// <summary>
    ///     <para>异步等待全部在途 Tick 退出，确保清理暂存与销毁协调器时不与节拍线程并发。</para>
    ///     <para>Asynchronously awaits all in-flight Tick calls to exit before cleaning staging or disposing the coordinator.</para>
    /// </summary>
    private Task WaitForInFlightTicksAsync()
    {
        lock (_gate)
        {
            if (_activeTicks == 0) return Task.CompletedTask;
            _ticksDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _ticksDrained.Task;
        }
    }

    /// <summary>
    ///     <para>执行三态异步关闭流程：先停止新节拍并等待解复用线程与在途节拍全部退出，再清理暂存并关闭协调器或输出。</para>
    ///     <para>Runs three-state async shutdown: stops new ticks, awaits demux workers and in-flight ticks, then cleans staging and closes the coordinator or output.</para>
    /// </summary>
    private async Task CloseAsync()
    {
        bool closed = false;
        try
        {
            Cancel();
            if (!_workersJoined)
            {
                await _demuxTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                _source.Dispose();
                _workersJoined = true;
            }
            _stageHook?.Invoke(AvSessionStage.WaitingInFlightTicks, CancellationToken.None);
            await WaitForInFlightTicksAsync().ConfigureAwait(false);
            lock (_audioWriteGate)
            {
                ClearAdaptedBlockLocked();
                _blockConverter?.Dispose();
                _blockConverter = null;
                _blockScratch = null;
            }
            lock (_gate) _startup.DisposeAll();
            _stageHook?.Invoke(AvSessionStage.StagedDisposed, CancellationToken.None);

            AudioPlaybackCoordinator<DecodedVideoFrame>? coordinator;
            PlaybackCore<DecodedVideoFrame>? videoCore;
            lock (_gate) (coordinator, videoCore) = (_coordinator, _videoCore);
            if (coordinator is not null)
            {
                await coordinator.DisposeAsync().ConfigureAwait(false);
                lock (_gate) _audioOutputClosed = true;
            }
            else
            {
                if (!_videoCleaned)
                {
                    if (videoCore is not null) await videoCore.DisposeAsync().ConfigureAwait(false);
                    else _videoSource.Dispose();
                    _videoCleaned = true;
                }
                await CloseUnownedOutputAsync().ConfigureAwait(false);
            }
            closed = true;
        }
        catch (Exception error)
        {
            lock (_gate) _cleanupFault ??= new PlaybackFault(PlaybackFaultStage.Cleanup, error.Message, error, 0);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (closed)
                {
                    _disposed = true;
                    _cts.Dispose();
                }
                else
                {
                    // 关闭超时或失败时保留所有权，允许后续 DisposeAsync 重试关闭设备。
                    _cleanupTask = null;
                }
            }
        }
    }
}
