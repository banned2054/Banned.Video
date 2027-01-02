using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Services;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Services;
using System.Collections.Concurrent;
using static Banned.Video.Tests.AvPlaybackSessionTests;
using static Banned.Video.Tests.PlaybackTestWait;

namespace Banned.Video.Tests;

/// <summary>
///     <para>离线验证双轨播放会话的并发取消、在途节拍屏障、内部链接令牌唤醒、启动移交故障、关闭超时重试与多轮释放。</para>
///     <para>Offline concurrency, fault and lifecycle tests for AvPlaybackSession covering cancellation barriers, in-flight Tick disposal, linked-token wakeup, post-transfer faults, close-timeout retry and 20-round cleanup.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
internal sealed class AvPlaybackSessionFaultTests
{
    /// <summary>
    ///     <para>验证输出打开、首帧暂存、音频背压、视频队列满、未完成尾部排空期间取消，以及另一轨阻塞时的生产故障唤醒。</para>
    ///     <para>Verifies cancellation during open, first-frame staging, audio backpressure, full video bridge, active tail drain, and producer fault waking a blocked peer.</para>
    /// </summary>
    [TestCase("open")]
    [TestCase("firstFrame")]
    [TestCase("audioBackpressure")]
    [TestCase("videoFull")]
    [TestCase("tailDrain")]
    [TestCase("producerFault")]
    public async Task CancelAndFaultAcrossStages_ReleaseAllResources(string stage)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        using var firstFrameEntered = new ManualResetEventSlim();
        using var holdFirstFrame = new ManualResetEventSlim();
        var output = new TestAudioOutput(clock)
        {
            BlockOpen = stage == "open",
            ZeroWritesRemaining = stage == "audioBackpressure" ? int.MaxValue : 0,
            FaultOnWrite = stage == "producerFault"
        };
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            options: new PlaybackCoreOptions { QueueCapacity = 2 },
            requestedAudioFormat: Mono8kS16,
            videoBridgeCapacity: 3,
            stageHook: (s, token) =>
            {
                if (stage == "firstFrame" && s == AvSessionStage.BeforeVideoStage)
                {
                    firstFrameEntered.Set();
                    holdFirstFrame.Wait(token);
                }
                else if (stage == "firstFrame" && s == AvSessionStage.BeforeAudioStage)
                {
                    holdFirstFrame.Wait(token);
                }
            });

        if (stage == "open")
        {
            Until(() => output.OpenEntered, "open", () => "waiting open");
            session.Cancel();
            await Assert.ThrowsAsync<MediaPlaybackOpenException>(async () => await session.OpeningAsync().WaitAsync(Guard));
        }
        else if (stage == "producerFault")
        {
            await session.OpeningAsync().WaitAsync(Guard);
            await Assert.ThrowsAsync<PlaybackFaultException>(async () => await session.Completion.WaitAsync(Guard));
            Assert.That(session.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(session.Statistics.Fault, Is.Not.Null);
            Assert.That(session.Tick().Kind, Is.EqualTo(PlaybackTickKind.Faulted));
        }
        else
        {
            await session.OpeningAsync().WaitAsync(Guard);
            if (stage == "firstFrame")
            {
                Assert.That(firstFrameEntered.Wait(Guard), Is.True);
                Assert.That(session.VideoCore, Is.Null);
            }
            else if (stage == "audioBackpressure")
            {
                Until(() => output.ZeroWriteHits > 0, "bp", () => "waiting bp");
            }
            else if (stage == "videoFull")
            {
                Until(() => session.VideoBridgeQueuedCount >= 3, "vfull", () => $"q={session.VideoBridgeQueuedCount}");
            }
            else if (stage == "tailDrain")
            {
                Until(() => session.AudioCoordinator is { AudioEnded: true }, "eof", () => "waiting audio eof");
                Until(() =>
                {
                    session.Tick();
                    return output.DrainEntered;
                }, "drain", () => "waiting active drain");
                Assert.That(output.DrainCompleted, Is.False);
            }
            session.Cancel();
            await Assert.ThrowsAsync<TaskCanceledException>(async () => await session.Completion.WaitAsync(Guard));
        }

        await session.DisposeAsync();
        Assert.That(session.VideoBridgeQueuedCount, Is.Zero);
        Assert.That(session.Statistics.OutstandingReferences, Is.Zero);
        if (stage != "open") Assert.That(output.Closes, Is.EqualTo(1));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>在途 Tick 正于 TryPumpStagedAudio/TryWrite 中阻塞时并发调用 DisposeAsync，验证等待在途 Tick 退出、不访问已释放块且终态为正常取消。</para>
    ///     <para>Concurrently calls DisposeAsync while an in-flight Tick is blocked inside TryPumpStagedAudio/TryWrite, verifying Tick drains cleanly without disposed access or fault.</para>
    /// </summary>
    [Test]
    public async Task InFlightTickDuringDispose_WaitsForTickExitWithoutFaultOrDisposedAccess()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var events = new ConcurrentQueue<string>();
        using var tickInTryWrite = new ManualResetEventSlim();
        using var releaseTryWrite = new ManualResetEventSlim();
        using var waitingTicksEntered = new ManualResetEventSlim();
        using var secondAudioBlocked = new ManualResetEventSlim();
        using var holdAudioAfterFirst = new ManualResetEventSlim();
        int audioCount = 0;
        int stagedDisposed = 0;
        int tickThreadId = 0;
        var output = new TestAudioOutput(clock) { ZeroWritesRemaining = int.MaxValue };
        output.OnTryWrite = (_, _) =>
        {
            if (Environment.CurrentManagedThreadId != Volatile.Read(ref tickThreadId)) return;
            events.Enqueue("TickEnteredTryWrite");
            tickInTryWrite.Set();
            releaseTryWrite.Wait(Guard);
            events.Enqueue("TickExitingTryWrite");
        };

        var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(), new RecordingEngine(60), () => output, clock, requestedAudioFormat: Mono8kS16,
            stageHook: (stage, token) =>
            {
                if (stage == AvSessionStage.BeforeVideoStage)
                {
                    // 等第 2 块音频到达并停在可取消屏障，确保第 1 块已完成暂存再由视频线程提交启动。
                    secondAudioBlocked.Wait(token);
                }
                else if (stage == AvSessionStage.BeforeAudioStage && Interlocked.Increment(ref audioCount) >= 2)
                {
                    secondAudioBlocked.Set();
                    holdAudioAfterFirst.Wait(token);
                }
                else if (stage == AvSessionStage.WaitingInFlightTicks)
                {
                    events.Enqueue("WaitingInFlightTicks");
                    waitingTicksEntered.Set();
                }
                else if (stage == AvSessionStage.StagedDisposed)
                {
                    Interlocked.Exchange(ref stagedDisposed, 1);
                    events.Enqueue("StagedDisposed");
                }
            });
        await session.OpeningAsync().WaitAsync(Guard);
        Assert.That(secondAudioBlocked.Wait(Guard), Is.True);
        Until(() => session.AudioCoordinator is not null && output.ZeroWriteHits > 0, "staged-ready", () => "waiting staged audio");

        Task tickTask = Task.Run(() =>
        {
            Volatile.Write(ref tickThreadId, Environment.CurrentManagedThreadId);
            session.Tick();
        });
        Assert.That(tickInTryWrite.Wait(Guard), Is.True);

        Task disposeTask = session.DisposeAsync().AsTask();
        // 确定性等待解复用线程退出并进入在途 Tick 等待屏障，断言放行前暂存尚未清理且设备未关闭。
        Assert.That(waitingTicksEntered.Wait(Guard), Is.True);
        Assert.That(disposeTask.IsCompleted, Is.False);
        Assert.That(Volatile.Read(ref stagedDisposed), Is.Zero);
        Assert.That(output.Closes, Is.Zero);

        releaseTryWrite.Set();
        await tickTask.WaitAsync(Guard);
        await disposeTask.WaitAsync(Guard);

        Assert.That(Volatile.Read(ref stagedDisposed), Is.EqualTo(1));
        Assert.That(events.ToArray(), Is.EqualTo(new[] { "TickEnteredTryWrite", "WaitingInFlightTicks", "TickExitingTryWrite", "StagedDisposed" }));
        Assert.That(session.State, Is.EqualTo(PlaybackState.Canceled));
        Assert.That(session.Statistics.Fault, Is.Null);
        Assert.That(session.Statistics.CleanupFault, Is.Null);
        Assert.That(output.Closes, Is.EqualTo(1));
        Assert.That(session.VideoBridgeQueuedCount, Is.Zero);
        Assert.That(session.Statistics.OutstandingReferences, Is.Zero);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>在音频 EOF 暂存排空首次返回零写入准备等待时由视频线程注入故障，验证无需外部取消即可经内部链接令牌结束并传播故障。</para>
    ///     <para>Injects a video fault right after audio EOF staged draining hits its first zero write, verifying self-termination via the internal linked token without external cancel.</para>
    /// </summary>
    [Test]
    public async Task VideoFaultDuringAudioEofBackpressure_TerminatesWithoutExternalCancel()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string shortPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mkv");
        try
        {
            M8MediaSamples.Run(["-i", M8MediaSamples.S02Video(), "-f", "lavfi", "-i", "sine=sample_rate=8000:duration=0.1", "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "pcm_s16le", shortPath]);
            var clock = new ManualPlaybackClock();
            var output = new TestAudioOutput(clock) { ZeroWritesRemaining = int.MaxValue };
            int inAudioEof = 0;
            using var eofZeroWriteHit = new ManualResetEventSlim();
            output.OnTryWrite = (_, _) =>
            {
                if (Volatile.Read(ref inAudioEof) != 0) eofZeroWriteHit.Set();
            };

            int videoCount = 0;
            await using var session = AvPlaybackSession.Create(
                shortPath, new RecordingEngine(60), () => output, clock, requestedAudioFormat: Mono8kS16,
                stageHook: (stage, token) =>
                {
                    if (stage == AvSessionStage.BeforeAudioEof)
                    {
                        Volatile.Write(ref inAudioEof, 1);
                    }
                    else if (stage == AvSessionStage.BeforeVideoStage && Interlocked.Increment(ref videoCount) == 2)
                    {
                        // 仅在音频 EOF 排空首次触发零写入背压后才注入视频故障，绝不调用 session.Cancel()。
                        eofZeroWriteHit.Wait(token);
                        throw new IOException("Injected video decode fault.");
                    }
                });

            await session.OpeningAsync().WaitAsync(Guard);
            PlaybackFaultException? ex = await Assert.ThrowsAsync<PlaybackFaultException>(async () => await session.Completion.WaitAsync(Guard));
            Assert.That(ex!.Message, Does.Contain("Injected video decode fault."));
            Assert.That(session.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(session.Statistics.Fault, Is.Not.Null);
            await session.DisposeAsync();
            Assert.That(output.Closes, Is.EqualTo(1));
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        finally
        {
            File.Delete(shortPath);
        }
    }

    /// <summary>
    ///     <para>固定由视频线程完成启动提交并在移交后抛出异常，验证暂存帧未被 ConsumeVideo 二次释放且故障正确报告。</para>
    ///     <para>Forces the video thread to commit startup and throws post-transfer, verifying the staged frame is not double-disposed and the fault is reported.</para>
    /// </summary>
    [Test]
    public async Task PostTransferStartupFailure_DisposesFrameOnceAndReportsFault()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var output = new TestAudioOutput(clock);
        using var audioStaged = new ManualResetEventSlim();
        using var holdSecondAudio = new ManualResetEventSlim();
        int audioCount = 0;
        int videoThreadId = 0;
        int commitThreadId = 0;
        int committedFrames = 0;
        AvPlaybackSession? session = null;

        session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(), new RecordingEngine(60), () => output, clock, requestedAudioFormat: Mono8kS16,
            stageHook: (stage, token) =>
            {
                if (stage == AvSessionStage.BeforeAudioStage)
                {
                    if (Interlocked.Increment(ref audioCount) == 1) return;
                    audioStaged.Set();
                    holdSecondAudio.Wait(token);
                }
                else if (stage == AvSessionStage.BeforeVideoStage)
                {
                    // 等待首块音频已入暂存，确保由视频线程触发启动提交。
                    audioStaged.Wait(token);
                    Volatile.Write(ref videoThreadId, Environment.CurrentManagedThreadId);
                }
                else if (stage == AvSessionStage.StartupCommitted)
                {
                    commitThreadId = Environment.CurrentManagedThreadId;
                    committedFrames = session!.CommittedStagedVideoFrames;
                    throw new InvalidOperationException("Post-transfer startup failure.");
                }
            });

        await using (session)
        {
            await session.OpeningAsync().WaitAsync(Guard);
            PlaybackFaultException? ex = await Assert.ThrowsAsync<PlaybackFaultException>(async () => await session.Completion.WaitAsync(Guard));
            Assert.That(ex!.Message, Does.Contain("Post-transfer startup failure."));
            Assert.That(commitThreadId, Is.EqualTo(videoThreadId));
            Assert.That(committedFrames, Is.EqualTo(1));
            Assert.That(session.State, Is.EqualTo(PlaybackState.Faulted));
            Assert.That(session.Statistics.Fault, Is.Not.Null);
        }

        Assert.That(session.VideoBridgeQueuedCount, Is.Zero);
        Assert.That(session.Statistics.OutstandingReferences, Is.Zero);
        Assert.That(output.Closes, Is.EqualTo(1));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>设备 OpenAsync 自身抛出异常且内部关闭超时后，再次调用 DisposeAsync 可成功重试关闭。</para>
    ///     <para>When OpenAsync throws and the initial close times out, a subsequent DisposeAsync retries closing and succeeds.</para>
    /// </summary>
    [Test]
    public async Task OpenAsyncThrowsAndCloseTimesOut_RetriesCloseOnNextDispose()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var output = new TestAudioOutput(clock) { FaultOnOpen = true, CloseTimeoutsRemaining = 2 };
        var session = AvPlaybackSession.Create(M8MediaSamples.S02AudioVideo(), new RecordingEngine(60), () => output, clock);

        await Assert.ThrowsAsync<MediaPlaybackOpenException>(async () => await session.OpeningAsync().WaitAsync(Guard));
        Assert.That(output.Opens, Is.Zero);
        Assert.That(output.CloseAttempts, Is.EqualTo(1));
        Assert.That(output.Closes, Is.Zero);
        Assert.That(session.Statistics.CleanupFault, Is.Not.Null);

        await Assert.ThrowsAsync<TimeoutException>(async () => await session.DisposeAsync());
        Assert.That(output.CloseAttempts, Is.EqualTo(2));
        Assert.That(output.Closes, Is.Zero);

        await session.DisposeAsync();
        Assert.That(output.CloseAttempts, Is.EqualTo(3));
        Assert.That(output.Closes, Is.EqualTo(1));

        await session.DisposeAsync();
        Assert.That(output.CloseAttempts, Is.EqualTo(3));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>打开失败路径发生关闭超时时保留设备所有权与清理故障，再次调用 DisposeAsync 成功重试关闭。</para>
    ///     <para>Close timeout during open failure retains output ownership and cleanup fault, succeeding on a subsequent DisposeAsync retry.</para>
    /// </summary>
    [Test]
    public async Task CloseTimeoutDuringOpen_RetainsOwnershipAndRetriesOnNextDispose()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string badAudioPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mkv");
        try
        {
            byte[] patched = File.ReadAllBytes(M8MediaSamples.S02AudioVideo());
            "A_UNSUPPORTED"u8.CopyTo(patched.AsSpan(patched.AsSpan().IndexOf("A_PCM/INT/LIT"u8)));
            File.WriteAllBytes(badAudioPath, patched);

            var clock = new ManualPlaybackClock();
            var output = new TestAudioOutput(clock) { CloseTimeoutsRemaining = 2 };
            var session = AvPlaybackSession.Create(badAudioPath, new RecordingEngine(60), () => output, clock);
            await Assert.ThrowsAsync<MediaPlaybackOpenException>(async () => await session.OpeningAsync().WaitAsync(Guard));
            Assert.That(session.Statistics.CleanupFault, Is.Not.Null);
            Assert.That(output.Closes, Is.Zero);

            await Assert.ThrowsAsync<TimeoutException>(async () => await session.DisposeAsync());
            Assert.That(output.CloseAttempts, Is.EqualTo(2));
            Assert.That(output.Closes, Is.Zero);

            await session.DisposeAsync();
            Assert.That(output.CloseAttempts, Is.EqualTo(3));
            Assert.That(output.Closes, Is.EqualTo(1));

            await session.DisposeAsync();
            Assert.That(output.CloseAttempts, Is.EqualTo(3));
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        finally
        {
            File.Delete(badAudioPath);
        }
    }

    /// <summary>
    ///     <para>正常播放期间关闭超时时协调器与会话保留设备所有权，再次调用 DisposeAsync 成功重试关闭。</para>
    ///     <para>Close timeout during active playback retains ownership in coordinator and session, succeeding on a subsequent DisposeAsync retry.</para>
    /// </summary>
    [Test]
    public async Task CloseTimeoutDuringPlayback_RetainsOwnershipAndRetriesOnNextDispose()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var output = new TestAudioOutput(clock) { CloseTimeoutsRemaining = 1 };
        var session = AvPlaybackSession.Create(M8MediaSamples.S02AudioVideo(), new RecordingEngine(60), () => output, clock, requestedAudioFormat: Mono8kS16);
        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        session.Tick();

        await Assert.ThrowsAsync<TimeoutException>(async () => await session.DisposeAsync());
        Assert.That(output.CloseAttempts, Is.EqualTo(1));
        Assert.That(output.Closes, Is.Zero);
        Assert.That(session.Statistics.CleanupFault, Is.Not.Null);

        await session.DisposeAsync();
        Assert.That(output.CloseAttempts, Is.EqualTo(2));
        Assert.That(output.Closes, Is.EqualTo(1));

        await session.DisposeAsync();
        Assert.That(output.CloseAttempts, Is.EqualTo(2));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>满包队列背压等待期间主动暂停超过停滞阈值（100 ms 超时、暂停 300 ms）后再恢复，不误报解复用停滞并正常完成。</para>
    ///     <para>Pausing longer than the stall timeout (100 ms timeout, 300 ms pause) while the packet queue is full under backpressure does not false-fault and completes normally on resume.</para>
    /// </summary>
    [Test]
    public async Task PausedWhilePacketQueueFull_BeyondStallTimeout_DoesNotFaultAndCompletesNormally()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var output = new TestAudioOutput(clock) { ZeroWritesRemaining = int.MaxValue };
        var limits = new PacketLimits(Packets: 1, Bytes: 256 * 1024, Milliseconds: 2000, TimeoutMs: 150);
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Mono8kS16,
            packetLimits: limits,
            videoBridgeCapacity: 1);
        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");

        // 等待生产者确定进入满包队列 Put() 等待空间分支后再暂停超过 2 倍停滞阈值
        Until(() => session.IsProducerWaitingForSpace, "packet-queue-full", () => "waiting producer blocked in full packet queue");
        session.SetPaused(true);
        await Task.Delay(350);
        Assert.That(session.State, Is.Not.EqualTo(PlaybackState.Faulted));

        Volatile.Write(ref output.ZeroWritesRemaining, 0);
        session.SetPaused(false);
        await DriveToEndAsync(session, output, clock, 5000);
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(session.Statistics.Fault, Is.Null);
        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>EOF 排空等待期间通过确定性屏障暂停超过停滞阈值（100 ms 超时、暂停 300 ms）后再恢复，不误报排空停滞并正常完成。</para>
    ///     <para>Pausing longer than the stall timeout (100 ms timeout, 300 ms pause) during EOF worker drain via a deterministic barrier does not false-fault and completes normally on resume.</para>
    /// </summary>
    [Test]
    public async Task PausedDuringEofDrain_BeyondStallTimeout_DoesNotFaultAndCompletesNormally()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var output = new TestAudioOutput(clock);
        using var enteredEof = new ManualResetEventSlim();
        using var releaseEof = new ManualResetEventSlim();
        var limits = new PacketLimits(Packets: 256, Bytes: 16 * 1024 * 1024, Milliseconds: 2000, TimeoutMs: 100);
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Mono8kS16,
            packetLimits: limits,
            stageHook: (stage, token) =>
            {
                if (stage == AvSessionStage.BeforeAudioEof)
                {
                    enteredEof.Set();
                    releaseEof.Wait(token);
                }
            });
        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        Assert.That(enteredEof.Wait(Guard), Is.True, "Audio worker did not reach EOF drain barrier.");

        // 在 EOF 排空等待期间暂停超过 3 倍停滞阈值，验证 IdleMs 冻结且恢复后不误报停滞
        session.SetPaused(true);
        await Task.Delay(300);
        Assert.That(session.State, Is.Not.EqualTo(PlaybackState.Faulted));
        session.SetPaused(false);
        releaseEof.Set();

        await DriveToEndAsync(session, output, clock, 5000);
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(session.Statistics.Fault, Is.Null);
        Assert.That(session.AudioSource, Is.Not.Null);
        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>连续 20 轮打开并取消会话，验证无句柄、帧引用或原生对象泄漏。</para>
    ///     <para>Opens and cancels 20 sessions in a row and verifies zero handle, frame or native leaks.</para>
    /// </summary>
    [Test]
    public async Task OpenAndCancelTwentyRounds_ZeroLeaks()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        int totalOpens = 0;
        int totalCloses = 0;
        string path = M8MediaSamples.S02AudioVideo();
        for (int i = 0; i < 20; i++)
        {
            var clock = new ManualPlaybackClock();
            var output = new TestAudioOutput(clock);
            await using (var session = AvPlaybackSession.Create(path, new RecordingEngine(60), () => output, clock, requestedAudioFormat: Mono8kS16))
            {
                await session.OpeningAsync().WaitAsync(Guard);
                session.Tick();
                session.Cancel();
            }
            totalOpens += output.Opens;
            totalCloses += output.Closes;
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        Assert.That(totalOpens, Is.EqualTo(20));
        Assert.That(totalCloses, Is.EqualTo(20));
    }
}
