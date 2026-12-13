using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>播放调度测试用的可释放帧：记录自身被 Dispose 的次数，并由 <see cref="PlaybackFrameTracker" /> 汇总。</para>
///     <para>Disposable frame used by playback scheduling tests: records how many times it was disposed and is aggregated by <see cref="PlaybackFrameTracker" />.</para>
/// </summary>
internal sealed class PlaybackTestFrame : IDisposable
{
    private readonly PlaybackFrameTracker? _tracker;
    private int _disposeCount;

    /// <summary>
    ///     <para>创建测试帧。</para>
    ///     <para>Creates a test frame.</para>
    /// </summary>
    internal PlaybackTestFrame(long index, PlaybackFrameTracker? tracker = null)
    {
        Index = index;
        _tracker = tracker;
    }

    /// <summary>
    ///     <para>帧在帧源中的序号。</para>
    ///     <para>The frame's index within the source.</para>
    /// </summary>
    public long Index { get; }

    /// <summary>
    ///     <para>被 Dispose 的次数。</para>
    ///     <para>How many times the frame was disposed.</para>
    /// </summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>
    ///     <para>为 true 时 Dispose 在计数之后抛出异常，用于模拟原生帧释放失败。</para>
    ///     <para>When true, Dispose throws after counting, simulating a failed native frame release.</para>
    /// </summary>
    internal bool ThrowOnDispose { get; set; }

    /// <summary>
    ///     <para>释放帧时控制生产者补帧的时序。</para>
    ///     <para>Controls the timing of queue refills during frame disposal.</para>
    /// </summary>
    internal Action? OnDispose { get; set; }

    /// <summary>
    ///     <para>记录一次释放。</para>
    ///     <para>Records one release.</para>
    /// </summary>
    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCount);
        _tracker?.OnDisposed();
        OnDispose?.Invoke();
        if (ThrowOnDispose) throw new InvalidOperationException("测试：帧释放抛出异常");
    }
}

/// <summary>
///     <para>汇总测试帧的创建与释放，用于独立核对「每帧恰好释放一次」。</para>
///     <para>Aggregates test frame creation and release to independently check that every frame is disposed exactly once.</para>
/// </summary>
internal sealed class PlaybackFrameTracker
{
    private readonly object _gate = new();
    private readonly List<PlaybackTestFrame> _frames = [];
    private int _created;
    private int _disposeCalls;

    /// <summary>
    ///     <para>创建并登记一帧。</para>
    ///     <para>Creates and registers a frame.</para>
    /// </summary>
    public PlaybackTestFrame Create(long index)
    {
        var frame = new PlaybackTestFrame(index, this);
        Interlocked.Increment(ref _created);
        lock (_gate) _frames.Add(frame);
        return frame;
    }

    /// <summary>
    ///     <para>已创建的帧数。</para>
    ///     <para>Frames created so far.</para>
    /// </summary>
    public int Created => Volatile.Read(ref _created);

    /// <summary>
    ///     <para>已发出的 Dispose 调用总数。</para>
    ///     <para>Total Dispose calls issued so far.</para>
    /// </summary>
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    /// <summary>
    ///     <para>已创建但尚未释放的帧数（创建数减 Dispose 调用数）。</para>
    ///     <para>Frames created but not released yet (created minus Dispose calls).</para>
    /// </summary>
    public int Live => Created - DisposeCalls;

    /// <summary>
    ///     <para>全部已创建帧的快照。</para>
    ///     <para>A snapshot of every created frame.</para>
    /// </summary>
    public PlaybackTestFrame[] Frames
    {
        get
        {
            lock (_gate) return _frames.ToArray();
        }
    }

    /// <summary>
    ///     <para>按序号查找帧。</para>
    ///     <para>Finds a frame by index.</para>
    /// </summary>
    public PlaybackTestFrame? Find(long index) => Frames.FirstOrDefault(frame => frame.Index == index);

    internal void OnDisposed() => Interlocked.Increment(ref _disposeCalls);
}

/// <summary>
///     <para>由用例手动推进的单调时钟。</para>
///     <para>A monotonic clock advanced manually by the test case.</para>
/// </summary>
internal sealed class ManualPlaybackClock : IPlaybackClock
{
    private long _now;

    /// <summary>
    ///     <para>当前读数（100 ns 滴答）。</para>
    ///     <para>The current reading in 100 ns ticks.</para>
    /// </summary>
    public long Now => Volatile.Read(ref _now);

    /// <summary>
    ///     <para>把读数设为指定滴答数。</para>
    ///     <para>Sets the reading to the given ticks.</para>
    /// </summary>
    public void Set(long ticks) => Volatile.Write(ref _now, ticks);

    /// <summary>
    ///     <para>推进指定滴答数。</para>
    ///     <para>Advances the reading by the given ticks.</para>
    /// </summary>
    public void Advance(long ticks) => Interlocked.Add(ref _now, ticks);
}

/// <summary>
///     <para>假帧源的单个脚本步骤。</para>
///     <para>One scripted step of the fake frame source.</para>
/// </summary>
internal readonly struct PlaybackSourceStep
{
    /// <summary>
    ///     <para>该步返回的结果类别。</para>
    ///     <para>The outcome this step returns.</para>
    /// </summary>
    public FrameSourceStatus Status { get; init; }

    /// <summary>
    ///     <para>返回帧时的时间信息。</para>
    ///     <para>Timing of the returned frame.</para>
    /// </summary>
    public FrameTimingInput Timing { get; init; }

    /// <summary>
    ///     <para>返回帧时声称的平面字节数。</para>
    ///     <para>Plane bytes claimed by the returned frame.</para>
    /// </summary>
    public long Bytes { get; init; }

    /// <summary>
    ///     <para>返回失败时附带的故障。</para>
    ///     <para>Fault attached to a failure.</para>
    /// </summary>
    public PlaybackFault? Fault { get; init; }

    /// <summary>
    ///     <para>非空时该步直接抛出此异常。</para>
    ///     <para>When non-null the step throws this exception.</para>
    /// </summary>
    public Exception? Exception { get; init; }

    /// <summary>
    ///     <para>为 true 时该步返回 Frame 状态但不带帧引用（违反契约的源结果）。</para>
    ///     <para>When true the step reports the Frame status without a frame reference (a contract-violating source result).</para>
    /// </summary>
    public bool OmitFrame { get; init; }

    /// <summary>
    ///     <para>为 true 时该步创建的帧在 Dispose 时抛出异常。</para>
    ///     <para>When true the frame created by this step throws when disposed.</para>
    /// </summary>
    public bool ThrowOnDispose { get; init; }

    /// <summary>
    ///     <para>返回一帧的步骤。</para>
    ///     <para>A step that returns a frame.</para>
    /// </summary>
    public static PlaybackSourceStep Frame(in FrameTimingInput timing, long bytes = 4096) =>
        new() { Status = FrameSourceStatus.Frame, Timing = timing, Bytes = bytes };

    /// <summary>
    ///     <para>声称返回帧却不带帧引用的步骤。</para>
    ///     <para>A step that claims to return a frame but carries no frame reference.</para>
    /// </summary>
    public static PlaybackSourceStep FrameWithoutReference(in FrameTimingInput timing) =>
        new() { Status = FrameSourceStatus.Frame, Timing = timing, OmitFrame = true };

    /// <summary>
    ///     <para>返回流结束的步骤。</para>
    ///     <para>A step that reports the end of the stream.</para>
    /// </summary>
    public static PlaybackSourceStep End => new() { Status = FrameSourceStatus.EndOfStream };

    /// <summary>
    ///     <para>返回读取失败的步骤。</para>
    ///     <para>A step that reports a read failure.</para>
    /// </summary>
    public static PlaybackSourceStep Fail(PlaybackFault fault) => new() { Status = FrameSourceStatus.Failed, Fault = fault };

    /// <summary>
    ///     <para>抛出异常的步骤。</para>
    ///     <para>A step that throws.</para>
    /// </summary>
    public static PlaybackSourceStep Throws(Exception exception) => new() { Status = FrameSourceStatus.Failed, Exception = exception };
}

/// <summary>
///     <para>假帧源的竞争点闸门：读出到指定步骤之前阻塞，直到用例放行。</para>
///     <para>A race-point gate of the fake frame source: blocks before reading a given step until the test case releases it.</para>
/// </summary>
internal sealed class PlaybackSourceGate
{
    private readonly ManualResetEventSlim _reached = new(false);
    private readonly ManualResetEventSlim _release = new(false);

    /// <summary>
    ///     <para>创建闸门。</para>
    ///     <para>Creates the gate.</para>
    /// </summary>
    /// <param name="stepIndex">
    ///     <para>读出之前会阻塞的步骤序号（从 0 起）。</para>
    ///     <para>The zero-based index of the step before which reading blocks.</para>
    /// </param>
    internal PlaybackSourceGate(int stepIndex)
    {
        StepIndex = stepIndex;
    }

    /// <summary>
    ///     <para>会阻塞的步骤序号。</para>
    ///     <para>The step index that blocks.</para>
    /// </summary>
    public int StepIndex { get; }

    /// <summary>
    ///     <para>生产者已到达闸门时置位。</para>
    ///     <para>Set once the producer has arrived at the gate.</para>
    /// </summary>
    public ManualResetEventSlim Reached => _reached;

    /// <summary>
    ///     <para>置位后放行生产者。</para>
    ///     <para>Setting this releases the producer.</para>
    /// </summary>
    public ManualResetEventSlim Release => _release;

    internal void Hold(CancellationToken cancellationToken)
    {
        _reached.Set();
        // 只作防挂起保护：用例失败而未放行时，生产者最终自行退出。
        _release.Wait(TimeSpan.FromSeconds(60), cancellationToken);
    }
}

/// <summary>
///     <para>按脚本返回结果的确定性假帧源。</para>
///     <para>A deterministic fake frame source that returns scripted results.</para>
/// </summary>
internal sealed class PlaybackFakeSource : IFrameSource<PlaybackTestFrame>
{
    private readonly PlaybackFrameTracker _tracker;
    private readonly PlaybackSourceStep[] _steps;
    private int _next;
    private int _openCount;
    private int _readCount;
    private int _disposeCount;

    /// <summary>
    ///     <para>创建假帧源。</para>
    ///     <para>Creates the fake source.</para>
    /// </summary>
    /// <param name="tracker">
    ///     <para>登记所创建帧的汇总器。</para>
    ///     <para>Tracker that registers created frames.</para>
    /// </param>
    /// <param name="steps">
    ///     <para>按顺序返回的脚本步骤。</para>
    ///     <para>Scripted steps returned in order.</para>
    /// </param>
    internal PlaybackFakeSource(PlaybackFrameTracker tracker, params PlaybackSourceStep[] steps)
    {
        _tracker = tracker;
        _steps = steps;
    }

    /// <summary>
    ///     <para>非空时让 <c>Open</c> 抛出该异常。</para>
    ///     <para>When non-null, <c>Open</c> throws this exception.</para>
    /// </summary>
    public Exception? OpenException { get; init; }

    /// <summary>
    ///     <para>非空时让 <c>Open</c> 返回该故障。</para>
    ///     <para>When non-null, <c>Open</c> returns this fault.</para>
    /// </summary>
    public PlaybackFault? OpenFault { get; init; }

    /// <summary>
    ///     <para>可选的竞争点闸门。</para>
    ///     <para>Optional race-point gate.</para>
    /// </summary>
    public PlaybackSourceGate? Gate { get; init; }

    /// <summary>
    ///     <para>可选的打开阶段竞争点闸门。</para>
    ///     <para>Optional race-point gate during opening.</para>
    /// </summary>
    public PlaybackSourceGate? OpenGate { get; init; }

    /// <summary>
    ///     <para><c>Open</c> 被调用的次数。</para>
    ///     <para>How many times <c>Open</c> was called.</para>
    /// </summary>
    public int OpenCount => Volatile.Read(ref _openCount);

    /// <summary>
    ///     <para><c>ReadNext</c> 返回结果的次数（不含被闸门阻塞的调用）。</para>
    ///     <para>How many times <c>ReadNext</c> returned a result (excluding calls still held at the gate).</para>
    /// </summary>
    public int ReadCount => Volatile.Read(ref _readCount);

    /// <summary>
    ///     <para><c>Dispose</c> 被调用的次数。</para>
    ///     <para>How many times <c>Dispose</c> was called.</para>
    /// </summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>
    ///     <para>打开时注册的可选取消回调。</para>
    ///     <para>Optional cancellation callback registered during opening.</para>
    /// </summary>
    internal Action? OnCancellation { get; init; }

    /// <summary>
    ///     <para>在关闭帧源时等待测试放行。</para>
    ///     <para>Waits for the test to allow source disposal to proceed.</para>
    /// </summary>
    internal PlaybackSourceGate? CloseGate { get; init; }

    /// <summary>
    ///     <para>打开帧源。</para>
    ///     <para>Opens the source.</para>
    /// </summary>
    public FrameSourceOpenResult Open(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _openCount);
        if (OnCancellation is { } callback) cancellationToken.Register(callback);
        if (OpenGate is { } openGate) openGate.Hold(cancellationToken);
        if (OpenException is not null) throw OpenException;
        return new FrameSourceOpenResult { Succeeded = OpenFault is null, Fault = OpenFault };
    }

    /// <summary>
    ///     <para>读取下一步。</para>
    ///     <para>Reads the next step.</para>
    /// </summary>
    public FrameSourceReadResult<PlaybackTestFrame> ReadNext(CancellationToken cancellationToken)
    {
        // 只由生产者线程调用，因此 _next 不需要同步。
        int index = _next;
        if (Gate is { } gate && index == gate.StepIndex) gate.Hold(cancellationToken);
        if ((uint)index >= (uint)_steps.Length)
            return new FrameSourceReadResult<PlaybackTestFrame> { Status = FrameSourceStatus.EndOfStream };

        _next = index + 1;
        Interlocked.Increment(ref _readCount);
        PlaybackSourceStep step = _steps[index];
        if (step.Exception is not null) throw step.Exception;
        if (step.Status != FrameSourceStatus.Frame)
            return new FrameSourceReadResult<PlaybackTestFrame> { Status = step.Status, Fault = step.Fault };

        return new FrameSourceReadResult<PlaybackTestFrame>
        {
            Status = FrameSourceStatus.Frame,
            Frame = step.OmitFrame ? null : CreateFrame(index, step),
            Timing = step.Timing,
            FrameBytes = step.Bytes
        };
    }

    private PlaybackTestFrame CreateFrame(int index, PlaybackSourceStep step)
    {
        PlaybackTestFrame frame = _tracker.Create(index);
        frame.ThrowOnDispose = step.ThrowOnDispose;
        return frame;
    }

    /// <summary>
    ///     <para>为 true 时 <c>Dispose</c> 抛出异常，用于模拟关闭解码会话失败。</para>
    ///     <para>When true, <c>Dispose</c> throws, simulating a failed decoder session close.</para>
    /// </summary>
    public bool ThrowOnDispose { get; init; }

    /// <summary>
    ///     <para>记录一次释放。</para>
    ///     <para>Records one disposal.</para>
    /// </summary>
    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCount);
        CloseGate?.Hold(CancellationToken.None);
        if (ThrowOnDispose) throw new InvalidOperationException("测试：关闭帧源抛出异常");
    }
}

/// <summary>
///     <para>按调用次序返回脚本结果的假提交端，并记录每次提交的帧序号。</para>
///     <para>A fake submitter that returns scripted results by call order and records the index of every submitted frame.</para>
/// </summary>
internal sealed class PlaybackSubmitterScript : IFrameSubmitter<PlaybackTestFrame>
{
    private readonly FrameSubmitStatus[] _script;
    private readonly long[] _submittedIndexes;
    private int _calls;

    /// <summary>
    ///     <para>创建假提交端。</para>
    ///     <para>Creates the fake submitter.</para>
    /// </summary>
    /// <param name="script">
    ///     <para>前几次调用依次返回的结果；之后的调用返回 <see cref="Default" />。</para>
    ///     <para>Results returned by the first calls in order; later calls return <see cref="Default" />.</para>
    /// </param>
    internal PlaybackSubmitterScript(params FrameSubmitStatus[] script)
    {
        _script = script;
        _submittedIndexes = new long[8192];
    }

    /// <summary>
    ///     <para>脚本用尽后返回的结果。</para>
    ///     <para>The result returned once the script is exhausted.</para>
    /// </summary>
    public FrameSubmitStatus Default { get; init; } = FrameSubmitStatus.Accepted;

    /// <summary>
    ///     <para>返回 <see cref="FrameSubmitStatus.Failed" /> 时附带的故障。</para>
    ///     <para>Fault attached to <see cref="FrameSubmitStatus.Failed" /> results.</para>
    /// </summary>
    public PlaybackFault? Failure { get; init; }

    /// <summary>
    ///     <para>拒帧时附带的故障。</para>
    ///     <para>Fault attached to a rejected submission.</para>
    /// </summary>
    internal PlaybackFault? Rejection { get; init; }

    /// <summary>
    ///     <para>抛出异常的调用序号（从 0 起）。</para>
    ///     <para>The zero-based call index that throws.</para>
    /// </summary>
    public int ThrowOnCall { get; init; } = -1;

    /// <summary>
    ///     <para>在提交返回前模拟同步工作。</para>
    ///     <para>Simulates synchronous work before submission returns.</para>
    /// </summary>
    internal Action<long>? OnSubmit { get; init; }

    /// <summary>
    ///     <para>抛出的异常。</para>
    ///     <para>The exception to throw.</para>
    /// </summary>
    public Exception? ExceptionToThrow { get; init; }

    /// <summary>
    ///     <para>提交调用的总次数。</para>
    ///     <para>Total number of submit calls.</para>
    /// </summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>
    ///     <para>每次调用得到的帧序号。</para>
    ///     <para>The frame index received by each call.</para>
    /// </summary>
    public long[] SubmittedIndexes => _submittedIndexes.AsSpan(0, Math.Min(Calls, _submittedIndexes.Length)).ToArray();

    /// <summary>
    ///     <para>提交一帧。</para>
    ///     <para>Submits a frame.</para>
    /// </summary>
    public FrameSubmitResult Submit(PlaybackTestFrame frame, long frameIndex)
    {
        int call = Interlocked.Increment(ref _calls) - 1;
        if ((uint)call < (uint)_submittedIndexes.Length) _submittedIndexes[call] = frameIndex;
        if (call == ThrowOnCall) throw ExceptionToThrow ?? new InvalidOperationException("脚本化提交异常。");
        OnSubmit?.Invoke(frameIndex);

        FrameSubmitStatus status = (uint)call < (uint)_script.Length ? _script[call] : Default;
        PlaybackFault? fault = status switch
        {
            FrameSubmitStatus.Failed   => Failure,
            FrameSubmitStatus.Rejected => Rejection,
            _                          => null
        };
        return new FrameSubmitResult { Status = status, Fault = fault };
    }
}

/// <summary>
///     <para>播放调度测试的等待与报告辅助。等待只作防挂起保护，超时消息包含当前阶段与统计全字段快照。</para>
///     <para>Wait and reporting helpers for playback scheduling tests. Waits only guard against hangs; a timeout message contains the current stage and a full statistics snapshot.</para>
/// </summary>
internal static class PlaybackTestWait
{
    /// <summary>
    ///     <para>等待生产端读完全部帧并到达结束。</para>
    ///     <para>Waits until the producer has read every frame and reached the end.</para>
    /// </summary>
    internal static void WaitForProducer<TFrame>(PlaybackCore<TFrame> core, long expectedFrames, string? stage = null)
        where TFrame : class, IDisposable
    {
        const string waiting = "等待生产端完成入队";
        Until(
            () => core.ProducerDone && core.Statistics is { ProducerCompleted: true, FramesEnqueued: var enqueued } && enqueued == expectedFrames,
            stage ?? waiting,
            () => Describe(stage is null ? waiting : $"{stage}：{waiting}", core.Statistics));
    }

    /// <summary>
    ///     <para>把时钟设为指定毫秒后调用一次节拍，并核对结果类别与帧号。</para>
    ///     <para>Sets the clock to the given millisecond, calls Tick once and checks the outcome kind and frame index.</para>
    /// </summary>
    internal static PlaybackTickResult TickAt<TFrame>(
        PlaybackCore<TFrame> core, ManualPlaybackClock clock, long ms, PlaybackTickKind expectedKind, long expectedFrameIndex)
        where TFrame : class, IDisposable
    {
        clock.Set(ms * PlaybackTimingSamples.MsTicks);
        PlaybackTickResult result = core.Tick();
        Assert.That(result.Kind, Is.EqualTo(expectedKind), Describe($"时钟 {ms} 毫秒的节拍", core.Statistics));
        Assert.That(result.FrameIndex, Is.EqualTo(expectedFrameIndex), Describe($"时钟 {ms} 毫秒的节拍帧号", core.Statistics));
        return result;
    }

    /// <summary>
    ///     <para>取消并释放会话，等待在防护时限内完成；超时消息带统计全字段快照。</para>
    ///     <para>Cancels and disposes the session, waiting within the hang-protection limit; a timeout message carries a full statistics snapshot.</para>
    /// </summary>
    internal static void DisposeAndWait<TFrame>(PlaybackCore<TFrame> core, string stage)
        where TFrame : class, IDisposable => WaitForDisposal(core.DisposeAsync(), core, stage);

    /// <summary>
    ///     <para>等待已启动的释放操作，保留异常根因和超时统计。</para>
    ///     <para>Waits for disposal to finish and reports the root exception or timeout statistics.</para>
    /// </summary>
    internal static void WaitForDisposal(ValueTask disposal, IPlaybackStatisticsSource core, string stage)
    {
        bool completed;
        try
        {
            completed = disposal.AsTask().Wait(Timeout);
        }
        catch (AggregateException exception)
        {
            throw new AssertionException($"{stage}：DisposeAsync 不应抛出异常，实际：{exception.GetBaseException()}。" +
                                         Describe(stage, core.Statistics));
        }
        Assert.That(completed, Is.True, Describe($"{stage}：DisposeAsync 未在防护时限内完成", core.Statistics));
    }

    /// <summary>
    ///     <para>防挂起保护的时限。</para>
    ///     <para>Hang-protection limit.</para>
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     <para>自旋等待直到条件成立。</para>
    ///     <para>Spins until the condition holds.</para>
    /// </summary>
    public static void Until(Func<bool> condition, string stage, Func<string> describe)
    {
        bool reached = SpinWait.SpinUntil(condition, Timeout);
        Assert.That(reached, Is.True, describe() + $"（等待阶段：{stage}）");
    }

    /// <summary>
    ///     <para>等待会话的终态通知，返回此时的统计快照。故障终态同样视为已到达。</para>
    ///     <para>Waits for the session's terminal notification and returns the statistics snapshot at that point. A faulted outcome also counts as reached.</para>
    /// </summary>
    public static PlaybackStatistics UntilTerminal(PlaybackCore<PlaybackTestFrame> core, string stage)
    {
        bool completed = Completed(core.Completion);
        Assert.That(completed, Is.True, Describe(stage, core.Statistics));
        return core.Statistics;
    }

    /// <summary>
    ///     <para>在防护时限内等待任务结束，不论其最终状态（成功、取消或故障）都返回 true。</para>
    ///     <para>Waits within the hang-protection limit for a task to finish and returns true regardless of its final state (completed, canceled or faulted).</para>
    /// </summary>
    public static bool Completed(Task task)
    {
        try
        {
            return task.Wait(Timeout);
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    /// <summary>
    ///     <para>输出当前阶段与统计全字段快照。</para>
    ///     <para>Renders the current stage and a full statistics snapshot.</para>
    /// </summary>
    public static string Describe(string stage, in PlaybackStatistics s)
    {
        return $"阶段：{stage}。" +
               $"FramesRead={s.FramesRead}，FramesEnqueued={s.FramesEnqueued}，LateSkippedFrames={s.LateSkippedFrames}，" +
               $"RejectedFrames={s.RejectedFrames}，UnpresentedReplacedFrames={s.UnpresentedReplacedFrames}，" +
               $"SubmittedFrames={s.SubmittedFrames}，PresentedFrames={s.PresentedFrames}，ReadbackFrames={s.ReadbackFrames}，" +
               $"QueueDepth={s.QueueDepth}，PeakQueueDepth={s.PeakQueueDepth}，QueueCapacity={s.QueueCapacity}，" +
               $"OutstandingReferences={s.OutstandingReferences}，ProducerHeldReferences={s.ProducerHeldReferences}，" +
               $"ConsumerHeldReferences={s.ConsumerHeldReferences}，PeakHeldBytes={s.PeakHeldBytes}，" +
               $"MissingTimestampsLastDuration={s.MissingTimestampsLastDuration}，MissingTimestampsNominalRate={s.MissingTimestampsNominalRate}，" +
               $"DuplicateTimestamps={s.DuplicateTimestamps}，RegressedTimestamps={s.RegressedTimestamps}，" +
               $"StaleNotifications={s.StaleNotifications}，ProducerCompleted={s.ProducerCompleted}，" +
               $"LastFrameIndex={s.LastFrameIndex}，LastFrameSubmitted={s.LastFrameSubmitted}，LastFrameConfirmed={s.LastFrameConfirmed}，" +
               $"EndHoldUntilTicks={s.EndHoldUntilTicks}，Fault={s.Fault?.Stage}/{s.Fault?.Message}，" +
               $"CleanupFault={s.CleanupFault?.Message}，TerminalNotifications={s.TerminalNotifications}，" +
               $"WaitingProducers={s.WaitingProducers}。";
    }
}

/// <summary>
///     <para>离开测试作用域时释放调度核心，等待清理完成后再检查引用。</para>
///     <para>Disposes the playback core on scope exit and waits for cleanup before reference checks.</para>
/// </summary>
internal readonly struct PlaybackCleanup(PlaybackCore<PlaybackTestFrame> core, string stage) : IDisposable
{
    /// <summary>
    ///     <para>在防挂起时限内等待释放，失败时报告当前阶段和统计快照。</para>
    ///     <para>Waits for disposal within the hang guard and reports the stage and statistics on failure.</para>
    /// </summary>
    public void Dispose() => PlaybackTestWait.DisposeAndWait(core, stage);
}
