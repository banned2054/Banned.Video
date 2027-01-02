using Banned.Video.FFmpeg.Services;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M9.Windows;
using System.Runtime.InteropServices;
using static Banned.Video.Tests.AvPlaybackSessionTests;
using static Banned.Video.Tests.PlaybackTestWait;

namespace Banned.Video.Tests;

/// <summary>
///     <para>全托管离线验证双轨会话接入 WasapiRouteController 的自动恢复、多次切换、格式变化与超 2 s 重放窗报错。</para>
///     <para>Managed offline integration tests for AvPlaybackSession + WasapiAudioOutput + WasapiRouteSessionHost covering automatic recovery, multi-switch, format changes and replay-window overflow.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
internal sealed class AvPlaybackRouteRecoveryTests
{
    private const int DeviceInvalidatedHResult = unchecked((int)0x88890004);
    private static readonly AudioFormat Format48kStereoF32 = new(48000, 2, AudioSampleFormat.Float32);
    private static readonly AudioFormat Format48kStereoS16 = new(48000, 2, AudioSampleFormat.Int16);
    private static readonly AudioFormat Format44kStereoF32 = new(44100, 2, AudioSampleFormat.Float32);

    /// <summary>
    ///     <para>用例 1：播放中首代端点触发 0x88890004 失效，自动恢复至代次 2 并自然播完且零原生泄漏。</para>
    ///     <para>Case 1: Gen 1 endpoint fails with 0x88890004 mid-playback, automatically recovers to Gen 2, plays to Ended with zero leaks.</para>
    /// </summary>
    [Test]
    public async Task DeviceInvalidatedMidPlayback_RecoversToGeneration2AndPlaysToEnd()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            int seq = Interlocked.Increment(ref openSeq);
            var ep = new RouteTestEndpoint(Format48kStereoF32, clock, failAfterSubmits: seq == 1 ? 3 : -1);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost();
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        int presented = await DriveWithRouteEndpointsAsync(session, endpoints, clock, maxSteps: 800);

        Assert.That(presented, Is.EqualTo(50));
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(session.Statistics.Fault, Is.Null);
        WasapiRouteDiagnostics routeDiag = routeHost.GetDiagnostics();
        Assert.That(routeDiag.RecoveryCount, Is.EqualTo(1));
        Assert.That(routeDiag.LastReason, Is.EqualTo(AudioRouteReason.SpecificDeviceInvalidated));
        Assert.That(routeDiag.LastHResult, Is.EqualTo(DeviceInvalidatedHResult));
        Assert.That(routeDiag.ActiveGeneration, Is.EqualTo(2));

        await session.DisposeAsync();
        WasapiOutputDiagnostics outDiag = output.GetDiagnostics();
        Assert.That(outDiag.OpenCount, Is.EqualTo(2));
        Assert.That(outDiag.CloseCount, Is.EqualTo(2));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 2：连续两次设备切换（Gen 1 → 2 → 3）无丢帧无死锁自然播完。</para>
    ///     <para>Case 2: Two consecutive endpoint switches (Gen 1 -> 2 -> 3) complete naturally without deadlock or leaks.</para>
    /// </summary>
    [Test]
    public async Task ConsecutiveRouteSwitches_Gen1To2To3_CompletesNaturally()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            int seq = Interlocked.Increment(ref openSeq);
            var ep = new RouteTestEndpoint(Format48kStereoF32, clock, failAfterSubmits: seq <= 2 ? 2 : -1);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost();
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        int presented = await DriveWithRouteEndpointsAsync(session, endpoints, clock, maxSteps: 1000);

        Assert.That(presented, Is.EqualTo(50));
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));
        WasapiRouteDiagnostics routeDiag = routeHost.GetDiagnostics();
        Assert.That(routeDiag.RecoveryCount, Is.EqualTo(2));
        Assert.That(routeDiag.ActiveGeneration, Is.EqualTo(3));

        await session.DisposeAsync();
        Assert.That(output.GetDiagnostics().OpenCount, Is.EqualTo(3));
        Assert.That(output.GetDiagnostics().CloseCount, Is.EqualTo(3));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 3a：同采样率格式变化（48k Stereo Int16 → 48k Stereo Float32）在线转换并更新 NegotiatedAudioFormat 播完。</para>
    ///     <para>Case 3a: Same-sample-rate format change (48k Stereo Int16 -> 48k Stereo Float32) converts online, updates NegotiatedAudioFormat and plays to Ended.</para>
    /// </summary>
    [Test]
    public async Task SameSampleRateFormatChange_ConvertsOnlineAndUpdatesNegotiatedFormat()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            int seq = Interlocked.Increment(ref openSeq);
            AudioFormat fmt = seq == 1 ? Format48kStereoS16 : Format48kStereoF32;
            var ep = new RouteTestEndpoint(fmt, clock, failAfterSubmits: seq == 1 ? 3 : -1);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost();
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoS16,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Assert.That(session.NegotiatedAudioFormat, Is.EqualTo(Format48kStereoS16));
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        int presented = await DriveWithRouteEndpointsAsync(session, endpoints, clock, maxSteps: 800);

        Assert.That(presented, Is.EqualTo(50));
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(session.NegotiatedAudioFormat, Is.EqualTo(Format48kStereoF32));
        Assert.That(routeHost.GetDiagnostics().RecoveryCount, Is.EqualTo(1));

        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 3b：跨采样率格式变化（48k → 44.1k）立即关闭新设备、不重试、会话 Faulted 且原因为 FormatUnavailable。</para>
    ///     <para>Case 3b: Cross-sample-rate format change (48k -> 44.1k) closes the reopened device immediately without retry and faults with FormatUnavailable.</para>
    /// </summary>
    [Test]
    public async Task CrossSampleRateFormatChange_ClosesNewDeviceAndFaultsFormatUnavailable()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            int seq = Interlocked.Increment(ref openSeq);
            AudioFormat fmt = seq == 1 ? Format48kStereoF32 : Format44kStereoF32;
            var ep = new RouteTestEndpoint(fmt, clock, failAfterSubmits: seq == 1 ? 3 : -1);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost(maxRetries: 3);
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        await DriveWithRouteEndpointsAsync(session, endpoints, clock, maxSteps: 400, expectFault: true);

        Assert.That(session.State, Is.EqualTo(PlaybackState.Faulted));
        WasapiRouteDiagnostics routeDiag = routeHost.GetDiagnostics();
        Assert.That(routeDiag.LastReason, Is.EqualTo(AudioRouteReason.FormatUnavailable));
        Assert.That(routeDiag.LastAttempts, Is.EqualTo(1));
        Assert.That(routeDiag.FailureCount, Is.EqualTo(1));

        await session.DisposeAsync();
        WasapiOutputDiagnostics outDiag = output.GetDiagnostics();
        Assert.That(outDiag.OpenCount, Is.EqualTo(2));
        Assert.That(outDiag.CloseCount, Is.EqualTo(2));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 4：未播缓冲超过 2 s 重放窗口后设备失效，验证零重开尝试、会话 Faulted、诊断含 replay window exceeded 且旧设备关闭零泄漏。</para>
    ///     <para>Case 4: Invalidation after > 2 s of unplayed PCM buffered fails with zero reopen attempts, Faulted state, replay window exceeded detail and clean old-device close.</para>
    /// </summary>
    [Test]
    public async Task ReplayWindowExceeded_FaultsWithZeroAttemptsAndClosesOldDevice()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = CreateAvSample(seconds: 4, audioMinusVideoMs: 0, containerShiftMs: 0, negativeAudio: false);
        try
        {
            var clock = new ManualPlaybackClock();
            // 10 ms 周期持续吸收软件环缓冲（无欠载）且播放头停在 0，写入 > 2 s 未播 PCM 后触发失效
            var endpoint = new RouteTestEndpoint(Format48kStereoF32, clock, failAfterSubmits: -1, frameCapacity: 480, holdHeadAtZero: true);
            var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => endpoint);
            var routeHost = new WasapiRouteSessionHost(maxRetries: 3);
            await using var session = AvPlaybackSession.Create(
                path,
                new RecordingEngine(32),
                () => output,
                clock,
                requestedAudioFormat: Format48kStereoF32,
                routeHandler: routeHost);

            await session.OpeningAsync().WaitAsync(Guard);
            Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");

            // 推进节拍启动音频并等待写入超过 2 s（96,000 帧）未播内容，同时保持播放头停在 0
            for (int i = 0; i < 400 && session.AudioCoordinator!.WrittenFrames <= 48000 * 2 + 4800; i++)
            {
                session.Tick();
                endpoint.Wake();
                await Task.Delay(5);
            }
            Assert.That(session.AudioCoordinator!.WrittenFrames - session.AudioCoordinator.ConfirmedFrames,
                Is.GreaterThan(session.AudioCoordinator.ReplayWindowFrames));

            // 注入设备失效通知，超窗应零次重开尝试并立即报错
            routeHost.NotifyRouteChanged(AudioRouteReason.SpecificDeviceInvalidated, DeviceInvalidatedHResult);
            await Assert.ThrowsAsync<PlaybackFaultException>(async () => await session.Completion.WaitAsync(Guard));

            Assert.That(session.State, Is.EqualTo(PlaybackState.Faulted));
            WasapiRouteDiagnostics routeDiag = routeHost.GetDiagnostics();
            Assert.That(routeDiag.LastAttempts, Is.EqualTo(0));
            Assert.That(routeDiag.FailureDetail, Does.Contain("replay window exceeded").IgnoreCase);

            await session.DisposeAsync();
            WasapiOutputDiagnostics outDiag = output.GetDiagnostics();
            Assert.That(outDiag.OpenCount, Is.EqualTo(1));
            Assert.That(outDiag.CloseCount, Is.EqualTo(1));
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    ///     <para>用例 5a：恢复阻塞在二代 OpenAsync 屏障期间调用 StopRouteRecoveryAsync 与 DisposeAsync，不死锁、回收半开设备且终态为 Canceled 非 Faulted。</para>
    ///     <para>Case 5a: Stopping and disposing while recovery is blocked inside Gen 2 OpenAsync cancels cleanly without deadlock, closes half-open device and ends Canceled.</para>
    /// </summary>
    [Test]
    public async Task StopAndDisposeDuringBlockedReopen_CancelsCleanlyWithoutDeadlockOrFault()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        using var gen2OpenEntered = new ManualResetEventSlim(false);
        using var releaseGen2Open = new ManualResetEventSlim(false);
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            int seq = Interlocked.Increment(ref openSeq);
            var ep = new RouteTestEndpoint(
                Format48kStereoF32, clock, failAfterSubmits: seq == 1 ? 2 : -1,
                onOpenEntered: seq == 2 ? gen2OpenEntered : null,
                openGate: seq == 2 ? releaseGen2Open : null);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost();
        var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        for (int i = 0; i < 100 && !gen2OpenEntered.IsSet; i++)
        {
            session.Tick();
            clock.Advance(10 * Ms);
            for (int j = 0; j < endpoints.Count; j++) endpoints[j].AdvanceMs(10);
            await Task.Delay(5);
        }
        Assert.That(gen2OpenEntered.IsSet, Is.True, "Gen 2 OpenAsync did not reach barrier.");

        // 并发停止路由恢复并放行二代打开，验证停止前确实阻塞在重开屏障上、半开设备被立即关闭且终态为 Canceled 而非 Faulted
        Task stopRouteTask = session.StopRouteRecoveryAsync().AsTask();
        Assert.That(stopRouteTask.IsCompleted, Is.False);
        releaseGen2Open.Set();
        await stopRouteTask.WaitAsync(Guard);
        await session.DisposeAsync().AsTask().WaitAsync(Guard);

        Assert.That(session.State, Is.EqualTo(PlaybackState.Canceled));
        WasapiOutputDiagnostics outDiag = output.GetDiagnostics();
        Assert.That(outDiag.CloseCount, Is.EqualTo(outDiag.OpenCount));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 5b：停止路由恢复后再注入失效/路由事件，绝不重开新代且资源归零。</para>
    ///     <para>Case 5b: Injecting route or invalidation events after StopRouteRecoveryAsync never reopens a new generation.</para>
    /// </summary>
    [Test]
    public async Task RouteEventAfterStop_DoesNotReopenNewGeneration()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var endpoint = new RouteTestEndpoint(Format48kStereoF32, clock, failAfterSubmits: -1);
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => endpoint);
        var routeHost = new WasapiRouteSessionHost();
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        await session.StopRouteRecoveryAsync().AsTask().WaitAsync(Guard);

        Assert.That(routeHost.NotifyRouteChanged(AudioRouteReason.SpecificDeviceInvalidated, DeviceInvalidatedHResult), Is.False);
        await session.DisposeAsync();
        WasapiOutputDiagnostics outDiag = output.GetDiagnostics();
        Assert.That(outDiag.OpenCount, Is.EqualTo(1));
        Assert.That(outDiag.CloseCount, Is.EqualTo(1));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 6a：路由恢复耗时超过包队列停滞阈值（250 ms 超时、恢复阻塞 450 ms）时冻结解复用停滞计时并正常播完。</para>
    ///     <para>Case 6a: Route recovery lasting longer than the packet-queue stall timeout (250 ms timeout, 450 ms blocked recovery) freezes stall timers and completes normally.</para>
    /// </summary>
    [Test]
    public async Task RecoveryBeyondPacketStallTimeout_FreezesPacketQueueAndCompletesNormally()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        using var gen2OpenEntered = new ManualResetEventSlim(false);
        using var releaseGen2Open = new ManualResetEventSlim(false);
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            int seq = Interlocked.Increment(ref openSeq);
            var ep = new RouteTestEndpoint(
                Format48kStereoF32, clock, failAfterSubmits: seq == 1 ? 2 : -1,
                onOpenEntered: seq == 2 ? gen2OpenEntered : null,
                openGate: seq == 2 ? releaseGen2Open : null);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost();
        var limits = new PacketLimits(Packets: 2, Bytes: 256 * 1024, Milliseconds: 2000, TimeoutMs: 250);
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            packetLimits: limits,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        int presented = 0;
        for (int i = 0; i < 100 && !gen2OpenEntered.IsSet; i++)
        {
            PlaybackTickResult t = session.Tick();
            if (t.Kind == PlaybackTickKind.FrameSubmitted && session.NotifyPresented(session.SessionId, t.FrameIndex))
                presented++;
            clock.Advance(20 * Ms);
            for (int j = 0; j < endpoints.Count; j++) endpoints[j].AdvanceMs(20);
            await Task.Delay(1);
        }
        Assert.That(gen2OpenEntered.IsSet, Is.True);

        // 等待解复用生产端进入满包队列等待空间分支，再保持超过包队列停滞超时（450 ms > 250 ms），验证停滞计时已冻结
        Until(() => session.IsProducerWaitingForSpace, "route-stall-wait", () => "waiting producer full packet queue");
        await Task.Delay(450);
        Assert.That(session.State, Is.Not.EqualTo(PlaybackState.Faulted));
        releaseGen2Open.Set();

        presented += await DriveWithRouteEndpointsAsync(session, endpoints, clock, maxSteps: 900, stepMs: 20);
        Assert.That(presented, Is.EqualTo(50));
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(routeHost.GetDiagnostics().RecoveryCount, Is.EqualTo(1));

        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 6b：用户暂停期间发生路由切换并恢复至代次 2，恢复后保持暂停不误续播，用户解除暂停后再自然播完。</para>
    ///     <para>Case 6b: Route recovery during user pause keeps playback paused after Gen 2 opens, then finishes once the user resumes.</para>
    /// </summary>
    [Test]
    public async Task UserPausedBeforeRouteRecovery_RemainsPausedAfterRecovery()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            Interlocked.Increment(ref openSeq);
            var ep = new RouteTestEndpoint(Format48kStereoF32, clock, failAfterSubmits: -1);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost();
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        // 先跑几拍建立可信快照，再进入用户暂停
        for (int i = 0; i < 15; i++)
        {
            PlaybackTickResult t = session.Tick();
            if (t.Kind == PlaybackTickKind.FrameSubmitted) session.NotifyPresented(session.SessionId, t.FrameIndex);
            clock.Advance(10 * Ms);
            endpoints[0].AdvanceMs(10);
            await Task.Delay(2);
        }
        session.SetPaused(true);

        Assert.That(routeHost.NotifyRouteChanged(AudioRouteReason.DefaultDeviceChanged), Is.True);
        Until(() => routeHost.GetDiagnostics().RecoveryCount == 1, "recover-paused", () => "waiting recovery while paused");

        // 恢复后推进数拍，二代端点在用户解除暂停前不得启动
        for (int i = 0; i < 10; i++)
        {
            session.Tick();
            await Task.Delay(5);
        }
        Assert.That(endpoints.Count, Is.EqualTo(2));
        Assert.That(endpoints[1].StartCalls, Is.EqualTo(0));

        session.SetPaused(false);
        await DriveWithRouteEndpointsAsync(session, endpoints, clock, maxSteps: 900);
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));

        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 6c：路由恢复期间收到音频正常 EOF，不丢失 EOF 信号且恢复后自然播完。</para>
    ///     <para>Case 6c: Audio EOF arriving while route recovery is in progress is preserved and completes naturally after recovery.</para>
    /// </summary>
    [Test]
    public async Task AudioEofArrivingDuringRouteRecovery_NotLostAndEndsNormally()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        using var gen2OpenEntered = new ManualResetEventSlim(false);
        using var releaseGen2Open = new ManualResetEventSlim(false);
        using var audioEofReached = new ManualResetEventSlim(false);
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            int seq = Interlocked.Increment(ref openSeq);
            var ep = new RouteTestEndpoint(
                Format48kStereoF32, clock, failAfterSubmits: -1,
                onOpenEntered: seq == 2 ? gen2OpenEntered : null,
                openGate: seq == 2 ? releaseGen2Open : null);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost();
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            stageHook: (stage, _) =>
            {
                if (stage != AvSessionStage.BeforeAudioEof) return;
                // 在 OnAudioEof 执行前触发路由恢复并等待进入二代打开屏障，确保 OnAudioEof 在恢复阻塞期内到达
                Assert.That(routeHost.NotifyRouteChanged(AudioRouteReason.DefaultDeviceChanged), Is.True);
                Assert.That(gen2OpenEntered.Wait(Guard), Is.True);
                audioEofReached.Set();
            },
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        for (int i = 0; i < 600 && !audioEofReached.IsSet; i++)
        {
            PlaybackTickResult t = session.Tick();
            if (t.Kind == PlaybackTickKind.FrameSubmitted) session.NotifyPresented(session.SessionId, t.FrameIndex);
            clock.Advance(20 * Ms);
            for (int j = 0; j < endpoints.Count; j++) endpoints[j].AdvanceMs(20);
            await Task.Delay(1);
        }
        Assert.That(audioEofReached.IsSet, Is.True);
        // 留出时间让 OnAudioEof 在恢复阻塞期内重试 TryFinishAudio，验证不丢失且未提前耗尽
        await Task.Delay(30);
        Assert.That(routeHost.GetDiagnostics().IsBlocked, Is.True);
        Assert.That(session.AudioCoordinator!.AudioDrained, Is.False);

        releaseGen2Open.Set();
        Until(() => routeHost.GetDiagnostics().RecoveryCount == 1, "eof-recover", () => "waiting recovery");

        await DriveWithRouteEndpointsAsync(session, endpoints, clock, maxSteps: 900);
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));

        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>用例 6d：恢复至代次 2 并正常运行后调用 GracefulStopAudioAsync，实际作用于代次 2 并返回 Applied。</para>
    ///     <para>Case 6d: GracefulStopAudioAsync after recovering to Gen 2 targets active generation 2 and returns Applied.</para>
    /// </summary>
    [Test]
    public async Task GracefulFadeOutAfterRecoveryToGen2_AppliesOnActiveGeneration2()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        int openSeq = 0;
        var endpoints = new List<RouteTestEndpoint>();
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () =>
        {
            int seq = Interlocked.Increment(ref openSeq);
            var ep = new RouteTestEndpoint(Format48kStereoF32, clock, failAfterSubmits: seq == 1 ? 2 : -1);
            endpoints.Add(ep);
            return ep;
        });
        var routeHost = new WasapiRouteSessionHost();
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(),
            new RecordingEngine(60),
            () => output,
            clock,
            requestedAudioFormat: Format48kStereoF32,
            routeHandler: routeHost);

        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.AudioCoordinator is not null, "coord", () => "waiting coordinator");
        // 推进至恢复到代次 2 且二代已启动运行
        for (int i = 0; i < 300 && (routeHost.GetDiagnostics().RecoveryCount < 1 || endpoints.Count < 2 || endpoints[1].StartCalls == 0); i++)
        {
            PlaybackTickResult t = session.Tick();
            if (t.Kind == PlaybackTickKind.FrameSubmitted) session.NotifyPresented(session.SessionId, t.FrameIndex);
            clock.Advance(10 * Ms);
            for (int j = 0; j < endpoints.Count; j++) endpoints[j].AdvanceMs(10);
            await Task.Delay(2);
        }
        Assert.That(routeHost.GetDiagnostics().ActiveGeneration, Is.EqualTo(2));
        Assert.That(endpoints[1].StartCalls, Is.GreaterThanOrEqualTo(1));

        // 停止路由恢复后执行优雅淡出，同时推进二代播放头以确认越过淡出尾帧
        await session.StopRouteRecoveryAsync().AsTask().WaitAsync(Guard);
        endpoints[1].AutoAdvanceOnPosition = true;
        AudioGracefulStopOutcome outcome = await session.GracefulStopAudioAsync(timeoutMs: 1000);
        Assert.That(outcome, Is.EqualTo(AudioGracefulStopOutcome.Applied));
        Assert.That(output.GetDiagnostics().Generation, Is.EqualTo(2));

        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>驱动双轨会话与模拟路由端点推进播放直至结束或故障，返回已确认呈现的视频帧数。</para>
    ///     <para>Drives a dual-track session with simulated route endpoints until completion or fault, returning confirmed presented frames.</para>
    /// </summary>
    private static async Task<int> DriveWithRouteEndpointsAsync(
        AvPlaybackSession session, List<RouteTestEndpoint> endpoints, ManualPlaybackClock clock, int maxSteps, bool expectFault = false, int stepMs = 10)
    {
        int presented = 0;
        for (int step = 0; step < maxSteps && !session.Completion.IsCompleted; step++)
        {
            PlaybackTickResult tick = session.Tick();
            if (tick.Kind == PlaybackTickKind.FrameSubmitted)
            {
                if (session.NotifyPresented(session.SessionId, tick.FrameIndex)) presented++;
            }
            if (session.Completion.IsCompleted) break;
            clock.Advance(stepMs * Ms);
            for (int i = 0; i < endpoints.Count; i++) endpoints[i].AdvanceMs(stepMs);
            await Task.Delay(stepMs >= 20 ? 1 : 2);
        }
        if (expectFault)
            await Assert.ThrowsAsync<PlaybackFaultException>(async () => await session.Completion.WaitAsync(Guard));
        else
            await session.Completion.WaitAsync(Guard);
        return presented;
    }

    /// <summary>
    ///     <para>支持可控第 N 次提交抛 0x88890004 失效与多格式协商的全托管共享端点替身。</para>
    ///     <para>Managed shared endpoint substitute supporting deterministic 0x88890004 invalidation after N submits and configurable mix formats.</para>
    /// </summary>
    private sealed class RouteTestEndpoint(
        AudioFormat format, ManualPlaybackClock clock, int failAfterSubmits, int frameCapacity = 960,
        bool holdHeadAtZero = false, ManualResetEventSlim? onOpenEntered = null, ManualResetEventSlim? openGate = null) : ISharedEndpoint
    {
        private readonly AutoResetEvent _wake = new(false);
        private long _submitted;
        private long _head;
        private int _submitCalls;
        private int _startCalls;
        private volatile bool _running;

        /// <summary>
        ///     <para>是否在采样位置时自动把播放头推进至已提交末尾（供淡出验证使用）。</para>
        ///     <para>Whether Position automatically advances the head to submitted frames for fade-out verification.</para>
        /// </summary>
        internal volatile bool AutoAdvanceOnPosition;

        /// <summary>
        ///     <para>端点启动次数。</para>
        ///     <para>Number of Start calls observed.</para>
        /// </summary>
        internal int StartCalls => Volatile.Read(ref _startCalls);

        /// <summary>
        ///     <para>按毫秒推进模拟播放头并唤醒工作线程。</para>
        ///     <para>Advances the simulated playback head by milliseconds and wakes the worker.</para>
        /// </summary>
        internal void AdvanceMs(int ms)
        {
            if (!_running || holdHeadAtZero) return;
            long delta = (long)format.SampleRate * ms / 1000;
            long sub = Interlocked.Read(ref _submitted);
            long cur = Interlocked.Read(ref _head);
            long next = Math.Min(sub, cur + delta);
            Interlocked.Exchange(ref _head, next);
            _wake.Set();
        }

        /// <inheritdoc />
        public (AudioFormat Format, int Frames) Open()
        {
            onOpenEntered?.Set();
            openGate?.Wait(5000);
            return (format, frameCapacity);
        }

        /// <inheritdoc />
        public void Wait() => _wake.WaitOne(5);

        /// <inheritdoc />
        public void Wake() => _wake.Set();

        /// <inheritdoc />
        public void Start()
        {
            Interlocked.Increment(ref _startCalls);
            _running = true;
        }

        /// <inheritdoc />
        public void Stop() => _running = false;

        /// <inheritdoc />
        public void Reset()
        {
            Interlocked.Exchange(ref _submitted, 0);
            Interlocked.Exchange(ref _head, 0);
        }

        /// <inheritdoc />
        public int Padding()
        {
            if (holdHeadAtZero || AutoAdvanceOnPosition) return 0;
            long buffered = Interlocked.Read(ref _submitted) - Interlocked.Read(ref _head);
            return (int)Math.Clamp(buffered, 0, frameCapacity);
        }

        /// <inheritdoc />
        public void Submit(byte[] bytes, int frames)
        {
            int count = Interlocked.Increment(ref _submitCalls);
            if (failAfterSubmits > 0 && count > failAfterSubmits)
                throw new COMException("Simulated AUDCLNT_E_DEVICE_INVALIDATED.", DeviceInvalidatedHResult);
            Interlocked.Add(ref _submitted, frames);
        }

        /// <inheritdoc />
        public AudioPositionSnapshot Position(long generation, long underruns)
        {
            long pos = AutoAdvanceOnPosition ? Interlocked.Read(ref _submitted) : Interlocked.Read(ref _head);
            return new(generation, pos, format.SampleRate, clock.Now,
                true, AudioClockReliability.DeviceTimestamp, "RouteFake", TimeSpan.FromMilliseconds(10), false, underruns);
        }

        /// <inheritdoc />
        public void Release() => _running = false;

        /// <inheritdoc />
        public void CloseEvent() => _wake.Dispose();
    }
}
