using System.Diagnostics;
using System.Runtime.InteropServices;
using Banned.Video.Core.Models;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using FFmpeg.AutoGen.Abstractions;
using static Banned.Video.Tests.PlaybackIntegrationCheck;
using static Banned.Video.Tests.PlaybackTestWait;

namespace Banned.Video.Tests;

/// <summary>
///     <para>Playback 集成的会话级用例：真实 FFmpeg 解码会话 → 调度核心 → 渲染引擎提交端。时钟由用例推进，提交端用引擎替身，不用 GPU 与窗口。</para>
///     <para>Session-level cases of the playback integration: a real FFmpeg decoding session, then the scheduling core, then the render-engine submitter. The clock is advanced by the test, the submitter targets an engine stand-in, and no GPU or window is involved.</para>
/// </summary>
[TestFixture]
public sealed class PlaybackIntegrationTests
{
    /// <summary>S02 的帧间隔（毫秒）：25 fps 下每帧 40 毫秒。Frame interval of S02 in milliseconds: 40 ms per frame at 25 fps.</summary>
    private const int FrameIntervalMs = 40;

    /// <summary>
    ///     <para>S02 的 v.mkv 只带量程标签（color_range=tv），矩阵、原色与传输函数按默认策略取值：可见高度 180 &lt; 720 属标清，取 Bt601 与 Bt1886。</para>
    ///     <para>S02's v.mkv carries only a range tag (color_range=tv), so matrix, primaries and transfer take the default policy: a visible height of 180 &lt; 720 counts as standard definition and takes Bt601 and Bt1886.</para>
    /// </summary>
    private static VideoFrameDescriptor S02Descriptor => new(M8MediaSamples.S02Width, M8MediaSamples.S02Height, PixelFormat.Yuv420P,
                                                           ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited);

    [OneTimeSetUp]
    public void RequirePackagedDesktopRuntime()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            Assert.Ignore("The packaged desktop FFmpeg libraries require win-x64.");
    }

    /// <summary>
    ///     <para>I01：S02 v.mkv（50 帧，25 fps，流时间基 1/1000）由可控时钟逐帧推进。提交端收到的帧序号 0..49 连续，零基 PTS 为 0..1960 毫秒；最后 Ended 恰好一次，没有迟到跳帧与拒绝帧，未归还引用为零。</para>
    ///     <para>I01: S02 v.mkv (50 frames, 25 fps, stream time base 1/1000) is advanced frame by frame by a controllable clock. The submitter receives the contiguous frame indexes 0..49 with zero-based PTS of 0..1960 ms; Ended then happens exactly once, with no late skips or rejected frames and zero outstanding references.</para>
    /// </summary>
    [Test]
    public void I01_S02Video_SubmitsFiftyFramesInOrderByClock_AndEndsExactlyOnce()
    {
        string path = M8MediaSamples.S02Video();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var engine = new RecordingEngine(M8MediaSamples.S02Frames);
        var recorder = new SubmitRecorder(engine, M8MediaSamples.S02Frames);
        var reader = new MediaVideoReader();
        VideoPlaybackSession session = VideoPlaybackSession.Create(path, engine, clock, new PlaybackCoreOptions(), recorder.Record, reader);
        try
        {
            MediaTrackSnapshot tracks = Open(session, "I01");
            Assert.That(tracks.FormatName, Is.EqualTo("matroska,webm"));
            Assert.That(tracks.Tracks.Select(track => track.Kind), Is.EqualTo(new[] { MediaTrackKind.Video }), "v.mkv 没有音轨。");
            Assert.That(tracks.SelectedVideoIndex, Is.Zero);
            Assert.That((tracks.Tracks[0].TimeBaseNumerator, tracks.Tracks[0].TimeBaseDenominator), Is.EqualTo((1, 1000)), "Matroska 的流时间基为 1/1000。");
            Assert.That(session.Source.Tracks, Is.SameAs(tracks), "会话门面的轨道快照取自帧源。");
            Assert.That(session.Source.OpenResult is { Succeeded: true }, Is.True);

            PlaybackCore<DecodedVideoFrame> core = session.Core;
            var submitted = new long[M8MediaSamples.S02Frames];
            long sessionId = session.SessionId;
            for (int index = 0; index < M8MediaSamples.S02Frames; index++)
            {
                WaitEnqueued(core, index, "I01");
                long dueMs = index * (long)FrameIntervalMs;
                if (index > 0)
                {
                    // 期望值来源：帧到期前一毫秒保持上一帧，下一到期时刻是该帧的归零起点 40 × 帧号 毫秒。
                    PlaybackTickResult hold = TickAt(core, clock, dueMs - 1, PlaybackTickKind.NoDueFrame, -1);
                    Assert.That(hold.NextDueTicks, Is.EqualTo(dueMs * MsTicks), $"帧 {index} 到期前的下一到期时刻");
                }

                submitted[index] = TickAt(core, clock, dueMs, PlaybackTickKind.FrameSubmitted, index).FrameIndex;
                Assert.That(core.NotifyPresented(sessionId, index), Is.True, $"帧 {index} 的呈现确认");
            }

            WaitForProducer(core, M8MediaSamples.S02Frames, "I01");

            // 期望值来源：末帧（帧 49）起点 1960 毫秒，保持时长 40 毫秒，2000 毫秒是保持结束时刻；此前即使已确认也不结束。
            TickAt(core, clock, 1960, PlaybackTickKind.NoDueFrame, -1);
            TickAt(core, clock, 1999, PlaybackTickKind.NoDueFrame, -1);
            Assert.That(core.State, Is.Not.EqualTo(PlaybackState.Ended));
            Assert.That(core.Statistics.TerminalNotifications, Is.Zero);

            TickAt(core, clock, 2000, PlaybackTickKind.Ended, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Ended));
            Assert.That(core.Completion.Wait(GuardTimeout), Is.True);
            Assert.That(core.Completion.Status, Is.EqualTo(TaskStatus.RanToCompletion));

            // 终态后的重复节拍持续返回 Ended，但不再发出第二次终态通知。
            TickAt(core, clock, 2400, PlaybackTickKind.Ended, -1);

            PlaybackStatistics statistics = core.Statistics;
            Assert.Multiple(() =>
            {
                Assert.That(statistics.TerminalNotifications, Is.EqualTo(1), "Ended 恰好一次。");
                Assert.That(statistics.FramesRead, Is.EqualTo(M8MediaSamples.S02Frames));
                Assert.That(statistics.FramesEnqueued, Is.EqualTo(M8MediaSamples.S02Frames));
                Assert.That(statistics.SubmittedFrames, Is.EqualTo(M8MediaSamples.S02Frames));
                Assert.That(statistics.PresentedFrames, Is.EqualTo(M8MediaSamples.S02Frames));
                Assert.That(statistics.LateSkippedFrames, Is.Zero);
                Assert.That(statistics.RejectedFrames, Is.Zero);
                Assert.That(statistics.UnpresentedReplacedFrames, Is.Zero, "每一帧都在下一帧提交之前被确认呈现。");
                Assert.That(statistics.OutstandingReferences, Is.Zero);
                Assert.That(statistics.ProducerHeldReferences, Is.Zero);
                Assert.That(statistics.ConsumerHeldReferences, Is.Zero);
                Assert.That(statistics.QueueDepth, Is.Zero);
                Assert.That(statistics.PeakQueueDepth, Is.LessThanOrEqualTo(PlaybackCoreOptions.DefaultQueueCapacity));
                Assert.That(statistics.QueueCapacity, Is.EqualTo(PlaybackCoreOptions.DefaultQueueCapacity));
                Assert.That(statistics.LastFrameIndex, Is.EqualTo(M8MediaSamples.S02Frames - 1));
                Assert.That(statistics.LastFrameSubmitted, Is.True);
                Assert.That(statistics.LastFrameConfirmed, Is.True);
                Assert.That(statistics.EndHoldUntilTicks, Is.EqualTo(2000 * MsTicks));
                Assert.That(statistics.Fault, Is.Null);
            });

            // 提交端收到的帧序号 0..49 连续；每次 SubmitFrame 之前 beforeSubmit 恰好一次（此刻引擎已被调用的次数等于此前完成的提交数）。
            Assert.That(submitted, Is.EqualTo(Enumerable.Range(0, M8MediaSamples.S02Frames).Select(index => (long)index)));
            Assert.That(engine.Calls, Is.EqualTo(M8MediaSamples.S02Frames));
            Assert.That(recorder.Calls, Is.EqualTo(M8MediaSamples.S02Frames));
            Assert.That(recorder.EngineCallsBefore, Is.EqualTo(Enumerable.Range(0, M8MediaSamples.S02Frames).Select(index => (int)index)));

            // 零基 PTS：时间基 1/1000，毫秒 = PTS × 1 / 1000 × 1000，即 PTS 本身；第 49 帧为 1960 毫秒。
            Assert.That(recorder.RawPts, Is.EqualTo(Enumerable.Range(0, M8MediaSamples.S02Frames).Select(index => (long)index * FrameIntervalMs)));
            Assert.That(recorder.TimeBaseNumerators, Is.All.EqualTo(1));
            Assert.That(recorder.TimeBaseDenominators, Is.All.EqualTo(1000));
            Assert.That(recorder.RawPts[0] * recorder.TimeBaseNumerators[0] * 1000L / recorder.TimeBaseDenominators[0], Is.Zero);
            Assert.That(recorder.RawPts[^1] * recorder.TimeBaseNumerators[^1] * 1000L / recorder.TimeBaseDenominators[^1], Is.EqualTo(1960));

            // 平面内容：引擎替身经 VideoFramePlane 视图按步长复制的有效像素，逐帧等于同一文件由独立解码会话直接解出的帧。
            string[] reference = ReferenceHashes(path, "I01");
            Assert.That(reference, Has.Length.EqualTo(M8MediaSamples.S02Frames));
            TestContext.Out.WriteLine($"I01 strides(frame 0) = {engine.Stride(0, 0)}/{engine.Stride(0, 1)}/{engine.Stride(0, 2)}，行字节数 = {S02Descriptor.GetPlaneRowBytes(0)}/{S02Descriptor.GetPlaneRowBytes(1)}/{S02Descriptor.GetPlaneRowBytes(2)}");
            for (int index = 0; index < M8MediaSamples.S02Frames; index++)
            {
                Assert.That(engine.Descriptor(index), Is.EqualTo(S02Descriptor), $"帧 {index} 的描述符");
                Assert.That(engine.Descriptor(index).HdrMetadata, Is.EqualTo(HdrMetadata.None), $"帧 {index} 没有 HDR 元数据");
                for (int plane = 0; plane < 3; plane++)
                    Assert.That(engine.Stride(index, plane), Is.GreaterThanOrEqualTo(S02Descriptor.GetPlaneRowBytes(plane)), $"帧 {index} 平面 {plane} 的步长不小于行字节数");
                Assert.That(SyntheticFrames.EffectivePixelHash(engine.Descriptor(index), engine.Copies(index)), Is.EqualTo(reference[index]),
                    $"帧 {index}：按步长复制的有效像素与独立解码一致");
            }
        }
        finally
        {
            Dispose(session, "I01 收尾");
        }

        Assert.That(reader.DisposeCount, Is.EqualTo(1), "帧源恰好释放解码会话一次。");
        Assert.That(reader.OpenedDecoderCount, Is.EqualTo(1), "只为视频轨打开一个解码器。");
        AssertSessionReleased(session.Core, reader, nativeBaseline, path, "I01 结束后");
    }

    /// <summary>
    ///     <para>I04（真实文件版 T09）：同一受控样本连续建立与释放会话 20 轮，交替「自然结束」与「队满取消」（容量 1 且不消费，生产者阻塞后取消）。
    ///     每轮终态唯一、未归还引用为零、会话号两两不同、原生对象回到基线、文件可再次打开且首帧哈希一致；逐轮记录句柄数与不强制回收的托管内存，
    ///     并用回收之后的三个读数（预热后、中点、末轮后）证明句柄与托管内存都不随轮数累积。</para>
    ///     <para>I04 (T09 with a real file): the same controlled sample is opened and released in 20 session rounds, alternating a natural end with a cancel at a full queue
    ///     (capacity 1, nothing consumed, cancelled once the producer blocks). Every round has one terminal outcome, zero outstanding references, a distinct session id,
    ///     native objects back at the baseline, and a file that reopens with the same first-frame hash. The handle count and the uncollected managed memory are recorded
    ///     every round, and three readings taken after collection — after warm-up, at the midpoint and after the last round — show that neither accumulates.</para>
    /// </summary>
    [Test]
    public void I04_TwentySessionRounds_AlternateNaturalEndAndCancelWhenFull_WithoutAccumulatingHandlesOrMemory()
    {
        const int Rounds = 20;
        string path = M8MediaSamples.S02Video();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var sessionIds = new long[Rounds];
        var states = new PlaybackState[Rounds];
        var outstanding = new int[Rounds];
        var handles = new int[Rounds];
        var memory = new long[Rounds];
        var firstFrameHashes = new string[Rounds];

        // 预热不计入 20 轮：两种结局各跑一次，使本链路的即时编译与首次初始化都发生在基线之前。
        RunSessionRound(path, nativeBaseline, naturalEnd: true, "I04 预热（自然结束）");
        RunSessionRound(path, nativeBaseline, naturalEnd: false, "I04 预热（队满取消）");

        using var process = Process.GetCurrentProcess();
        (int baselineHandles, long baselineMemory) = Settle(process);
        (int midpointHandles, long midpointMemory) = (0, 0);
        for (int round = 0; round < Rounds; round++)
        {
            bool naturalEnd = round % 2 == 0;
            string stage = $"I04 第 {round} 轮（{(naturalEnd ? "自然结束" : "队满取消")}）";
            (sessionIds[round], states[round], outstanding[round]) = RunSessionRound(path, nativeBaseline, naturalEnd, stage);

            // 文件可再次打开且首帧内容一致：用独立的解码会话重新打开并解出首帧。
            firstFrameHashes[round] = ReferenceFirstFrameHash(path, stage);

            // 采样点固定在每轮释放与复核之后。Process 的计数默认缓存，必须先 Refresh 才是本轮的真实读数。
            memory[round] = GC.GetTotalMemory(false);
            process.Refresh();
            handles[round] = process.HandleCount;
            if (round == Rounds / 2 - 1) (midpointHandles, midpointMemory) = Settle(process);
        }

        (int finalHandles, long finalMemory) = Settle(process);

        for (int round = 0; round < Rounds; round++)
            TestContext.Out.WriteLine($"I04 round={round,2} mode={(round % 2 == 0 ? "natural-end     " : "cancel-when-full")} state={states[round],-8} sessionId={sessionIds[round]} " +
                                      $"outstanding={outstanding[round]} handles={handles[round]} managedBytes={memory[round]} firstFrameHash={firstFrameHashes[round]}");

        TestContext.Out.WriteLine($"I04 settled baseline (after warm-up): handles={baselineHandles} managedBytes={baselineMemory} threads={process.Threads.Count}");
        TestContext.Out.WriteLine($"I04 settled midpoint (after round {Rounds / 2 - 1}): handles={midpointHandles} managedBytes={midpointMemory} threads={process.Threads.Count}");
        TestContext.Out.WriteLine($"I04 settled final (after round {Rounds - 1}): handles={finalHandles} managedBytes={finalMemory} threads={process.Threads.Count}");

        Assert.That(sessionIds.Distinct().Count(), Is.EqualTo(Rounds), "SessionId 两两不同。");
        Assert.That(firstFrameHashes, Is.All.EqualTo(firstFrameHashes[0]), "每轮之后文件可再次打开，且首帧哈希一致。");

        const int HandleTolerance = 4;
        const long MemoryToleranceBytes = 4L * 1024 * 1024;
        Assert.That(midpointHandles, Is.LessThanOrEqualTo(baselineHandles + HandleTolerance), "第 10 轮之后（垃圾已回收）句柄数不应高于基线加 4。");
        Assert.That(finalHandles, Is.LessThanOrEqualTo(baselineHandles + HandleTolerance), "第 20 轮之后（垃圾已回收）句柄数不应高于基线加 4。");
        Assert.That(midpointMemory, Is.LessThanOrEqualTo(baselineMemory + MemoryToleranceBytes), "第 10 轮之后（垃圾已回收）托管内存不应高于基线加 4 MB。");
        Assert.That(finalMemory, Is.LessThanOrEqualTo(baselineMemory + MemoryToleranceBytes), "第 20 轮之后（垃圾已回收）托管内存不应高于基线加 4 MB。");
    }

    // 跑完一轮会话并核对收尾，返回会话号、终态与未归还引用数。自然结束的一轮按节拍消费完全部帧；队满取消的一轮不取帧，等生产者阻塞后取消。
    private static (long SessionId, PlaybackState State, int Outstanding) RunSessionRound(string path, int nativeBaseline, bool naturalEnd, string stage)
    {
        var clock = new ManualPlaybackClock();
        var engine = new RecordingEngine(naturalEnd ? M8MediaSamples.S02Frames : 1, copyPlanes: false);
        var reader = new MediaVideoReader();
        VideoPlaybackSession session = VideoPlaybackSession.Create(path, engine, clock,
            new PlaybackCoreOptions { QueueCapacity = naturalEnd ? PlaybackCoreOptions.DefaultQueueCapacity : 1 }, null, reader);
        try
        {
            Open(session, stage);
            PlaybackCore<DecodedVideoFrame> core = session.Core;
            if (naturalEnd)
            {
                for (int index = 0; index < M8MediaSamples.S02Frames; index++)
                {
                    WaitEnqueued(core, index, stage);
                    TickAt(core, clock, index * (long)FrameIntervalMs, PlaybackTickKind.FrameSubmitted, index);
                    Assert.That(core.NotifyPresented(session.SessionId, index), Is.True, stage);
                }

                WaitForProducer(core, M8MediaSamples.S02Frames, stage);
                TickAt(core, clock, M8MediaSamples.S02Frames * (long)FrameIntervalMs, PlaybackTickKind.Ended, -1);
                Assert.That(engine.Calls, Is.EqualTo(M8MediaSamples.S02Frames), stage);
            }
            else
            {
                // 竞争点：容量 1，第一帧已入队（队满），生产者持第二帧阻塞等待空位；消费者始终不取帧。
                WaitProducerBlockedOnFullQueue(core, stage);
                session.Cancel();
            }

            // 取消会话的完成任务是「已取消」，Task.Wait 会据此抛出；这里只等它结束，结局由下面的状态断言核对。
            Assert.That(PlaybackTestWait.Completed(session.Completion), Is.True, PlaybackTestWait.Describe(stage, core.Statistics));
            Assert.That(session.Completion.Status, Is.EqualTo(naturalEnd ? TaskStatus.RanToCompletion : TaskStatus.Canceled), stage);
        }
        finally
        {
            Dispose(session, stage + " 收尾");
        }

        PlaybackCore<DecodedVideoFrame> released = session.Core;
        PlaybackState state = released.State;
        int outstanding = released.Statistics.OutstandingReferences;
        Assert.Multiple(() =>
        {
            Assert.That(released.State, Is.EqualTo(naturalEnd ? PlaybackState.Ended : PlaybackState.Canceled), stage + "：终态唯一。");
            Assert.That(released.Statistics.TerminalNotifications, Is.EqualTo(1), stage);
            Assert.That(released.Statistics.OutstandingReferences, Is.Zero, stage);
            Assert.That(released.Statistics.Fault, Is.Null, stage);
            Assert.That(released.Statistics.PeakQueueDepth, Is.LessThanOrEqualTo(naturalEnd ? PlaybackCoreOptions.DefaultQueueCapacity : 1), stage);
            Assert.That(reader.DisposeCount, Is.EqualTo(1), stage + "：帧源恰好释放解码会话一次。");
            Assert.That(reader.CleanupFault, Is.Null, stage);
        });
        AssertSessionReleased(released, reader, nativeBaseline, path, stage);
        return (session.SessionId, state, outstanding);
    }

    // 回收垃圾并等终结器跑完之后再采样：此时句柄数与托管内存不含在途垃圾和等待终结的对象，才能跨轮比较。
    private static (int Handles, long ManagedBytes) Settle(Process process)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        process.Refresh();
        return (process.HandleCount, GC.GetTotalMemory(false));
    }

    /// <summary>
    ///     <para>I05：打不开的输入（不存在的路径、目录、仅音频、仅封面、不支持的像素格式、空文件）——<see cref="VideoPlaybackSession.OpeningAsync" /> 以
    ///     <see cref="MediaPlaybackOpenException" /> 结束且错误类别正确，类别、原生错误码与细节原样保留；随后 <see cref="VideoPlaybackSession.DisposeAsync" /> 可重复调用且不抛出，没有残留生产任务。</para>
    ///     <para>I05: inputs that cannot be opened (a missing path, a directory, audio only, cover art only, an unsupported pixel format, an empty file) end
    ///     <see cref="VideoPlaybackSession.OpeningAsync" /> with a <see cref="MediaPlaybackOpenException" /> of the right error category, keeping the category, native error code and detail unchanged;
    ///     <see cref="VideoPlaybackSession.DisposeAsync" /> can then be called repeatedly without throwing, and no producer work is left behind.</para>
    /// </summary>
    [TestCase("missing", "RejectedInput")]
    [TestCase("directory", "RejectedInput")]
    [TestCase("audio-only", "NoVideo")]
    [TestCase("cover-art", "OnlyCoverArt")]
    [TestCase("yuv444", "UnsupportedPixelFormat")]
    [TestCase("empty", "InvalidData")]
    public async Task I05_UnopenableInputs_FailOpeningWithTheirErrorKind_AndDisposeRepeatedly(string input, string expectedKind)
    {
        string path = UnopenableInput(input);
        var expected = Enum.Parse<MediaErrorKind>(expectedKind);
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var reader = new MediaVideoReader();
        var engine = new RecordingEngine(1, copyPlanes: false);
        await using VideoPlaybackSession session = VideoPlaybackSession.Create(path, engine, new ManualPlaybackClock(), new PlaybackCoreOptions(), null, reader);

        MediaPlaybackOpenException? thrown = await Assert.ThrowsAsync<MediaPlaybackOpenException>(() => session.OpeningAsync(CancellationToken.None));
        Assert.That(thrown, Is.Not.Null);
        MediaPlaybackOpenException failure = thrown!;
        MediaError error = failure.Error;
        TestContext.Out.WriteLine($"I05 {input}: kind={error.Kind} nativeCode={error.NativeErrorCode} message={error.Message} detail={error.Detail}");
        Assert.That(error.Kind, Is.EqualTo(expected));
        Assert.That(failure.Message, Is.EqualTo(error.Message), "异常的消息即错误的原文。");
        Assert.That(error.Message, Is.Not.Empty);
        Assert.That(session.Source.OpenResult is { Succeeded: false }, Is.True, "帧源保存了这次打开的失败结果。");
        Assert.That(session.Source.OpenResult!.Value.Error, Is.EqualTo(error), "帧源保存的原始错误与异常携带的错误一致。");
        Assert.That(session.Source.Tracks, Is.Null);
        Assert.That(engine.Calls, Is.Zero, "打不开时没有任何帧到达引擎。");

        // 调度核心侧：同一原因成为会话的首个故障，阶段 Open；消息保留类别名称与原文，原生错误码原样带出。
        Assert.That(session.Core.State, Is.EqualTo(PlaybackState.Faulted));
        PlaybackFault? fault = session.Core.Statistics.Fault;
        Assert.That(fault, Is.Not.Null);
        Assert.That(fault!.Stage, Is.EqualTo(PlaybackFaultStage.Open));
        Assert.That(fault.NativeErrorCode, Is.EqualTo(error.NativeErrorCode));
        Assert.That(fault.Exception, Is.Null);
        Assert.That(fault.Message, Does.Contain(error.Kind.ToString()).And.Contain(error.Message), "故障消息保留类别名称与原文。");
        if (error.Detail is not null) Assert.That(fault.Message, Does.Contain(error.Detail), "故障消息保留补充细节。");
        if (expected == MediaErrorKind.InvalidData) Assert.That(error.NativeErrorCode, Is.EqualTo(ffmpeg.AVERROR_INVALIDDATA), "空文件：FFmpeg 的返回码原样带出。");

        Dispose(session, "I05 首次释放");
        Dispose(session, "I05 重复释放");
        Dispose(session, "I05 再次重复释放");

        // 无残留生产任务：终态通知恰好一次，完成 任务已结束且保持故障结局。
        Assert.That(session.Completion.IsCompleted, Is.True);
        Assert.That(session.Completion.Status, Is.EqualTo(TaskStatus.Faulted));
        Assert.That(session.Core.Statistics.TerminalNotifications, Is.EqualTo(1), "重复释放不再发出终态通知。");
        Assert.That(reader.OpenedDecoderCount, Is.Zero, "打不开的输入不打开任何解码器。");
        AssertSessionReleased(session.Core, reader, nativeBaseline, null, $"I05 {input} 结束后");
    }

    /// <summary>
    ///     <para>I06（S08 跨会话）：依次建立会话播放 8-bit → 10-bit → 带 HDR 元数据的 10-bit → 8-bit、不同尺寸、同尺寸不同颜色标签与非方形像素的样本，各取首帧。
    ///     每个会话提交端收到的首帧描述符（格式、宽高、矩阵、原色、传输、量程、HDR 元数据）与经 <c>beforeSubmit</c> 看到的 SAR 等于各自样本定义，没有上一会话的残留。</para>
    ///     <para>I06 (S08 across sessions): sessions are created in turn for 8-bit, 10-bit, 10-bit with HDR metadata, 8-bit again, a different size, the same size with different color tags and non-square pixels, taking the first frame of each.
    ///     The first-frame descriptor the submitter receives in every session (format, dimensions, matrix, primaries, transfer, range, HDR metadata) and the SAR seen through <c>beforeSubmit</c> equal that sample's own definition, with nothing left over from the previous session.</para>
    /// </summary>
    [Test]
    public void I06_CrossSession_FirstFrameDescriptorsMatchEachSampleDefinition()
    {
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        HdrMetadata none = HdrMetadata.None;
        // 期望值来源：各样本的生成参数与公开标准（色彩标签与 SAR 已由运行时包的 ffprobe 独立核实，见 MediaVideoReaderTests 的 S03 / S06 / S08 用例）。
        // 只带量程标签或未标记的 SDR 样本按解码层默认策略取值：可见高度低于 720 为 Bt601，传输 Bt1886，量程 Limited。
        var steps = new (string Name, string Path, int Width, int Height, PixelFormat Format, ColorMatrix Matrix, ColorPrimaries Primaries, TransferFunction Transfer,
                         ColorRange Range, HdrMetadata Hdr, bool HdrWithinTolerance, int SarNumerator, int SarDenominator)[]
        {
            ("8-bit 320x180，仅量程标签", M8MediaSamples.S02Video(), 320, 180, PixelFormat.Yuv420P,
                ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited, none, false, 1, 1),
            ("10-bit PQ 96x64", M8MediaSamples.S03aTenBit(), 96, 64, PixelFormat.Yuv420P10Le,
                ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited, none, false, 1, 1),
            ("10-bit PQ 带 HDR 静态元数据", M8MediaSamples.S03bHdr(), 320, 180, PixelFormat.Yuv420P10Le,
                ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited,
                new HdrMetadata(M8MediaSamples.S03bMaxLuminance, (float)M8MediaSamples.S03bMinLuminance, M8MediaSamples.S03bMaxContentLightLevel, M8MediaSamples.S03bMaxFrameAverageLightLevel), true, 1, 1),
            ("8-bit 320x180，仅量程标签（再次）", M8MediaSamples.S02Video(), 320, 180, PixelFormat.Yuv420P,
                ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited, none, false, 1, 1),
            ("竖幅 360x640，未标记", M8MediaSamples.S06Square(), 360, 640, PixelFormat.Yuv420P,
                ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited, none, false, 1, 1),
            ("同尺寸，BT.709 标签", M8MediaSamples.S08Bt709(), 320, 180, PixelFormat.Yuv420P,
                ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited, none, false, 1, 1),
            ("同尺寸，BT.601 标签", M8MediaSamples.S08Bt601(), 320, 180, PixelFormat.Yuv420P,
                ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited, none, false, 1, 1),
            ("720x576，非方形像素 16:15", M8MediaSamples.S06WideSar(), 720, 576, PixelFormat.Yuv420P,
                ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited, none, false, 16, 15)
        };

        foreach (var step in steps)
        {
            var engine = new RecordingEngine(1, copyPlanes: false);
            var recorder = new SubmitRecorder(engine, 1);
            var clock = new ManualPlaybackClock();
            var reader = new MediaVideoReader();
            VideoPlaybackSession session = VideoPlaybackSession.Create(step.Path, engine, clock, new PlaybackCoreOptions(), recorder.Record, reader);
            try
            {
                Open(session, step.Name);
                WaitEnqueued(session.Core, 0, step.Name);
                TickAt(session.Core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
            }
            finally
            {
                Dispose(session, step.Name + " 收尾");
            }

            Assert.That(engine.Calls, Is.EqualTo(1), step.Name);
            VideoFrameDescriptor actual = engine.Descriptor(0);
            TestContext.Out.WriteLine($"I06 {step.Name}: {actual.Width}x{actual.Height} {actual.PixelFormat} matrix={actual.ColorMatrix} primaries={actual.ColorPrimaries} " +
                                      $"transfer={actual.TransferFunction} range={actual.ColorRange} hdr={actual.HdrMetadata} sar={recorder.SarNumerators[0]}/{recorder.SarDenominators[0]}");
            Assert.That((actual.Width, actual.Height, actual.PixelFormat, actual.ColorMatrix, actual.ColorPrimaries, actual.TransferFunction, actual.ColorRange),
                Is.EqualTo((step.Width, step.Height, step.Format, step.Matrix, step.Primaries, step.Transfer, step.Range)), step.Name);

            // HDR 元数据：没有静态元数据的样本必须恰好是 HdrMetadata.None；S03b 的四个字段等于生成参数（母版亮度为有理数换算，允许浮点误差）。
            HdrMetadata hdr = actual.HdrMetadata;
            if (!step.HdrWithinTolerance)
            {
                Assert.That(hdr, Is.EqualTo(step.Hdr), step.Name + "：HDR 静态元数据。");
            }
            else
            {
                Assert.That(hdr.MasteringDisplayMaxLuminance, Is.EqualTo(step.Hdr.MasteringDisplayMaxLuminance).Within(0.001f), step.Name + "：母版最大亮度。");
                Assert.That(hdr.MasteringDisplayMinLuminance, Is.EqualTo(step.Hdr.MasteringDisplayMinLuminance).Within(0.0001f), step.Name + "：母版最小亮度。");
                Assert.That(hdr.MaxContentLightLevel, Is.EqualTo(step.Hdr.MaxContentLightLevel).Within(0.001f), step.Name + "：MaxCLL。");
                Assert.That(hdr.MaxFrameAverageLightLevel, Is.EqualTo(step.Hdr.MaxFrameAverageLightLevel).Within(0.001f), step.Name + "：MaxFALL。");
            }

            // SAR 不在核心描述符里，经 beforeSubmit 观察到：每帧恰好一次，取自当前帧。
            Assert.That(recorder.Calls, Is.EqualTo(1), step.Name);
            Assert.That(recorder.EngineCallsBefore[0], Is.Zero, step.Name + "：回调发生在 SubmitFrame 之前。");
            Assert.That((recorder.SarNumerators[0], recorder.SarDenominators[0]), Is.EqualTo((step.SarNumerator, step.SarDenominator)), step.Name + "：像素宽高比。");
            AssertSessionReleased(session.Core, reader, nativeBaseline, step.Path, step.Name + " 结束后");
        }
    }

    /// <summary>
    ///     <para>I08：S02 long.mkv 的音轨比视频长（容器 3 秒，音频在流索引 0）。音频包被丢弃，视频在第 50 帧保持时长后（媒体时刻 2000 毫秒）Ended，而不是等到音频结束的 3000 毫秒；
    ///     整个会话只为视频轨打开过一个解码器，从未创建音频解码器。</para>
    ///     <para>I08: in S02 long.mkv the audio track outlasts the video (a 3 s container with audio at stream index 0). Audio packets are dropped, the video ends (Ended) after the hold of its 50th frame at media time 2000 ms instead of waiting for the audio to finish at 3000 ms,
    ///     and the whole session opened exactly one decoder, for the video track, never an audio decoder.</para>
    /// </summary>
    [Test]
    public void I08_LongerAudioTrack_IsDiscarded_AndVideoEndsAfterItsLastFrame()
    {
        string path = M8MediaSamples.S02LongAudio();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var engine = new RecordingEngine(M8MediaSamples.S02Frames);
        var reader = new MediaVideoReader();
        VideoPlaybackSession session = VideoPlaybackSession.Create(path, engine, clock, new PlaybackCoreOptions(), null, reader);
        try
        {
            MediaTrackSnapshot tracks = Open(session, "I08");
            Assert.That(tracks.Tracks.Select(track => track.Kind), Is.EqualTo(new[] { MediaTrackKind.Audio, MediaTrackKind.Video }), "long.mkv 的音频在流索引 0。");
            Assert.That(tracks.Tracks[0].CodecName, Is.EqualTo("pcm_s16le"));
            Assert.That(tracks.SelectedVideoIndex, Is.EqualTo(1), "仍选中视频轨。");
            Assert.That(tracks.ContainerDurationInTimeBase, Is.EqualTo(3_000_000), "容器时长 3 秒（微秒），比视频长。");

            PlaybackCore<DecodedVideoFrame> core = session.Core;
            long sessionId = session.SessionId;
            for (int index = 0; index < M8MediaSamples.S02Frames; index++)
            {
                WaitEnqueued(core, index, "I08");
                TickAt(core, clock, index * (long)FrameIntervalMs, PlaybackTickKind.FrameSubmitted, index);
                Assert.That(core.NotifyPresented(sessionId, index), Is.True, $"帧 {index} 的呈现确认");
            }

            WaitForProducer(core, M8MediaSamples.S02Frames, "I08");
            Assert.That(core.State, Is.Not.EqualTo(PlaybackState.Ended), "末帧保持时长未到，不结束。");

            // 期望值来源：视频共 50 帧、每帧 40 毫秒，末帧保持到 2000 毫秒即结束；音轨更长的部分不参与。
            TickAt(core, clock, 2000, PlaybackTickKind.Ended, -1);
            Assert.That(core.State, Is.EqualTo(PlaybackState.Ended));
            Assert.That(core.Completion.Wait(GuardTimeout), Is.True);
            Assert.That(core.Completion.Status, Is.EqualTo(TaskStatus.RanToCompletion));

            PlaybackStatistics statistics = core.Statistics;
            Assert.Multiple(() =>
            {
                Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
                Assert.That(statistics.FramesRead, Is.EqualTo(M8MediaSamples.S02Frames), "只读取视频帧。");
                Assert.That(statistics.SubmittedFrames, Is.EqualTo(M8MediaSamples.S02Frames));
                Assert.That(statistics.LateSkippedFrames, Is.Zero);
                Assert.That(statistics.RejectedFrames, Is.Zero);
                Assert.That(statistics.OutstandingReferences, Is.Zero);
                Assert.That(statistics.Fault, Is.Null);
            });
            Assert.That(engine.Calls, Is.EqualTo(M8MediaSamples.S02Frames));
        }
        finally
        {
            Dispose(session, "I08 收尾");
        }

        // 解码层提供的诊断：本会话成功打开的解码器个数；只为选中的视频轨打开，因此恒为 0 或 1。等于 1 即从未创建音频解码器。
        Assert.That(reader.OpenedDecoderCount, Is.EqualTo(1), "会话只打开了视频轨的解码器，从未创建音频解码器。");
        Assert.That(reader.DisposeCount, Is.EqualTo(1));
        AssertSessionReleased(session.Core, reader, nativeBaseline, path, "I08 结束后");
    }

    /// <summary>
    ///     <para>I09：预热 64 帧后，连续 128 帧「到期提交」在提交线程（<c>Tick</c> 调用线程）上 <see cref="GC.GetAllocatedBytesForCurrentThread" /> 的差值为 0。</para>
    ///     <para>I09: after 64 warm-up frames, 128 consecutive due submissions leave the <see cref="GC.GetAllocatedBytesForCurrentThread" /> delta at zero on the submitting thread (the thread calling <c>Tick</c>).</para>
    /// </summary>
    [Test]
    public void I09_SteadyStateDueSubmissionsOnTheTickThread_AllocateNothing()
    {
        const int WarmupFrames = 64, MeasuredFrames = 128, FrameCount = WarmupFrames + MeasuredFrames;

        // 64×48、25 fps 的 192 帧 Y4M：由样本助手按 S01 的定义逐帧构造（纯代码，不经命令行），同名覆盖且不删除。
        string path = Path.Combine(M8MediaSamples.Fixture("playback-integration"), "s01-definition-192.y4m");
        File.WriteAllBytes(path, M8MediaSamples.BuildS01File(FrameCount));
        Assert.That(new FileInfo(path).Length, Is.EqualTo(41 + FrameCount * (6 + M8MediaSamples.S01Width * M8MediaSamples.S01Height * 3L / 2)), "41 字节头部加逐帧的 FRAME 标记与平面。");

        var clock = new ManualPlaybackClock();
        // 关闭平面复制的引擎替身只计数并保存描述符：测量到的分配全部来自被测链路。
        var engine = new RecordingEngine(FrameCount, copyPlanes: false);
        var recorder = new SubmitRecorder(engine, FrameCount);
        VideoPlaybackSession session = VideoPlaybackSession.Create(path, engine, clock, new PlaybackCoreOptions(), recorder.Record);
        var kinds = new PlaybackTickKind[FrameCount];
        var indexes = new long[FrameCount];
        var confirmed = new bool[FrameCount];
        var starved = new bool[FrameCount];
        long allocatedBefore = 0, allocatedAfter = 0;
        try
        {
            Open(session, "I09");
            PlaybackCore<DecodedVideoFrame> core = session.Core;
            long sessionId = session.SessionId;
            GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < FrameCount; index++)
            {
                // 等这一帧入队：只轮询统计快照，不创建闭包、断言对象或字符串。
                starved[index] = !WaitEnqueuedQuiet(core, index);
                clock.Set(index * (long)FrameIntervalMs * MsTicks);
                if (index == WarmupFrames) allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                PlaybackTickResult result = core.Tick();
                confirmed[index] = core.NotifyPresented(sessionId, index);
                if (index == FrameCount - 1) allocatedAfter = GC.GetAllocatedBytesForCurrentThread();
                kinds[index] = result.Kind;
                indexes[index] = result.FrameIndex;
            }
        }
        finally
        {
            Dispose(session, "I09 收尾");
        }

        TestContext.Out.WriteLine($"I09 warmup={WarmupFrames} measured={MeasuredFrames} allocatedBytesOnTickThread={allocatedAfter - allocatedBefore}");
        Assert.That(starved.Any(value => value), Is.False, "每一轮都必须等到该帧入队，或会话提前进入了终态。");
        Assert.That(allocatedAfter - allocatedBefore, Is.Zero, "测量窗口内提交线程（Tick 调用线程）的堆分配字节数。");
        for (int index = 0; index < FrameCount; index++)
        {
            Assert.That(kinds[index], Is.EqualTo(PlaybackTickKind.FrameSubmitted), $"帧 {index} 的节拍结果");
            Assert.That(indexes[index], Is.EqualTo(index), $"帧 {index} 的序号");
            Assert.That(confirmed[index], Is.True, $"帧 {index} 的呈现确认");
        }

        Assert.That(engine.Calls, Is.EqualTo(FrameCount));
        Assert.That(recorder.Calls, Is.EqualTo(FrameCount));
        Assert.That(recorder.EngineCallsBefore, Is.EqualTo(Enumerable.Range(0, FrameCount).Select(index => (int)index)));
        Assert.That(session.Core.Statistics.SubmittedFrames, Is.EqualTo(FrameCount));
        Assert.That(session.Core.Statistics.OutstandingReferences, Is.Zero);
    }

    /// <summary>
    ///     <para>打开进行期间取消会话：取消只建立终态并发出唤醒，清理等到后台打开返回后才完成；<see cref="VideoPlaybackSession.OpeningAsync" /> 以 <see cref="MediaPlaybackOpenException" /> 结束，
    ///     错误类别为 Canceled，可与真正的打开失败区分。</para>
    ///     <para>Cancelling the session while the open is in progress: the cancellation only establishes the terminal state and wakes waiters, cleanup completes once the background open returns,
    ///     and <see cref="VideoPlaybackSession.OpeningAsync" /> ends with a <see cref="MediaPlaybackOpenException" /> whose category is Canceled, which can be told apart from a genuine open failure.</para>
    /// </summary>
    [Test]
    public async Task Session_CancelWhileOpening_ReportsCanceledOpenError_AndCompletesAsCanceled()
    {
        string path = M8MediaSamples.S02Video();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var reader = new MediaVideoReader();
        // 竞争点：解码会话的打开流程已走到最后一个阶段点（Opened），尚未返回。
        using var gate = new StageGate(reader, MediaDecodeStage.Opened);
        var session = VideoPlaybackSession.Create(path, new RecordingEngine(1, copyPlanes: false), new ManualPlaybackClock(), new PlaybackCoreOptions(), null, reader);
        try
        {
            gate.WaitUntilReached("打开中取消");
            Assert.That(session.Core.State, Is.EqualTo(PlaybackState.Opening));
            session.Cancel();
            Assert.That(session.Core.State, Is.EqualTo(PlaybackState.Canceled));
            Assert.That(session.Completion.IsCompleted, Is.False, "后台打开尚未返回，清理此刻不可能完成。");
            gate.Proceed();

            MediaPlaybackOpenException? thrown = await Assert.ThrowsAsync<MediaPlaybackOpenException>(() => session.OpeningAsync(CancellationToken.None));
            Assert.That(thrown, Is.Not.Null);
            Assert.That(thrown!.Error.Kind, Is.EqualTo(MediaErrorKind.Canceled));
            Assert.That(PlaybackTestWait.Completed(session.Completion), Is.True, "后台打开返回后清理完成。");
            Assert.That(session.Completion.Status, Is.EqualTo(TaskStatus.Canceled));
            Assert.That(session.Core.Statistics.TerminalNotifications, Is.EqualTo(1));
        }
        finally
        {
            gate.Proceed();
            Dispose(session, "打开中取消收尾");
        }

        AssertSessionReleased(session.Core, reader, nativeBaseline, path, "打开中取消结束后");
    }

    /// <summary>
    ///     <para><see cref="VideoPlaybackSession.OpeningAsync" /> 的令牌只取消本次等待：令牌取消时任务按惯例以取消异常结束并处于已取消状态，后台打开本身照常完成。</para>
    ///     <para>The token of <see cref="VideoPlaybackSession.OpeningAsync" /> only cancels this wait: once it is cancelled the task ends with a cancellation exception as convention dictates and is in the canceled state, while the background open itself still completes.</para>
    /// </summary>
    [Test]
    public async Task Session_OpeningAsyncCallerTokenCanceled_ThrowsOperationCanceled_AndDoesNotAffectTheOpen()
    {
        var reader = new MediaVideoReader();
        using var gate = new StageGate(reader, MediaDecodeStage.Opened);
        using var cancellation = new CancellationTokenSource();
        var session = VideoPlaybackSession.Create(M8MediaSamples.S02Video(), new RecordingEngine(1, copyPlanes: false), new ManualPlaybackClock(), new PlaybackCoreOptions(), null, reader);
        try
        {
            Task<MediaTrackSnapshot> opening = session.OpeningAsync(cancellation.Token);
            gate.WaitUntilReached("调用方令牌取消");
            Assert.That(opening.IsCompleted, Is.False);

            cancellation.Cancel();
            await Assert.ThatAsync(() => opening, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(opening.IsCanceled, Is.True);

            // 后台打开不受调用方令牌影响：放行后照常完成，会话可正常释放。
            gate.Proceed();
            Assert.That(session.Core.Opening.Wait(GuardTimeout), Is.True);
            Assert.That(session.Core.Opening.IsCompletedSuccessfully, Is.True);
            Assert.That(session.Core.State, Is.Not.EqualTo(PlaybackState.Faulted));
        }
        finally
        {
            gate.Proceed();
            Dispose(session, "调用方令牌取消收尾");
        }

        Assert.That(session.Core.State, Is.EqualTo(PlaybackState.Canceled));
        Assert.That(session.Core.Statistics.TerminalNotifications, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para><see cref="VideoPlaybackSession.Cancel" /> 非阻塞：生产者被挡在解码会话的阶段点、不响应取消时，取消立即返回且清理尚未完成；<see cref="VideoPlaybackSession.DisposeAsync" /> 幂等，
    ///     重复调用返回的每个任务都在清理完成后结束且不抛出。</para>
    ///     <para><see cref="VideoPlaybackSession.Cancel" /> does not block: while the producer is parked at a decoding stage and ignores the cancellation, Cancel returns at once with cleanup still pending;
    ///     <see cref="VideoPlaybackSession.DisposeAsync" /> is idempotent, and every task returned by repeated calls completes once cleanup has finished without throwing.</para>
    /// </summary>
    [Test]
    public void Session_CancelIsNonBlocking_AndDisposeAsyncIsIdempotent()
    {
        string path = M8MediaSamples.S02Video();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var reader = new MediaVideoReader();
        // 竞争点：第一帧已入队（容量 1，队满），生产者停在读第二个目标包的阶段钩子里。
        using var gate = new StageGate(reader, MediaDecodeStage.TargetPacketRead, hitToBlock: 2);
        var session = VideoPlaybackSession.Create(path, new RecordingEngine(1, copyPlanes: false), new ManualPlaybackClock(), new PlaybackCoreOptions { QueueCapacity = 1 }, null, reader);
        Task first, second, third;
        try
        {
            Open(session, "非阻塞取消");
            gate.WaitUntilReached("非阻塞取消");
            PlaybackStatistics parked = session.Core.Statistics;
            Assert.That((parked.QueueDepth, parked.FramesEnqueued, parked.ProducerCompleted), Is.EqualTo((1, 1L, false)), "竞争点：队满，生产者尚未结束。");

            session.Cancel();
            Assert.That(session.Core.State, Is.EqualTo(PlaybackState.Canceled));
            Assert.That(session.Completion.IsCompleted, Is.False, "生产者仍被挡住：取消只建立终态，不等清理完成。");

            ValueTask firstDisposal = session.DisposeAsync();
            ValueTask secondDisposal = session.DisposeAsync();
            ValueTask thirdDisposal = session.DisposeAsync();
            Assert.That((firstDisposal.IsCompleted, secondDisposal.IsCompleted, thirdDisposal.IsCompleted), Is.EqualTo((false, false, false)));
            first = firstDisposal.AsTask();
            second = secondDisposal.AsTask();
            third = thirdDisposal.AsTask();

            gate.Proceed();
            Assert.That(Task.WaitAll([first, second, third], GuardTimeout), Is.True, "放行后三次释放都随清理完成而结束。");
            Assert.That(session.Completion.Status, Is.EqualTo(TaskStatus.Canceled));
            Assert.That(session.Core.Statistics.TerminalNotifications, Is.EqualTo(1));
        }
        finally
        {
            gate.Proceed();
            Dispose(session, "非阻塞取消收尾");
        }

        AssertSessionReleased(session.Core, reader, nativeBaseline, path, "非阻塞取消结束后");
    }

    /// <summary>
    ///     <para>读取途中解码失败：会话转 Faulted，首个故障的阶段为 Read，消息保留错误类别名称与原文；不冒充正常结束，终态通知恰好一次，未归还引用为零。</para>
    ///     <para>A decoding failure during reading: the session turns Faulted with its first fault at the Read stage, and the message keeps the error category name and the original text; it never masquerades as a natural end, the terminal notification happens exactly once and no reference is left outstanding.</para>
    /// </summary>
    [Test]
    public void Session_ReadFailure_FaultsAtReadStage_AndNeverEnds()
    {
        string path = M8MediaSamples.S02Video();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var reader = new MediaVideoReader();
        int hits = 0;
        // 第一帧正常交付并入队；解码器交出第二帧时由阶段钩子注入故障。
        reader.SetStageHook(stage =>
        {
            if (stage == MediaDecodeStage.FrameReceived && Interlocked.Increment(ref hits) == 2) throw new InvalidOperationException("injected decode failure");
        });
        var clock = new ManualPlaybackClock();
        var engine = new RecordingEngine(1, copyPlanes: false);
        VideoPlaybackSession session = VideoPlaybackSession.Create(path, engine, clock, new PlaybackCoreOptions { QueueCapacity = 1 }, null, reader);
        try
        {
            Open(session, "读取故障");
            PlaybackTestWait.Until(() => session.Core.Completion.IsCompleted, "等待读取故障后的终态", () => PlaybackTestWait.Describe("等待读取故障后的终态", session.Core.Statistics));
            Assert.That(hits, Is.EqualTo(2), "注入点确实到达。");

            Assert.That(session.Core.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(session.Completion.Status, Is.EqualTo(TaskStatus.Faulted));
            PlaybackFault? fault = session.Core.Statistics.Fault;
            Assert.That(fault, Is.Not.Null);
            Assert.That(fault!.Stage, Is.EqualTo(PlaybackFaultStage.Read));
            Assert.That(fault.NativeErrorCode, Is.Zero);
            Assert.That(fault.Message, Does.Contain("Unknown").And.Contain("injected decode failure").And.Contain("FrameReceived"), "保留类别名称与解码层原文。");

            clock.Set(0);
            PlaybackTickResult result = session.Core.Tick();
            Assert.That(result.Kind, Is.EqualTo(PlaybackTickKind.Faulted));
            Assert.That(result.Fault, Is.SameAs(fault));
            Assert.That(result.Kind, Is.Not.EqualTo(PlaybackTickKind.Ended), "读取失败不得冒充正常结束。");
        }
        finally
        {
            Dispose(session, "读取故障收尾");
        }

        Assert.That(engine.Calls, Is.Zero, "第一帧留在队列里，故障后由清理归还，不提交给引擎。");
        AssertSessionReleased(session.Core, reader, nativeBaseline, path, "读取故障结束后");
    }

    /// <summary>
    ///     <para>空参数与非法选项在启动后台生产者之前抛出异常，解码会话不被打开。</para>
    ///     <para>Null arguments and invalid options throw before the background producer starts, and the decoding session is never opened.</para>
    /// </summary>
    [Test]
    public void Create_InvalidArguments_ThrowBeforeStartingTheProducer()
    {
        var engine = new RecordingEngine(1, copyPlanes: false);
        var clock = new ManualPlaybackClock();
        var reader = new MediaVideoReader();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;

        Assert.Throws<ArgumentNullException>(() => VideoPlaybackSession.Create(null!, engine, clock, new PlaybackCoreOptions(), null, reader));
        Assert.Throws<ArgumentNullException>(() => VideoPlaybackSession.Create(M8MediaSamples.S01EightFrames(), null!, clock, new PlaybackCoreOptions(), null, reader));
        Assert.Throws<ArgumentNullException>(() => VideoPlaybackSession.Create(M8MediaSamples.S01EightFrames(), engine, null!, new PlaybackCoreOptions(), null, reader));
        Assert.Throws<ArgumentNullException>(() => VideoPlaybackSession.Create(M8MediaSamples.S01EightFrames(), engine, clock, null!, null, reader));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoPlaybackSession.Create(M8MediaSamples.S01EightFrames(), engine, clock, new PlaybackCoreOptions { QueueCapacity = 0 }, null, reader));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoPlaybackSession.Create(M8MediaSamples.S01EightFrames(), engine, clock, new PlaybackCoreOptions { DeliveryTimeoutTicks = -1 }, null, reader));

        Assert.Multiple(() =>
        {
            Assert.That(reader.Tracks, Is.Null, "解码会话从未被打开。");
            Assert.That(reader.OpenedDecoderCount, Is.Zero);
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline));
            Assert.That(engine.Calls, Is.Zero);
        });
    }
}
