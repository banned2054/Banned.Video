using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>离线验证音频时间戳重锚容差（5 ms）、44.1 kHz MKV AAC 量化抖动连续性、单重采样器波形等价性与真实间断重锚回归。</para>
///     <para>Offline regression tests for the 5 ms audio timestamp reanchor tolerance, 44.1 kHz MKV AAC quantized jitter continuity, continuous resampler equivalence and real discontinuity reanchoring.</para>
/// </summary>
[TestFixture]
public sealed class AudioContinuityTests
{
    private static readonly PcmFormat Source44kFltp = new(44100, PcmLayout.Stereo, PcmEncoding.Float32, true);
    private static readonly PcmFormat Target48kFlt = new(48000, PcmLayout.Stereo, PcmEncoding.Float32, false);
    private static readonly AudioFormat Managed48kFlt = new(48000, 2, AudioSampleFormat.Float32);

    /// <summary>
    ///     <para>按真实 MKV 毫秒时间基（含 -2.02 ms 负向抖动）连续输入 1,400 包（32.5 s）44.1 kHz AAC 帧，验证零错误重锚、零补静音与零裁重叠。</para>
    ///     <para>Feeds 1,400 frames (32.5 s) of 44.1 kHz AAC with MKV millisecond quantization and -2.02 ms jitter, verifying zero false reanchors, zero inserted silence and zero trimmed overlap.</para>
    /// </summary>
    [Test]
    public async Task Mkv44100AacQuantizedJitter_32Seconds_ZeroReanchorsAndZeroCoordinatorEdits()
    {
        var clock = new ManualPlaybackClock();
        var output = new SinkAudioOutput();
        await output.OpenAsync(1, Managed48kFlt);
        await using var coordinator = new AudioPlaybackCoordinator<DummyFrame>(
            output, 1, Managed48kFlt, new EmptyFrameSource(), new DummySubmitter(), clock, 0, new PlaybackCoreOptions());
        using var writer = new AudioSegmentWriter(Target48kFlt, numerator: 1, denominator: 1000, start: 0);

        byte[][] planes = [new byte[1024 * sizeof(float)], new byte[1024 * sizeof(float)]];
        MemoryMarshal.Cast<byte, float>(planes[0].AsSpan()).Fill(0.25f);
        MemoryMarshal.Cast<byte, float>(planes[1].AsSpan()).Fill(0.25f);

        Action<DecodedAudioBlock> feed = block =>
        {
            using var managed = new AudioBlock(1, TimeSpan.FromTicks(block.PtsTicks), Managed48kFlt, block.Samples);
            int written = coordinator.TryWrite(managed);
            Assert.That(written, Is.EqualTo(managed.FrameCount));
        };

        const int packets = 1400;
        for (int i = 0; i < packets; i++)
        {
            long quantizedMs = (long)Math.Floor(i * 1024.0 * 1000.0 / 44100.0);
            // 每隔 9 包注入 -2 ms 负向抖动，复现真实 MKV 44.1 kHz AAC 的 -2.02 ms 残差模式
            if (i > 0 && i % 9 == 0) quantizedMs -= 2;
            writer.Write(Source44kFltp, planes, 1024, quantizedMs, feed);
        }
        writer.Flush(feed);

        Assert.That(writer.TimestampReanchorCount, Is.EqualTo(0));
        double maxResidualMs = writer.MaxTimestampResidualTicks / (double)TimeSpan.TicksPerMillisecond;
        Assert.That(maxResidualMs, Is.GreaterThan(1.5).And.LessThanOrEqualTo(3.5));
        Assert.That(coordinator.InsertedSilenceFrames, Is.EqualTo(0));
        Assert.That(coordinator.SkippedOverlapFrames, Is.EqualTo(0));
    }

    /// <summary>
    ///     <para>44.1 kHz 双声道连续正弦波经 MKV 量化抖动 PTS 送入 AudioSegmentWriter，输出应与单一连续 AudioResampler 逐样本等价。</para>
    ///     <para>Verifies a continuous 44.1 kHz stereo sine wave with MKV quantized PTS through AudioSegmentWriter matches a single continuous AudioResampler sample-for-sample.</para>
    /// </summary>
    [Test]
    public void ContinuousSineWave_MkvQuantizedPts_MatchesSingleContinuousResampler()
    {
        const int packets = 300;
        const int framesPerPacket = 1024;
        var referenceSamples = new List<float>(packets * 1200 * 2);
        var writerSamples = new List<float>(packets * 1200 * 2);

        using var reference = new AudioResampler(Source44kFltp, Target48kFlt);
        using var writer = new AudioSegmentWriter(Target48kFlt, numerator: 1, denominator: 1000, start: 0);

        byte[][] planes = [new byte[framesPerPacket * sizeof(float)], new byte[framesPerPacket * sizeof(float)]];
        Span<float> left = MemoryMarshal.Cast<byte, float>(planes[0].AsSpan());
        Span<float> right = MemoryMarshal.Cast<byte, float>(planes[1].AsSpan());

        Action<DecodedAudioBlock> collectWriter = block =>
        {
            ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(block.Samples);
            for (int j = 0; j < floats.Length; j++) writerSamples.Add(floats[j]);
        };

        for (int p = 0; p < packets; p++)
        {
            for (int s = 0; s < framesPerPacket; s++)
            {
                double t = (p * (long)framesPerPacket + s) / 44100.0;
                left[s] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 440.0 * t));
                right[s] = (float)(0.5 * Math.Cos(2.0 * Math.PI * 440.0 * t));
            }

            byte[][] refBuf = [new byte[reference.Capacity(framesPerPacket) * Target48kFlt.Stride]];
            int refFrames = reference.Convert(planes, framesPerPacket, refBuf);
            ReadOnlySpan<float> refFloats = MemoryMarshal.Cast<byte, float>(refBuf[0].AsSpan(0, refFrames * Target48kFlt.Stride));
            for (int j = 0; j < refFloats.Length; j++) referenceSamples.Add(refFloats[j]);

            long ptsMs = (long)Math.Floor(p * 1024.0 * 1000.0 / 44100.0);
            if (p > 0 && p % 7 == 0) ptsMs -= 2;
            writer.Write(Source44kFltp, planes, framesPerPacket, ptsMs, collectWriter);
        }

        while (true)
        {
            byte[][] flushBuf = [new byte[reference.Capacity(0) * Target48kFlt.Stride]];
            int flushed = reference.Flush(flushBuf);
            if (flushed == 0) break;
            ReadOnlySpan<float> refFloats = MemoryMarshal.Cast<byte, float>(flushBuf[0].AsSpan(0, flushed * Target48kFlt.Stride));
            for (int j = 0; j < refFloats.Length; j++) referenceSamples.Add(refFloats[j]);
        }
        writer.Flush(collectWriter);

        Assert.That(writer.TimestampReanchorCount, Is.EqualTo(0));
        Assert.That(writerSamples.Count, Is.EqualTo(referenceSamples.Count));
        float maxDiff = 0f;
        for (int i = 0; i < referenceSamples.Count; i++)
        {
            float diff = Math.Abs(writerSamples[i] - referenceSamples[i]);
            if (diff > maxDiff) maxDiff = diff;
        }
        Assert.That(maxDiff, Is.LessThan(1e-6f));
    }

    /// <summary>
    ///     <para>注入 +20 ms、-20 ms 与 +250 ms 真实时间戳跳变，验证仍准确触发重锚并在协调器中正确补静音与裁重叠。</para>
    ///     <para>Injects +20 ms, -20 ms and +250 ms real timestamp discontinuities and verifies reanchoring plus coordinator silence insertion and overlap trimming.</para>
    /// </summary>
    [Test]
    public async Task RealTimestampDiscontinuities_TriggerReanchorAndCoordinatorGapHandling()
    {
        var clock = new ManualPlaybackClock();
        var output = new SinkAudioOutput();
        await output.OpenAsync(1, Managed48kFlt);
        await using var coordinator = new AudioPlaybackCoordinator<DummyFrame>(
            output, 1, Managed48kFlt, new EmptyFrameSource(), new DummySubmitter(), clock, 0, new PlaybackCoreOptions());
        using var writer = new AudioSegmentWriter(Target48kFlt, numerator: 1, denominator: 1000, start: 0);

        byte[][] planes = [new byte[1024 * sizeof(float)], new byte[1024 * sizeof(float)]];
        MemoryMarshal.Cast<byte, float>(planes[0].AsSpan()).Fill(0.2f);
        MemoryMarshal.Cast<byte, float>(planes[1].AsSpan()).Fill(0.2f);

        Action<DecodedAudioBlock> feed = block =>
        {
            using var managed = new AudioBlock(1, TimeSpan.FromTicks(block.PtsTicks), Managed48kFlt, block.Samples);
            int offset = 0;
            while (offset < managed.FrameCount)
                offset += coordinator.TryWrite(managed, offset);
        };

        long offsetMs = 0;
        for (int i = 0; i < 40; i++)
        {
            if (i == 10) offsetMs += 20;
            else if (i == 20) offsetMs -= 20;
            else if (i == 30) offsetMs += 250;
            long ptsMs = (long)Math.Round(i * 1024.0 * 1000.0 / 44100.0) + offsetMs;
            writer.Write(Source44kFltp, planes, 1024, ptsMs, feed);
        }
        writer.Flush(feed);

        Assert.That(writer.TimestampReanchorCount, Is.EqualTo(3));
        Assert.That(coordinator.InsertedSilenceFrames, Is.GreaterThan(0));
        Assert.That(coordinator.SkippedOverlapFrames, Is.GreaterThan(0));
    }

    /// <summary>
    ///     <para>在设备每次仅接收部分帧的背压下，验证前向空洞补静音与反向重叠裁剪计数均精确无重复累计。</para>
    ///     <para>Verifies exact InsertedSilenceFrames and SkippedOverlapFrames counts without double counting under partial-write backpressure.</para>
    /// </summary>
    [Test]
    public async Task PartialWriteBackpressure_TracksExactInsertedSilenceAndSkippedOverlapFrames()
    {
        var clock = new ManualPlaybackClock();
        var output = new SinkAudioOutput { MaxAcceptPerCall = 128 };
        await output.OpenAsync(1, Managed48kFlt);
        await using var coordinator = new AudioPlaybackCoordinator<DummyFrame>(
            output, 1, Managed48kFlt, new EmptyFrameSource(), new DummySubmitter(), clock, 0, new PlaybackCoreOptions());

        static long TicksAt(long frames) => (long)((Int128)frames * TimeSpan.TicksPerSecond / 48000);
        byte[] pcm1000 = new byte[1000 * Managed48kFlt.BytesPerFrame];
        byte[] pcm300 = new byte[300 * Managed48kFlt.BytesPerFrame];

        static void WriteAll(AudioPlaybackCoordinator<DummyFrame> coord, AudioBlock block)
        {
            int offset = 0;
            int guard = 0;
            while (offset < block.FrameCount)
            {
                int accepted = coord.TryWrite(block, offset);
                offset += accepted;
                Assert.That(++guard, Is.LessThan(200), "背压重试循环超出预期上限。");
            }
        }

        // 首块写入 1000 帧（t = 0）
        using (var first = new AudioBlock(1, TimeSpan.Zero, Managed48kFlt, pcm1000))
            WriteAll(coordinator, first);
        Assert.That(coordinator.InsertedSilenceFrames, Is.EqualTo(0));
        Assert.That(coordinator.SkippedOverlapFrames, Is.EqualTo(0));

        // 注入精确 6000 帧（125 ms，跨多轮 80 ms 静音块且受 128 帧背压切分）的前向空洞，再写入 1000 帧
        using (var gapped = new AudioBlock(1, TimeSpan.FromTicks(TicksAt(7000)), Managed48kFlt, pcm1000))
            WriteAll(coordinator, gapped);
        Assert.That(coordinator.InsertedSilenceFrames, Is.EqualTo(6000));
        Assert.That(coordinator.SkippedOverlapFrames, Is.EqualTo(0));

        // 注入精确 350 帧部分重叠（起点 7650 < 当前 8000），剩余 650 帧受 128 帧背压分多轮写入，验证重叠仅计数一次
        using (var partialOverlap = new AudioBlock(1, TimeSpan.FromTicks(TicksAt(7650)), Managed48kFlt, pcm1000))
            WriteAll(coordinator, partialOverlap);
        Assert.That(coordinator.SkippedOverlapFrames, Is.EqualTo(350));
        Assert.That(coordinator.InsertedSilenceFrames, Is.EqualTo(6000));

        // 注入完全重叠块（300 帧均早于当前 8650），单次调用全量跳过并精确累计
        using (var fullOverlap = new AudioBlock(1, TimeSpan.FromTicks(TicksAt(8000)), Managed48kFlt, pcm300))
            Assert.That(coordinator.TryWrite(fullOverlap), Is.EqualTo(300));
        Assert.That(coordinator.SkippedOverlapFrames, Is.EqualTo(650));
        Assert.That(coordinator.InsertedSilenceFrames, Is.EqualTo(6000));
    }

    /// <summary>
    ///     <para>用于纯音频协调器离线测试的占位视频帧。</para>
    ///     <para>Placeholder video frame for offline audio coordinator tests.</para>
    /// </summary>
    private sealed class DummyFrame : IDisposable
    {
        /// <summary>
        ///     <para>无操作释放。</para>
        ///     <para>No-op disposal.</para>
        /// </summary>
        public void Dispose() { }
    }

    /// <summary>
    ///     <para>始终立即返回流结束的空视频帧源。</para>
    ///     <para>Empty video frame source that immediately reports end of stream.</para>
    /// </summary>
    private sealed class EmptyFrameSource : IFrameSource<DummyFrame>
    {
        /// <summary>
        ///     <para>返回打开成功。</para>
        ///     <para>Returns a successful open result.</para>
        /// </summary>
        public FrameSourceOpenResult Open(CancellationToken cancellationToken) => new() { Succeeded = true };

        /// <summary>
        ///     <para>直接返回流尾状态。</para>
        ///     <para>Immediately returns end-of-stream status.</para>
        /// </summary>
        public FrameSourceReadResult<DummyFrame> ReadNext(CancellationToken cancellationToken) => new() { Status = FrameSourceStatus.EndOfStream };

        /// <summary>
        ///     <para>无操作释放。</para>
        ///     <para>No-op disposal.</para>
        /// </summary>
        public void Dispose() { }
    }

    /// <summary>
    ///     <para>始终接受提交的占位帧提交端。</para>
    ///     <para>Placeholder frame submitter that always accepts submissions.</para>
    /// </summary>
    private sealed class DummySubmitter : IFrameSubmitter<DummyFrame>
    {
        /// <summary>
        ///     <para>直接返回已接受状态。</para>
        ///     <para>Immediately returns Accepted status.</para>
        /// </summary>
        public FrameSubmitResult Submit(DummyFrame frame, long frameIndex) => new() { Status = FrameSubmitStatus.Accepted };
    }

    /// <summary>
    ///     <para>纯内存零声卡音频输出接收端，用于离线测试协调器补静音与裁重叠行为。</para>
    ///     <para>In-memory sink audio output without hardware access for offline coordinator gap and overlap tests.</para>
    /// </summary>
    private sealed class SinkAudioOutput : IAudioOutput
    {
        private AudioFormat _format;

        /// <summary>
        ///     <para>单次 TryWrite 最多接收的帧数上限，用于模拟部分写入背压。</para>
        ///     <para>Maximum frames accepted per TryWrite call for simulating partial-write backpressure.</para>
        /// </summary>
        internal int MaxAcceptPerCall { get; set; } = int.MaxValue;

        /// <summary>
        ///     <para>按请求格式记录并返回协商格式。</para>
        ///     <para>Records and returns the requested format as negotiated.</para>
        /// </summary>
        public ValueTask<AudioFormat> OpenAsync(long generation, AudioFormat requested, CancellationToken cancellationToken = default)
        {
            _format = requested;
            return ValueTask.FromResult(requested);
        }

        /// <summary>
        ///     <para>按单次上限同步接收剩余帧。</para>
        ///     <para>Synchronously accepts remaining frames up to MaxAcceptPerCall.</para>
        /// </summary>
        public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0) =>
            new(Math.Min(block.FrameCount - frameOffset, MaxAcceptPerCall));

        /// <summary>
        ///     <para>无操作启动。</para>
        ///     <para>No-op start.</para>
        /// </summary>
        public void Start(long generation) { }

        /// <summary>
        ///     <para>无操作暂停。</para>
        ///     <para>No-op pause.</para>
        /// </summary>
        public void Pause(long generation) { }

        /// <summary>
        ///     <para>无操作丢弃。</para>
        ///     <para>No-op discard.</para>
        /// </summary>
        public void Discard(long generation) { }

        /// <summary>
        ///     <para>立即返回已完成的排空任务。</para>
        ///     <para>Immediately returns a completed drain task.</para>
        /// </summary>
        public Task DrainAsync(long generation, CancellationToken cancellationToken = default) => Task.CompletedTask;

        /// <summary>
        ///     <para>返回零位置有效设备时钟快照。</para>
        ///     <para>Returns a valid zero-position device clock snapshot.</para>
        /// </summary>
        public AudioPositionSnapshot GetPositionSnapshot(long generation) =>
            new(generation, 0, _format.SampleRate, 0, true, AudioClockReliability.DeviceTimestamp, "Sink", TimeSpan.Zero, false, 0);

        /// <summary>
        ///     <para>无操作异步关闭。</para>
        ///     <para>No-op asynchronous close.</para>
        /// </summary>
        public ValueTask CloseAsync(long generation) => ValueTask.CompletedTask;
    }
}
