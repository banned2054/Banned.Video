using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using static Banned.Video.Tests.PlaybackTestWait;
using static Banned.Video.Tests.PlaybackTimingSamples;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证播放调度核心的到期提交、迟到跳过、队满取消、故障、末帧确认、挂起恢复、多轮生命周期与稳态零分配。时钟由用例推进，帧源与提交端为确定性假实现。</para>
///     <para>Checks due submission, late skipping, cancellation with a full queue, faults, last-frame confirmation, suspend and resume, repeated lifecycles and steady-state allocation of the playback core. The clock is advanced by the test; the source and submitter are deterministic fakes.</para>
/// </summary>
[TestFixture]
public sealed class PlaybackCoreTests
{
    private const long MsTicks = PlaybackTimingSamples.MsTicks;

    /// <summary>
    ///     <para>跳过旧帧时补入的到期帧留到下一节拍。</para>
    ///     <para>Due frames added while skipping older frames wait for the next tick.</para>
    /// </summary>
    [Test]
    public void Tick_RefillDuringSkip_StopsAtInitialQueueDepth()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var options = new PlaybackCoreOptions { QueueCapacity = 2 };
        var core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, options, FourFrames());
        using var cleanup = new PlaybackCleanup(core, "补帧收尾");
        Until(() => core.Statistics.WaitingProducers == 1, "等待队满", () => Describe("队满", core.Statistics));
        TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
        Until(() => core.Statistics is { FramesEnqueued: 3, WaitingProducers: 1 }, "等待第四帧", () => Describe("补帧", core.Statistics));
        tracker.Find(1)!.OnDispose = () => WaitForProducer(core, 4);

        TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 2);
        Assert.That(core.Statistics.LateSkippedFrames, Is.EqualTo(1));
        Assert.That(core.Statistics.QueueDepth, Is.EqualTo(1));
        TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
        Assert.That(core.Statistics.OutstandingReferences, Is.Zero);
        Assert.That(tracker.Frames.All(item => item.DisposeCount == 1), Is.True);
    }

    /// <summary>
    ///     <para>空流与已确认末帧都等待关闭结果，关闭返回后无需额外节拍。</para>
    ///     <para>Empty and confirmed streams both await closure and need no further tick afterward.</para>
    /// </summary>
    [TestCase(true, false, false)]
    [TestCase(false, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, true)]
    [TestCase(false, true, true)]
    public void BlockedClose_PreservesFailureOrCancellation(bool empty, bool fail, bool cancel)
    {
        var gate = new PlaybackSourceGate(0);
        var tracker = new PlaybackFrameTracker();
        var clock = new ManualPlaybackClock();
        var source = new PlaybackFakeSource(tracker, empty ? [PlaybackSourceStep.End] : FourFrames())
        {
            CloseGate = gate,
            ThrowOnDispose = fail
        };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        using var cleanup = new PlaybackCleanup(core, "关闭帧源收尾");
        try
        {
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True);
            if (!empty)
            {
                TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
                TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
                Assert.That(core.NotifyPresented(core.SessionId, 3), Is.True);
            }
            TickAt(core, clock, 140, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Draining));
            if (cancel) core.Cancel();
            Assert.That(core.Completion.IsCompleted, Is.False);
        }
        finally
        {
            gate.Release.Set();
        }

        PlaybackStatistics stats = UntilTerminal(core, "等待关闭返回");
        Assert.That(core.State, Is.EqualTo(cancel ? PlaybackState.Canceled : fail ? PlaybackState.Faulted : PlaybackState.Ended));
        Assert.That(core.Completion.IsCanceled, Is.EqualTo(cancel));
        Assert.That(core.Completion.IsFaulted, Is.EqualTo(fail && !cancel));
        if (fail) Assert.That((cancel ? stats.CleanupFault : stats.Fault)?.Stage, Is.EqualTo(PlaybackFaultStage.Cleanup));
        Assert.That(stats.TerminalNotifications, Is.EqualTo(1));
        Assert.That(stats.OutstandingReferences, Is.Zero);
        Assert.That(source.DisposeCount, Is.EqualTo(1));
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True);
    }

    /// <summary>
    ///     <para>重试期间取消时按实际接受结果计数，终态优先且不再重试。</para>
    ///     <para>Cancellation during retry preserves actual acceptance counts and prevents further retries.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void CancelDuringBusyRetry_ReportsCancellationAndCountsAcceptance(bool accepted)
    {
        var tracker = new PlaybackFrameTracker();
        var clock = new ManualPlaybackClock();
        var gate = new PlaybackSourceGate(1);
        int calls = 0;
        var submitter = new PlaybackSubmitterScript(FrameSubmitStatus.Busy, accepted ? FrameSubmitStatus.Accepted : FrameSubmitStatus.Busy)
        {
            OnSubmit = _ =>
            {
                if (calls++ == gate.StepIndex) gate.Hold(CancellationToken.None);
            }
        };
        var core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(), FourFrames());
        using var cleanup = new PlaybackCleanup(core, "重试取消收尾");
        WaitForProducer(core, 4);
        TickAt(core, clock, 0, PlaybackTickKind.Busy, 0);
        Task<PlaybackTickResult> retry = Task.Run(core.Tick);
        try
        {
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True);
            core.Cancel();
            Until(() => core.Statistics.QueueDepth == 0, "等待取消清空队列", () => Describe("取消", core.Statistics));
            Assert.That(core.Completion.IsCompleted, Is.False);
            Assert.That(core.Statistics.ConsumerHeldReferences, Is.EqualTo(1));
            Assert.That(tracker.Find(0)!.DisposeCount, Is.Zero);
        }
        finally
        {
            gate.Release.Set();
        }
        Assert.That(retry.Wait(PlaybackTestWait.Timeout), Is.True);
        Assert.That(retry.Result.Kind, Is.EqualTo(PlaybackTickKind.Canceled));
        PlaybackStatistics stats = UntilTerminal(core, "等待在途提交归还");
        TickAt(core, clock, 140, PlaybackTickKind.Canceled, -1);
        Assert.That(core.Completion.IsCanceled, Is.True);
        Assert.That(submitter.Calls, Is.EqualTo(2));
        Assert.That(stats.SubmittedFrames, Is.EqualTo(accepted ? 1 : 0));
        Assert.That(stats.PresentedFrames, Is.Zero);
        Assert.That(stats.ConsumerHeldReferences, Is.Zero);
        Assert.That(stats.OutstandingReferences, Is.Zero);
        Assert.That(stats.TerminalNotifications, Is.EqualTo(1));
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True);
    }

    /// <summary>
    ///     <para>T01：四帧 0/40/100/120 毫秒按时钟提交，末帧保持 20 毫秒后且交付已确认才结束一次。</para>
    ///     <para>T01: frames at 0/40/100/120 ms are submitted by the clock; the session ends exactly once after the last frame's 20 ms hold and its confirmed delivery.</para>
    /// </summary>
    [Test]
    public void T01_FourFrames_AreSubmittedAndHeldByMediaClock()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "T01 收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;

            // 期望值来源：媒体时间 = 时钟读数 − 首帧被取出时的读数（此处首帧在 0 被取出）；帧到期时刻 = PTS × 10_000 滴答/毫秒。
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(session, 0), Is.True);

            PlaybackTickResult hold = TickAt(core, clock, 39, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(hold.NextDueTicks, Is.EqualTo(40 * MsTicks));

            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(core.NotifyPresented(session, 1), Is.True);
            hold = TickAt(core, clock, 99, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(hold.NextDueTicks, Is.EqualTo(100 * MsTicks));

            TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(core.NotifyPresented(session, 2), Is.True);

            TickAt(core, clock, 119, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.State, Is.Not.EqualTo(PlaybackState.Ended));

            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(core.NotifyPresented(session, 3), Is.True);

            // 末帧起点 120 毫秒 + 时长 20 毫秒 = 140 毫秒是保持结束时刻；此前即使已确认也不结束。
            TickAt(core, clock, 139, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.State, Is.Not.EqualTo(PlaybackState.Ended));
            Assert.That(core.Statistics.TerminalNotifications, Is.Zero);

            TickAt(core, clock, 140, PlaybackTickKind.Ended, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Ended));
            Assert.That(core.Completion.Wait(PlaybackTestWait.Timeout), Is.True);
            Assert.That(core.Completion.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            TickAt(core, clock, 141, PlaybackTickKind.Ended, -1);

            PlaybackStatistics statistics = core.Statistics;
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
            Assert.That(statistics.FramesRead, Is.EqualTo(4));
            Assert.That(statistics.FramesEnqueued, Is.EqualTo(4));
            Assert.That(statistics.SubmittedFrames, Is.EqualTo(4));
            Assert.That(statistics.PresentedFrames, Is.EqualTo(4));
            Assert.That(statistics.LateSkippedFrames, Is.Zero);
            Assert.That(statistics.RejectedFrames, Is.Zero);
            Assert.That(statistics.UnpresentedReplacedFrames, Is.Zero);
            Assert.That(statistics.PeakQueueDepth, Is.EqualTo(4));
            Assert.That(statistics.QueueCapacity, Is.EqualTo(4));
            Assert.That(statistics.PeakHeldBytes, Is.EqualTo(4 * 4096));
            Assert.That(statistics.EndHoldUntilTicks, Is.EqualTo(140 * MsTicks));
            Assert.That(statistics.LastFrameIndex, Is.EqualTo(3));
            Assert.That(statistics.LastFrameSubmitted, Is.True);
            Assert.That(statistics.LastFrameConfirmed, Is.True);
            Assert.That(statistics.ProducerCompleted, Is.True);
            Assert.That(statistics.OutstandingReferences, Is.Zero);
        }
    }

    /// <summary>
    ///     <para>T01b：时钟从 0 直接跳到 110 毫秒，只跳过 40 毫秒那一帧，被跳过帧的引用已归还。</para>
    ///     <para>T01b: when the clock jumps from 0 straight to 110 ms, only the 40 ms frame is skipped and its reference is returned.</para>
    /// </summary>
    [Test]
    public void T01b_ClockJumpTo110_SkipsOnlyTheFortyMillisecondFrame()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var submitter = new PlaybackSubmitterScript();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "T01b 收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(session, 0), Is.True);

            // 期望值来源：110 毫秒时帧 1（40）与帧 2（100）到期，帧 3（120）未到期；只提交最新到期帧 2，帧 1 计入迟到跳过。
            PlaybackTickResult result = TickAt(core, clock, 110, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(result.NextDueTicks, Is.EqualTo(-1));
            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 2 }));

            PlaybackStatistics statistics = core.Statistics;
            Assert.That(statistics.LateSkippedFrames, Is.EqualTo(1));
            Assert.That(statistics.SubmittedFrames, Is.EqualTo(2));
            Assert.That(statistics.RejectedFrames, Is.Zero);
            Assert.That(statistics.OutstandingReferences, Is.EqualTo(1), "只剩仍在排队的帧 3。");

            // 被跳过的帧 1 与已提交的帧 0、帧 2 都恰好释放一次；帧 3 仍在队列中。
            Assert.That(tracker.Find(0)!.DisposeCount, Is.EqualTo(1));
            Assert.That(tracker.Find(1)!.DisposeCount, Is.EqualTo(1));
            Assert.That(tracker.Find(2)!.DisposeCount, Is.EqualTo(1));
            Assert.That(tracker.Find(3)!.DisposeCount, Is.Zero);
            Assert.That(tracker.Live, Is.EqualTo(1));
        }

        Assert.That(tracker.Live, Is.Zero);
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True);
    }

    /// <summary>
    ///     <para>首帧延迟 5 秒到达时，第一帧在其首个节拍立即提交，后续帧相对间隔保持 40 毫秒；加载延迟不计入播放进度。</para>
    ///     <para>When the first frame arrives after a 5 s load, it is submitted on its first tick and later frames stay 40 ms apart; the load delay is not counted as playback progress.</para>
    /// </summary>
    [TestCase(-80L, TestName = "T02a_FirstFrameDelayedFiveSeconds_NegativeStartPts")]
    [TestCase(1000L, TestName = "T02b_FirstFrameDelayedFiveSeconds_PositiveStartPts")]
    public void T02_FirstFrameDelayedFiveSeconds(long startPtsMs)
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var submitter = new PlaybackSubmitterScript();
        var gate = new PlaybackSourceGate(0);
        var source = new PlaybackFakeSource(tracker,
            PlaybackSourceStep.Frame(Ms(startPtsMs, 40)),
            PlaybackSourceStep.Frame(Ms(startPtsMs + 40, 40)),
            PlaybackSourceStep.Frame(Ms(startPtsMs + 80, 40)),
            PlaybackSourceStep.Frame(Ms(startPtsMs + 120, 40)),
            PlaybackSourceStep.End) { Gate = gate };
        var core = new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "T02 收尾"))
        {
            // 竞争点：生产者已卡在第一次 ReadNext 里，首帧尚不可得。
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True, PlaybackTestWait.Describe("等待生产者到达闸门", core.Statistics));
            PlaybackTickResult loading = TickAt(core, clock, 0, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(loading.NextDueTicks, Is.EqualTo(-1));
            Assert.That(core.State, Is.Not.EqualTo(PlaybackState.Ended));

            const long loadDelayMs = 5000;
            clock.Set(loadDelayMs * MsTicks);
            gate.Release.Set();
            WaitForProducer(core, 4);

            // 期望值来源：媒体时间原点 = 首帧可被提交时的时钟读数（5 秒）；首帧 PTS 为基准，后续帧依次偏移 40、80、120 毫秒。
            TickAt(core, clock, loadDelayMs, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, loadDelayMs + 39, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, loadDelayMs + 40, PlaybackTickKind.FrameSubmitted, 1);
            TickAt(core, clock, loadDelayMs + 79, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, loadDelayMs + 80, PlaybackTickKind.FrameSubmitted, 2);
            TickAt(core, clock, loadDelayMs + 119, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, loadDelayMs + 120, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 1, 2, 3 }));
            Assert.That(core.State, Is.Not.EqualTo(PlaybackState.Ended));
        }
    }

    /// <summary>
    ///     <para>T03 核心侧：已知时长加缺 PTS，推算出的帧按推算时间到期并计数。</para>
    ///     <para>T03 at the core: frames inferred from the previous duration fall due at their inferred times and are counted.</para>
    /// </summary>
    [Test]
    public void T03a_Core_MissingTimestampUsesLastDuration_AndCountsIt()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(),
            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.Frame(MissingMs(40)), PlaybackSourceStep.Frame(MissingMs(40)), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "T03a 收尾"))
        {
            WaitForProducer(core, 3);
            long session = core.SessionId;

            // 期望值来源：起点 = 上一帧起点 + 上一帧时长 40 毫秒，即 0、40、80 毫秒。
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(session, 0), Is.True);
            PlaybackTickResult hold = TickAt(core, clock, 39, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(hold.NextDueTicks, Is.EqualTo(40 * MsTicks));
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(core.NotifyPresented(session, 1), Is.True);
            TickAt(core, clock, 80, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(core.NotifyPresented(session, 2), Is.True);

            PlaybackStatistics statistics = core.Statistics;
            Assert.That(statistics.MissingTimestampsLastDuration, Is.EqualTo(2));
            Assert.That(statistics.MissingTimestampsNominalRate, Is.Zero);
            Assert.That(statistics.DuplicateTimestamps, Is.Zero);
            Assert.That(statistics.RegressedTimestamps, Is.Zero);
            Assert.That(statistics.Fault, Is.Null);

            // 末帧时长 40 毫秒：120 毫秒时保持结束。
            TickAt(core, clock, 119, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 120, PlaybackTickKind.Ended, -1);
        }
    }

    /// <summary>
    ///     <para>T03 核心侧：缺 PTS 且只能用标称帧率。</para>
    ///     <para>T03 at the core: a missing PTS where only the nominal rate is available.</para>
    /// </summary>
    [Test]
    public void T03b_Core_MissingTimestampUsesNominalRate_AndCountsIt()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(),
            PlaybackSourceStep.Frame(Ms(0, 0, 25, 1)), PlaybackSourceStep.Frame(MissingMs(0, 25, 1)), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "T03b 收尾"))
        {
            WaitForProducer(core, 2);
            long session = core.SessionId;

            // 期望值来源：标称 25 fps 的间隔 40 毫秒，帧 1 在 40 毫秒到期。
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(session, 0), Is.True);
            TickAt(core, clock, 39, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);

            PlaybackStatistics statistics = core.Statistics;
            Assert.That(statistics.MissingTimestampsLastDuration, Is.Zero);
            Assert.That(statistics.MissingTimestampsNominalRate, Is.EqualTo(1));
            Assert.That(statistics.DuplicateTimestamps, Is.Zero);
            Assert.That(statistics.RegressedTimestamps, Is.Zero);
        }
    }

    /// <summary>
    ///     <para>T03 核心侧：相同 PTS 按上一帧时长前移并计数。</para>
    ///     <para>T03 at the core: equal timestamps step by the previous duration and are counted.</para>
    /// </summary>
    [Test]
    public void T03c_Core_DuplicateTimestampIsCountedAndStillPresented()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var submitter = new PlaybackSubmitterScript();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(),
            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "T03c 收尾"))
        {
            WaitForProducer(core, 2);
            long session = core.SessionId;

            // 期望值来源：重复帧起点 = 0 + 上一帧时长 40 毫秒；调度时间不倒退，两帧都得到提交。
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(session, 0), Is.True);
            TickAt(core, clock, 39, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 1 }));

            PlaybackStatistics statistics = core.Statistics;
            Assert.That(statistics.DuplicateTimestamps, Is.EqualTo(1));
            Assert.That(statistics.RegressedTimestamps, Is.Zero);
            Assert.That(statistics.MissingTimestampsLastDuration, Is.Zero);
            Assert.That(statistics.MissingTimestampsNominalRate, Is.Zero);
            Assert.That(statistics.LateSkippedFrames, Is.Zero);
        }
    }

    /// <summary>
    ///     <para>T03 核心侧：回退时间戳不倒退调度并计数。</para>
    ///     <para>T03 at the core: a regressed timestamp never moves the schedule backwards and is counted.</para>
    /// </summary>
    [Test]
    public void T03d_Core_RegressedTimestampIsCountedAndScheduleStaysMonotonic()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var submitter = new PlaybackSubmitterScript();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(),
            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.Frame(Ms(40, 40)), PlaybackSourceStep.Frame(Ms(30, 40)), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "T03d 收尾"))
        {
            WaitForProducer(core, 3);
            long session = core.SessionId;

            // 期望值来源：回退帧起点 = 40 + 上一帧时长 40 = 80 毫秒，而不是 PTS 30 对应的 30 毫秒。
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(session, 0), Is.True);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(core.NotifyPresented(session, 1), Is.True);
            TickAt(core, clock, 79, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 80, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 1, 2 }));

            PlaybackStatistics statistics = core.Statistics;
            Assert.That(statistics.RegressedTimestamps, Is.EqualTo(1));
            Assert.That(statistics.DuplicateTimestamps, Is.Zero);
            Assert.That(statistics.LateSkippedFrames, Is.Zero);
        }
    }

    /// <summary>
    ///     <para>T03 核心侧：首帧缺 PTS 后出现有效 PTS，后续帧与已有推算对齐。</para>
    ///     <para>T03 at the core: after a missing first timestamp, a valid timestamp aligns with the existing inference.</para>
    /// </summary>
    [Test]
    public void T03e_Core_FirstTimestampMissingThenValid_AlignsWithInferenceAndCounts()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(),
            PlaybackSourceStep.Frame(MissingMs(40)), PlaybackSourceStep.Frame(MissingMs(40)), PlaybackSourceStep.Frame(Ms(1000, 40)),
            PlaybackSourceStep.Frame(Ms(1040, 40)), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "T03e 收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;

            // 期望值来源：推算起点 0、40 毫秒；PTS 1000 对齐到 80 毫秒（基准 = 920 毫秒），PTS 1040 为 120 毫秒。没有跳回开头。
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(session, 0), Is.True);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(core.NotifyPresented(session, 1), Is.True);
            TickAt(core, clock, 80, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(core.NotifyPresented(session, 2), Is.True);
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(core.NotifyPresented(session, 3), Is.True);

            PlaybackStatistics statistics = core.Statistics;
            Assert.That(statistics.MissingTimestampsLastDuration, Is.EqualTo(1), "首帧以相对 0 起步，不消耗推算来源。");
            Assert.That(statistics.MissingTimestampsNominalRate, Is.Zero);
            Assert.That(statistics.DuplicateTimestamps, Is.Zero);
            Assert.That(statistics.RegressedTimestamps, Is.Zero);
            Assert.That(statistics.LateSkippedFrames, Is.Zero);
            Assert.That(statistics.SubmittedFrames, Is.EqualTo(4));

            // 末帧保持 40 毫秒：160 毫秒时结束。
            TickAt(core, clock, 159, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 160, PlaybackTickKind.Ended, -1);
        }
    }

    /// <summary>
    ///     <para>T03 核心侧：完全无法推算时转 <see cref="PlaybackState.Faulted" />，故障阶段为 Timeline，帧全部归还。</para>
    ///     <para>T03 at the core: with nothing to infer from, the session faults at the Timeline stage and every frame is released.</para>
    /// </summary>
    [Test]
    public void T03f_Core_UninferableTimestamp_FaultsSessionAtTimelineStage()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(),
            PlaybackSourceStep.Frame(MissingMs()), PlaybackSourceStep.Frame(MissingMs()), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "T03f 收尾"))
        {
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "等待无法推算的时间轴故障");

            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.Not.Null);
            Assert.That(statistics.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Timeline));
            Assert.That(statistics.Fault.Message, Does.Contain("推算"));
            Assert.That(statistics.FramesRead, Is.EqualTo(2));
            Assert.That(statistics.FramesEnqueued, Is.EqualTo(1));
            Assert.That(statistics.SubmittedFrames, Is.Zero, "不得当作 0 或静默丢弃，也不得开始播放。");
            Assert.That(statistics.OutstandingReferences, Is.Zero);
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
            Assert.That(core.Completion.IsFaulted, Is.True);

            PlaybackTickResult result = TickAt(core, clock, 0, PlaybackTickKind.Faulted, -1);
            Assert.That(result.Fault, Is.SameAs(statistics.Fault));
        }

        Assert.That(tracker.Live, Is.Zero);
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True);
    }

    /// <summary>
    ///     <para>创建四帧序列：tb 1/1000，PTS 0/40/100/120 毫秒，时长 40/40/20/20 毫秒，随后结束。</para>
    ///     <para>Builds the four-frame sequence: time base 1/1000, PTS 0/40/100/120 ms, durations 40/40/20/20 ms, then the end.</para>
    /// </summary>
    private static PlaybackSourceStep[] FourFrames() =>
    [
        PlaybackSourceStep.Frame(Ms(0, 40)),
        PlaybackSourceStep.Frame(Ms(40, 40)),
        PlaybackSourceStep.Frame(Ms(100, 20)),
        PlaybackSourceStep.Frame(Ms(120, 20)),
        PlaybackSourceStep.End
    ];

    /// <summary>
    ///     <para>创建八帧序列：每帧间隔与时长均为 40 毫秒，随后结束。</para>
    ///     <para>Builds an eight-frame sequence: 40 ms spacing and duration, then the end.</para>
    /// </summary>
    private static PlaybackSourceStep[] EightFrames() =>
    [
        PlaybackSourceStep.Frame(Ms(0, 40)),
        PlaybackSourceStep.Frame(Ms(40, 40)),
        PlaybackSourceStep.Frame(Ms(80, 40)),
        PlaybackSourceStep.Frame(Ms(120, 40)),
        PlaybackSourceStep.Frame(Ms(160, 40)),
        PlaybackSourceStep.Frame(Ms(200, 40)),
        PlaybackSourceStep.Frame(Ms(240, 40)),
        PlaybackSourceStep.Frame(Ms(280, 40)),
        PlaybackSourceStep.End
    ];

    private static PlaybackCore<PlaybackTestFrame> CreateCore(ManualPlaybackClock clock, PlaybackSubmitterScript submitter, PlaybackFrameTracker tracker, PlaybackCoreOptions options, params PlaybackSourceStep[] steps) =>
        new(new PlaybackFakeSource(tracker, steps), submitter, clock, options);
}
