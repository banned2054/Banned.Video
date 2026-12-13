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
    ///     <para>T05：容量 1，生产者已持第二帧且队已满时取消并释放，无需消费者再取帧即退出。</para>
    ///     <para>T05: with capacity 1, cancelling and disposing while the producer holds the second frame and the queue is full exits without the consumer taking another frame.</para>
    /// </summary>
    [Test]
    public void T05_CapacityOne_CancelWhileProducerHoldsSecondFrameAndQueueIsFull()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions { QueueCapacity = 1 }, EightFrames());
        using (new PlaybackCleanup(core, "T05 取消后释放"))
        {
            // 竞争点：第一帧已入队（队满），第二帧在生产者手里等待空位，第三帧尚未读取。
            PlaybackTestWait.Until(() => core.Statistics.WaitingProducers == 1, "生产者持帧等待入队", () => PlaybackTestWait.Describe("等待生产者持帧等待", core.Statistics));
            PlaybackStatistics held = core.Statistics;
            Assert.That(held.FramesRead, Is.EqualTo(2));
            Assert.That(held.FramesEnqueued, Is.EqualTo(1));
            Assert.That(held.QueueDepth, Is.EqualTo(1));
            Assert.That(held.PeakQueueDepth, Is.EqualTo(1));
            Assert.That(held.OutstandingReferences, Is.EqualTo(2));
            Assert.That(held.ProducerHeldReferences, Is.EqualTo(1));
            Assert.That(held.ConsumerHeldReferences, Is.Zero);
            Assert.That(held.ProducerCompleted, Is.False);
            Assert.That(held.PeakHeldBytes, Is.EqualTo(2 * 4096));

            core.Cancel();
        }

        Assert.That(core.State, Is.EqualTo(PlaybackState.Canceled));
        Assert.That(core.Completion.IsCompleted, Is.True);
        Assert.That(core.Completion.Status, Is.EqualTo(TaskStatus.Canceled));
        PlaybackStatistics statistics = core.Statistics;
        Assert.That(statistics.PeakQueueDepth, Is.LessThanOrEqualTo(1));
        Assert.That(statistics.QueueDepth, Is.Zero);
        Assert.That(statistics.OutstandingReferences, Is.Zero);
        Assert.That(statistics.ProducerHeldReferences, Is.Zero);
        Assert.That(statistics.ConsumerHeldReferences, Is.Zero);
        Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
        Assert.That(statistics.Fault, Is.Null);
        Assert.That(tracker.Created, Is.EqualTo(2));
        Assert.That(tracker.Live, Is.Zero);
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True);
        TickAt(core, clock, 0, PlaybackTickKind.Canceled, -1);

        // 重复释放无害。
        DisposeAndWait(core, "T05 重复释放");
        Assert.That(core.Statistics.TerminalNotifications, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>T06：队空但生产者未结束时节拍为 NoDueFrame 且状态非 Ended；随后源 Failed，状态为 Faulted 且故障阶段为 Read，两者都未误报 Ended。</para>
    ///     <para>T06: with an empty queue and an active producer the tick is NoDueFrame and the state is not Ended; after the source then fails, the state is Faulted at the Read stage, and neither case reports Ended.</para>
    /// </summary>
    [Test]
    public void T06_EmptyQueueWithActiveProducerIsNotEnded_ThenSourceFailureReportsReadFault()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var readFault = new PlaybackFault(PlaybackFaultStage.Read, "测试读取失败。", null, -1094995529);
        var gate = new PlaybackSourceGate(0);
        var source = new PlaybackFakeSource(tracker, PlaybackSourceStep.Fail(readFault)) { Gate = gate };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "T06 收尾"))
        {
            // (a) 竞争点：生产者卡在第一次 ReadNext 里，队列为空且生产端未结束。
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True, PlaybackTestWait.Describe("等待生产者到达闸门", core.Statistics));
            PlaybackTickResult waiting = TickAt(core, clock, 0, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(waiting.NextDueTicks, Is.EqualTo(-1));
            Assert.That(core.State, Is.EqualTo(PlaybackState.Priming));
            Assert.That(core.Statistics is { QueueDepth: 0, ProducerCompleted: false }, Is.True);
            Assert.That(core.Completion.IsCompleted, Is.False);

            // (b) 放行后源返回 Failed。
            gate.Release.Set();
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "源失败后等待终态");
            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.SameAs(readFault));
            Assert.That(statistics.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Read));
            Assert.That(statistics.Fault.NativeErrorCode, Is.EqualTo(-1094995529));
            Assert.That(core.Completion.IsFaulted, Is.True);
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
            Assert.That(statistics.OutstandingReferences, Is.Zero);
            Assert.That(source.DisposeCount, Is.EqualTo(1));

            PlaybackTickResult result = TickAt(core, clock, 5, PlaybackTickKind.Faulted, -1);
            Assert.That(result.Fault, Is.SameAs(readFault));
        }

        Assert.That(tracker.Created, Is.Zero);
    }

    /// <summary>
    ///     <para>T07 ①：首次提交抛异常。该帧引用恰好释放一次，状态 Faulted 且阶段 Submit，异常不逃出 Tick。</para>
    ///     <para>T07 ①: the first Submit throws. The frame reference is released exactly once, the state is Faulted at the Submit stage, and the exception never escapes Tick.</para>
    /// </summary>
    [Test]
    public void T07a_SubmitThrowsOnFirstCall_FaultsAtSubmitAndReleasesFrameOnce()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var failure = new InvalidOperationException("测试：提交端抛出异常");
        var submitter = new PlaybackSubmitterScript { ThrowOnCall = 0, ExceptionToThrow = failure };
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions { QueueCapacity = 1 }, FourFrames());
        using (new PlaybackCleanup(core, "T07a 收尾"))
        {
            PlaybackTestWait.Until(() => core.Statistics.FramesEnqueued == 1, "等待首帧入队", () => PlaybackTestWait.Describe("等待首帧入队", core.Statistics));
            clock.Set(0);

            PlaybackTickResult result = default;
            Assert.DoesNotThrow(() => result = core.Tick());
            Assert.That(result.Kind, Is.EqualTo(PlaybackTickKind.Faulted));
            Assert.That(result.Fault, Is.Not.Null);
            Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Submit));
            Assert.That(result.Fault.Exception, Is.SameAs(failure));
            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(submitter.Calls, Is.EqualTo(1));
            Assert.That(tracker.Find(0)!.DisposeCount, Is.EqualTo(1));
        }

        PlaybackStatistics statistics = core.Statistics;
        Assert.That(statistics.OutstandingReferences, Is.Zero);
        Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
        Assert.That(statistics.SubmittedFrames, Is.Zero);
        Assert.That(tracker.Live, Is.Zero);
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True, "故障后生产者手里与队列里的帧也各释放一次。");
    }

    /// <summary>
    ///     <para>T07 ②：连续两次 Busy 后 Accepted。两次 Busy 期间结果为 Busy、待提交帧不被新帧覆盖，最终只计一次提交。</para>
    ///     <para>T07 ②: two Busy results and then Accepted. Both busy ticks report Busy, the pending frame is not overwritten, and only one submission is counted.</para>
    /// </summary>
    [Test]
    public void T07b_TwoBusyThenAccepted_CountsOneSubmissionAndKeepsPendingFrame()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var submitter = new PlaybackSubmitterScript(FrameSubmitStatus.Busy, FrameSubmitStatus.Busy);
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "T07b 收尾"))
        {
            WaitForProducer(core, 4);
            PlaybackTickResult first = TickAt(core, clock, 0, PlaybackTickKind.Busy, 0);
            Assert.That(first.NextDueTicks, Is.EqualTo(0));

            // 时钟跳到 110 毫秒：帧 1、2 也已到期，但第二次提交仍须先重试待提交帧，不能被新到期帧无声覆盖。
            TickAt(core, clock, 110, PlaybackTickKind.Busy, 0);
            Assert.That(core.Statistics.SubmittedFrames, Is.Zero);
            Assert.That(core.Statistics.LateSkippedFrames, Is.Zero);
            Assert.That(core.Statistics.ConsumerHeldReferences, Is.EqualTo(1), "待提交帧仍由消费者持有。");
            Assert.That(tracker.Find(0)!.DisposeCount, Is.Zero);

            // 第三次提交被接受：同一帧只计一次提交，源帧引用随即归还。
            TickAt(core, clock, 110, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.Statistics.SubmittedFrames, Is.EqualTo(1));
            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 0, 0 }));
            Assert.That(tracker.Find(0)!.DisposeCount, Is.EqualTo(1));

            // 待提交帧被接受后恢复取帧：帧 1、2 在 110 毫秒都已到期，只提交最新的帧 2，帧 1 计入迟到跳过。
            TickAt(core, clock, 110, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(core.Statistics.LateSkippedFrames, Is.EqualTo(1));
            Assert.That(core.Statistics.SubmittedFrames, Is.EqualTo(2));
        }
    }

    /// <summary>
    ///     <para>T07 ③：末帧迟到确认后按有效时长保持，再恰好结束一次。</para>
    ///     <para>T07 ③: a late final frame is held for its effective duration after confirmation, then ends once.</para>
    /// </summary>
    [Test]
    public void T07c_LastFrameConfirmedLate_EndsOnlyAfterConfirmation()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "T07c 收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(session, 0), Is.True);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(core.NotifyPresented(session, 1), Is.True);
            TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(core.NotifyPresented(session, 2), Is.True);
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);

            // 期望值来源：末帧保持到 140 毫秒；未确认时即使过了 140、200 毫秒也不结束。
            TickAt(core, clock, 139, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 140, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 200, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Draining));
            Assert.That(core.Statistics.TerminalNotifications, Is.Zero);
            Assert.That(core.Completion.IsCompleted, Is.False);
            Assert.That(core.Statistics.LastFrameSubmitted, Is.True);
            Assert.That(core.Statistics.LastFrameConfirmed, Is.False);

            Assert.That(core.NotifyPresented(session, 3), Is.True);
            Assert.That(core.Statistics.LastFrameConfirmed, Is.True);
            Assert.That(core.Statistics.EndHoldUntilTicks, Is.EqualTo(220 * MsTicks));
            Assert.That(core.Completion.IsCompleted, Is.False);
            TickAt(core, clock, 219, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.NotifyPresented(session, 3), Is.True);
            TickAt(core, clock, 220, PlaybackTickKind.Ended, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Ended));
            TickAt(core, clock, 221, PlaybackTickKind.Ended, -1);
            Assert.That(core.Statistics.TerminalNotifications, Is.EqualTo(1));
        }
    }

    /// <summary>
    ///     <para>末帧计划起点或交付时刻加上时长溢出时，保持终点饱和到最大时钟值。</para>
    ///     <para>The hold deadline saturates at the largest clock value when adding the final duration to its start or confirmation would overflow.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void FinalHold_ClampsOverflowingDeadline(bool lateConfirmation)
    {
        const int ticksPerSecond = 10_000_000;
        const long confirmation = long.MaxValue - 5;
        long start = lateConfirmation ? 20 : confirmation;
        var clock = new ManualPlaybackClock();
        var core = CreateCore(clock, new PlaybackSubmitterScript(), new PlaybackFrameTracker(), new PlaybackCoreOptions(),
            PlaybackSourceStep.Frame(new FrameTimingInput(0, 1, ticksPerSecond, 10, 0, 0)),
            PlaybackSourceStep.Frame(new FrameTimingInput(start, 1, ticksPerSecond, 10, 0, 0)),
            PlaybackSourceStep.End);
        using var cleanup = new PlaybackCleanup(core, "末帧保持终点溢出收尾");
        WaitForProducer(core, 2);

        TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
        Assert.That(core.NotifyPresented(core.SessionId, 0), Is.True);
        Assert.That(core.Statistics.EndHoldUntilTicks, Is.EqualTo(lateConfirmation ? 30L : long.MaxValue));

        clock.Set(lateConfirmation ? confirmation - 1 : confirmation);
        PlaybackTickResult submitted = core.Tick();
        Assert.That((submitted.Kind, submitted.FrameIndex), Is.EqualTo((PlaybackTickKind.FrameSubmitted, 1L)));
        clock.Set(confirmation);
        Assert.That(core.NotifyPresented(core.SessionId, 1), Is.True);
        Assert.That(core.Statistics.EndHoldUntilTicks, Is.EqualTo(long.MaxValue));
        clock.Set(long.MaxValue - 1);
        Assert.That(core.Tick().Kind, Is.EqualTo(PlaybackTickKind.NoDueFrame));
        clock.Set(long.MaxValue);
        Assert.That(core.Tick().Kind, Is.EqualTo(PlaybackTickKind.Ended));
    }

    /// <summary>
    ///     <para>EOF 晚于末帧回读时，仍从回读确认时刻计算保持终点。</para>
    ///     <para>When EOF follows final readback, the hold still starts at the readback confirmation time.</para>
    /// </summary>
    [Test]
    public void ReadbackBeforeEof_FinalHoldStartsAtConfirmation()
    {
        var clock = new ManualPlaybackClock();
        var gate = new PlaybackSourceGate(4);
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(), FourFrames()) { Gate = gate };
        var options = new PlaybackCoreOptions { DeliveryConfirmation = PlaybackDeliveryConfirmation.Readback };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, options);
        try
        {
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True);
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            clock.Set(200 * MsTicks);
            Assert.That(core.NotifyReadback(core.SessionId, 3), Is.True);
            gate.Release.Set();
            WaitForProducer(core, 4);

            Assert.That(core.Statistics.EndHoldUntilTicks, Is.EqualTo(220 * MsTicks));
            TickAt(core, clock, 219, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 220, PlaybackTickKind.Ended, -1);
        }
        finally
        {
            gate.Release.Set();
            DisposeAndWait(core, "EOF 前回读确认收尾");
        }
    }

    /// <summary>
    ///     <para>T08：挂起期间无新到期，恢复后按冻结策略继续且不跳帧；取消不死锁；旧会话号的迟到通知被丢弃，新会话不受影响。</para>
    ///     <para>T08: nothing becomes due while suspended, playback continues after resume without skipping, cancellation does not deadlock, and a late notification with the old session id is dropped without affecting the new session.</para>
    /// </summary>
    [Test]
    public void T08_SuspendFreezesMediaTime_CancelDoesNotDeadlock_StaleSessionNotificationIsDropped()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var submitter = new PlaybackSubmitterScript();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(), FourFrames());
        long oldSession;
        // 取消不死锁：释放必须在防护时限内完成。
        using (new PlaybackCleanup(core, "T08 取消后释放"))
        {
            WaitForProducer(core, 4);
            oldSession = core.SessionId;
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.NotifyPresented(oldSession, 0), Is.True);

            // 在 10 毫秒处挂起，随后时钟前进 10 秒。
            clock.Set(10 * MsTicks);
            core.Suspend();
            core.Suspend();
            clock.Advance(10_000 * MsTicks);
            for (var i = 0; i < 5; i++)
            {
                PlaybackTickResult frozen = TickAt(core, clock, 10_010, PlaybackTickKind.NoDueFrame, -1);
                Assert.That(frozen.NextDueTicks, Is.EqualTo(40 * MsTicks));
            }
            Assert.That(core.Statistics.SubmittedFrames, Is.EqualTo(1));
            Assert.That(core.Statistics.LateSkippedFrames, Is.Zero);

            // 恢复：扣除 10 秒暂停后媒体时间回到 10 毫秒，帧 1 仍在恢复后的 30 毫秒（时钟 10_040 毫秒）到期，不跳帧。
            core.Resume();
            core.Resume();
            PlaybackTickResult resumed = TickAt(core, clock, 10_010, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(resumed.NextDueTicks, Is.EqualTo(40 * MsTicks));
            TickAt(core, clock, 10_039, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 10_040, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 1 }));
            Assert.That(core.Statistics.LateSkippedFrames, Is.Zero);

            core.Cancel();
        }

        Assert.That(core.State, Is.EqualTo(PlaybackState.Canceled));
        Assert.That(core.Statistics.OutstandingReferences, Is.Zero);
        Assert.That(tracker.Live, Is.Zero);

        // 新会话：用旧会话号发迟到通知。
        var newClock = new ManualPlaybackClock();
        var newTracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> fresh = CreateCore(newClock, new PlaybackSubmitterScript(), newTracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(fresh, "T08 新会话收尾"))
        {
            WaitForProducer(fresh, 4);
            long newSession = fresh.SessionId;
            Assert.That(newSession, Is.Not.EqualTo(oldSession));
            TickAt(fresh, newClock, 0, PlaybackTickKind.FrameSubmitted, 0);

            Assert.That(fresh.NotifyPresented(oldSession, 0), Is.False);
            Assert.That(fresh.NotifyReadback(oldSession, 0), Is.False);
            Assert.That(fresh.Statistics.StaleNotifications, Is.EqualTo(2));
            Assert.That(fresh.Statistics.PresentedFrames, Is.Zero);
            Assert.That(fresh.Statistics.ReadbackFrames, Is.Zero);
            Assert.That(fresh.State, Is.EqualTo(PlaybackState.Draining));

            // 新会话自身的通知照常生效，重复通知不重复计数。
            Assert.That(fresh.NotifyPresented(newSession, 0), Is.True);
            Assert.That(fresh.NotifyPresented(newSession, 0), Is.True);
            Assert.That(fresh.Statistics.PresentedFrames, Is.EqualTo(1));
            Assert.That(fresh.Statistics.StaleNotifications, Is.EqualTo(2));
        }
    }

    /// <summary>
    ///     <para>T09：同一假源序列连续打开与释放 20 轮，交替自然结束与队满取消。每轮终态唯一、引用归零、会话号两两不同。</para>
    ///     <para>T09: the same fake source sequence is opened and released 20 times, alternating a natural end with a cancel at a full queue. Each round has one terminal outcome, zero outstanding references, and all session ids differ.</para>
    /// </summary>
    [Test]
    public void T09_TwentyRounds_AlternatingNaturalEndAndCancelWhenFull()
    {
        var sessionIds = new HashSet<long>();
        for (var round = 0; round < 20; round++)
        {
            bool naturalEnd = round % 2 == 0;
            string stage = $"T09 第 {round} 轮（{(naturalEnd ? "自然结束" : "队满取消")}）";
            string cleanupStage = stage + " 收尾";
            var clock = new ManualPlaybackClock();
            var tracker = new PlaybackFrameTracker();
            var source = new PlaybackFakeSource(tracker, naturalEnd ? FourFrames() : EightFrames());
            var options = new PlaybackCoreOptions { QueueCapacity = naturalEnd ? PlaybackCoreOptions.DefaultQueueCapacity : 1 };
            var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, options);
            using (new PlaybackCleanup(core, cleanupStage))
            {
                Assert.That(sessionIds.Add(core.SessionId), Is.True, stage);

                if (naturalEnd)
                {
                    WaitForProducer(core, 4);
                    long session = core.SessionId;
                    long[] dueMs = [0, 40, 100, 120];
                    for (int index = 0; index < dueMs.Length; index++)
                    {
                        TickAt(core, clock, dueMs[index], PlaybackTickKind.FrameSubmitted, index);
                        Assert.That(core.NotifyPresented(session, index), Is.True, stage);
                    }
                    TickAt(core, clock, 139, PlaybackTickKind.NoDueFrame, -1);
                    TickAt(core, clock, 140, PlaybackTickKind.Ended, -1);
                    Assert.That(PlaybackTestWait.Completed(core.Completion), Is.True, PlaybackTestWait.Describe(stage, core.Statistics));
                    Assert.That(core.State, Is.EqualTo(PlaybackState.Ended), stage);
                    Assert.That(source.ReadCount, Is.EqualTo(5), "读到结束为止。");
                }
                else
                {
                    PlaybackTestWait.Until(() => core.Statistics.WaitingProducers == 1, stage, () => PlaybackTestWait.Describe(stage, core.Statistics));
                    core.Cancel();
                    Assert.That(PlaybackTestWait.Completed(core.Completion), Is.True, PlaybackTestWait.Describe(stage, core.Statistics));
                    Assert.That(core.State, Is.EqualTo(PlaybackState.Canceled), stage);
                    Assert.That(core.Statistics.PeakQueueDepth, Is.EqualTo(1), stage);
                }

                PlaybackStatistics statistics = core.Statistics;
                Assert.That(statistics.TerminalNotifications, Is.EqualTo(1), stage);
                Assert.That(statistics.OutstandingReferences, Is.Zero, stage);
                Assert.That(statistics.ProducerHeldReferences, Is.Zero, stage);
                Assert.That(statistics.ConsumerHeldReferences, Is.Zero, stage);
                Assert.That(statistics.QueueDepth, Is.Zero, stage);
                Assert.That(source.OpenCount, Is.EqualTo(1), stage);
                Assert.That(source.DisposeCount, Is.EqualTo(1), stage);
                Assert.That(tracker.Live, Is.Zero, stage);
                Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True, stage);
            }

            Assert.That(core.Statistics.TerminalNotifications, Is.EqualTo(1), stage + " 重复释放后");
        }

        Assert.That(sessionIds.Count, Is.EqualTo(20));
    }

    /// <summary>
    ///     <para>提交端返回 Failed：转 Faulted，提交端给出的故障原样成为首个原因。</para>
    ///     <para>A Failed submit result faults the session, and the submitter's fault becomes the first cause unchanged.</para>
    /// </summary>
    [Test]
    public void SubmitReportsFailed_FaultsWithSubmitterFault()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var failure = new PlaybackFault(PlaybackFaultStage.Submit, "测试：设备丢失。", null, -4);
        var submitter = new PlaybackSubmitterScript(FrameSubmitStatus.Failed) { Failure = failure };
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions { QueueCapacity = 1 }, FourFrames());
        using (new PlaybackCleanup(core, "提交返回失败收尾"))
        {
            PlaybackTestWait.Until(() => core.Statistics.FramesEnqueued == 1, "等待首帧入队", () => PlaybackTestWait.Describe("等待首帧入队", core.Statistics));
            clock.Set(0);

            PlaybackTickResult result = core.Tick();

            Assert.That(result.Kind, Is.EqualTo(PlaybackTickKind.Faulted));
            Assert.That(result.Fault, Is.SameAs(failure));
            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
        }

        Assert.That(core.Statistics.OutstandingReferences, Is.Zero);
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True);
    }

    /// <summary>
    ///     <para>帧源声称返回帧却不带帧引用：按读取故障终止生产者，不在无进展的结果上循环。</para>
    ///     <para>A source that claims to return a frame without a frame reference stops the producer with a read fault instead of looping on a result that makes no progress.</para>
    /// </summary>
    [Test]
    public void SourceReturnsFrameWithoutReference_FaultsAtReadStage()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var source = new PlaybackFakeSource(tracker, PlaybackSourceStep.FrameWithoutReference(Ms(0, 40)), PlaybackSourceStep.End);
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "无帧引用收尾"))
        {
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "等待无帧引用结果后的终态");

            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.Not.Null);
            Assert.That(statistics.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Read));
            Assert.That(statistics.Fault.Message, Does.Contain("没有帧"));
            Assert.That(statistics.OutstandingReferences, Is.Zero);
            Assert.That(source.ReadCount, Is.EqualTo(1));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
            Assert.That(tracker.Created, Is.Zero);
        }
    }

    /// <summary>
    ///     <para>正常调度中释放帧出错：按清理阶段故障转 Faulted，引用计数照常归还。</para>
    ///     <para>A frame that throws on release during normal scheduling faults the session at the Cleanup stage while the reference count is still returned.</para>
    /// </summary>
    [Test]
    public void FrameReleaseFailure_IsReportedAsCleanupFault()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(),
            PlaybackSourceStep.Frame(Ms(0, 40)) with { ThrowOnDispose = true }, PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "帧释放失败收尾"))
        {
            WaitForProducer(core, 1);

            PlaybackTickResult result = TickAt(core, clock, 0, PlaybackTickKind.Faulted, -1);

            Assert.That(result.Fault, Is.Not.Null);
            Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Cleanup));
            Assert.That(result.Fault.Exception, Is.Not.Null);
        }

        Assert.That(core.Statistics.OutstandingReferences, Is.Zero);
        Assert.That(core.Statistics.TerminalNotifications, Is.EqualTo(1));
        Assert.That(tracker.Find(0)!.DisposeCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>取消后的清理中释放帧出错：终态仍是 Canceled，错误只作为清理阶段的附加信息。</para>
    ///     <para>A frame that throws on release during post-cancel cleanup leaves the terminal state Canceled; the error is only additional cleanup information.</para>
    /// </summary>
    [Test]
    public void FrameReleaseFailureDuringCancelCleanup_IsAdditionalInfoNotTheTerminalCause()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions { QueueCapacity = 1 },
            PlaybackSourceStep.Frame(Ms(0, 40)) with { ThrowOnDispose = true }, PlaybackSourceStep.Frame(Ms(40, 40)), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "取消清理中的帧释放失败收尾"))
        {
            PlaybackTestWait.Until(() => core.Statistics.FramesEnqueued == 1, "等待首帧入队", () => PlaybackTestWait.Describe("等待首帧入队", core.Statistics));
            core.Cancel();
        }

        PlaybackStatistics statistics = core.Statistics;
        Assert.That(core.State, Is.EqualTo(PlaybackState.Canceled));
        Assert.That(statistics.Fault, Is.Null);
        Assert.That(statistics.CleanupFault, Is.Not.Null);
        Assert.That(statistics.CleanupFault!.Stage, Is.EqualTo(PlaybackFaultStage.Cleanup));
        Assert.That(statistics.OutstandingReferences, Is.Zero);
        Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>读取失败之后关闭帧源又出错：首个原因保持不变，关闭失败记为清理阶段的附加信息。</para>
    ///     <para>When closing the source also fails after a read failure: the first cause is kept and the close failure is recorded as additional cleanup information.</para>
    /// </summary>
    [Test]
    public void SourceDisposeFailureAfterReadFailure_KeepsFirstCauseAndRecordsCleanupFault()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var readFault = new PlaybackFault(PlaybackFaultStage.Read, "测试：读取失败。", null, -1);
        var source = new PlaybackFakeSource(tracker, PlaybackSourceStep.Fail(readFault)) { ThrowOnDispose = true };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "关闭帧源失败收尾"))
        {
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "等待读取失败且关闭失败后的终态");

            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.SameAs(readFault));
            Assert.That(statistics.CleanupFault, Is.Not.Null);
            Assert.That(statistics.CleanupFault!.Stage, Is.EqualTo(PlaybackFaultStage.Cleanup));
            Assert.That(statistics.CleanupFault.Exception, Is.Not.Null);
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
        }

        Assert.That(source.DisposeCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>正常读到结束之后关闭帧源出错：尚无终态时，关闭失败本身就是首个原因，阶段 Cleanup。</para>
    ///     <para>When closing the source fails after a normal end of stream: with no terminal state yet, the close failure itself is the first cause at the Cleanup stage.</para>
    /// </summary>
    [Test]
    public void SourceDisposeFailureAfterEndOfStream_FaultsAtCleanupStage()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var source = new PlaybackFakeSource(tracker, FourFrames()) { ThrowOnDispose = true };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "结束后关闭失败收尾"))
        {
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "等待关闭帧源失败后的终态");

            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.Not.Null);
            Assert.That(statistics.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Cleanup));
            Assert.That(statistics.SubmittedFrames, Is.Zero, "帧已入队但尚未呈现任何一帧。");
            Assert.That(statistics.OutstandingReferences, Is.Zero);
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
        }

        Assert.That(tracker.Live, Is.Zero);
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True);
    }

    /// <summary>
    ///     <para>确认窗口覆盖最近 64 个已提交帧号：更早的帧按未知帧返回 false，窗口内的帧正常确认。</para>
    ///     <para>The confirmation window covers the most recent 64 submitted frame indexes: older frames return false as unknown, frames inside the window are confirmed normally.</para>
    /// </summary>
    [Test]
    public void ConfirmationsOlderThanWindow_ReturnFalseAsUnknownFrames()
    {
        const int frameCount = 70;
        var steps = new PlaybackSourceStep[frameCount + 1];
        for (int i = 0; i < frameCount; i++) steps[i] = PlaybackSourceStep.Frame(Ms(i * 40L, 40));
        steps[frameCount] = PlaybackSourceStep.End;
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions { QueueCapacity = frameCount }, steps);
        using (new PlaybackCleanup(core, "确认窗口收尾"))
        {
            WaitForProducer(core, frameCount);
            long session = core.SessionId;
            for (int i = 0; i < frameCount; i++) TickAt(core, clock, i * 40L, PlaybackTickKind.FrameSubmitted, i);

            // 期望值来源：提交到帧 69 后窗口为帧 6..69（69 − 63 = 6）；帧 0、5 已滑出窗口。
            Assert.That(core.NotifyPresented(session, 0), Is.False);
            Assert.That(core.NotifyPresented(session, 5), Is.False);
            Assert.That(core.NotifyPresented(session, 6), Is.True);
            Assert.That(core.NotifyPresented(session, 69), Is.True);
            Assert.That(core.Statistics.PresentedFrames, Is.EqualTo(2));
            Assert.That(core.Statistics.StaleNotifications, Is.Zero, "未知帧号不计入过期会话通知。");

            // 期望值来源：70 次提交里，后 69 次都覆盖了尚未确认的上一帧。
            Assert.That(core.Statistics.UnpresentedReplacedFrames, Is.EqualTo(69));
        }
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
