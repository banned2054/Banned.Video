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
    ///     <para>反复在「生产者正阻塞于队满等待」时终止会话，交替由控制线程取消与由呈现线程提交失败：每次都必须在防护时限内完成清理，不死锁，不丢引用。</para>
    ///     <para>Repeatedly ends the session while the producer is blocked waiting for space, alternating cancellation from the control thread with a submit failure on the presenter thread: every round must finish cleanup within the hang-protection limit, without deadlock or lost references.</para>
    /// </summary>
    [Test]
    public void CancelStress_ProducerBlockedOnFullQueue_NeverDeadlocksOrLeaksFrames()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        for (var round = 0; round < 200; round++)
        {
            bool byCancel = round % 2 == 0;
            string stage = $"队满终止压力 第 {round} 轮（{(byCancel ? "取消" : "提交失败")}）";
            var submitter = new PlaybackSubmitterScript { ThrowOnCall = 0, ExceptionToThrow = new InvalidOperationException("测试：提交失败") };
            PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions { QueueCapacity = 1 }, EightFrames());
            using (new PlaybackCleanup(core, stage))
            {
                // 竞争点：第一帧已入队（队满），生产者持第二帧阻塞等待空位。
                PlaybackTestWait.Until(() => core.Statistics.WaitingProducers == 1, stage, () => PlaybackTestWait.Describe(stage, core.Statistics));
                if (byCancel) core.Cancel();
                else
                {
                    clock.Set(0);
                    PlaybackTickResult result = core.Tick();
                    Assert.That(result.Kind, Is.EqualTo(PlaybackTickKind.Faulted), stage);
                }
            }

            PlaybackStatistics statistics = core.Statistics;
            Assert.That(core.State, Is.EqualTo(byCancel ? PlaybackState.Canceled : PlaybackState.Faulted), stage);
            Assert.That(statistics.Fault?.Stage, Is.EqualTo(byCancel ? (PlaybackFaultStage?)null : PlaybackFaultStage.Submit), stage);
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1), stage);
            Assert.That(statistics.OutstandingReferences, Is.Zero, stage);
            Assert.That(statistics.ProducerHeldReferences, Is.Zero, stage);
            Assert.That(statistics.ConsumerHeldReferences, Is.Zero, stage);
            Assert.That(statistics.PeakQueueDepth, Is.EqualTo(1), stage);
        }

        // 期望值来源：每轮至少读取两帧（一帧入队、一帧在生产者手里）。提交失败轮里呈现端取走队首会唤醒生产者，
        // 它至多再读入并持有一帧即再次阻塞，因此每轮 2～3 帧，200 轮共 400～500 帧；真正的判据是全部恰好释放一次。
        Assert.That(tracker.Created, Is.InRange(400, 500));
        Assert.That(tracker.Live, Is.Zero);
        Assert.That(tracker.Frames.All(frame => frame.DisposeCount == 1), Is.True);
    }

    /// <summary>
    ///     <para>Z：预热后连续 200 次「到期提交 + NoDueFrame + 重复通知」，<see cref="GC.GetAllocatedBytesForCurrentThread" /> 差值为 0。</para>
    ///     <para>Z: after warm-up, 200 consecutive rounds of due submission, NoDueFrame and repeated notifications leave the <see cref="GC.GetAllocatedBytesForCurrentThread" /> delta at zero.</para>
    /// </summary>
    [Test]
    public void Z_SteadyStateTickAndNotifications_AllocateNothing()
    {
        const int warmupRounds = 300;
        const int measuredRounds = 200;
        const int frameCount = warmupRounds + measuredRounds + 64;
        var steps = new PlaybackSourceStep[frameCount + 1];
        for (var i = 0; i < frameCount; i++) steps[i] = PlaybackSourceStep.Frame(Ms(i * 40L, 40));
        steps[frameCount] = PlaybackSourceStep.End;

        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(), steps);
        long sessionId = core.SessionId;
        var submittedKinds = new PlaybackTickKind[measuredRounds];
        var submittedIndexes = new long[measuredRounds];
        var idleKinds = new PlaybackTickKind[measuredRounds];
        var confirmations = new bool[measuredRounds * 3];
        var starved = new bool[measuredRounds];
        long allocatedBefore = 0;
        long allocatedAfter = 0;
        using (new PlaybackCleanup(core, "Z 收尾"))
        {
            for (int round = 0; round < warmupRounds + measuredRounds; round++)
            {
                int slot = round - warmupRounds;
                bool measured = slot >= 0;
                long frameIndex = round;
                clock.Set(frameIndex * 40 * MsTicks);
                if (round == warmupRounds) allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

                // 生产者异步补队：队列暂时为空时节拍返回同样零分配的 NoDueFrame，直到该帧可取。
                PlaybackTickResult submitted = default;
                int attempts = 0;
                while ((submitted = core.Tick()).Kind != PlaybackTickKind.FrameSubmitted && ++attempts < 1_000_000) Thread.SpinWait(32);

                bool first = core.NotifyPresented(sessionId, frameIndex);
                PlaybackTickResult idle = core.Tick();
                bool duplicate = core.NotifyPresented(sessionId, frameIndex);
                bool history = core.NotifyPresented(sessionId, frameIndex - 1);
                if (round == warmupRounds + measuredRounds - 1) allocatedAfter = GC.GetAllocatedBytesForCurrentThread();

                // 记录只写入预分配数组，测量窗口内不产生任何断言对象。
                if (!measured) continue;
                submittedKinds[slot] = submitted.Kind;
                submittedIndexes[slot] = submitted.FrameIndex;
                idleKinds[slot] = idle.Kind;
                confirmations[slot * 3] = first;
                confirmations[slot * 3 + 1] = duplicate;
                confirmations[slot * 3 + 2] = history;
                starved[slot] = attempts >= 1_000_000;
            }
        }

        Assert.That(allocatedAfter - allocatedBefore, Is.Zero, "测量窗口内当前线程的堆分配字节数。");
        Assert.That(starved.Any(value => value), Is.False, "每一轮都必须取到到期帧。");
        Assert.That(submittedKinds.All(kind => kind == PlaybackTickKind.FrameSubmitted), Is.True);
        Assert.That(idleKinds.All(kind => kind == PlaybackTickKind.NoDueFrame), Is.True);
        Assert.That(confirmations.All(value => value), Is.True, "首次确认、重复通知与历史帧通知都应被接受。");
        for (int slot = 0; slot < measuredRounds; slot++)
            Assert.That(submittedIndexes[slot], Is.EqualTo(warmupRounds + slot));
        Assert.That(tracker.Live, Is.Zero);
    }

    /// <summary>
    ///     <para>末帧提交后超过交付超时（按媒体时间计）仍未确认：转 Faulted，阶段 EndDelivery，消息写明停在哪一步。</para>
    ///     <para>When the last frame stays unconfirmed past the delivery timeout measured in media time, the session faults at the EndDelivery stage with a message naming where it stopped.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void EndDelivery_TimeoutReportsWhereItStopped(bool notifyBeforeTick)
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var options = new PlaybackCoreOptions { DeliveryTimeoutTicks = 1000 * MsTicks };
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, options, FourFrames());
        using (new PlaybackCleanup(core, "交付超时收尾"))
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

            // 期望值来源：末帧在媒体时间 120 毫秒被提交，超时 1000 毫秒按媒体时间计；1120 毫秒恰好等于超时（未超过），再多 1 滴答即超过。
            TickAt(core, clock, 1120, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Draining));

            clock.Set(1120 * MsTicks + 1);
            if (notifyBeforeTick)
            {
                Assert.That(core.NotifyPresented(session, 3), Is.False);
                Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
                Assert.That(core.Statistics.LastFrameConfirmed, Is.False);
            }
            PlaybackTickResult result = core.Tick();
            Assert.That(result.Kind, Is.EqualTo(PlaybackTickKind.Faulted));
            Assert.That(result.Fault, Is.Not.Null);
            Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.EndDelivery));
            Assert.That(result.Fault.Message, Does.Contain("帧 3").And.Contain("已提交=True").And.Contain("已呈现=False").And.Contain("已回读=False").And.Contain("NotifyPresented"));
            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
        }

        Assert.That(core.Statistics.OutstandingReferences, Is.Zero);
        Assert.That(core.Statistics.TerminalNotifications, Is.EqualTo(1));
        Assert.That(tracker.Live, Is.Zero);
    }

    /// <summary>
    ///     <para>回读模式下末帧只由 <c>NotifyReadback</c> 确认；<c>NotifyPresented</c> 被记录但不触发结束。</para>
    ///     <para>In readback mode the last frame is confirmed only by <c>NotifyReadback</c>; <c>NotifyPresented</c> is recorded but does not end the session.</para>
    /// </summary>
    [Test]
    public void ReadbackConfirmation_LastFrameNeedsNotifyReadback()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var options = new PlaybackCoreOptions { DeliveryConfirmation = PlaybackDeliveryConfirmation.Readback };
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, options, FourFrames());
        using (new PlaybackCleanup(core, "回读确认收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;
            long[] dueMs = [0, 40, 100, 120];
            for (int index = 0; index < dueMs.Length; index++)
            {
                TickAt(core, clock, dueMs[index], PlaybackTickKind.FrameSubmitted, index);
                if (index < 3) Assert.That(core.NotifyReadback(session, index), Is.True);
            }

            Assert.That(core.NotifyPresented(session, 3), Is.True);
            Assert.That(core.Statistics.LastFrameConfirmed, Is.False);
            TickAt(core, clock, 140, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 200, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Draining));

            Assert.That(core.NotifyReadback(session, 3), Is.True);
            TickAt(core, clock, 219, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 220, PlaybackTickKind.Ended, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Ended));
            PlaybackStatistics statistics = core.Statistics;
            Assert.That(statistics.ReadbackFrames, Is.EqualTo(4));
            Assert.That(statistics.UnpresentedReplacedFrames, Is.Zero);
            Assert.That(statistics.PresentedFrames, Is.EqualTo(1));
            Assert.That(statistics.LastFrameConfirmed, Is.True);
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
        }
    }

    /// <summary>
    ///     <para>非末帧被拒绝：计数并释放，播放继续，最终自然结束。</para>
    ///     <para>A rejected non-last frame is counted and released while playback continues to a natural end.</para>
    /// </summary>
    [Test]
    public void Rejected_NonLastFrameIsCountedDroppedAndPlaybackContinues()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var submitter = new PlaybackSubmitterScript(FrameSubmitStatus.Rejected);
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "非末帧拒绝收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;

            // 期望值来源：帧 0 被拒绝后本节拍没有新提交，返回 NoDueFrame 且下一到期时刻是帧 1 的 40 毫秒。
            PlaybackTickResult rejected = TickAt(core, clock, 0, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(rejected.NextDueTicks, Is.EqualTo(40 * MsTicks));
            Assert.That(core.Statistics.RejectedFrames, Is.EqualTo(1));
            Assert.That(core.Statistics.SubmittedFrames, Is.Zero);
            Assert.That(tracker.Find(0)!.DisposeCount, Is.EqualTo(1));
            Assert.That(core.State, Is.EqualTo(PlaybackState.Draining));

            TickAt(core, clock, 0, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(core.NotifyPresented(session, 1), Is.True);
            TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(core.NotifyPresented(session, 2), Is.True);
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(core.NotifyPresented(session, 3), Is.True);
            TickAt(core, clock, 140, PlaybackTickKind.Ended, -1);

            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 1, 2, 3 }));
            Assert.That(core.Statistics.RejectedFrames, Is.EqualTo(1));
            Assert.That(core.Statistics.SubmittedFrames, Is.EqualTo(3));
        }
    }

    /// <summary>
    ///     <para>宿主在覆盖前后拒绝非末帧时均只计一次，后续帧仍可交付。</para>
    ///     <para>A host rejection before or after replacement counts once and later frames can still be delivered.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void HostRejection_NonFinalFrameIsCountedOnce(bool afterReplacement)
    {
        var clock = new ManualPlaybackClock();
        var core = CreateCore(clock, new PlaybackSubmitterScript(), new PlaybackFrameTracker(), new PlaybackCoreOptions(), FourFrames());
        using var cleanup = new PlaybackCleanup(core, "宿主拒帧收尾");
        WaitForProducer(core, 4);
        long session = core.SessionId;

        TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
        Assert.That(core.NotifyRejected(session + 1, 0, "stale"), Is.False);
        if (afterReplacement)
        {
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(core.Statistics.UnpresentedReplacedFrames, Is.EqualTo(1));
        }

        Assert.That(core.NotifyRejected(session, 0, "invalid frame"), Is.True);
        Assert.That(core.NotifyRejected(session, 0, "duplicate"), Is.True);
        Assert.That(core.NotifyPresented(session, 0), Is.False);
        Assert.That(core.NotifyReadback(session, 0), Is.False);
        if (!afterReplacement) TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
        Assert.That(core.NotifyPresented(session, 1), Is.True);
        TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 2);
        Assert.That(core.NotifyPresented(session, 2), Is.True);
        TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
        Assert.That(core.NotifyPresented(session, 3), Is.True);
        TickAt(core, clock, 140, PlaybackTickKind.Ended, -1);

        PlaybackStatistics statistics = core.Statistics;
        Assert.That(statistics.RejectedFrames, Is.EqualTo(1));
        Assert.That(statistics.SubmittedFrames, Is.EqualTo(4));
        Assert.That(statistics.PresentedFrames, Is.EqualTo(3));
        Assert.That(statistics.ReadbackFrames, Is.Zero);
        Assert.That(statistics.UnpresentedReplacedFrames, Is.Zero);
    }

    /// <summary>
    ///     <para>宿主在 EOF 前后拒绝末帧时均以拒帧原因结束。</para>
    ///     <para>Host rejection of the final frame faults with the rejection reason on either side of EOF.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void HostRejection_FinalFrameFaultsWithReason(bool beforeEof)
    {
        var clock = new ManualPlaybackClock();
        var gate = new PlaybackSourceGate(4);
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(), FourFrames()) { Gate = beforeEof ? gate : null };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        try
        {
            if (beforeEof) Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True);
            else WaitForProducer(core, 4);

            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(core.NotifyRejected(core.SessionId, 3, "invalid final frame"), Is.True);
            if (beforeEof) Assert.That(core.State, Is.EqualTo(PlaybackState.Running));
            gate.Release.Set();

            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "末帧被宿主拒绝");
            Assert.That(statistics.Fault?.Stage, Is.EqualTo(PlaybackFaultStage.Submit));
            Assert.That(statistics.Fault?.Message, Does.Contain("invalid final frame"));
            Assert.That(statistics.RejectedFrames, Is.EqualTo(1));
            Assert.That(statistics.LastFrameConfirmed, Is.False);
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
        }
        finally
        {
            gate.Release.Set();
            DisposeAndWait(core, "宿主拒绝末帧收尾");
        }
    }

    /// <summary>
    ///     <para>末帧被拒绝即转 Faulted：末帧不可丢。</para>
    ///     <para>A rejected last frame faults the session: the last frame must not be lost.</para>
    /// </summary>
    [Test]
    public void Rejected_LastFrame_FaultsAtSubmit()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var cause = new ArgumentOutOfRangeException("Matrix", "The BT.2020 constant-luminance (bt2020c) transform is unsupported.");
        var submitter = new PlaybackSubmitterScript(FrameSubmitStatus.Accepted, FrameSubmitStatus.Accepted, FrameSubmitStatus.Accepted, FrameSubmitStatus.Rejected)
        {
            Rejection = new PlaybackFault(PlaybackFaultStage.Submit, cause.Message, cause, 0)
        };
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "末帧拒绝收尾"))
        {
            WaitForProducer(core, 4);
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 2);

            PlaybackTickResult result = TickAt(core, clock, 120, PlaybackTickKind.Faulted, -1);
            Assert.That(result.Fault, Is.Not.Null);
            Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Submit));
            Assert.That(result.Fault.Message, Does.Contain("末帧").And.Contain("bt2020c"));
            Assert.That(result.Fault.Exception, Is.SameAs(cause));
            Assert.That(tracker.Find(3)!.DisposeCount, Is.EqualTo(1));
            Assert.That(core.Statistics.RejectedFrames, Is.EqualTo(1));
        }

        Assert.That(core.Statistics.OutstandingReferences, Is.Zero);
        Assert.That(tracker.Live, Is.Zero);
    }

    /// <summary>
    ///     <para>EOF 确认被拒帧是末帧时保留原始暂存故障。</para>
    ///     <para>EOF preserves the original staging fault when the rejected frame turns out to be final.</para>
    /// </summary>
    [Test]
    public void Rejected_LastFrameBeforeEndIsKnown_FaultsOnceProducerCompletes()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        const int nativeError = -22;
        var cause = new ArgumentException("Staging rejected the plane layout.");
        var submitter = new PlaybackSubmitterScript(FrameSubmitStatus.Accepted, FrameSubmitStatus.Accepted, FrameSubmitStatus.Accepted, FrameSubmitStatus.Rejected)
        {
            Rejection = new PlaybackFault(PlaybackFaultStage.Submit, cause.Message, cause, nativeError)
        };
        var gate = new PlaybackSourceGate(4);
        var source = new PlaybackFakeSource(tracker, FourFrames()) { Gate = gate };
        var core = new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "末帧延迟识别收尾"))
        {
            // 竞争点：四帧都已入队，生产者卡在返回 End 之前，末帧身份尚未确定。
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True, PlaybackTestWait.Describe("等待生产者到达结束前的闸门", core.Statistics));
            Assert.That(core.Statistics.FramesEnqueued, Is.EqualTo(4));

            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Running));
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 2);
            PlaybackTickResult rejected = TickAt(core, clock, 120, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(rejected.NextDueTicks, Is.EqualTo(-1));
            Assert.That(core.Statistics.RejectedFrames, Is.EqualTo(1));
            Assert.That(core.State, Is.EqualTo(PlaybackState.Running));

            gate.Release.Set();
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "末帧被拒后等待终态");
            PlaybackTickResult faulted = TickAt(core, clock, 121, PlaybackTickKind.Faulted, -1);
            Assert.That(faulted.Fault, Is.Not.Null);
            Assert.That(faulted.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Submit));
            Assert.That(faulted.Fault.Message, Does.Contain("末帧").And.Contain(cause.Message));
            Assert.That(faulted.Fault.Exception, Is.SameAs(cause));
            Assert.That(faulted.Fault.NativeErrorCode, Is.EqualTo(nativeError));
            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.SameAs(faulted.Fault));
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
        }
    }

    /// <summary>
    ///     <para>末帧 Busy 时一直保持待提交，直到被接受。</para>
    ///     <para>A busy last frame stays pending until it is accepted.</para>
    /// </summary>
    [Test]
    public void LastFrameBusy_StaysPendingUntilAccepted()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var submitter = new PlaybackSubmitterScript(FrameSubmitStatus.Accepted, FrameSubmitStatus.Accepted, FrameSubmitStatus.Accepted, FrameSubmitStatus.Busy);
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, submitter, tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "末帧 Busy 收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 2);

            PlaybackTickResult busy = TickAt(core, clock, 120, PlaybackTickKind.Busy, 3);
            Assert.That(busy.NextDueTicks, Is.EqualTo(120 * MsTicks));
            Assert.That(core.Statistics.SubmittedFrames, Is.EqualTo(3));
            Assert.That(tracker.Find(3)!.DisposeCount, Is.Zero);
            Assert.That(core.Statistics.ConsumerHeldReferences, Is.EqualTo(1));

            TickAt(core, clock, 121, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(core.NotifyPresented(session, 3), Is.True);
            Assert.That(core.Statistics.SubmittedFrames, Is.EqualTo(4));
            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 1, 2, 3, 3 }));
            TickAt(core, clock, 141, PlaybackTickKind.Ended, -1);
        }
    }

    /// <summary>
    ///     <para>上一已提交帧尚未被 NotifyPresented 确认就被新帧覆盖时计入替换；迟到的确认仍按唯一帧计数。</para>
    ///     <para>A submitted frame overwritten before NotifyPresented confirms it is counted as replaced; a late confirmation is still counted once per frame.</para>
    /// </summary>
    [Test]
    public void SubmittedFramesOverwrittenWithoutPresentation_AreCountedAsUnpresentedReplaced()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "替换记录收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;

            // 期望值来源：帧 1 覆盖未确认的帧 0，帧 2 覆盖未确认的帧 1，帧 3 覆盖未确认的帧 2，共 3 次；末帧之后没有新帧，不会被替换。
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That(core.Statistics.UnpresentedReplacedFrames, Is.Zero);
            TickAt(core, clock, 40, PlaybackTickKind.FrameSubmitted, 1);
            Assert.That(core.Statistics.UnpresentedReplacedFrames, Is.EqualTo(1));
            TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(core.Statistics.UnpresentedReplacedFrames, Is.EqualTo(2));
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(core.Statistics.UnpresentedReplacedFrames, Is.EqualTo(3));

            // 被替换的帧 0 之后才收到确认：仍按唯一帧计入 PresentedFrames，替换计数不变。
            Assert.That(core.NotifyPresented(session, 0), Is.True);
            Assert.That(core.Statistics.PresentedFrames, Is.EqualTo(1));
            Assert.That(core.Statistics.UnpresentedReplacedFrames, Is.EqualTo(3));
        }
    }

    /// <summary>
    ///     <para>未知帧号（从未提交，如被迟到跳过）的通知返回 false，不计入任何计数。</para>
    ///     <para>Notifications for unknown frame indexes (never submitted, such as late-skipped frames) return false and are not counted.</para>
    /// </summary>
    [Test]
    public void UnknownFrameIndexNotifications_ReturnFalseAndAreNotCounted()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(), FourFrames());
        using (new PlaybackCleanup(core, "未知帧号收尾"))
        {
            WaitForProducer(core, 4);
            long session = core.SessionId;
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, 110, PlaybackTickKind.FrameSubmitted, 2);

            Assert.That(core.NotifyPresented(session, 1), Is.False, "帧 1 被迟到跳过，从未提交。");
            Assert.That(core.NotifyReadback(session, 1), Is.False);
            Assert.That(core.NotifyPresented(session, 7), Is.False);
            Assert.That(core.NotifyPresented(session, -1), Is.False);
            Assert.That(core.Statistics.PresentedFrames, Is.Zero);
            Assert.That(core.Statistics.ReadbackFrames, Is.Zero);
            Assert.That(core.Statistics.StaleNotifications, Is.Zero);

            Assert.That(core.NotifyPresented(session, 0), Is.True);
            Assert.That(core.NotifyPresented(session, 2), Is.True);
            Assert.That(core.Statistics.PresentedFrames, Is.EqualTo(2));
        }
    }

    /// <summary>
    ///     <para>帧源 Open 失败：状态 Faulted，阶段 Open；Opening 与 Completion 均为 Faulted 并保留首个原因；帧源被释放。</para>
    ///     <para>When the source's Open fails: the state is Faulted at the Open stage, Opening and Completion both fault with the first cause, and the source is released.</para>
    /// </summary>
    [Test]
    public void OpenFailure_FaultsOpeningAndCompletionKeepingFirstCause()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var openFault = new PlaybackFault(PlaybackFaultStage.Open, "测试：打开失败。", null, -5);
        var source = new PlaybackFakeSource(tracker, FourFrames()) { OpenFault = openFault };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "打开失败收尾"))
        {
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "等待打开失败后的终态");

            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.SameAs(openFault));
            Assert.That(statistics.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Open));
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
            Assert.That(statistics.OutstandingReferences, Is.Zero);
            Assert.That(core.Opening.IsFaulted, Is.True, "Opening 随即 Faulted。");
            Assert.That(((PlaybackFaultException)core.Opening.Exception!.InnerException!).Fault, Is.SameAs(openFault));
            Assert.That(core.Completion.IsFaulted, Is.True, "Completion 随即 Faulted。");
            Assert.That(source.ReadCount, Is.Zero);
            Assert.That(source.DisposeCount, Is.EqualTo(1));
            Assert.That(tracker.Created, Is.Zero);

            PlaybackTickResult result = TickAt(core, clock, 0, PlaybackTickKind.Faulted, -1);
            Assert.That(result.Fault, Is.SameAs(openFault));
        }
    }

    /// <summary>
    ///     <para>帧源 Open 抛出异常：保留为首个原因，阶段 Open。</para>
    ///     <para>When the source's Open throws: the exception is kept as the first cause at the Open stage.</para>
    /// </summary>
    [Test]
    public void OpenThrows_PreservesExceptionAtOpenStage()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var failure = new InvalidOperationException("测试：打开抛出异常");
        var source = new PlaybackFakeSource(tracker, FourFrames()) { OpenException = failure };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "打开异常收尾"))
        {
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "等待打开异常后的终态");

            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.Not.Null);
            Assert.That(statistics.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Open));
            Assert.That(statistics.Fault.Exception, Is.SameAs(failure));
            Assert.That(core.Opening.IsFaulted, Is.True);
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }

    /// <summary>
    ///     <para>帧源读取时抛出异常：保留为首个原因，阶段 Read；已取得的帧恰好释放一次。</para>
    ///     <para>When the source throws while reading: the exception is kept as the first cause at the Read stage and the frame already obtained is released exactly once.</para>
    /// </summary>
    [Test]
    public void ReadThrows_PreservesExceptionAtReadStageAndReleasesFrames()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var failure = new IOException("测试：读取抛出异常");
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions { QueueCapacity = 1 },
            PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.Throws(failure), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "读取异常收尾"))
        {
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "等待读取异常后的终态");

            Assert.That(core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(statistics.Fault, Is.Not.Null);
            Assert.That(statistics.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Read));
            Assert.That(statistics.Fault.Exception, Is.SameAs(failure));
            Assert.That(core.Opening.IsCompletedSuccessfully, Is.True);
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
            Assert.That(statistics.OutstandingReferences, Is.Zero);
            Assert.That(tracker.Find(0)!.DisposeCount, Is.EqualTo(1));
        }

        Assert.That(tracker.Live, Is.Zero);
    }

    /// <summary>
    ///     <para>同步提交耗时超过交付窗口时，返回后的即时确认仍然有效。</para>
    ///     <para>Immediate confirmation remains valid when synchronous submission exceeds the delivery window.</para>
    /// </summary>
    [Test]
    public void SlowSubmit_DeliveryWindowStartsAfterAcceptance()
    {
        var clock = new ManualPlaybackClock();
        var submitter = new PlaybackSubmitterScript
        {
            OnSubmit = index =>
            {
                if (index == 3) clock.Set(200 * MsTicks);
            }
        };
        var options = new PlaybackCoreOptions { DeliveryTimeoutTicks = 10 * MsTicks };
        var core = CreateCore(clock, submitter, new PlaybackFrameTracker(), options, FourFrames());
        using (new PlaybackCleanup(core, "同步提交收尾"))
        {
            WaitForProducer(core, 4);
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(core.NotifyPresented(core.SessionId, 3), Is.True);
            TickAt(core, clock, 219, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 220, PlaybackTickKind.Ended, -1);
        }
    }

    /// <summary>
    ///     <para>后续帧到达后，先前暂存的迟到确认只计一次。</para>
    ///     <para>Counts a deferred late confirmation exactly once when another frame arrives.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void LateConfirmationBeforeNextFrame_CountsOnce(bool presented)
    {
        var clock = new ManualPlaybackClock();
        var gate = new PlaybackSourceGate(1);
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(), FourFrames()) { Gate = gate };
        var options = new PlaybackCoreOptions
        {
            DeliveryConfirmation = presented ? PlaybackDeliveryConfirmation.Presented : PlaybackDeliveryConfirmation.Readback,
            DeliveryTimeoutTicks = 10 * MsTicks
        };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, options);
        try
        {
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True);
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            clock.Set(11 * MsTicks);
            Assert.That(presented ? core.NotifyPresented(core.SessionId, 0) : core.NotifyReadback(core.SessionId, 0), Is.False);
            gate.Release.Set();
            WaitForProducer(core, 4);
            Assert.That(presented ? core.Statistics.PresentedFrames : core.Statistics.ReadbackFrames, Is.EqualTo(1));
            Assert.That(presented ? core.NotifyPresented(core.SessionId, 0) : core.NotifyReadback(core.SessionId, 0), Is.True);
            Assert.That(presented ? core.Statistics.PresentedFrames : core.Statistics.ReadbackFrames, Is.EqualTo(1));
        }
        finally
        {
            gate.Release.Set();
            DisposeAndWait(core, "非末帧迟到确认收尾");
        }
    }

    /// <summary>
    ///     <para>末帧身份在超时回读之后才确定时，仍须报告交付超时。</para>
    ///     <para>Reports a delivery timeout even when EOF follows a late readback.</para>
    /// </summary>
    [Test]
    public void LateReadbackBeforeEof_CannotEndNormally()
    {
        var clock = new ManualPlaybackClock();
        var gate = new PlaybackSourceGate(4);
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(), FourFrames()) { Gate = gate };
        var options = new PlaybackCoreOptions
        {
            DeliveryConfirmation = PlaybackDeliveryConfirmation.Readback,
            DeliveryTimeoutTicks = 1000 * MsTicks
        };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, options);
        try
        {
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True);
            TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            clock.Set(1120 * MsTicks + 1);
            Assert.That(core.NotifyReadback(core.SessionId, 3), Is.False);
            gate.Release.Set();
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "超时回读后等待 EOF");
            Assert.That(statistics.Fault?.Stage, Is.EqualTo(PlaybackFaultStage.EndDelivery));
            Assert.That(statistics.LastFrameConfirmed, Is.False);
            Assert.That(statistics.OutstandingReferences, Is.Zero);
        }
        finally
        {
            gate.Release.Set();
            DisposeAndWait(core, "超时回读收尾");
        }
    }

    /// <summary>
    ///     <para>取消回调阻塞并抛错时，调用方仍能返回，清理完成后再通知终态。</para>
    ///     <para>A blocking, throwing callback lets the caller return and delays completion until cleanup finishes.</para>
    /// </summary>
    [Test]
    public void Cancel_BlockingCallbackFailure_DoesNotSkipCleanup()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var tracker = new PlaybackFrameTracker();
        var source = new PlaybackFakeSource(tracker, FourFrames())
        {
            OnCancellation = () =>
            {
                entered.Set();
                if (!release.Wait(PlaybackTestWait.Timeout)) throw new TimeoutException();
                throw new InvalidOperationException("取消回调故障");
            }
        };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), new ManualPlaybackClock(), new PlaybackCoreOptions());
        try
        {
            WaitForProducer(core, 4);
            core.Cancel();
            core.Cancel();
            Assert.That(entered.Wait(PlaybackTestWait.Timeout), Is.True);
            Assert.That(core.Completion.IsCompleted, Is.False);
        }
        finally
        {
            release.Set();
            DisposeAndWait(core, "取消回调故障收尾");
        }

        Assert.That(core.Completion.IsCanceled, Is.True);
        Assert.That(core.Statistics.CleanupFault?.Exception?.GetBaseException().Message, Is.EqualTo("取消回调故障"));
        Assert.That(core.Statistics.TerminalNotifications, Is.EqualTo(1));
        Assert.That(tracker.Live, Is.Zero);
        Assert.That(source.DisposeCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>帧源阻塞在 Open 时取消：生产者被唤醒，会话以 Canceled 结束，帧源被释放。</para>
    ///     <para>Cancelling while the source blocks in Open wakes the producer, ends the session as Canceled and releases the source.</para>
    /// </summary>
    [Test]
    public void CancelWhileSourceOpenIsBlocked_CompletesAsCanceledAndReleasesSource()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var gate = new PlaybackSourceGate(0);
        var source = new PlaybackFakeSource(tracker, FourFrames()) { OpenGate = gate };
        var core = new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "打开阻塞时取消后释放"))
        {
            // 竞争点：生产者卡在 Open 里。
            Assert.That(gate.Reached.Wait(PlaybackTestWait.Timeout), Is.True, PlaybackTestWait.Describe("等待生产者进入 Open", core.Statistics));
            Assert.That(core.State, Is.EqualTo(PlaybackState.Opening));
            Assert.That(core.Opening.IsCompleted, Is.False);

            core.Cancel();
        }

        Assert.That(core.State, Is.EqualTo(PlaybackState.Canceled));
        Assert.That(core.Completion.IsCompleted, Is.True);
        Assert.That(core.Completion.Status, Is.EqualTo(TaskStatus.Canceled));
        Assert.That(core.Opening.IsCanceled, Is.True);
        Assert.That(source.ReadCount, Is.Zero);
        Assert.That(source.DisposeCount, Is.EqualTo(1));
        Assert.That(tracker.Created, Is.Zero);
        Assert.That(core.Statistics.TerminalNotifications, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>空流：没有任何可呈现的帧，生产端完成即自然结束，无需消费者再调用节拍。</para>
    ///     <para>An empty stream: with nothing to present, the session ends naturally as soon as the producer completes, without another tick from the consumer.</para>
    /// </summary>
    [Test]
    public void EmptyStream_EndsNaturallyWithoutFrames()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        PlaybackCore<PlaybackTestFrame> core = CreateCore(clock, new PlaybackSubmitterScript(), tracker, new PlaybackCoreOptions(), PlaybackSourceStep.End);
        using (new PlaybackCleanup(core, "空流收尾"))
        {
            PlaybackStatistics statistics = PlaybackTestWait.UntilTerminal(core, "等待空流结束");

            Assert.That(core.State, Is.EqualTo(PlaybackState.Ended));
            Assert.That(core.Completion.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
            Assert.That(statistics.FramesRead, Is.Zero);
            Assert.That(statistics.LastFrameIndex, Is.EqualTo(-1));
            Assert.That(statistics.EndHoldUntilTicks, Is.EqualTo(-1));
            Assert.That(statistics.Fault, Is.Null);
            TickAt(core, clock, 0, PlaybackTickKind.Ended, -1);
        }
    }

    /// <summary>
    ///     <para>首帧到达前挂起：挂起期间没有任何帧变为到期，恢复后首帧在其首个节拍立即提交。</para>
    ///     <para>Suspending before the first frame: nothing becomes due while suspended, and after resume the first frame is submitted on its first tick.</para>
    /// </summary>
    [Test]
    public void SuspendBeforeFirstFrame_NothingBecomesDueUntilResume()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var gate = new PlaybackSourceGate(0);
        var source = new PlaybackFakeSource(tracker, FourFrames()) { Gate = gate };
        var submitter = new PlaybackSubmitterScript();
        var core = new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, new PlaybackCoreOptions());
        using (new PlaybackCleanup(core, "首帧前挂起收尾"))
        {
            core.Suspend();
            gate.Release.Set();
            WaitForProducer(core, 4);

            // 期望值来源：挂起期间媒体时间冻结且原点未确立，帧已排队也不到期。
            PlaybackTickResult suspended = TickAt(core, clock, 0, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(suspended.NextDueTicks, Is.EqualTo(0), "下一到期时刻是队首帧的起点 0。");
            TickAt(core, clock, 60, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.Statistics.SubmittedFrames, Is.Zero);

            core.Resume();
            // 恢复后首帧在时钟 60 毫秒被取出，该时刻成为媒体时间原点。
            TickAt(core, clock, 60, PlaybackTickKind.FrameSubmitted, 0);
            TickAt(core, clock, 99, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 100, PlaybackTickKind.FrameSubmitted, 1);
            TickAt(core, clock, 160, PlaybackTickKind.FrameSubmitted, 2);
            TickAt(core, clock, 180, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(submitter.SubmittedIndexes, Is.EqualTo(new long[] { 0, 1, 2, 3 }));
        }
    }

    /// <summary>
    ///     <para>非法选项或空参数在启动生产者之前抛出异常。</para>
    ///     <para>Invalid options or null arguments throw before the producer starts.</para>
    /// </summary>
    [Test]
    public void InvalidOptionsOrArguments_ThrowWithoutStartingTheProducer()
    {
        var clock = new ManualPlaybackClock();
        var tracker = new PlaybackFrameTracker();
        var source = new PlaybackFakeSource(tracker, FourFrames());
        var submitter = new PlaybackSubmitterScript();

        Assert.Throws<ArgumentOutOfRangeException>(() => new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, new PlaybackCoreOptions { QueueCapacity = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, new PlaybackCoreOptions { QueueCapacity = -4 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, new PlaybackCoreOptions { DeliveryTimeoutTicks = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, new PlaybackCoreOptions { DeliveryTimeoutTicks = -1 }));
        Assert.Throws<ArgumentNullException>(() => new PlaybackCore<PlaybackTestFrame>(null!, submitter, clock, new PlaybackCoreOptions()));
        Assert.Throws<ArgumentNullException>(() => new PlaybackCore<PlaybackTestFrame>(source, null!, clock, new PlaybackCoreOptions()));
        Assert.Throws<ArgumentNullException>(() => new PlaybackCore<PlaybackTestFrame>(source, submitter, null!, new PlaybackCoreOptions()));
        Assert.Throws<ArgumentNullException>(() => new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, null!));

        Assert.That(source.OpenCount, Is.Zero);
        Assert.That(tracker.Created, Is.Zero);
        Assert.That(new PlaybackCoreOptions().QueueCapacity, Is.EqualTo(PlaybackCoreOptions.DefaultQueueCapacity));
        Assert.That(new PlaybackCoreOptions().DeliveryTimeoutTicks, Is.EqualTo(TimeSpan.FromSeconds(10).Ticks));
        Assert.That(new PlaybackCoreOptions().DeliveryConfirmation, Is.EqualTo(PlaybackDeliveryConfirmation.Presented));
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
