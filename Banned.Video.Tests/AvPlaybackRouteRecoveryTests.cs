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
    ///     <para>驱动双轨会话与模拟路由端点推进播放直至结束或故障，返回已确认呈现的视频帧数。</para>
    ///     <para>Drives a dual-track session with simulated route endpoints until completion or fault, returning confirmed presented frames.</para>
    /// </summary>
    private static async Task<int> DriveWithRouteEndpointsAsync(
        AvPlaybackSession session, List<RouteTestEndpoint> endpoints, ManualPlaybackClock clock, int maxSteps, bool expectFault = false)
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
            clock.Advance(10 * Ms);
            for (int i = 0; i < endpoints.Count; i++) endpoints[i].AdvanceMs(10);
            await Task.Delay(2);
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
        AudioFormat format, ManualPlaybackClock clock, int failAfterSubmits, int frameCapacity = 960, bool holdHeadAtZero = false) : ISharedEndpoint
    {
        private readonly AutoResetEvent _wake = new(false);
        private long _submitted;
        private long _head;
        private int _submitCalls;
        private volatile bool _running;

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
        public (AudioFormat Format, int Frames) Open() => (format, frameCapacity);

        /// <inheritdoc />
        public void Wait() => _wake.WaitOne(5);

        /// <inheritdoc />
        public void Wake() => _wake.Set();

        /// <inheritdoc />
        public void Start() => _running = true;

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
            if (holdHeadAtZero) return 0;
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
        public AudioPositionSnapshot Position(long generation, long underruns) =>
            new(generation, Interlocked.Read(ref _head), format.SampleRate, clock.Now,
                true, AudioClockReliability.DeviceTimestamp, "RouteFake", TimeSpan.FromMilliseconds(10), false, underruns);

        /// <inheritdoc />
        public void Release() => _running = false;

        /// <inheritdoc />
        public void CloseEvent() => _wake.Dispose();
    }
}
