using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>离线解码真实音频包并验证分段样本边界。</para>
///     <para>Decodes real audio packets offline and verifies segment sample boundaries.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class MediaAudioDecoderTests
{
    private static readonly PcmFormat Mono = new(48000, PcmLayout.Mono, PcmEncoding.Int16);

    /// <summary>
    ///     <para>仅供测试标记当前借用包损坏。</para>
    ///     <para>Marks the currently borrowed packet for test corruption only.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_packet")]
    private static extern ref nint Packet(MediaDemuxer demuxer);

    /// <summary>
    ///     <para>读取选中流，归还所有包，交付结果在会话释放后仍可读。</para>
    ///     <para>Reads the selected stream, returns all packets and keeps results readable after disposal.</para>
    /// </summary>
    private static List<DecodedAudioBlock> Decode(string path, PcmFormat format, bool corruptFirst = false)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var demux = new MediaDemuxer();
        var opened = demux.Open(path, default);
        Assert.That(opened.Succeeded, Is.True, opened.Error.Message);
        using var decoder = demux.OpenAudio(format, out var selection);
        Assert.That(decoder, Is.Not.Null);
        Assert.That(decoder!.StreamIndex, Is.EqualTo(selection.SelectedIndex));
        List<DecodedAudioBlock> result = [];
        bool injected = false;
        while (demux.ReadPacket(default) is int index)
        {
            try
            {
                if (index != decoder.StreamIndex) continue;
                if (corruptFirst && !injected)
                {
                    int flags = (int)Marshal.OffsetOf<AVPacket>(nameof(AVPacket.flags));
                    Marshal.WriteInt32(Packet(demux), flags, demux.Flags | ffmpeg.AV_PKT_FLAG_CORRUPT);
                    injected = true;
                }
                decoder.DecodePacket(result.Add);
            }
            finally
            {
                demux.UnrefPacket();
            }
        }

        decoder.Drain(result.Add);
        int count = result.Count;
        decoder.Drain(result.Add);
        Assert.That(result, Has.Count.EqualTo(count));
        Assert.That(decoder.CorruptPackets, Is.EqualTo(corruptFirst ? 1 : 0));
        Assert.That(decoder.CorruptFrames, Is.Zero);
        decoder.Dispose();
        decoder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => decoder.Drain(result.Add));
        demux.Dispose();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        return result;
    }

    /// <summary>
    ///     <para>无音轨不创建上下文，有音轨时仅跳过显式损坏的包。</para>
    ///     <para>No context for video-only input and only the explicitly corrupt packet is skipped.</para>
    /// </summary>
    [Test]
    public void MissingAudioAndCorruptPacket()
    {
        using (var demux = new MediaDemuxer())
        {
            Assert.That(demux.Open(M8MediaSamples.S01EightFrames(), default).Succeeded, Is.True);
            int baseline = MediaNativeObjectTracker.LiveCount;
            Assert.That(demux.OpenAudio(Mono, out var selection), Is.Null);
            Assert.That(selection.Failure, Is.EqualTo(MediaErrorKind.None));
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }

        string path = M8MediaSamples.S02LongAudio();
        var complete = Decode(path, Mono);
        var damaged = Decode(path, Mono, true);
        Assert.That(complete.Sum(b => b.FrameCount), Is.EqualTo(144000));
        Assert.That(damaged.Sum(b => b.FrameCount), Is.EqualTo(144000 - complete[0].FrameCount));
        Assert.That(damaged[0].PtsTicks, Is.EqualTo(complete[1].PtsTicks).Within(TimeSpan.TicksPerMillisecond));
        Assert.That(damaged[0].Samples.SequenceEqual(complete[1].Samples), Is.True);
    }

    /// <summary>
    ///     <para>运行时封装已知样本，检查单帧、无损压缩和预留与填充裁剪。</para>
    ///     <para>Muxes known samples to check single-frame input, lossless compression and priming and padding removal.</para>
    /// </summary>
    [TestCase("pcm_s16le", 1)]
    [TestCase("flac", 10001)]
    [TestCase("libopus", 4801)]
    public void EffectiveSampleBoundaries(string codec, int frames)
    {
        M8MediaSamples.RequireCli();
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string raw = Path.Combine(root, "input.raw");
            string path = Path.Combine(root, "sample.mkv");
            short[] samples = new short[frames];
            for (int i = 0; i < frames; i++) samples[i] = (short)(10000 * Math.Cos(i * Math.PI / 48));
            byte[] reference = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
            File.WriteAllBytes(raw, reference);
            M8MediaSamples.Run(["-f", "s16le", "-ar", "48000", "-ac", "1", "-i", raw, "-c:a", codec, path]);
            var blocks = Decode(path, Mono);
            Assert.That(blocks.Sum(b => b.FrameCount), Is.EqualTo(frames));
            Assert.That(blocks[0].IsEstimated, Is.False);
            Assert.That(blocks[0].PtsTicks, Is.EqualTo(0).Within(TimeSpan.TicksPerMillisecond));
            var decoded = blocks.SelectMany(b => b.Samples.ToArray()).ToArray();
            if (codec != "libopus") Assert.That(decoded, Is.EqualTo(reference));
            else
            {
                var signal = MemoryMarshal.Cast<byte, short>(decoded.AsSpan());
                Assert.That(signal[0], Is.GreaterThan(2000));
                Assert.That(signal[^1], Is.GreaterThan(2000));
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    ///     <para>真实多包重采样排空后逐段核对累计时间。</para>
    ///     <para>Checks cumulative time across real resampled packets including the drained tail.</para>
    /// </summary>
    [Test]
    public void ResampledPacketsUseCumulativeBoundaries()
    {
        var target = Mono with { Rate = 44100, Encoding = PcmEncoding.Float32, Layout = PcmLayout.Stereo };
        var blocks = Decode(M8MediaSamples.S02AudioVideo(), target);
        long frames = 0;
        foreach (var block in blocks)
        {
            Assert.That(block.Format, Is.EqualTo(target));
            Assert.That(block.FormatGeneration, Is.EqualTo(1));
            Assert.That(block.Samples.Length, Is.EqualTo(block.FrameCount * target.Stride));
            Assert.That(block.PtsTicks, Is.EqualTo((long)Math.Round(frames * 10000000d / target.Rate)));
            frames += block.FrameCount;
            Assert.That(block.PtsTicks + block.DurationTicks, Is.EqualTo((long)Math.Round(frames * 10000000d / target.Rate)));
        }
        Assert.That(frames, Is.EqualTo(88200));
        Assert.That(blocks[^1].IsResamplerTail, Is.True);
    }

    /// <summary>
    ///     <para>缺失时间使用流起点，首个有效负时间重锚，格式切换前交付旧尾部。</para>
    ///     <para>Missing time uses stream start, first negative timestamp reanchors and old tail precedes format change.</para>
    /// </summary>
    [Test]
    public void FirstValidTimestampAndFormatChange()
    {
        using var writer = new AudioSegmentWriter(Mono, 1, 1000, -300);
        var source = Mono with { Rate = 44100 };
        List<DecodedAudioBlock> blocks = [];
        writer.Write(source, [new byte[8820]], 4410, ffmpeg.AV_NOPTS_VALUE, blocks.Add);
        Assert.That(blocks[0].IsEstimated, Is.True);
        Assert.That(blocks[0].PtsTicks, Is.EqualTo(-3000000));
        writer.Write(source, [new byte[8820]], 4410, -150, blocks.Add);
        Assert.That(blocks[^1].IsEstimated, Is.False);
        Assert.That(blocks[^1].PtsTicks, Is.EqualTo(-1500000));
        writer.Write(Mono, [new byte[20]], 10, -50, blocks.Add);
        writer.Flush(blocks.Add);
        Assert.That(blocks[^2].IsResamplerTail, Is.True);
        Assert.That(blocks[^2].FormatGeneration, Is.EqualTo(1));
        Assert.That(blocks[^2].PtsTicks + blocks[^2].DurationTicks, Is.EqualTo(-500000));
        Assert.That(blocks[^1].FormatGeneration, Is.EqualTo(2));
        Assert.That(blocks[^1].PtsTicks, Is.EqualTo(-500000));
        Assert.That(blocks[^1].FrameCount, Is.EqualTo(10));
    }

    /// <summary>
    ///     <para>跨格式变化且新段缺失 PTS 时，已锚定段保持非估计语义并衔接旧段末尾，未锚定段保持估计语义。</para>
    ///     <para>When format changes with missing PTS, an already-anchored stream stays non-estimated from the previous end while an unanchored stream stays estimated.</para>
    /// </summary>
    [Test]
    public void FormatChangeWithMissingPts_PreservesEstimatedSemantics()
    {
        var source44k = Mono with { Rate = 44100 };

        // 场景 A：首段已有真实 PTS（非估计），跨格式变化后新段缺失 PTS，继续沿已锚定累计时间推进且保持非估计
        using (var anchored = new AudioSegmentWriter(Mono, 1, 1000, 0))
        {
            List<DecodedAudioBlock> blocks = [];
            anchored.Write(source44k, [new byte[8820]], 4410, 100, blocks.Add);
            Assert.That(blocks[^1].IsEstimated, Is.False);
            Assert.That(blocks[^1].FormatGeneration, Is.EqualTo(1));

            anchored.Write(Mono, [new byte[20]], 10, ffmpeg.AV_NOPTS_VALUE, blocks.Add);
            anchored.Flush(blocks.Add);

            DecodedAudioBlock tail = blocks[^2];
            DecodedAudioBlock next = blocks[^1];
            Assert.That(tail.IsResamplerTail, Is.True);
            Assert.That(tail.IsEstimated, Is.False);
            Assert.That(next.FormatGeneration, Is.EqualTo(2));
            Assert.That(next.IsEstimated, Is.False);
            Assert.That(next.PtsTicks, Is.EqualTo(tail.PtsTicks + tail.DurationTicks));
            Assert.That(next.PtsTicks, Is.EqualTo(2_000_000));
        }

        // 场景 B：首段缺失 PTS（估计），跨格式变化后新段仍缺失 PTS，继续保持估计标记并衔接旧段末尾
        using (var estimated = new AudioSegmentWriter(Mono, 1, 1000, 50))
        {
            List<DecodedAudioBlock> blocks = [];
            estimated.Write(source44k, [new byte[8820]], 4410, ffmpeg.AV_NOPTS_VALUE, blocks.Add);
            Assert.That(blocks[^1].IsEstimated, Is.True);

            estimated.Write(Mono, [new byte[20]], 10, ffmpeg.AV_NOPTS_VALUE, blocks.Add);
            estimated.Flush(blocks.Add);

            DecodedAudioBlock tail = blocks[^2];
            DecodedAudioBlock next = blocks[^1];
            Assert.That(next.FormatGeneration, Is.EqualTo(2));
            Assert.That(next.IsEstimated, Is.True);
            Assert.That(next.PtsTicks, Is.EqualTo(tail.PtsTicks + tail.DurationTicks));
            Assert.That(next.PtsTicks, Is.EqualTo(1_500_000));
        }
    }
}
