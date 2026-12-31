using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证有界 PCM 队列的帧顺序、所有权与欠载统计。</para>
///     <para>Verifies frame order, ownership and underrun accounting in the bounded PCM queue.</para>
/// </summary>
[TestFixture]
public sealed class PcmRingBufferTests
{
    private static readonly AudioFormat Stereo = new(48000, 2, AudioSampleFormat.Int16);

    /// <summary>
    ///     <para>非二次幂容量下跨尾写入与读取，满时保留调用方尾部。</para>
    ///     <para>Wraps both writes and reads at a non-power-of-two capacity, retaining the caller's tail when full.</para>
    /// </summary>
    [Test]
    public void PartialWritesAndReadsWrapInOrder()
    {
        var ring = new PcmRingBuffer(Stereo, 3);
        int[] source = [1, 2, 3, 4, 5, 6];
        Span<byte> input = MemoryMarshal.AsBytes(source.AsSpan());
        int[] output = new int[3];
        Span<byte> destination = MemoryMarshal.AsBytes(output.AsSpan());

        Assert.That(ring.Write(input[..8]), Is.EqualTo(2));
        Assert.That(ring.Read(destination[..4]), Is.EqualTo(new PcmReadResult(1, 0)));
        Assert.That(output[0], Is.EqualTo(1));
        Assert.That(ring.Write(input[8..]), Is.EqualTo(2));
        Assert.That(ring.Write(input[16..]), Is.Zero);
        Assert.That(ring.Read(destination), Is.EqualTo(new PcmReadResult(3, 0)));
        Assert.That(output, Is.EqualTo(new[] { 2, 3, 4 }));

        Assert.That(ring.Write(input[16..]), Is.EqualTo(2));
        source.AsSpan().Clear();
        Assert.That(ring.Read(destination), Is.EqualTo(new PcmReadResult(2, 1)));
        Assert.That(output, Is.EqualTo(new[] { 5, 6, 0 }));
    }

    /// <summary>
    ///     <para>内容静音仍占有效帧，空读只累计实际缺口。</para>
    ///     <para>Recorded silence counts as content and only actual shortages accumulate.</para>
    /// </summary>
    [Test]
    public void SilenceDiffersFromUnderrun()
    {
        var ring = new PcmRingBuffer(Stereo, 1);
        byte[] output = new byte[12];
        Array.Fill(output, byte.MaxValue);
        Assert.That(ring.Write([]), Is.Zero);
        Assert.That(ring.Write(new byte[4]), Is.EqualTo(1));
        Assert.That(ring.Read([]), Is.EqualTo(default(PcmReadResult)));
        Assert.That(ring.Read(output), Is.EqualTo(new PcmReadResult(1, 2)));
        Assert.That(output, Is.All.Zero);
        Array.Fill(output, byte.MaxValue);
        Assert.That(ring.Read(output), Is.EqualTo(new PcmReadResult(0, 3)));
        Assert.That(output, Is.All.Zero);
        Assert.That(ring.UnderrunFrames, Is.EqualTo(5));
    }

    /// <summary>
    ///     <para>丢弃保留统计，重置清空统计，两者均可复用。</para>
    ///     <para>Discard preserves statistics, reset clears them and both allow reuse.</para>
    /// </summary>
    [Test]
    public void QuiescentControlsInvalidateOldContent()
    {
        var ring = new PcmRingBuffer(Stereo, 1);
        byte[] frame = [1, 2, 3, 4];
        byte[] output = new byte[4];
        ring.Read(output);
        ring.Write(frame);
        ring.Discard();
        Assert.That(ring.UnderrunFrames, Is.EqualTo(1));
        Assert.That(ring.Read(output).ContentFrames, Is.Zero);
        Assert.That(ring.Write(frame), Is.EqualTo(1));
        ring.Reset();
        Assert.That(ring.UnderrunFrames, Is.Zero);
        Assert.That(ring.Read(output).ContentFrames, Is.Zero);
        Assert.That(ring.Write(frame), Is.EqualTo(1));
        Assert.That(ring.Read(output).ContentFrames, Is.EqualTo(1));
        Assert.That(output, Is.EqualTo(frame));
    }

    /// <summary>
    ///     <para>拒绝无效容量、非交错格式和残帧，异常不改变队列。</para>
    ///     <para>Rejects invalid capacity, planar formats and partial frames without mutating the queue.</para>
    /// </summary>
    [Test]
    public void ValidatesBeforePublishing()
    {
        var planar = new AudioFormat(48000, 2, AudioSampleFormat.Float32, false);
        Assert.Throws<ArgumentException>(() => new PcmRingBuffer(default, 1));
        Assert.Throws<ArgumentException>(() => new PcmRingBuffer(planar, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PcmRingBuffer(Stereo, 0));
        Assert.Throws<OverflowException>(() => new PcmRingBuffer(Stereo, int.MaxValue / 3));
        var ring = new PcmRingBuffer(Stereo, 2);
        Assert.Throws<ArgumentException>(() => ring.Write(new byte[5]));
        ring.Write([1, 2, 3, 4]);
        Assert.Throws<ArgumentException>(() => ring.Read(new byte[7]));
        byte[] output = new byte[4];
        Assert.That(ring.Read(output).ContentFrames, Is.EqualTo(1));
        Assert.That(output, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        Assert.That(ring.UnderrunFrames, Is.Zero);
    }

    /// <summary>
    ///     <para>双线程以不同批量跨多圈传输，核对每个序号。</para>
    ///     <para>Transfers unequal batches across many laps on two threads and checks every sequence number.</para>
    /// </summary>
    [Test]
    public async Task SingleProducerAndConsumerPreserveSequence()
    {
        const int count = 50000;
        var ring = new PcmRingBuffer(Stereo, 17);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int[] source = Enumerable.Range(1, count).ToArray();
        int[] received = new int[count];
        Task producer = Task.Factory.StartNew(() =>
        {
            int index = 0;
            while (index < count)
            {
                timeout.Token.ThrowIfCancellationRequested();
                Span<int> batch = source.AsSpan(index, Math.Min(11, count - index));
                int written = ring.Write(MemoryMarshal.AsBytes(batch));
                index += written;
                if (written == 0) Thread.Yield();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task consumer = Task.Factory.StartNew(() =>
        {
            int index = 0;
            while (index < count)
            {
                timeout.Token.ThrowIfCancellationRequested();
                Span<int> batch = received.AsSpan(index, Math.Min(7, count - index));
                var result = ring.Read(MemoryMarshal.AsBytes(batch));
                index += result.ContentFrames;
                if (result.ContentFrames == 0) Thread.Yield();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await Task.WhenAll(producer, consumer);
        Assert.That(received, Is.EqualTo(source));
    }

    /// <summary>
    ///     <para>含回绕和欠载的稳态传输不产生托管分配。</para>
    ///     <para>Steady transfers including wraparound and underruns allocate no managed memory.</para>
    /// </summary>
    [Test]
    public void SteadyTransfersAllocateNothing()
    {
        var ring = new PcmRingBuffer(Stereo, 7);
        Span<byte> data = stackalloc byte[32];
        ring.Write(data);
        ring.Read(data);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
        {
            ring.Write(data[..20]);
            ring.Read(data);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
        Assert.That(ring.UnderrunFrames, Is.EqualTo(30001));
    }
}
