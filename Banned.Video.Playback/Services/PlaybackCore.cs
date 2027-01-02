using Banned.Video.Playback.Models;
using System.Diagnostics;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>把 <see cref="PlaybackFault" /> 作为任务异常暴露。消息与内部异常都取自该故障。</para>
///     <para>Exposes a <see cref="PlaybackFault" /> as a task exception. The message and inner exception are taken from that fault.</para>
/// </summary>
internal sealed class PlaybackFaultException : Exception
{
    /// <summary>
    ///     <para>用故障创建异常。</para>
    ///     <para>Creates the exception from a fault.</para>
    /// </summary>
    /// <param name="fault">
    ///     <para>被暴露的故障。</para>
    ///     <para>The fault to expose.</para>
    /// </param>
    internal PlaybackFaultException(PlaybackFault fault) : base(fault.Message, fault.Exception)
    {
        Fault = fault;
    }

    /// <summary>
    ///     <para>被暴露的故障。</para>
    ///     <para>The exposed fault.</para>
    /// </summary>
    public PlaybackFault Fault { get; }
}

/// <summary>
///     <para>播放调度核心：单个后台生产者从帧源读帧并入有界队列，呈现端按单调时钟节拍取出到期帧交给提交端。</para>
///     <para>Playback scheduling core: one background producer reads frames from the source into a bounded queue, and the presenter takes due frames on clock ticks and hands them to the submitter.</para>
/// </summary>
/// <typeparam name="TFrame">
///     <para>帧类型。</para>
///     <para>The frame type.</para>
/// </typeparam>
/// <remarks>
///     <para>
///         <c>Tick</c> 由单一呈现线程调用，绝不在调用线程上等待解码；通知与控制方法可从任意线程调用。
///         会话状态受一把锁保护，锁内只变更状态：读取帧源、提交、等待 GPU、释放帧与完成任务都不持锁。
///         稳态下 <c>Tick</c> 与通知路径零堆分配。
///     </para>
///     <para>
///         <c>Tick</c> is called by a single presenter thread and never waits for decoding on the calling thread; notifications and control methods may be called from any thread.
///         Session state is protected by one lock that only guards state changes: reading the source, submitting, waiting for the GPU, releasing frames and completing tasks all happen outside it.
///         In steady state <c>Tick</c> and the notification paths allocate nothing.
///     </para>
///     <para>
///         任务状态与结局的对应：<see cref="Opening" /> 在帧源打开成功时为 <c>RanToCompletion</c>，打开失败时为 <c>Faulted</c>；
///         <see cref="Completion" /> 在自然结束时为 <c>RanToCompletion</c>，取消时为 <c>Canceled</c>，故障时为 <c>Faulted</c>。
///     </para>
///     <para>
///         Task states map to outcomes: <see cref="Opening" /> runs to completion when the source opens and faults when it does not;
///         <see cref="Completion" /> runs to completion on a natural end, is canceled on cancellation and faults on a fault.
///     </para>
/// </remarks>
internal sealed class PlaybackCore<TFrame> : IAsyncDisposable, IPlaybackStatisticsSource
    where TFrame : class, IDisposable
{
    private const int ConfirmationWindowBits = 64;

    // 一帧当前由谁持有，决定归还时扣减哪个引用计数。
    private enum FrameHolder
    {
        // 已从源取得、尚未入队。
        Producer,

        // 在队列中等待取出。
        Queue,

        // 已被呈现端取出，正在提交或等待重试。
        Consumer
    }

    private static long s_nextSessionId;

    private readonly object _gate = new();
    private readonly IFrameSource<TFrame> _source;
    private readonly IFrameSubmitter<TFrame> _submitter;
    private readonly IPlaybackClock _clock;
    private readonly PlaybackCoreOptions _options;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly BoundedFrameQueue<TFrame> _queue;
    private readonly PlaybackTimeline _timeline;
    private readonly IMediaClockSource? _mediaClock;
    private long _mediaTicks, _sampledAt;
    private bool _confirmationNeedsSample;
    private bool _mediaValid, _videoCompleted, _allowEnd;
    private readonly TaskCompletionSource _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _sessionId = Interlocked.Increment(ref s_nextSessionId);

    // 会话状态
    private PlaybackState _state = PlaybackState.Opening;
    private PlaybackFault? _fault;
    private PlaybackFault? _cleanupFault;
    private bool _producerCompleted;
    private bool _producerDone;
    private bool _stopPending;
    private int _terminalNotifications;

    // 媒体时间
    private bool _suspended;
    private bool _originSet;
    private long _originClockTicks;
    private long _suspendClockTicks;

    // 待提交帧：上次提交返回 Busy，尚未被提交端接受
    private TFrame? _pendingFrame;
    private FrameTiming _pendingTiming;
    private long _pendingBytes;

    // 交付确认窗口：覆盖最近 64 个已提交帧号
    private long _confirmationBase;
    private ulong _submittedBits;
    private ulong _presentedBits;
    private ulong _readbackBits;
    private ulong _rejectedBits;
    private ulong _replacedBits;
    private bool _hasSubmitted;
    private long _lastSubmittedIndex;
    private long _lastSubmittedStartTicks;
    private long _lastSubmittedActiveTicks;
    private long _lastConfirmedMediaTicks;

    // 结束
    private long _endFrameIndex = -1;
    private long _endHoldUntilTicks;
    private bool _endConfirmed;
    private long _lateConfirmationIndex = -1;
    private PlaybackFault? _lastFrameRejection;

    // 统计
    private long _framesRead;
    private long _framesEnqueued;
    private long _lateSkippedFrames;
    private long _rejectedFrames;
    private long _unpresentedReplacedFrames;
    private long _submittedFrames;
    private long _presentedFrames;
    private long _readbackFrames;
    private int _outstandingReferences;
    private int _producerHeldReferences;
    private int _consumerHeldReferences;
    private long _heldBytes;
    private long _peakHeldBytes;
    private long _missingLastDuration;
    private long _missingNominalRate;
    private long _duplicates;
    private long _regressed;
    private long _staleNotifications;
    private long _lastFrameIndex = -1;
    private long _lastFrameStartTicks;
    private long _lastFrameDurationTicks;
    private long _lastIntervalTicks;

    /// <summary>
    ///     <para>创建会话并立即启动后台生产者线程。</para>
    ///     <para>Creates the session and immediately starts the background producer thread.</para>
    /// </summary>
    /// <param name="source">
    ///     <para>帧源。其 <c>Open</c> 与 <c>ReadNext</c> 只在生产者线程调用，并在该线程退出前释放。</para>
    ///     <para>The frame source. Its <c>Open</c> and <c>ReadNext</c> are called on the producer thread only, and it is disposed before that thread exits.</para>
    /// </param>
    /// <param name="submitter">
    ///     <para>帧提交端。</para>
    ///     <para>The frame submitter.</para>
    /// </param>
    /// <param name="clock">
    ///     <para>单调时钟。</para>
    ///     <para>The monotonic clock.</para>
    /// </param>
    /// <param name="options">
    ///     <para>调度选项。</para>
    ///     <para>The scheduling options.</para>
    /// </param>
    /// <param name="mediaClock">
    ///     <para>可选媒体时间源，仅由调度节拍读取。</para>
    ///     <para>Optional media clock sampled only by scheduler ticks.</para>
    /// </param>
    /// <param name="sharedOriginTicks">
    ///     <para>原始视频时间戳的共同原点。外部时钟下省略表示输入已对齐。</para>
    ///     <para>Shared origin of raw video timestamps. Omission with an external clock means input is already aligned.</para>
    /// </param>
    /// <param name="endOnVideoCompletion">
    ///     <para>关闭时须由协调方显式允许会话结束。</para>
    ///     <para>When false, the coordinator must explicitly permit session completion.</para>
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <para>必需参数为空。</para>
    ///     <para>A required argument is null.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><see cref="PlaybackCoreOptions.QueueCapacity" /> 小于 1 或 <see cref="PlaybackCoreOptions.DeliveryTimeoutTicks" /> 不为正。</para>
    ///     <para><see cref="PlaybackCoreOptions.QueueCapacity" /> is less than 1 or <see cref="PlaybackCoreOptions.DeliveryTimeoutTicks" /> is not positive.</para>
    /// </exception>
    public PlaybackCore(
        IFrameSource<TFrame> source, IFrameSubmitter<TFrame> submitter, IPlaybackClock clock, PlaybackCoreOptions options,
        IMediaClockSource? mediaClock = null, long? sharedOriginTicks = null, bool endOnVideoCompletion = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(submitter);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.QueueCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.DeliveryTimeoutTicks);
        _source = source;
        _submitter = submitter;
        _clock = clock;
        _mediaClock = mediaClock;
        _timeline = new PlaybackTimeline(sharedOriginTicks ?? (mediaClock == null ? null : 0L));
        _allowEnd = endOnVideoCompletion;
        _options = options;
        _queue = new BoundedFrameQueue<TFrame>(options.QueueCapacity, _gate);

        // 生产者会长时间阻塞在解码与队满等待上，因此使用专用线程而不是线程池。
        var producerThread = new Thread(RunProducer) { IsBackground = true, Name = "Banned.Video.Playback.Producer" };
        producerThread.Start();
    }

    /// <summary>
    ///     <para>进程内单调递增、跨会话唯一的会话编号。</para>
    ///     <para>A session id that increases monotonically within the process and is unique across sessions.</para>
    /// </summary>
    public long SessionId => _sessionId;

    /// <summary>
    ///     <para>当前生命周期状态。</para>
    ///     <para>The current lifecycle state.</para>
    /// </summary>
    public PlaybackState State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    /// <summary>
    ///     <para>当前统计快照。</para>
    ///     <para>The current statistics snapshot.</para>
    /// </summary>
    public PlaybackStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new PlaybackStatistics
                {
                    FramesRead = _framesRead,
                    FramesEnqueued = _framesEnqueued,
                    LateSkippedFrames = _lateSkippedFrames,
                    RejectedFrames = _rejectedFrames,
                    UnpresentedReplacedFrames = _unpresentedReplacedFrames,
                    SubmittedFrames = _submittedFrames,
                    PresentedFrames = _presentedFrames,
                    ReadbackFrames = _readbackFrames,
                    QueueDepth = _queue.Count,
                    PeakQueueDepth = _queue.PeakCount,
                    QueueCapacity = _options.QueueCapacity,
                    OutstandingReferences = _outstandingReferences,
                    ProducerHeldReferences = _producerHeldReferences,
                    ConsumerHeldReferences = _consumerHeldReferences,
                    PeakHeldBytes = _peakHeldBytes,
                    MissingTimestampsLastDuration = _missingLastDuration,
                    MissingTimestampsNominalRate = _missingNominalRate,
                    DuplicateTimestamps = _duplicates,
                    RegressedTimestamps = _regressed,
                    StaleNotifications = _staleNotifications,
                    ProducerCompleted = _producerCompleted,
                    LastFrameIndex = _lastFrameIndex,
                    LastFrameSubmitted = _endFrameIndex >= 0 && _hasSubmitted && _lastSubmittedIndex == _endFrameIndex,
                    LastFrameConfirmed = _endFrameIndex >= 0 && _endConfirmed,
                    EndHoldUntilTicks = _endFrameIndex >= 0 ? _endHoldUntilTicks : -1,
                    Fault = _fault,
                    CleanupFault = _cleanupFault,
                    TerminalNotifications = _terminalNotifications,
                    WaitingProducers = _queue.WaitingProducers
                };
            }
        }
    }

    /// <summary>
    ///     <para>帧源 <c>Open</c> 完成时结束：成功为 <c>RanToCompletion</c>；失败为 <c>Faulted</c>，此时 <see cref="Completion" /> 随即转为 <c>Faulted</c>。</para>
    ///     <para>Completes when the source's <c>Open</c> finishes: <c>RanToCompletion</c> on success; <c>Faulted</c> on failure, in which case <see cref="Completion" /> soon becomes <c>Faulted</c> as well.</para>
    /// </summary>
    public Task Opening => _opening.Task;

    /// <summary>
    ///     <para>进入终态且清理完成时恰好完成一次。自然结束为 <c>RanToCompletion</c>，取消为 <c>Canceled</c>，故障为 <c>Faulted</c>。</para>
    ///     <para>Completes exactly once, when a terminal state has been entered and cleanup has finished: <c>RanToCompletion</c> for a natural end, <c>Canceled</c> for cancellation, <c>Faulted</c> for a fault.</para>
    /// </summary>
    /// <remarks>
    ///     <para>清理完成指帧源已关闭，且从帧源取得的每一帧都已归还。帧源若不响应取消，本任务会一直等到它返回。</para>
    ///     <para>Cleanup has finished once the source is closed and every frame obtained from it has been released. A source that ignores cancellation keeps this task pending until it returns.</para>
    /// </remarks>
    public Task Completion => _completion.Task;

    /// <summary>
    ///     <para>视频已完成末帧确认和保持或为空流，不代表音频结束。</para>
    ///     <para>Video has completed final delivery and hold or is empty, independently of audio completion.</para>
    /// </summary>
    internal bool VideoCompleted
    {
        get { lock (_gate) return _videoCompleted; }
    }

    /// <summary>
    ///     <para>读取指定最近已提交帧经调度器归一化后的目标媒体时间（百纳秒刻度）。</para>
    ///     <para>Reads the scheduler-normalized target media time in 100 ns ticks for the specified recently submitted frame.</para>
    /// </summary>
    internal bool TryGetSubmittedTargetMediaTicks(long frameIndex, out long targetMediaTicks)
    {
        lock (_gate)
        {
            if (_hasSubmitted && _lastSubmittedIndex == frameIndex)
            {
                targetMediaTicks = _lastSubmittedStartTicks;
                return true;
            }
            targetMediaTicks = 0;
            return false;
        }
    }

    /// <summary>
    ///     <para>允许两轨协调后的自然结束，仍须满足视频完成条件。</para>
    ///     <para>Allows coordinated natural completion, still subject to video completion.</para>
    /// </summary>
    internal void AllowEnd()
    {
        lock (_gate) _allowEnd = true;
        TryFinish(_clock.Now);
    }

    /// <summary>
    ///     <para>生产者是否已完成帧源关闭尝试。</para>
    ///     <para>Whether the producer has finished attempting to close the source.</para>
    /// </summary>
    internal bool ProducerDone
    {
        get
        {
            lock (_gate) return _producerDone;
        }
    }

    /// <summary>
    ///     <para>呈现端每个节拍调用一次：至多让提交端接受一个新帧，未到期时保持现有画面。</para>
    ///     <para>Called by the presenter on every tick: lets the submitter accept at most one new frame and keeps the current picture while nothing is due.</para>
    /// </summary>
    /// <returns>
    ///     <para>本节拍的结果。进入终态后重复调用持续返回同一终态类别。</para>
    ///     <para>The result of this tick. After a terminal state, repeated calls keep returning the same terminal kind.</para>
    /// </returns>
    public PlaybackTickResult Tick()
    {
        long now = _clock.Now;
        PlaybackTickResult result = Step(now);
        if (result.Kind == PlaybackTickKind.NoDueFrame) CheckEndDelivery(now);

        // 本次节拍若归还了最后一帧，终态通知在此发出。
        TryFinish(now);
        lock (_gate) return IsTerminal(_state) ? TerminalResult() : result;
    }

    /// <summary>
    ///     <para>通知某帧已被呈现。会话号过期或帧号未知时忽略并返回 false；同一帧重复通知返回 true 但不重复计数。</para>
    ///     <para>Reports that a frame was presented. Stale session ids and unknown frame indexes are ignored and return false; a repeated notification for the same frame returns true without counting again.</para>
    /// </summary>
    /// <param name="sessionId">
    ///     <para>发出该帧的会话编号。</para>
    ///     <para>The session the frame belongs to.</para>
    /// </param>
    /// <param name="frameIndex">
    ///     <para>被呈现的帧序号。</para>
    ///     <para>The presented frame's index.</para>
    /// </param>
    /// <returns>
    ///     <para>通知是否被本会话接受。</para>
    ///     <para>Whether this session accepted the notification.</para>
    /// </returns>
    public bool NotifyPresented(long sessionId, long frameIndex) => Confirm(sessionId, frameIndex, presented: true);

    /// <summary>
    ///     <para>通知某帧已被回读。会话号过期或帧号未知时忽略并返回 false；同一帧重复通知返回 true 但不重复计数。</para>
    ///     <para>Reports that a frame was read back. Stale session ids and unknown frame indexes are ignored and return false; a repeated notification for the same frame returns true without counting again.</para>
    /// </summary>
    /// <param name="sessionId">
    ///     <para>发出该帧的会话编号。</para>
    ///     <para>The session the frame belongs to.</para>
    /// </param>
    /// <param name="frameIndex">
    ///     <para>被回读的帧序号。</para>
    ///     <para>The read-back frame's index.</para>
    /// </param>
    /// <returns>
    ///     <para>通知是否被本会话接受。</para>
    ///     <para>Whether this session accepted the notification.</para>
    /// </returns>
    public bool NotifyReadback(long sessionId, long frameIndex) => Confirm(sessionId, frameIndex, presented: false);

    /// <summary>
    ///     <para>记录暂存成功后被宿主拒绝的帧。重复通知成功但不重复计数。</para>
    ///     <para>Records a host rejection after staging succeeded. Duplicate notifications succeed without counting twice.</para>
    /// </summary>
    public bool NotifyRejected(long sessionId, long frameIndex, string reason)
    {
        lock (_gate)
        {
            if (sessionId != _sessionId)
            {
                _staleNotifications++;
                return false;
            }

            ulong bit = ConfirmationBit(frameIndex);
            if ((_rejectedBits & bit) != 0) return true;
            if ((_submittedBits & bit) == 0 || ((_presentedBits | _readbackBits) & bit) != 0 || IsTerminal(_state)) return false;

            _rejectedBits |= bit;
            _rejectedFrames++;
            if ((_replacedBits & bit) != 0)
            {
                _replacedBits &= ~bit;
                _unpresentedReplacedFrames--;
            }
            if (_lateConfirmationIndex == frameIndex) _lateConfirmationIndex = -1;
            if (frameIndex == _lastFrameIndex)
                RecordLastFrameRejection(CreateFault(PlaybackFaultStage.Submit, $"末帧（帧 {frameIndex}）在暂存后被宿主拒绝：{reason}"));
            return true;
        }
    }

    /// <summary>
    ///     <para>冻结媒体时间。挂起期间 <see cref="Tick" /> 不会让任何帧变为到期；重复调用无害。</para>
    ///     <para>Freezes media time. While suspended, <see cref="Tick" /> never makes a frame due; repeated calls are harmless.</para>
    /// </summary>
    public void Suspend()
    {
        long now = _clock.Now;
        lock (_gate)
        {
            if (_suspended || IsTerminal(_state)) return;
            _suspended = true;
            _suspendClockTicks = now;
        }
    }

    /// <summary>
    ///     <para>解除冻结并扣除暂停时长；重复调用无害。</para>
    ///     <para>Lifts the freeze and subtracts the paused duration; repeated calls are harmless.</para>
    /// </summary>
    public void Resume()
    {
        long now = _clock.Now;
        lock (_gate)
        {
            if (!_suspended) return;
            _suspended = false;
            if (_originSet) _originClockTicks += now - _suspendClockTicks;
        }
    }

    /// <summary>
    ///     <para>非阻塞地终止会话：阻止新工作、唤醒生产者并归还已排队的帧。帧源若正阻塞在读取中，会等到它返回后再完成清理。</para>
    ///     <para>Stops the session without blocking: refuses new work, wakes the producer and releases queued frames. A source blocked in a read finishes its cleanup only after it returns.</para>
    /// </summary>
    /// <remarks>
    ///     <para>已有终态时不改变终态。</para>
    ///     <para>An existing terminal state is left unchanged.</para>
    /// </remarks>
    public void Cancel()
    {
        lock (_gate)
        {
            if (IsTerminal(_state)) return;
            _state = PlaybackState.Canceled;
            BeginStop();
        }
    }

    /// <summary>
    ///     <para>取消会话并等待清理完成。幂等、可重复调用，不在调用线程上同步等待。</para>
    ///     <para>Cancels the session and waits for cleanup. Idempotent and safe to call repeatedly; never blocks the calling thread synchronously.</para>
    /// </summary>
    /// <returns>
    ///     <para>清理完成时结束的任务。取消与故障的结局不从这里抛出，它们保存在 <see cref="State" />、<see cref="Statistics" /> 与 <see cref="Completion" /> 中。</para>
    ///     <para>A task that completes when cleanup has finished. Cancellation and fault outcomes are not thrown from here; they are available in <see cref="State" />, <see cref="Statistics" /> and <see cref="Completion" />.</para>
    /// </returns>
    public ValueTask DisposeAsync()
    {
        Cancel();
        Task completion = _completion.Task;
        return completion.IsCompletedSuccessfully ? default : new ValueTask(ObserveAsync(completion));
    }

    private static async Task ObserveAsync(Task completion)
    {
        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消是预期的终态。
        }
        catch (PlaybackFaultException)
        {
            // 故障已保存在 Statistics.Fault 与 Completion 中；这里只负责观察，避免成为未观察的任务异常。
        }
    }

    private static bool IsTerminal(PlaybackState state) => state is PlaybackState.Ended or PlaybackState.Canceled or PlaybackState.Faulted;

    private static PlaybackFault CreateFault(PlaybackFaultStage stage, string message, Exception? exception = null, int nativeErrorCode = 0) =>
        new(stage, message, exception, nativeErrorCode);

    private PlaybackTickResult NoDueResult()
    {
        lock (_gate)
        {
            return _queue.TryPeek(out QueuedFrame<TFrame> head)
                ? new PlaybackTickResult(PlaybackTickKind.NoDueFrame, -1, head.Timing.StartTicks, null)
                : new PlaybackTickResult(PlaybackTickKind.NoDueFrame, -1, -1, null);
        }
    }

    private PlaybackTickResult TerminalResult()
    {
        lock (_gate)
        {
            return _state switch
            {
                PlaybackState.Ended => new PlaybackTickResult(PlaybackTickKind.Ended, -1, -1, null),
                PlaybackState.Canceled => new PlaybackTickResult(PlaybackTickKind.Canceled, -1, -1, null),
                _ => new PlaybackTickResult(PlaybackTickKind.Faulted, -1, -1, _fault)
            };
        }
    }

    // 生产者线程

    private void RunProducer()
    {
        bool opened = false;
        try
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            FrameSourceOpenResult open = _source.Open(_cancellation.Token);
            if (open.Succeeded)
            {
                opened = true;
                lock (_gate)
                {
                    if (_state == PlaybackState.Opening) _state = PlaybackState.Priming;
                }
                _opening.TrySetResult();
                while (TryOfferNextFrame())
                {
                }
            }
            else
            {
                CompleteOpeningWithFault(open.Fault ?? CreateFault(PlaybackFaultStage.Open, "帧源打开失败。", null));
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // 取消是调用方的意图而不是故障；终态已由 Cancel 建立。
            if (!opened) _opening.TrySetCanceled();
        }
        catch (Exception exception)
        {
            string message = opened ? $"读取帧源时抛出异常：{exception.Message}" : $"打开帧源时抛出异常：{exception.Message}";
            CompleteOpeningWithFault(CreateFault(opened ? PlaybackFaultStage.Read : PlaybackFaultStage.Open, message, exception));
        }
        finally
        {
            CloseSourceAndFinish();
        }
    }

    private void CompleteOpeningWithFault(PlaybackFault fault)
    {
        // 取消先于故障到达时终态保持 Canceled，Opening 随之按取消结束。
        if (Fail(fault)) _opening.TrySetException(new PlaybackFaultException(fault));
        else _opening.TrySetCanceled();
    }

    // 每次调用都取得输入（读帧）、等待（队满）或改变状态（结束、故障、取消）；返回 false 即生产者退出。
    private bool TryOfferNextFrame()
    {
        CancellationToken token = _cancellation.Token;
        token.ThrowIfCancellationRequested();
        FrameSourceReadResult<TFrame> read = _source.ReadNext(token);
        if (read.Status == FrameSourceStatus.EndOfStream)
        {
            CompleteProducer();
            return false;
        }

        TFrame? frame = read.Frame;
        if (read.Status != FrameSourceStatus.Frame || frame is null)
        {
            // 源给出了没有帧的结果：先记录首个原因，再归还可能附带的帧引用，然后终止生产者。
            PlaybackFault fault = read.Status == FrameSourceStatus.Failed
                ? read.Fault ?? CreateFault(PlaybackFaultStage.Read, "帧源读取失败。", null)
                : CreateFault(PlaybackFaultStage.Read, $"帧源返回了没有帧的结果 {read.Status}。", null);
            Fail(fault);
            if (frame is not null)
            {
                lock (_gate) RegisterProducerFrame(read.FrameBytes);
                ReleaseProducerFrame(frame, read.FrameBytes);
            }
            return false;
        }

        lock (_gate) RegisterProducerFrame(read.FrameBytes);
        FrameTiming timing = default;
        PlaybackFault? timelineFault;
        try
        {
            timelineFault = _timeline.TryNormalize(read.Timing, out timing);
        }
        catch (Exception exception)
        {
            // 时间轴归一化只应以故障返回；万一抛出异常，同样不逃出生产者线程，下面的归还路径照常执行。
            timelineFault = CreateFault(PlaybackFaultStage.Internal, $"第 {_lastFrameIndex + 1} 帧的时间轴处理抛出异常：{exception.Message}", exception);
        }

        if (timelineFault is not null)
        {
            // 时间戳无法定时间轴：明确报错，不当作 0，也不静默丢弃。
            Fail(timelineFault);
            ReleaseProducerFrame(frame, read.FrameBytes);
            return false;
        }

        lock (_gate)
        {
            // 后续帧已到，上一帧不受末帧交付期限约束。此时它仍在确认窗口内。
            if (_lateConfirmationIndex >= 0)
            {
                ulong bit = 1UL << (int)(_lateConfirmationIndex - _confirmationBase);
                RecordConfirmation(bit, _options.DeliveryConfirmation == PlaybackDeliveryConfirmation.Presented);
                _lateConfirmationIndex = -1;
            }

            _lastFrameIndex = timing.FrameIndex;
            _lastFrameRejection = null;
            _lastFrameStartTicks = timing.StartTicks;
            _lastFrameDurationTicks = timing.DurationTicks;
            _lastIntervalTicks = _timeline.LastIntervalTicks;
            switch (timing.Correction)
            {
                case TimestampCorrection.MissingLastDuration:
                    _missingLastDuration++;
                    break;
                case TimestampCorrection.MissingNominalRate:
                    _missingNominalRate++;
                    break;
                case TimestampCorrection.Duplicate:
                    _duplicates++;
                    break;
                case TimestampCorrection.Regressed:
                    _regressed++;
                    break;
            }
        }

        // 队满时在队列内阻塞等待，可被取消唤醒；等待期间不持有会话锁。
        if (_queue.Enqueue(frame, timing, read.FrameBytes, token) != FrameQueueWaitStatus.Accepted)
        {
            // 队列已中止：帧未入队，所有权仍在生产者。
            ReleaseProducerFrame(frame, read.FrameBytes);
            return false;
        }

        lock (_gate)
        {
            _producerHeldReferences--;
            _framesEnqueued++;
        }
        return true;
    }

    private void RegisterProducerFrame(long frameBytes)
    {
        _framesRead++;
        _producerHeldReferences++;
        _outstandingReferences++;
        _heldBytes += frameBytes;
        if (_heldBytes > _peakHeldBytes) _peakHeldBytes = _heldBytes;
    }

    // 归还仍由生产者持有的帧：已登记、尚未入队。
    private void ReleaseProducerFrame(TFrame frame, long frameBytes) =>
        RecordCleanupFailure(DisposeHeldFrame(frame, frameBytes, FrameHolder.Producer));

    private void CompleteProducer()
    {
        lock (_gate)
        {
            _producerCompleted = true;
            if (_framesRead > 0)
            {
                // 末帧到此才确定：它可能仍在排队、待提交，也可能早已提交并确认。
                _endFrameIndex = _lastFrameIndex;
                _endConfirmed = IsEndConfirmed(_endFrameIndex);
                UpdateEndHold();
                if (_lastFrameRejection is { } rejection)
                    Fail(rejection);
                else if (_lateConfirmationIndex == _endFrameIndex)
                    Fail(CreateEndDeliveryFault());
            }

            if (_state is PlaybackState.Priming or PlaybackState.Running) _state = PlaybackState.Draining;
            _queue.CompleteProducer();
        }
    }

    private void CloseSourceAndFinish()
    {
        try
        {
            _source.Dispose();
        }
        catch (Exception exception)
        {
            // Fail 在已有终态时只补记清理故障，保留首个原因。
            Fail(CreateFault(PlaybackFaultStage.Cleanup, $"关闭帧源时抛出异常：{exception.Message}", exception));
        }

        // 末帧可能已确认并保持到期，调用方此时可能只在等待 Completion。
        lock (_gate) _producerDone = true;
        TryFinish(_clock.Now);
    }

    // 终态与清理

    private bool Fail(PlaybackFault fault)
    {
        bool transitioned;
        lock (_gate)
        {
            transitioned = !IsTerminal(_state);
            if (transitioned)
            {
                _state = PlaybackState.Faulted;
                _fault = fault;
            }
            else if (fault.Stage == PlaybackFaultStage.Cleanup)
            {
                // 已有终态：清理阶段的错误只作附加信息，不覆盖首个原因。
                _cleanupFault ??= fault;
            }

            if (transitioned) BeginStop();
        }
        return transitioned;
    }

    /// <summary>
    ///     <para>持锁中止队列，异步执行取消回调和帧清理。</para>
    ///     <para>Aborts the queue under lock and runs cancellation callbacks and frame cleanup asynchronously.</para>
    /// </summary>
    private void BeginStop()
    {
        _stopPending = true;
        _queue.Abort();
        Task callbacks = _cancellation.CancelAsync();
        _ = Task.Run(async () =>
        {
            RunCleanup();
            try
            {
                await callbacks.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                lock (_gate) _cleanupFault ??= CreateFault(PlaybackFaultStage.Cleanup, $"取消回调失败：{exception.Message}", exception);
            }
            finally
            {
                lock (_gate) _stopPending = false;
                TryFinish();
            }
        });
    }

    private void RecordCleanupFailure(Exception? failure)
    {
        if (failure is null) return;
        lock (_gate) _cleanupFault ??= CreateFault(PlaybackFaultStage.Cleanup, $"释放帧时抛出异常：{failure.Message}", failure);
    }

    private Exception? DisposeHeldFrame(TFrame frame, long frameBytes, FrameHolder holder)
    {
        Exception? failure = null;
        // 释放帧不持锁：原生帧的释放可能阻塞。
        try
        {
            frame.Dispose();
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        lock (_gate)
        {
            _outstandingReferences--;
            _heldBytes -= frameBytes;
            // 只有生产者或消费者「在手」的帧才计入各自的持有数；排队中的帧两者都不占。
            if (holder == FrameHolder.Producer) _producerHeldReferences--;
            else if (holder == FrameHolder.Consumer) _consumerHeldReferences--;
        }
        return failure;
    }

    private bool TryReleaseFrame(TFrame frame, long frameBytes)
    {
        Exception? failure = DisposeHeldFrame(frame, frameBytes, FrameHolder.Consumer);
        if (failure is null) return true;

        // 消费者在正常调度中释放帧时出错：按清理阶段的故障处理。
        Fail(CreateFault(PlaybackFaultStage.Cleanup, $"释放帧时抛出异常：{failure.Message}", failure));
        return false;
    }

    private void RunCleanup()
    {
        while (true)
        {
            TFrame frame;
            long frameBytes;
            FrameHolder holder;
            lock (_gate)
            {
                if (!IsTerminal(_state)) return;
                if (_queue.TryDequeue(out QueuedFrame<TFrame> entry))
                {
                    frame = entry.Frame;
                    frameBytes = entry.FrameBytes;
                    holder = FrameHolder.Queue;
                }
                else if (_pendingFrame is not null)
                {
                    frame = _pendingFrame;
                    frameBytes = _pendingBytes;
                    holder = FrameHolder.Consumer;
                    _pendingFrame = null;
                }
                else
                {
                    return;
                }
            }

            RecordCleanupFailure(DisposeHeldFrame(frame, frameBytes, holder));
        }
    }

    private void TryFinish(long? now = null)
    {
        PlaybackState state;
        PlaybackFault? fault;
        lock (_gate)
        {
            // 清理完成的判据：帧源已关闭（生产者已退出），且从帧源取得的每一帧都已归还。
            if (_stopPending || !_producerDone || _outstandingReferences != 0 || _terminalNotifications != 0) return;
            if (!IsTerminal(_state))
            {
                if (!_videoCompleted && (!now.HasValue || !CanEnd(now.Value))) return;
                _videoCompleted = true;
                if (!_allowEnd) return;
                _state = PlaybackState.Ended;
            }
            _terminalNotifications++;
            state = _state;
            fault = _fault;
        }

        // 终态只通知一次；任务的完成在锁外进行。
        switch (state)
        {
            case PlaybackState.Ended:
                _completion.TrySetResult();
                break;
            case PlaybackState.Canceled:
                _completion.TrySetCanceled();
                break;
            default:
                _completion.TrySetException(new PlaybackFaultException(fault!));
                break;
        }
    }

    // 呈现节拍

    private PlaybackTickResult Step(long now)
    {
        long mediaNow;
        int remaining;
        lock (_gate)
        {
            if (IsTerminal(_state)) return TerminalResult();
            // 挂起期间媒体时间冻结，不得让任何帧变为到期。
            if (_suspended || _videoCompleted) return NoDueResult();
            if (_mediaClock != null)
            {
                _mediaValid = _mediaClock.TryGetMediaTicks(out long ticks);
                if (!_mediaValid) return NoDueResult();
                _mediaTicks = ticks;
                _sampledAt = now;
                if (_confirmationNeedsSample)
                {
                    _confirmationNeedsSample = false;
                    _lastConfirmedMediaTicks = ticks;
                    if (_endConfirmed) UpdateEndHold();
                }
            }
            if (!_originSet)
            {
                if (_queue.Count == 0) return NoDueResult();

                // 单调计时从首个可调度节拍起算，外部媒体时间保留两轨起始差。
                _originSet = true;
                _originClockTicks = now;
                if (_state is PlaybackState.Opening or PlaybackState.Priming) _state = PlaybackState.Running;
            }
            mediaNow = MediaNow(now);
            remaining = _queue.Count;
        }
        return SubmitDueFrames(mediaNow, remaining);
    }

    private PlaybackTickResult SubmitDueFrames(long mediaNow, int remaining)
    {
        // 已有待提交帧时先重试它，不用新帧无声覆盖。
        TFrame? pendingFrame;
        FrameTiming pendingTiming;
        long pendingBytes;
        lock (_gate)
        {
            if (IsTerminal(_state)) return TerminalResult();
            pendingFrame = _pendingFrame;
            pendingTiming = _pendingTiming;
            pendingBytes = _pendingBytes;
            _pendingFrame = null;
        }
        if (pendingFrame is not null)
            return Submit(new QueuedFrame<TFrame>(pendingFrame, pendingTiming, pendingBytes));

        if (remaining == 0) return NoDueResult();
        while (true)
        {
            QueuedFrame<TFrame> entry;
            bool superseded;
            lock (_gate)
            {
                if (IsTerminal(_state)) return TerminalResult();
                if (!_queue.TryPeek(out QueuedFrame<TFrame> head)) return NoDueResult();
                if (head.Timing.StartTicks > mediaNow)
                    return new PlaybackTickResult(PlaybackTickKind.NoDueFrame, -1, head.Timing.StartTicks, null);

                // 队首已到期。紧随其后的帧若同样到期，队首就被最新到期帧取代。
                _queue.TryDequeue(out entry);
                _consumerHeldReferences++;
                // 释放旧帧期间补入的帧留给下一节拍。
                remaining--;
                superseded = remaining > 0 &&
                             _queue.TryPeek(out QueuedFrame<TFrame> next) &&
                             next.Timing.StartTicks <= mediaNow;
            }
            if (!superseded) return Submit(in entry);

            // 更早的到期帧逐一释放并计入迟到跳过。
            if (!TryReleaseFrame(entry.Frame, entry.FrameBytes)) return TerminalResult();
            lock (_gate) _lateSkippedFrames++;
        }
    }

    private PlaybackTickResult Submit(in QueuedFrame<TFrame> entry)
    {
        TFrame frame = entry.Frame;
        long frameIndex = entry.Timing.FrameIndex;
        FrameSubmitResult result;
        try
        {
            // 同步调用且不持锁：提交端可能等待 GPU。
            result = _submitter.Submit(frame, frameIndex);
        }
        catch (Exception exception)
        {
            return FailSubmit(entry, CreateFault(PlaybackFaultStage.Submit, $"提交第 {frameIndex} 帧时提交端抛出异常：{exception.Message}", exception));
        }

        switch (result.Status)
        {
            case FrameSubmitStatus.Accepted:
            {
                long acceptedAt = _clock.Now;
                lock (_gate)
                {
                    _submittedFrames++;
                    if (_hasSubmitted && !IsEndConfirmed(_lastSubmittedIndex))
                    {
                        ulong previousBit = ConfirmationBit(_lastSubmittedIndex);
                        if ((_rejectedBits & previousBit) == 0)
                        {
                            _replacedBits |= previousBit;
                            _unpresentedReplacedFrames++;
                        }
                    }
                    _hasSubmitted = true;
                    _lastSubmittedIndex = frameIndex;
                    _lastSubmittedStartTicks = entry.Timing.StartTicks;
                    _confirmationNeedsSample = false;
                    _lastSubmittedActiveTicks = ActiveTicks(acceptedAt);
                    TrackSubmitted(frameIndex);
                }

                // 提交端返回即视为数据已被复制或接管，立即归还源帧引用。
                if (!TryReleaseFrame(frame, entry.FrameBytes)) return TerminalResult();
                return new PlaybackTickResult(PlaybackTickKind.FrameSubmitted, frameIndex, -1, null);
            }
            case FrameSubmitStatus.Busy:
            {
                // Busy 期间不重复计交付，帧原样保留为待提交状态。
                bool parked;
                lock (_gate)
                {
                    parked = !IsTerminal(_state);
                    if (parked)
                    {
                        _pendingFrame = frame;
                        _pendingTiming = entry.Timing;
                        _pendingBytes = entry.FrameBytes;
                    }
                }

                // 调用 Submit 期间进入终态：不再保留待提交帧。
                if (!parked)
                {
                    TryReleaseFrame(frame, entry.FrameBytes);
                    return TerminalResult();
                }
                return new PlaybackTickResult(PlaybackTickKind.Busy, frameIndex, entry.Timing.StartTicks, null);
            }
            case FrameSubmitStatus.Rejected:
            {
                lock (_gate)
                {
                    _rejectedFrames++;
                    if (frameIndex == _lastFrameIndex)
                    {
                        string message = $"末帧（帧 {frameIndex}）被提交端拒绝。";
                        if (result.Fault is { } cause) message = $"{message} {cause.Message}";
                        RecordLastFrameRejection(CreateFault(PlaybackFaultStage.Submit, message,
                            result.Fault?.Exception, result.Fault?.NativeErrorCode ?? 0));
                    }
                }

                if (!TryReleaseFrame(frame, entry.FrameBytes)) return TerminalResult();
                return NoDueResult();
            }
            default:
                return FailSubmit(entry, result.Fault ?? CreateFault(PlaybackFaultStage.Submit, $"第 {frameIndex} 帧被提交端报告为失败。", null));
        }
    }

    private PlaybackTickResult FailSubmit(in QueuedFrame<TFrame> entry, PlaybackFault fault)
    {
        // 先记录首个原因，再归还帧：帧恰好释放一次，提交端的异常不逃出 Tick。
        Fail(fault);
        TryReleaseFrame(entry.Frame, entry.FrameBytes);
        return TerminalResult();
    }

    // 结束判定

    private void CheckEndDelivery(long now)
    {
        PlaybackFault? fault = null;
        lock (_gate)
        {
            if (IsTerminal(_state) || !_producerCompleted || _endFrameIndex < 0 || _outstandingReferences != 0) return;

            if (!_hasSubmitted || _lastSubmittedIndex != _endFrameIndex)
            {
                // 末帧不可丢：它已出队却没有被提交端接受，之后也不会再有帧。
                fault = CreateFault(PlaybackFaultStage.Submit, $"末帧（帧 {_endFrameIndex}）未被提交端接受。末帧不可丢弃，播放无法正常结束。", null);
            }
            else if (!_endConfirmed)
            {
                if (DeliveryExpired(now)) fault = CreateEndDeliveryFault();
            }
        }

        if (fault is not null) Fail(fault);
    }

    private PlaybackFault CreateEndDeliveryFault()
    {
        long index = _endFrameIndex;
        string awaited = _options.DeliveryConfirmation == PlaybackDeliveryConfirmation.Presented ? "Presented（NotifyPresented）" : "Readback（NotifyReadback）";
        return CreateFault(PlaybackFaultStage.EndDelivery,
            $"末帧（帧 {index}）提交后超过 {_options.DeliveryTimeoutTicks} 滴答仍未确认交付，停在等待{awaited}。已提交=True，已呈现={IsPresented(index)}，已回读={IsReadback(index)}。");
    }

    private void RecordLastFrameRejection(PlaybackFault fault)
    {
        // 调用方持锁并确认帧号仍是最新解码帧；若还有下一帧，生产者会清除这条诊断。
        _lastFrameRejection = fault;
        if (_producerCompleted) Fail(fault);
    }

    private void UpdateEndHold()
    {
        long holdTicks = _lastFrameDurationTicks > 0 ? _lastFrameDurationTicks : _lastIntervalTicks;
        long start = _endConfirmed ? Math.Max(_lastFrameStartTicks, _lastConfirmedMediaTicks) : _lastFrameStartTicks;
        _endHoldUntilTicks = start > long.MaxValue - holdTicks ? long.MaxValue : start + holdTicks;
    }

    // 交付确认

    private bool Confirm(long sessionId, long frameIndex, bool presented)
    {
        long now = _clock.Now;
        lock (_gate)
        {
            if (sessionId != _sessionId)
            {
                _staleNotifications++;
                return false;
            }

            // 未知帧号：从未提交（如被迟到跳过），或早于确认窗口。
            ulong bit = ConfirmationBit(frameIndex);
            if ((_submittedBits & bit) == 0 || (_rejectedBits & bit) != 0) return false;

            ulong confirmed = presented ? _presentedBits : _readbackBits;
            // 同一帧重复通知（窗口模式的历史帧重绘）不重复计数。
            if ((confirmed & bit) != 0) return true;
            if (IsTerminal(_state)) return false;
            if (_hasSubmitted &&
                frameIndex == _lastSubmittedIndex &&
                frameIndex == _lastFrameIndex &&
                presented == (_options.DeliveryConfirmation == PlaybackDeliveryConfirmation.Presented) &&
                DeliveryExpired(now))
            {
                // EOF 可能晚于确认，先保留超时结果，等末帧身份确定再报错。
                _lateConfirmationIndex = frameIndex;
                if (_producerCompleted && frameIndex == _endFrameIndex) Fail(CreateEndDeliveryFault());
                return false;
            }

            RecordConfirmation(bit, presented);

            if (frameIndex != _lastSubmittedIndex ||
                presented != (_options.DeliveryConfirmation == PlaybackDeliveryConfirmation.Presented)) return true;

            _lastConfirmedMediaTicks = MediaNow(now);
            // 异步确认不能回溯到较早的采样点，等下一次有效节拍再起算保持时长。
            _confirmationNeedsSample = _mediaClock != null && (!_mediaValid || now > _sampledAt);
            if (!_producerCompleted || frameIndex != _endFrameIndex) return true;
            _endConfirmed = true;
            UpdateEndHold();
        }

        TryFinish(now);
        return true;
    }

    /// <summary>
    ///     <para>在锁内登记已去重的呈现或回读确认。</para>
    ///     <para>Records a deduplicated presentation or readback confirmation under the lock.</para>
    /// </summary>
    private void RecordConfirmation(ulong bit, bool presented)
    {
        if (presented)
        {
            _presentedBits |= bit;
            _presentedFrames++;
        }
        else
        {
            _readbackBits |= bit;
            _readbackFrames++;
        }
    }

    private bool CanEnd(long now)
    {
        if (!_producerCompleted) return false;
        if (_framesRead == 0) return true;

        return _endFrameIndex >= 0 &&
               _queue.Count == 0 &&
               _pendingFrame is null &&
               _hasSubmitted && _lastSubmittedIndex == _endFrameIndex &&
               _endConfirmed && !_confirmationNeedsSample &&
               (_mediaClock == null || _mediaValid) &&
               MediaNow(now) >= _endHoldUntilTicks;
    }

    private void TrackSubmitted(long frameIndex)
    {
        // 窗口覆盖最近 64 个已提交帧号。帧号单调递增；被迟到跳过的帧号从不进入窗口，其通知按未知帧处理。
        long offset = frameIndex - _confirmationBase;
        if (offset >= ConfirmationWindowBits)
        {
            int shift = (int)(offset - (ConfirmationWindowBits - 1));
            _confirmationBase += shift;
            _submittedBits = ShiftOut(_submittedBits, shift);
            _presentedBits = ShiftOut(_presentedBits, shift);
            _readbackBits = ShiftOut(_readbackBits, shift);
            _rejectedBits = ShiftOut(_rejectedBits, shift);
            _replacedBits = ShiftOut(_replacedBits, shift);
            offset = frameIndex - _confirmationBase;
        }
        _submittedBits |= 1UL << (int)offset;
    }

    private ulong ConfirmationBit(long frameIndex)
    {
        long offset = frameIndex - _confirmationBase;
        return offset >= 0 && offset < ConfirmationWindowBits ? 1UL << (int)offset : 0;
    }

    private bool IsPresented(long frameIndex)
    {
        long offset = frameIndex - _confirmationBase;
        return offset >= 0 && offset < ConfirmationWindowBits && (_presentedBits & (1UL << (int)offset)) != 0;
    }

    private bool IsReadback(long frameIndex)
    {
        long offset = frameIndex - _confirmationBase;
        return offset >= 0 && offset < ConfirmationWindowBits && (_readbackBits & (1UL << (int)offset)) != 0;
    }

    private bool IsEndConfirmed(long frameIndex) =>
        _options.DeliveryConfirmation == PlaybackDeliveryConfirmation.Presented ? IsPresented(frameIndex) : IsReadback(frameIndex);

    private static ulong ShiftOut(ulong bits, int shift) => shift >= ConfirmationWindowBits ? 0 : bits >> shift;

    /// <summary>
    ///     <para>扣除显式暂停的单调时间，音频欠载不会冻结交付期限。</para>
    ///     <para>Monotonic time excluding explicit suspension, unaffected by audio underruns.</para>
    /// </summary>
    private long ActiveTicks(long now) => (_suspended ? _suspendClockTicks : now) - _originClockTicks;

    /// <summary>
    ///     <para>节拍与异步确认共用同一交付期限。</para>
    ///     <para>Uses the same delivery deadline for ticks and asynchronous confirmation.</para>
    /// </summary>
    private bool DeliveryExpired(long now) => ActiveTicks(now) - _lastSubmittedActiveTicks > _options.DeliveryTimeoutTicks;

    /// <summary>
    ///     <para>跨线程确认只使用调度线程缓存的外部读数。</para>
    ///     <para>Cross-thread confirmation uses only the external reading cached by the scheduler.</para>
    /// </summary>
    private long MediaNow(long now) => _mediaClock == null ? ActiveTicks(now) : _mediaTicks;
}
