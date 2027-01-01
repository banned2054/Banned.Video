using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>离线验证两条解码路径的背压、末尾和包所有权。</para>
///     <para>Verifies backpressure, end conditions and packet ownership on two offline decode paths.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DualStreamTests
{
    private static readonly PcmFormat Mono = new(48000, PcmLayout.Mono, PcmEncoding.Int16);

    /// <summary>
    ///     <para>单帧文件无需等待入队，末帧交付阻塞仍须触发排空超时并回收资源。</para>
    ///     <para>A single frame fits immediately but blocked final delivery must still time out and release resources.</para>
    /// </summary>
    [Test]
    public void EofTimeoutCancelsBlockedDelivery()
    {
        string path = M8MediaSamples.S01SingleFrame();
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaAvReader(new PacketLimits(TimeoutMs: 300));
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var blocked = new ManualResetEventSlim();
        bool exited = false;
        var error = Assert.Throws<InvalidDataException>(() => reader.Run(path, Mono, (_, token) =>
        {
            try { blocked.Wait(token); }
            finally { exited = true; }
        }, (_, _) => Assert.Fail(), watchdog.Token));
        Assert.That(error!.Message, Does.Contain("EOF drain stall stream=0").And.Contain("idleMs="));
        Assert.That(exited, Is.True);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>封口和释放均拒绝写入，失败时包仍归调用方。</para>
    ///     <para>Completion and disposal both reject writes and leave the packet with its caller.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ClosedQueueRejectsPackets(bool dispose)
    {
        using var demux = new MediaDemuxer();
        var opened = demux.Open(M8MediaSamples.S01SingleFrame(), default);
        Assert.That(demux.ReadPacket(default), Is.EqualTo(0));
        using var packet = demux.DetachPacket();
        using var queue = new MediaPacketQueue(new PacketLimits(), default);
        if (dispose) queue.Dispose();
        else queue.Complete();
        int baseline = MediaNativeObjectTracker.LiveCount;
        Assert.Throws<InvalidOperationException>(() => queue.Put(packet, opened.Tracks!.Tracks[0]));
        Assert.That(queue.Take(), Is.Null);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>视频停在首帧时音频仍能补给，恢复后逐字节核对长音轨。</para>
    ///     <para>Audio advances while video holds frame one and the entire longer audio track matches byte for byte.</para>
    /// </summary>
    [Test]
    public void BlockedVideoStillAllowsAudioProgress()
    {
        string path = M8MediaSamples.S02LongAudio();
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var signal = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var reader = new MediaAvReader();
        using var actual = new MemoryStream();
        int frames = 0;
        reader.Run(path, Mono, (frame, token) =>
        {
            using (frame)
            {
                if (++frames == 1) signal.Wait(token);
            }
        }, (block, _) =>
        {
            actual.Write(block.Samples);
            if (actual.Length >= 48000) signal.Set();
        }, timeout.Token);
        Assert.That(frames, Is.EqualTo(50));
        Assert.That(actual.Length, Is.EqualTo(144000 * 2));
        Assert.That(reader.AudioDecoderCount, Is.EqualTo(1));
        Assert.That(reader.AudioCorruptionCount, Is.Zero);

        using (var demux = new MediaDemuxer())
        {
            Assert.That(demux.Open(path, default).Succeeded, Is.True);
            using var decoder = demux.OpenAudio(Mono, out _)!;
            using var expected = new MemoryStream();
            Action<DecodedAudioBlock> append = block => expected.Write(block.Samples);
            long packets = 0;
            while (demux.ReadPacket(default) is int stream)
            {
                if (stream == decoder.StreamIndex)
                {
                    packets++;
                    decoder.DecodePacket(append);
                }
                demux.UnrefPacket();
            }
            decoder.Drain(append);
            Assert.That(reader.AudioPackets, Is.EqualTo(packets));
            Assert.That(expected.ToArray().AsSpan().SequenceEqual(actual.ToArray()), Is.True);
        }
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>极短音轨结束后仍提交完整视频，托管源保留代次和协商格式。</para>
    ///     <para>Video completes after short audio while the managed source preserves generation and negotiated format.</para>
    /// </summary>
    [Test]
    public void ShortAudioDoesNotTruncateVideo()
    {
        string video = M8MediaSamples.S02Video();
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mkv");
        try
        {
            M8MediaSamples.Run(["-i", video, "-f", "lavfi", "-i", "sine=sample_rate=48000:duration=0.25",
                                "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "pcm_s16le", path]);
            using var source = new MediaAvSource();
            var target = new AudioFormat(48000, 2, AudioSampleFormat.Float32);
            int frames = 0, samples = 0;
            bool valid = true;
            source.Run(path, 7, target, (frame, _) =>
            {
                frame.Dispose();
                frames++;
            }, (block, _) =>
            {
                using (block)
                {
                    valid &= block.Generation == 7 && block.Format == target &&
                             block.GetFrames(0).Length == block.FrameCount * target.BytesPerFrame;
                    samples += block.FrameCount;
                }
            }, default);
            Assert.That(valid, Is.True);
            Assert.That(frames, Is.EqualTo(50));
            Assert.That(samples, Is.EqualTo(12000));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    ///     <para>无音轨时不打开音频解码器且不产生块。</para>
    ///     <para>Video-only input opens no audio decoder and emits no blocks.</para>
    /// </summary>
    [Test]
    public void NoAudioOpensNoDecoder()
    {
        using var reader = new MediaAvReader();
        int frames = 0;
        reader.Run(M8MediaSamples.S01EightFrames(), Mono, (frame, _) =>
        {
            frame.Dispose();
            frames++;
        }, (_, _) => throw new InvalidOperationException(), default);
        Assert.That(frames, Is.EqualTo(8));
        Assert.That(reader.AudioDecoderCount, Is.Zero);
        Assert.That(reader.AudioPackets, Is.Zero);
    }

    /// <summary>
    ///     <para>保留音轨类型和容器长度，仅替换副本的编码标识以验证显式降级。</para>
    ///     <para>Preserves track type and container size while replacing only the copied codec identifier to test explicit fallback.</para>
    /// </summary>
    [Test]
    public void UnknownAudioRequiresOptInFallback()
    {
        byte[] bytes = File.ReadAllBytes(M8MediaSamples.S02AudioVideo());
        int index = bytes.AsSpan().IndexOf("A_PCM/INT/LIT"u8);
        Assert.That(index, Is.GreaterThanOrEqualTo(0));
        "A_UNSUPPORTED"u8.CopyTo(bytes.AsSpan(index));
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mkv");
        int baseline = MediaNativeObjectTracker.LiveCount;
        try
        {
            File.WriteAllBytes(path, bytes);
            using var strict = new MediaAvReader();
            Assert.Throws<InvalidDataException>(() =>
                strict.Run(path, Mono, (frame, _) => frame.Dispose(), (_, _) => Assert.Fail(), default));
            Assert.That(strict.AudioFailure, Is.EqualTo(MediaErrorKind.NoDecoder));
            using var fallback = new MediaAvReader();
            int frames = 0;
            fallback.Run(path, Mono, (frame, _) =>
            {
                frame.Dispose();
                frames++;
            }, (_, _) => Assert.Fail(), default, allowSilentFallback: true);
            Assert.That(frames, Is.EqualTo(50));
            Assert.That(fallback.AudioFailure, Is.EqualTo(MediaErrorKind.NoDecoder));
            Assert.That(fallback.AudioDecoderCount, Is.Zero);
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    ///     <para>停止消费后满队列必须明确报错，单包超出字节或时长上限同样拒绝。</para>
    ///     <para>A full stalled queue fails explicitly as do single packets over byte or duration limits.</para>
    /// </summary>
    [TestCase(1, 16777216, 2000)]
    [TestCase(256, 16777216, 100)]
    [TestCase(256, 1, 2000)]
    [TestCase(256, 16777216, 1)]
    public void LimitsReportStall(int packets, int bytes, int milliseconds)
    {
        string path = M8MediaSamples.S02LongAudio();
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaAvReader(new PacketLimits(packets, bytes, milliseconds, 300));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var blocked = new ManualResetEventSlim();
        var error = Assert.Throws<InvalidDataException>(() =>
            reader.Run(path, Mono, (frame, _) => frame.Dispose(), (_, token) => blocked.Wait(token), timeout.Token));
        Assert.That(error!.Message, Does.Contain("Demux stall stream=").And.Contain("packets=")
                                       .And.Contain("bytes=").And.Contain("spanMs=").And.Contain("idleMs="));
        if (packets == 1) Assert.That(reader.AudioPackets, Is.EqualTo(2));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>取消或外部释放打断满队列等待和阻塞交付，归还正在消费与排队中的包。</para>
    ///     <para>Cancellation or external disposal interrupts blocked delivery and full queues and releases all packets.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancelDuringBackpressure(bool dispose)
    {
        string path = M8MediaSamples.S02LongAudio();
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var reader = new MediaAvReader(new PacketLimits(Packets: 1));
        using var blocked = new ManualResetEventSlim();
        Task run = Task.Run(() => reader.Run(path, Mono, (frame, _) => frame.Dispose(),
                                             (_, token) => blocked.Wait(token), stop.Token));
        Assert.That(SpinWait.SpinUntil(() => reader.AudioPackets == 2, TimeSpan.FromSeconds(3)), Is.True);
        if (dispose) reader.Dispose();
        else stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await run.WaitAsync(TimeSpan.FromSeconds(3)));
        reader.Dispose();
        reader.Dispose();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>下游抛出异常时保留根因，终止另一轨并清空队列。</para>
    ///     <para>Preserves downstream failure and stops the other track while reclaiming the queues.</para>
    /// </summary>
    [Test]
    public void CallbackFailureReclaimsPackets()
    {
        string path = M8MediaSamples.S02LongAudio();
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaAvReader();
        var failure = new IOException("consumer failed");
        var actual = Assert.Throws<IOException>(() =>
            reader.Run(path, Mono, (_, _) => throw failure, (_, _) => { }, default));
        Assert.That(actual, Is.SameAs(failure));
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }
}
