using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static Banned.Video.Tests.PlaybackTestWait;
using static Banned.Video.Tests.PlaybackTimingSamples;
using Session = Banned.Video.Playback.Services.AudioPlaybackCoordinator<Banned.Video.Tests.PlaybackTestFrame>;

namespace Banned.Video.Tests;

/// <summary>
///     <para>以真实双流解码和模拟设备检查生命周期及音画调度，不访问声卡。</para>
///     <para>Checks lifetime and scheduling with dual-stream decoding and a simulated device only.</para>
/// </summary>
[TestFixture, NonParallelizable]
internal sealed class M9IntegrationTests
{
    private const int Rate = 8000;
    private const long Millisecond = TimeSpan.TicksPerMillisecond;
    private static readonly AudioFormat Format = new(Rate, 1, AudioSampleFormat.Int16);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     <para>记录本轮实际解码的容器摘要。</para>
    ///     <para>Logs the digest of the container decoded in this run.</para>
    /// </summary>
    private static void LogHash(string path, string name)
    {
        using var stream = File.OpenRead(path);
        TestContext.Out.WriteLine($"{name} sha256={Convert.ToHexString(SHA256.HashData(stream))}");
    }

    /// <summary>
    ///     <para>在双轨回调均持有资源时取消，复用同一设备检查代次隔离和清理。</para>
    ///     <para>Cancels with both callbacks active and reuses one device to verify generation isolation and cleanup.</para>
    /// </summary>
    [Test]
    public async Task CancelAndReopenTwentyTimes()
    {
        string path = M8MediaSamples.S02AudioVideo();
        LogHash(path, "cancel");
        int baseline = MediaNativeObjectTracker.LiveCount;
        var device = new Meter(new ManualPlaybackClock());
        for (int generation = 1; generation <= 20; generation++)
        {
            var tracker = new PlaybackFrameTracker();
            var video = new PlaybackFakeSource(tracker, PlaybackSourceStep.Frame(Ms(0, 40)), PlaybackSourceStep.End);
            using var source = new MediaAvSource();
            using var cancel = new CancellationTokenSource(Guard);
            using var entered = new CountdownEvent(2);
            using var hold = new ManualResetEventSlim();
            int active = 0;
            await device.OpenAsync(generation, Format, cancel.Token);
            if (generation > 1)
                Assert.Throws<InvalidOperationException>(() => device.GetPositionSnapshot(generation - 1));

            var session = new Session(device, generation, Format, video, new PlaybackSubmitterScript(), device.Time, 0, new());
            Task drain;
            await using (session)
            {
                WaitForProducer(session.Video, 1);
                int current = generation;
                Task run = Task.Run(() => source.Run(path, current, Format, (frame, token) =>
                {
                    Interlocked.Increment(ref active);
                    try
                    {
                        entered.Signal();
                        hold.Wait(token);
                    }
                    finally
                    {
                        frame.Dispose();
                        Interlocked.Decrement(ref active);
                    }
                }, (block, token) =>
                {
                    Interlocked.Increment(ref active);
                    try
                    {
                        using (block)
                        {
                            if (session.TryWrite(block) <= 0) throw new InvalidDataException("PCM rejected.");
                            entered.Signal();
                            hold.Wait(token);
                        }
                    }
                    finally { Interlocked.Decrement(ref active); }
                }, cancel.Token), cancel.Token);
                bool ready = entered.Wait(Guard);
                cancel.Cancel();
                var canceled = await Assert.ThrowsAsync<OperationCanceledException>(async () => await run.WaitAsync(Guard));
                Assert.That(ready, Is.True);
                // 双轨读取器使用链接令牌，任务可能以已观察的取消异常完成。
                Assert.That(canceled!.CancellationToken.IsCancellationRequested, Is.True);
                if (run.Exception is { } failure)
                    Assert.That(failure.Flatten().InnerExceptions, Has.Exactly(1).TypeOf<OperationCanceledException>());
                Assert.That(active, Is.Zero);
                Assert.That(device.Written, Is.Positive);
                drain = device.DrainAsync(generation);
                Assert.That(drain.IsCompleted, Is.False);
            }
            Assert.That(drain.IsCanceled, Is.True);
            Assert.That(session.Video.State, Is.EqualTo(PlaybackState.Canceled));
            Assert.That(session.Video.Completion.IsCanceled, Is.True);
            Assert.That(video.DisposeCount, Is.EqualTo(1));
            Assert.That(tracker.Live, Is.Zero);
            Assert.That(tracker.Created, Is.Positive);
            Assert.That(device.Closes, Is.EqualTo(generation));
            Assert.Throws<InvalidOperationException>(() => device.GetPositionSnapshot(generation));
            CheckReleased(session.Video.Statistics);
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        Assert.That(device.Opens, Is.EqualTo(20));
        TestContext.Out.WriteLine($"generations=1..20 opens={device.Opens} closes={device.Closes} active=0 queue=0 refs=0 nativeDelta=0");
    }

    /// <summary>
    ///     <para>确认无音轨不会触发解码器和按首块打开的输出，随后走真实视频会话。</para>
    ///     <para>Verifies zero decoder and first-block device opens for video-only input and exercises the video session.</para>
    /// </summary>
    [Test]
    public async Task VideoOnlyUsesM8ThroughFinalConfirmation()
    {
        string path = M8MediaSamples.S02Video();
        LogHash(path, "videoOnly");
        var clock = new ManualPlaybackClock();
        var device = new Meter(clock);
        using var reader = new MediaAvReader();
        int pictures = 0;
        reader.Run(path, new PcmFormat(Rate, PcmLayout.Mono, PcmEncoding.Int16), (frame, _) =>
        {
            frame.Dispose();
            pictures++;
        }, (_, token) =>
        {
            if (device.Opens == 0) device.OpenAsync(1, Format, token).GetAwaiter().GetResult();
        }, default);
        Assert.That(pictures, Is.EqualTo(50));
        Assert.That(reader.AudioDecoderCount, Is.Zero);
        Assert.That(reader.AudioPackets, Is.Zero);
        Assert.That(device.Opens, Is.Zero);

        await using var session = VideoPlaybackSession.Create(path, new RecordingEngine(50), clock, new PlaybackCoreOptions());
        var core = session.Core;
        for (int i = 0; i < pictures; i++)
        {
            PlaybackIntegrationCheck.WaitEnqueued(core, i, "video-only");
            clock.Set(i * 40 * Millisecond);
            Assert.That(core.Tick().FrameIndex, Is.EqualTo(i));
            if (i != pictures - 1) Assert.That(core.NotifyPresented(session.SessionId, i), Is.True);
        }
        WaitForProducer(core, pictures);
        clock.Set(2000 * Millisecond);
        core.Tick();
        Assert.That(core.Completion.IsCompleted, Is.False);
        Assert.That(core.NotifyPresented(session.SessionId, 49), Is.True);
        core.Tick();
        Assert.That(core.Statistics.EndHoldUntilTicks, Is.EqualTo(2040 * Millisecond));
        clock.Set(2040 * Millisecond);
        core.Tick();
        await core.Completion.WaitAsync(Guard);
        core.Tick();
        CheckEnded(core.State, core.Statistics);
        TestContext.Out.WriteLine($"videoOnly frames={pictures} audioDecoderOpens={reader.AudioDecoderCount} outputOpens={device.Opens} ended=1");
    }

    /// <summary>
    ///     <para>生成带真实白帧与单样本脉冲的无损文件，解码后只保留调度信息与单声道数据。</para>
    ///     <para>Generates lossless white frames and single-sample impulses, retaining decoded timing and mono samples.</para>
    /// </summary>
    private static Clip Decode(int seconds, int offsetMs)
    {
        string stem = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string video = stem + ".yuv", audio = stem + ".pcm", path = stem + ".mkv";
        try
        {
            int count = seconds * 4;
            var picture = new byte[32 * 32 * 3 / 2];
            Array.Fill(picture, (byte)128);
            using (var file = File.Create(video))
            {
                for (int index = 0; index < count; index++)
                {
                    byte luma = index % 20 == 4 ? (byte)235 : (byte)16;
                    picture.AsSpan(0, 1024).Fill(luma);
                    file.Write(picture);
                }
            }
            var second = new short[Rate];
            using (var file = File.Create(audio))
            {
                for (int index = 0; index < seconds; index++)
                {
                    second[0] = index % 5 == 1 ? short.MaxValue : (short)0;
                    file.Write(MemoryMarshal.AsBytes(second.AsSpan()));
                }
            }

            M8MediaSamples.Run(["-f", "rawvideo", "-s", "32x32", "-pix_fmt", "yuv420p", "-framerate", "4",
                                "-itsoffset", offsetMs < 0 ? "0.250" : "0", "-i", video,
                                "-f", "s16le", "-ar", "8000", "-ac", "1",
                                "-itsoffset", offsetMs > 0 ? "0.250" : "0", "-i", audio,
                                "-c:v", "ffv1", "-threads", "1", "-c:a", "copy", "-bitexact", path]);
            LogHash(path, $"seconds={seconds} audioMinusVideoMs={offsetMs}");
            var clip = new Clip();
            using var source = new MediaAvSource();
            source.Run(path, 1, Format, (frame, _) =>
            {
                using (frame)
                {
                    if (frame.GetPlane(0)[0] > 200) clip.White.Add(clip.Pictures.Count);
                    var timing = new FrameTimingInput(frame.RawPts, frame.TimeBaseNumerator, frame.TimeBaseDenominator,
                                                      frame.Duration, frame.NominalRateNumerator, frame.NominalRateDenominator);
                    clip.Pictures.Add(PlaybackSourceStep.Frame(timing));
                }
            }, (block, _) =>
            {
                using (block)
                {
                    clip.AudioStart ??= block.StartMediaTime;
                    long expected = clip.AudioStart.Value.Ticks + clip.Pcm.Length / 2 * TimeSpan.TicksPerSecond / Rate;
                    if (Math.Abs(expected - block.StartMediaTime.Ticks) > Millisecond)
                        throw new InvalidDataException("Noncontiguous decoded samples.");
                    clip.Pcm.Write(block.GetFrames(0));
                }
            }, default);
            Assert.That(clip.Pictures.Count, Is.EqualTo(count));
            Assert.That(clip.Pcm.Length, Is.EqualTo(2 * Rate * seconds));
            Assert.That(clip.AudioStart, Is.EqualTo(TimeSpan.FromMilliseconds(Math.Max(0, offsetMs))));
            return clip;
        }
        finally
        {
            File.Delete(path);
            File.Delete(video);
            File.Delete(audio);
        }
    }

    /// <summary>
    ///     <para>两条解码线程各写各自的轨道，返回后由模拟调度器独占。</para>
    ///     <para>Decode workers fill separate tracks before handing them to the simulator.</para>
    /// </summary>
    private sealed class Clip
    {
        internal readonly List<PlaybackSourceStep> Pictures = [];
        internal readonly HashSet<int> White = [];
        internal readonly MemoryStream Pcm = new();
        internal TimeSpan? AudioStart;
    }

    /// <summary>
    ///     <para>从解码的时间戳重放视频调度，按实际写入的脉冲位置测量两轨差。</para>
    ///     <para>Replays decoded video timing and measures skew against impulses actually written.</para>
    /// </summary>
    [TestCase(2, 250)]
    [TestCase(2, -250)]
    [TestCase(1800, 0)]
    public async Task ReplayDecodedTracks(int seconds, int offsetMs)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var clip = Decode(seconds, offsetMs);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        using var pcm = clip.Pcm;
        var time = new ManualPlaybackClock();
        var device = new Meter(time);
        var tracker = new PlaybackFrameTracker();
        var source = new PlaybackFakeSource(tracker, [.. clip.Pictures, PlaybackSourceStep.End]);
        var flashes = new List<double>();
        var pulses = new List<double>();
        var random = new Random(912);
        bool drift = offsetMs == 0;
        int frames = seconds * Rate;
        int audioEnd = frames + Math.Max(0, offsetMs) * Rate / 1000;
        int sent = 0, presented = 0, callbacks = 0;
        long peak = 0;
        bool checkedTail = false;
        await device.OpenAsync(1, Format);
        var session = new Session(device, 1, Format, source, new PlaybackSubmitterScript(), time, 0, new() { QueueCapacity = 8 });
        var core = session.Video;
        await using (session)
        {
            while (!core.Completion.IsCompleted && time.Now < (seconds + 2L) * TimeSpan.TicksPerSecond)
            {
                // 模拟时钟只在解码数据就绪后推进，避免把宿主线程调度当作音画误差。
                if (core.Statistics.QueueDepth == 0 && !core.ProducerDone)
                    Until(() => core.Statistics.QueueDepth > 0 || core.ProducerDone, "video", () => Describe("video", core.Statistics));

                while (sent < frames && device.Written - device.Played < Rate / 5)
                {
                    int count = Math.Min(Rate / 10, frames - sent);
                    var pts = clip.AudioStart!.Value + TimeSpan.FromTicks(sent * TimeSpan.TicksPerSecond / Rate);
                    using var block = new AudioBlock(1, pts, Format, pcm.GetBuffer().AsSpan(sent * 2, count * 2));
                    long before = device.Written;
                    sent += session.TryWrite(block);
                    if (before == device.Written) throw new InvalidOperationException("No write progress.");
                    if (sent == frames) session.FinishAudio(1);
                }
                peak = Math.Max(peak, device.Written - device.Played);
                var tick = session.Tick();
                if (tick.Kind == PlaybackTickKind.FrameSubmitted)
                {
                    Assert.That(tick.FrameIndex, Is.EqualTo(presented));
                    if (presented == 0) Assert.That(time.Now, Is.EqualTo(Math.Max(0, -offsetMs) * Millisecond));
                    if (clip.White.Contains(presented)) flashes.Add(time.Now / (double)Millisecond);
                    Assert.That(core.NotifyPresented(core.SessionId, presented++), Is.True);
                }
                if (!drift && time.Now == seconds * TimeSpan.TicksPerSecond)
                {
                    Assert.That(core.Completion.IsCompleted, Is.False);
                    if (offsetMs > 0)
                    {
                        Assert.That(core.VideoCompleted && core.Statistics.LastFrameConfirmed, Is.True);
                        Assert.That(device.Played, Is.LessThan(audioEnd));
                    }
                    else
                    {
                        Assert.That(device.Played, Is.EqualTo(audioEnd));
                        Assert.That(core.VideoCompleted, Is.False);
                    }
                    checkedTail = true;
                }
                if (core.Completion.IsCompleted) break;

                int interval = drift ? random.Next(7, 20) : 10;
                long start = time.Now;
                time.Advance(interval * Millisecond);
                // 相对宿主快 100 ppm。以实际消费帧内插脉冲时刻，独立于带抖动的时钟快照。
                long target = (long)((Int128)time.Now * Rate * (drift ? 10001 : 10000) / (10000L * TimeSpan.TicksPerSecond));
                long prior = device.Played;
                int advance = (int)(Math.Min(audioEnd, target) - prior);
                if (advance > 0)
                {
                    device.Advance(advance, drift && target < audioEnd ? random.Next(-8, 9) : 0);
                    callbacks++;
                    while (pulses.Count < device.Impulses.Count && device.Impulses[pulses.Count] < device.Played)
                    {
                        double fraction = (device.Impulses[pulses.Count] - prior) / (double)advance;
                        pulses.Add(start / (double)Millisecond + interval * fraction);
                    }
                }
            }
            Assert.That(core.State, Is.EqualTo(PlaybackState.Ended), Describe("timeout", core.Statistics));
            await core.Completion.WaitAsync(Guard);
            session.Tick();
            CheckEnded(core.State, core.Statistics);
            Assert.That(presented, Is.EqualTo(clip.Pictures.Count));
            Assert.That(device.Played, Is.EqualTo(audioEnd));
            Assert.That(device.Written, Is.EqualTo(audioEnd));
            Assert.That(device.GetPositionSnapshot(1).UnderrunFrames, Is.Zero);
            Assert.That(device.Opens, Is.EqualTo(1));
            Assert.That(core.Statistics.PeakQueueDepth, Is.LessThanOrEqualTo(8));
            TestContext.Out.WriteLine($"videoFrames={presented} samples={device.Played} callbacks={callbacks} " +
                                      $"peakAudioFrames={peak} peakVideo={core.Statistics.PeakQueueDepth} endedMs={time.Now / Millisecond} ended=1");
            if (drift)
            {
                Assert.That(peak, Is.LessThanOrEqualTo(Rate * 3 / 10));
                Assert.That(clip.White.Order(), Is.EqualTo(Enumerable.Range(0, 360).Select(i => 4 + 20 * i)));
                Assert.That(device.Impulses, Is.EqualTo(Enumerable.Range(0, 360).Select(i => (1L + 5L * i) * Rate)));
                ReportSync(flashes, pulses);
            }
            else
            {
                Assert.That(checkedTail, Is.True);
                Assert.That(time.Now, Is.EqualTo((seconds * 1000L + 250) * Millisecond));
                Assert.That(flashes, Has.Count.EqualTo(1));
                Assert.That(pulses, Has.Count.EqualTo(1));
                Assert.That(flashes[0] - pulses[0], Is.EqualTo(-offsetMs).Within(0.125));
                TestContext.Out.WriteLine($"whiteMinusPulseMs={flashes[0] - pulses[0]}");
            }
        }
        CheckReleased(core.Statistics);
        Assert.That(device.Closes, Is.EqualTo(1));
        Assert.That(tracker.Live, Is.Zero);
    }

    /// <summary>
    ///     <para>报告有符号中位数、绝对误差最近秩分位及首末分钟差。</para>
    ///     <para>Reports signed median, nearest-rank absolute errors and first-to-last minute drift.</para>
    /// </summary>
    private static void ReportSync(List<double> flashes, List<double> pulses)
    {
        Assert.That(flashes, Has.Count.EqualTo(360));
        Assert.That(pulses, Has.Count.EqualTo(360));
        double[] delta = flashes.Zip(pulses, (visible, audible) => visible - audible).ToArray();
        double[] absolute = delta.Select(Math.Abs).Order().ToArray();
        double first = Median(delta[..12]), last = Median(delta[^12..]);
        double median = Median(delta), p95 = absolute[(int)Math.Ceiling(absolute.Length * 0.95) - 1];
        TestContext.Out.WriteLine($"n={delta.Length} medianMs={median:F4} absP95Ms={p95:F4} absMaxMs={absolute[^1]:F4} " +
                                  $"firstMs={first:F4} lastMs={last:F4} driftMs={last - first:F4}");
        Assert.That(Math.Abs(median), Is.LessThanOrEqualTo(20.125));
        Assert.That(p95, Is.LessThanOrEqualTo(50));
        Assert.That(absolute[^1], Is.LessThanOrEqualTo(19 + 1 + 0.125));
        Assert.That(Math.Abs(last - first), Is.LessThanOrEqualTo(20));
    }

    /// <summary>
    ///     <para>取偶数个测点中间两值的均值。</para>
    ///     <para>Averages the two middle observations for even-sized samples.</para>
    /// </summary>
    private static double Median(double[] values)
    {
        Array.Sort(values);
        int mid = values.Length / 2;
        return (values[mid - 1] + values[mid]) / 2;
    }

    /// <summary>
    ///     <para>核对末帧确认和唯一正常终态。</para>
    ///     <para>Checks final confirmation and a single successful terminal notification.</para>
    /// </summary>
    private static void CheckEnded(PlaybackState state, PlaybackStatistics statistics)
    {
        Assert.That(state, Is.EqualTo(PlaybackState.Ended));
        Assert.That(statistics.LastFrameConfirmed, Is.True);
        Assert.That(statistics.TerminalNotifications, Is.EqualTo(1));
        Assert.That(statistics.LateSkippedFrames, Is.Zero);
        CheckReleased(statistics);
    }

    /// <summary>
    ///     <para>检查队列、持有引用及异步清理结果。</para>
    ///     <para>Checks queues, retained references and asynchronous cleanup.</para>
    /// </summary>
    private static void CheckReleased(PlaybackStatistics statistics)
    {
        Assert.That(statistics.QueueDepth, Is.Zero);
        Assert.That(statistics.OutstandingReferences, Is.Zero);
        Assert.That(statistics.ProducerHeldReferences, Is.Zero);
        Assert.That(statistics.ConsumerHeldReferences, Is.Zero);
        Assert.That(statistics.WaitingProducers, Is.Zero);
        Assert.That(statistics.Fault, Is.Null);
        Assert.That(statistics.CleanupFault, Is.Null);
    }

    /// <summary>
    ///     <para>包装模拟设备，在接收端检测脉冲并独立注入读数抖动。</para>
    ///     <para>Wraps the simulator to detect submitted pulses and inject independent position jitter.</para>
    /// </summary>
    private sealed class Meter(ManualPlaybackClock time) : IAudioOutput
    {
        private readonly SimulatedAudioOutput _inner = new();
        private int _jitter;
        internal readonly ManualPlaybackClock Time = time;
        internal readonly List<long> Impulses = [];
        internal long Written, Played;
        internal int Opens, Closes;

        /// <summary>
        ///     <para>记录成功打开的代次。</para>
        ///     <para>Counts successful generation opens.</para>
        /// </summary>
        public async ValueTask<AudioFormat> OpenAsync(
            long generation, AudioFormat requested, CancellationToken cancellationToken = default)
        {
            var format = await _inner.OpenAsync(generation, requested, cancellationToken);
            Opens++;
            Written = Played = 0;
            Impulses.Clear();
            return format;
        }

        /// <summary>
        ///     <para>在实际接收的单声道样本内定位正满幅脉冲。</para>
        ///     <para>Locates positive full-scale pulses in accepted mono samples.</para>
        /// </summary>
        public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0)
        {
            var result = _inner.TryWrite(block, frameOffset);
            var samples = MemoryMarshal.Cast<byte, short>(block.GetFrames(frameOffset));
            for (int i = 0; i < result.AcceptedFrames; i++)
                if (samples[i] == short.MaxValue) Impulses.Add(Written + i);
            Written += result.AcceptedFrames;
            return result;
        }

        /// <summary>
        ///     <para>推进真实模拟读头，抖动只影响查询值。</para>
        ///     <para>Advances the simulated read head with jitter confined to queries.</para>
        /// </summary>
        internal void Advance(int frames, int jitter)
        {
            _inner.Advance(1, frames);
            Played = _inner.GetPositionSnapshot(1).Position;
            _jitter = jitter;
        }

        /// <summary>
        ///     <para>在宿主单调时基中返回带抖动的测量值。</para>
        ///     <para>Returns a jittered measurement on the host monotonic time base.</para>
        /// </summary>
        public AudioPositionSnapshot GetPositionSnapshot(long generation)
        {
            var raw = _inner.GetPositionSnapshot(generation);
            return raw with { Position = raw.Position + _jitter, SampledAtClockTicks = Time.Now };
        }

        /// <summary>
        ///     <para>启动模拟消费。</para>
        ///     <para>Starts simulated consumption.</para>
        /// </summary>
        public void Start(long generation) => _inner.Start(generation);

        /// <summary>
        ///     <para>暂停模拟消费。</para>
        ///     <para>Pauses simulated consumption.</para>
        /// </summary>
        public void Pause(long generation) => _inner.Pause(generation);

        /// <summary>
        ///     <para>清空模拟队列。</para>
        ///     <para>Discards the simulated queue.</para>
        /// </summary>
        public void Discard(long generation) => _inner.Discard(generation);

        /// <summary>
        ///     <para>等待模拟队列排空。</para>
        ///     <para>Waits for the simulated queue to drain.</para>
        /// </summary>
        public Task DrainAsync(long generation, CancellationToken cancellationToken = default) =>
            _inner.DrainAsync(generation, cancellationToken);

        /// <summary>
        ///     <para>记录完成的设备关闭。</para>
        ///     <para>Counts completed device closes.</para>
        /// </summary>
        public async ValueTask CloseAsync(long generation)
        {
            await _inner.CloseAsync(generation);
            Closes++;
        }
    }
}
