using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using System.Globalization;
using static Banned.Video.Tests.PlaybackTestWait;

namespace Banned.Video.Tests;

/// <summary>
///     <para>离线验证双轨播放会话的基础流程：无音轨零打开、共同原点、元数据偏差、格式协商、背压与短/空/不可解码音轨。</para>
///     <para>Offline integration tests for AvPlaybackSession core flows: video-only zero open, shared origin, metadata bias, format negotiation, backpressure and short/empty/undecodable audio.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
internal sealed class AvPlaybackSessionTests
{
    internal const long Ms = TimeSpan.TicksPerMillisecond;
    internal static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    internal static readonly AudioFormat Stereo48kF32 = new(48000, 2, AudioSampleFormat.Float32);
    internal static readonly AudioFormat Mono8kS16 = new(8000, 1, AudioSampleFormat.Int16);

    /// <summary>
    ///     <para>无音轨时不调用设备工厂也不打开输出，直接按纯视频路径完整播完。</para>
    ///     <para>Video-only input invokes neither factory nor output open and plays to completion.</para>
    /// </summary>
    [Test]
    public async Task VideoOnly_ZeroDeviceOpens_PlaysToCompletion()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        int factoryCalls = 0;
        var clock = new ManualPlaybackClock();
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02Video(),
            new RecordingEngine(50),
            () =>
            {
                factoryCalls++;
                return new TestAudioOutput(clock);
            },
            clock);
        MediaTrackSnapshot tracks = await session.OpeningAsync().WaitAsync(Guard);
        Assert.That(tracks.SelectedVideoIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(factoryCalls, Is.Zero);
        Assert.That(session.HasAudio, Is.False);
        Assert.That(session.NegotiatedAudioFormat, Is.Null);
        for (int i = 0; i < 50; i++)
        {
            PlaybackIntegrationCheck.WaitEnqueued(session.VideoCore!, i, "video-only");
            clock.Set(i * 40 * Ms);
            Assert.That(session.Tick().FrameIndex, Is.EqualTo(i));
            Assert.That(session.NotifyPresented(session.SessionId, i), Is.True);
        }
        WaitForProducer(session.VideoCore!, 50);
        clock.Set(2040 * Ms);
        session.Tick();
        await session.Completion.WaitAsync(Guard);
        Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(session.VideoBridgeQueuedCount, Is.Zero);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>覆盖视频先到、音频先到、负 PTS、非零容器起点，验证共同原点及分轨 EOF。</para>
    ///     <para>Covers video-first, audio-first, negative PTS and non-zero container start with shared origin and per-track EOF.</para>
    /// </summary>
    [TestCase("videoFirst", 250, 0)]
    [TestCase("audioFirst", -250, 0)]
    [TestCase("negativeStart", 0, -250)]
    [TestCase("nonZeroStart", 0, 5000)]
    public async Task SharedOriginAndPerTrackEof_WorkAcrossOffsets(string mode, int audioMinusVideoMs, int containerShiftMs)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = CreateAvSample(1, audioMinusVideoMs, containerShiftMs, negativeAudio: mode == "negativeStart");
        try
        {
            var clock = new ManualPlaybackClock();
            var output = new TestAudioOutput(clock);
            AudioFormat req = mode == "negativeStart" ? new AudioFormat(48000, 1, AudioSampleFormat.Float32) : Mono8kS16;
            await using var session = AvPlaybackSession.Create(path, new RecordingEngine(40), () => output, clock, requestedAudioFormat: req);
            await session.OpeningAsync().WaitAsync(Guard);
            Assert.That(output.Opens, Is.EqualTo(1));
            int presented = await DriveToEndAsync(session, output, clock, 4000);
            Assert.That(presented, Is.EqualTo(4));
            Assert.That(session.State, Is.EqualTo(PlaybackState.Ended));
            Assert.That(session.AudioCoordinator!.AudioEnded && session.AudioCoordinator.AudioDrained, Is.True);
            Assert.That(session.AudioCoordinator.ClockState, Is.EqualTo(AudioClockState.Monotonic));
            if (mode == "negativeStart") Assert.That(session.OriginTicks, Is.LessThan(0));
            else if (mode == "nonZeroStart") Assert.That(session.OriginTicks, Is.GreaterThanOrEqualTo(4500 * Ms));
            else Assert.That(session.OriginTicks, Is.EqualTo(0));
            await session.DisposeAsync();
            Assert.That(output.Closes, Is.EqualTo(1));
            Assert.That(session.VideoBridgeQueuedCount, Is.Zero);
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    ///     <para>验证元数据偏差时按真实负首块确定原点、暂存达到上限时标记估计状态以及迟到更早 PTS 被诊断记录。</para>
    ///     <para>Verifies real negative first-block origin under biased metadata, estimated marking at staging cap and late-earlier-PTS diagnostics.</para>
    /// </summary>
    [Test]
    public async Task SharedOrigin_StagingCapAndLateEarlierPts_RecordsEstimatedAndDiagnostic()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string negativePath = CreateAvSample(1, 0, 0, negativeAudio: true);
        try
        {
            using var videoSeen = new ManualResetEventSlim();
            var biasClock = new ManualPlaybackClock();
            var biasOutput = new TestAudioOutput(biasClock);
            await using (var session = AvPlaybackSession.Create(
                negativePath, new RecordingEngine(40), () => biasOutput, biasClock,
                requestedAudioFormat: new AudioFormat(48000, 1, AudioSampleFormat.Float32),
                videoBridgeCapacity: 6,
                stageHook: (stage, token) =>
                {
                    if (stage == AvSessionStage.BeforeVideoStage) videoSeen.Set();
                    else if (stage == AvSessionStage.BeforeAudioStage) videoSeen.Wait(token);
                },
                openInfoOverride: info => info with { ContainerStartTicks = 500 * Ms, VideoStartTicks = 500 * Ms, AudioStartTicks = 500 * Ms }))
            {
                await session.OpeningAsync().WaitAsync(Guard);
                int presented = await DriveToEndAsync(session, biasOutput, biasClock, 4000);
                Assert.That(presented, Is.EqualTo(4));
                Assert.That(session.OriginTicks, Is.LessThan(0));
                Assert.That(session.IsOriginEstimated, Is.False);
            }

            using var releaseLateAudio = new ManualResetEventSlim();
            var lateClock = new ManualPlaybackClock();
            var lateOutput = new TestAudioOutput(lateClock);
            await using (var session = AvPlaybackSession.Create(
                negativePath, new RecordingEngine(40), () => lateOutput, lateClock,
                requestedAudioFormat: new AudioFormat(48000, 1, AudioSampleFormat.Float32),
                videoBridgeCapacity: 3,
                stageHook: (stage, token) =>
                {
                    if (stage == AvSessionStage.BeforeAudioStage) releaseLateAudio.Wait(token);
                },
                openInfoOverride: info => info with { ContainerStartTicks = null, AudioStartTicks = null }))
            {
                await session.OpeningAsync().WaitAsync(Guard);
                Until(() => session.OriginTicks.HasValue, "late-staging", () => "waiting forced startup");
                Assert.That(session.OriginTicks, Is.EqualTo(0));
                Assert.That(session.IsOriginEstimated, Is.True);
                Assert.That(session.OriginDiagnostic, Is.Not.Null);
                releaseLateAudio.Set();
                int presented = await DriveToEndAsync(session, lateOutput, lateClock, 4000);
                Assert.That(presented, Is.EqualTo(4));
                Assert.That(session.EarlierPtsAfterStartCount, Is.GreaterThan(0));
                Assert.That(session.EarliestLatePtsTicks, Is.LessThan(0));
                Assert.That(session.OriginDiagnostic, Does.Contain("Observed earlier audio PTS"));
            }
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        finally
        {
            File.Delete(negativePath);
        }
    }

    /// <summary>
    ///     <para>设备协商格式与请求不同时，重采样与音频块均使用协商格式。</para>
    ///     <para>When output negotiates a different format, resampler and blocks both use the negotiated format.</para>
    /// </summary>
    [Test]
    public async Task NegotiatedFormatDiffersFromRequested_UsesNegotiatedFormat()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var negotiated = new AudioFormat(44100, 1, AudioSampleFormat.Int16);
        var clock = new ManualPlaybackClock();
        var output = new TestAudioOutput(clock) { NegotiatedOverride = negotiated };
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(), new RecordingEngine(60), () => output, clock, requestedAudioFormat: Stereo48kF32);
        await session.OpeningAsync().WaitAsync(Guard);
        Assert.That(session.NegotiatedAudioFormat, Is.EqualTo(negotiated));
        Assert.That(await DriveToEndAsync(session, output, clock, 4000), Is.EqualTo(50));
        Assert.That(session.AudioCoordinator!.Format, Is.EqualTo(negotiated));
        Assert.That(output.SawUnexpectedFormat, Is.False);
        Assert.That(output.Written, Is.InRange(87000, 89500));
        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>验证零写入背压、部分写入、80ms 预缓冲与低容量视频桥接满时不丢帧。</para>
    ///     <para>Verifies zero-write backpressure, partial writes, 80 ms prebuffer and lossless bounded video bridging.</para>
    /// </summary>
    [Test]
    public async Task Backpressure_ZeroAndPartialWrites_AndBoundedVideoBridge_DropsZeroFrames()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clock = new ManualPlaybackClock();
        var output = new TestAudioOutput(clock, writeLimit: 128) { ZeroWritesRemaining = 4 };
        await using var session = AvPlaybackSession.Create(
            M8MediaSamples.S02AudioVideo(), new RecordingEngine(60), () => output, clock,
            options: new PlaybackCoreOptions { QueueCapacity = 2 }, requestedAudioFormat: Mono8kS16, videoBridgeCapacity: 3);
        await session.OpeningAsync().WaitAsync(Guard);
        Until(() => session.VideoBridgeQueuedCount > 0 && output.ZeroWriteHits >= 4, "backpressure", () => $"bridge={session.VideoBridgeQueuedCount} zero={output.ZeroWriteHits}");
        Assert.That(session.VideoBridgeQueuedCount, Is.LessThanOrEqualTo(3));
        Assert.That(output.StartCalls, Is.Zero);
        Assert.That(await DriveToEndAsync(session, output, clock, 5000), Is.EqualTo(50));
        Assert.That(output.StartCalls, Is.GreaterThanOrEqualTo(1));
        Assert.That(output.Written, Is.EqualTo(16000));
        await session.DisposeAsync();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>验证极短音频、无有效音频块与不可解码音轨（显式报错并关闭已开设备）。</para>
    ///     <para>Verifies short audio, zero audio blocks and undecodable audio closing the opened output with explicit error.</para>
    /// </summary>
    [Test]
    public async Task ShortAudio_EmptyAudio_AndUndecodableAudio()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string shortPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mkv");
        string emptyPcm = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pcm");
        string emptyAudioPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mkv");
        string badAudioPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mkv");
        try
        {
            File.WriteAllBytes(emptyPcm, []);
            M8MediaSamples.Run(["-i", M8MediaSamples.S02Video(), "-f", "lavfi", "-i", "sine=sample_rate=8000:duration=0.2", "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "pcm_s16le", shortPath]);
            M8MediaSamples.Run(["-i", M8MediaSamples.S02Video(), "-f", "s16le", "-ar", "8000", "-ac", "1", "-i", emptyPcm, "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "pcm_s16le", emptyAudioPath]);
            byte[] patched = File.ReadAllBytes(M8MediaSamples.S02AudioVideo());
            "A_UNSUPPORTED"u8.CopyTo(patched.AsSpan(patched.AsSpan().IndexOf("A_PCM/INT/LIT"u8)));
            File.WriteAllBytes(badAudioPath, patched);

            foreach (string p in new[] { shortPath, emptyAudioPath })
            {
                var clock = new ManualPlaybackClock();
                var audioOut = new TestAudioOutput(clock);
                await using var s = AvPlaybackSession.Create(p, new RecordingEngine(60), () => audioOut, clock, requestedAudioFormat: Mono8kS16);
                await s.OpeningAsync().WaitAsync(Guard);
                Assert.That(await DriveToEndAsync(s, audioOut, clock, 4000), Is.EqualTo(50));
            }

            var badClock = new ManualPlaybackClock();
            var badOut = new TestAudioOutput(badClock);
            await using (var s = AvPlaybackSession.Create(badAudioPath, new RecordingEngine(60), () => badOut, badClock))
            {
                MediaPlaybackOpenException? ex = await Assert.ThrowsAsync<MediaPlaybackOpenException>(async () => await s.OpeningAsync().WaitAsync(Guard));
                Assert.That(ex!.Error.Kind, Is.EqualTo(MediaErrorKind.NoDecoder));
                Assert.That(badOut.Opens, Is.EqualTo(1));
                Assert.That(badOut.Closes, Is.EqualTo(1));
            }
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        finally
        {
            File.Delete(shortPath);
            File.Delete(emptyPcm);
            File.Delete(emptyAudioPath);
            File.Delete(badAudioPath);
        }
    }

    /// <summary>
    ///     <para>用手动单调钟与模拟输出推进会话直至结束，返回实际提交并确认的视频帧数。</para>
    ///     <para>Drives the session with a manual clock and simulated output until completion, returning confirmed video frames.</para>
    /// </summary>
    internal static async Task<int> DriveToEndAsync(AvPlaybackSession session, TestAudioOutput output, ManualPlaybackClock clock, int maxMs)
    {
        int presented = 0;
        for (int step = 0; step <= maxMs / 10 && !session.Completion.IsCompleted; step++)
        {
            PlaybackTickResult tick = session.Tick();
            if (tick.Kind == PlaybackTickKind.FrameSubmitted)
            {
                Assert.That(session.NotifyPresented(session.SessionId, tick.FrameIndex), Is.True);
                presented++;
            }
            if (session.Completion.IsCompleted) break;
            clock.Advance(10 * Ms);
            output.AdvanceMs(10);
            if (step % 5 == 0) await Task.Delay(1);
        }
        await session.Completion.WaitAsync(Guard);
        return presented;
    }

    /// <summary>
    ///     <para>生成带可控偏移或负音频起点的无损双轨测试容器。</para>
    ///     <para>Generates a lossless dual-track test container with controlled offsets or negative audio start.</para>
    /// </summary>
    internal static string CreateAvSample(int seconds, int audioMinusVideoMs, int containerShiftMs, bool negativeAudio)
    {
        string stem = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string v = stem + ".yuv";
        string a = stem + ".pcm";
        string path = stem + ".mkv";
        try
        {
            var frame = new byte[32 * 32 * 3 / 2];
            Array.Fill(frame, (byte)128);
            using (FileStream file = File.Create(v))
            {
                for (int i = 0; i < seconds * 4; i++) file.Write(frame);
            }
            int rate = negativeAudio ? 48000 : 8000;
            using (FileStream file = File.Create(a)) file.Write(new byte[seconds * rate * 2]);
            double vOff = (containerShiftMs + (audioMinusVideoMs < 0 ? -audioMinusVideoMs : 0)) / 1000.0;
            double aOff = (containerShiftMs + (audioMinusVideoMs > 0 ? audioMinusVideoMs : 0)) / 1000.0;
            M8MediaSamples.Run(negativeAudio
                ? ["-f", "rawvideo", "-s", "32x32", "-pix_fmt", "yuv420p", "-framerate", "4", "-i", v, "-f", "s16le", "-ar", "48000", "-ac", "1", "-i", a, "-c:v", "ffv1", "-threads", "1", "-c:a", "pcm_s16le", "-af", "asetpts=PTS-12000", "-avoid_negative_ts", "disabled", path]
                : ["-f", "rawvideo", "-s", "32x32", "-pix_fmt", "yuv420p", "-framerate", "4", "-itsoffset", vOff.ToString("F3", CultureInfo.InvariantCulture), "-i", v,
                   "-f", "s16le", "-ar", "8000", "-ac", "1", "-itsoffset", aOff.ToString("F3", CultureInfo.InvariantCulture), "-i", a,
                   "-c:v", "ffv1", "-threads", "1", "-c:a", "copy", path]);
            return path;
        }
        finally
        {
            File.Delete(v);
            File.Delete(a);
        }
    }

    /// <summary>
    ///     <para>可注入格式协商、背压、故障、排空观察与关闭超时的纯托管测试音频输出。</para>
    ///     <para>Managed test audio output supporting format override, backpressure, faults, drain observation and close timeouts.</para>
    /// </summary>
    internal sealed class TestAudioOutput(ManualPlaybackClock clock, int writeLimit = int.MaxValue) : IAudioOutput
    {
        private readonly SimulatedAudioOutput _inner = new(writeLimit);
        private AudioFormat _active;
        internal AudioFormat? NegotiatedOverride;
        internal Action<AudioBlock, int>? OnTryWrite;
        internal bool BlockOpen;
        internal bool OpenEntered;
        internal bool FaultOnOpen;
        internal bool FaultOnWrite;
        internal bool SawUnexpectedFormat;
        internal bool DrainEntered;
        internal bool DrainCompleted;
        internal int Opens;
        internal int Closes;
        internal int CloseAttempts;
        internal int CloseTimeoutsRemaining;
        internal int StartCalls;
        internal int ZeroWritesRemaining;
        internal int ZeroWriteHits;
        internal long Written;

        /// <inheritdoc />
        public async ValueTask<AudioFormat> OpenAsync(long generation, AudioFormat requested, CancellationToken cancellationToken = default)
        {
            OpenEntered = true;
            if (BlockOpen) await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
            if (FaultOnOpen) throw new InvalidOperationException("Simulated audio output open failure.");
            _active = await _inner.OpenAsync(generation, NegotiatedOverride ?? requested, cancellationToken);
            Interlocked.Increment(ref Opens);
            return _active;
        }

        /// <inheritdoc />
        public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0)
        {
            OnTryWrite?.Invoke(block, frameOffset);
            if (FaultOnWrite) throw new IOException("Simulated audio output fault.");
            if (block.Format != _active) SawUnexpectedFormat = true;
            if (Interlocked.Decrement(ref ZeroWritesRemaining) >= 0)
            {
                Interlocked.Increment(ref ZeroWriteHits);
                return new AudioWriteResult(0);
            }
            AudioWriteResult result = _inner.TryWrite(block, frameOffset);
            Interlocked.Add(ref Written, result.AcceptedFrames);
            return result;
        }

        /// <inheritdoc />
        public void Start(long generation)
        {
            Interlocked.Increment(ref StartCalls);
            _inner.Start(generation);
        }

        /// <inheritdoc />
        public void Pause(long generation) => _inner.Pause(generation);

        /// <inheritdoc />
        public void Discard(long generation) => _inner.Discard(generation);

        /// <inheritdoc />
        public async Task DrainAsync(long generation, CancellationToken cancellationToken = default)
        {
            DrainEntered = true;
            await _inner.DrainAsync(generation, cancellationToken).ConfigureAwait(false);
            DrainCompleted = true;
        }

        /// <inheritdoc />
        public AudioPositionSnapshot GetPositionSnapshot(long generation) =>
            _inner.GetPositionSnapshot(generation) with { SampledAtClockTicks = clock.Now };

        /// <inheritdoc />
        public async ValueTask CloseAsync(long generation)
        {
            Interlocked.Increment(ref CloseAttempts);
            if (Interlocked.Decrement(ref CloseTimeoutsRemaining) >= 0)
                throw new TimeoutException("Simulated audio output close timeout.");
            await _inner.CloseAsync(generation).ConfigureAwait(false);
            Interlocked.Increment(ref Closes);
        }

        /// <summary>
        ///     <para>按毫秒推进模拟输出消费。</para>
        ///     <para>Advances simulated output consumption by milliseconds.</para>
        /// </summary>
        internal void AdvanceMs(int ms)
        {
            if (Opens > 0 && Closes == 0) _inner.Advance(1, _active.SampleRate * ms / 1000);
        }
    }
}
