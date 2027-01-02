using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>使用真实转换库处理离线 PCM，不打开任何设备。</para>
///     <para>Exercises the real converter on offline PCM without opening devices.</para>
/// </summary>
[TestFixture]
public sealed class AudioResamplerTests
{
    private static readonly PcmFormat Mono = new(48000, PcmLayout.Mono, PcmEncoding.Float32);

    /// <summary>
    ///     <para>分配独立的输出平面。</para>
    ///     <para>Allocates independent output planes.</para>
    /// </summary>
    private static byte[][] Allocate(PcmFormat format, int frames)
    {
        var result = new byte[format.Planes][];
        for (int i = 0; i < result.Length; i++) result[i] = new byte[frames * format.Stride];
        return result;
    }

    /// <summary>
    ///     <para>三个编码的恒等转换逐字节保真。</para>
    ///     <para>Identity conversion preserves every byte for all three encodings.</para>
    /// </summary>
    [Test]
    public void IdentityPreservesSamples()
    {
        foreach (var encoding in new[] { PcmEncoding.Int16, PcmEncoding.Int32, PcmEncoding.Float32 })
        {
            var format = Mono with { Encoding = encoding, Layout = PcmLayout.Stereo };
            using var converter = new AudioResampler(format, format);
            byte[][] input = Allocate(format, 128);
            if (encoding == PcmEncoding.Float32)
            {
                var samples = MemoryMarshal.Cast<byte, float>(input[0].AsSpan());
                for (int i = 0; i < samples.Length; i++) samples[i] = (i - 128) / 128f;
            }
            else new Random(42).NextBytes(input[0]);

            var output = Allocate(format, converter.Capacity(128));
            Assert.That(converter.Convert(input, 128, output), Is.EqualTo(128));
            Assert.That(output[0], Is.EqualTo(input[0]));
            Assert.That(converter.Flush(output), Is.Zero);
        }
    }

    /// <summary>
    ///     <para>核对冲激位置、采样率换算与必须由空输入取出的尾帧。</para>
    ///     <para>Checks impulse position, rate conversion and tail frames requiring null input.</para>
    /// </summary>
    [Test]
    public void ResampleAndDrain()
    {
        var source = Mono with { Rate = 44100 };
        using var converter = new AudioResampler(source, Mono);
        var input = Allocate(source, 4410);
        MemoryMarshal.Cast<byte, float>(input[0].AsSpan())[2205] = 1;
        var output = Allocate(Mono, converter.Capacity(4410));
        int written = converter.Convert(input, 4410, output);
        Assert.That(written, Is.InRange(2401, 4799));
        Assert.That(converter.DelayFrames, Is.Positive);
        Span<float> samples = MemoryMarshal.Cast<byte, float>(output[0].AsSpan())[..written];
        int peak = 0;
        for (int i = 1; i < written; i++)
            if (Math.Abs(samples[i]) > Math.Abs(samples[peak])) peak = i;
        Assert.That(peak, Is.EqualTo(2400).Within(1));
        Assert.That(samples[peak], Is.InRange(0.9f, 1.01f));

        var tail = Allocate(Mono, converter.Capacity(0));
        int flushed = converter.Flush(tail);
        Assert.That(flushed, Is.Positive);
        Assert.That(written + flushed, Is.EqualTo(4800));
        Assert.That(converter.Flush(Allocate(Mono, converter.Capacity(0))), Is.Zero);
        Assert.That(converter.Flush(tail), Is.Zero);
        Assert.Throws<InvalidOperationException>(() => converter.Convert(input, 4410, output));
    }

    /// <summary>
    ///     <para>分平面整数转交错浮点再转分平面整数，核对左右顺序。</para>
    ///     <para>Converts planar integers to packed floats and back to planar integers in left-right order.</para>
    /// </summary>
    [Test]
    public void StereoPlanesPreserveOrder()
    {
        var source = new PcmFormat(48000, PcmLayout.Stereo, PcmEncoding.Int16, true);
        var packed = Mono with { Layout = PcmLayout.Stereo };
        var target = source with { Encoding = PcmEncoding.Int32 };
        using var first = new AudioResampler(source, packed);
        using var second = new AudioResampler(packed, target);
        var input = Allocate(source, 2);
        MemoryMarshal.Cast<byte, short>(input[0].AsSpan()).Fill(16384);
        MemoryMarshal.Cast<byte, short>(input[1].AsSpan()).Fill(-8192);
        var middle = Allocate(packed, 2);
        Assert.That(first.Convert(input, 2, middle), Is.EqualTo(2));
        Assert.That(MemoryMarshal.Cast<byte, float>(middle[0].AsSpan()).ToArray(), Is.EqualTo(new[] { 0.5f, -0.25f, 0.5f, -0.25f }));
        var output = Allocate(target, 2);
        Assert.That(second.Convert(middle, 2, output), Is.EqualTo(2));
        Assert.That(MemoryMarshal.Cast<byte, int>(output[0].AsSpan()).ToArray(), Is.All.EqualTo(1073741824));
        Assert.That(MemoryMarshal.Cast<byte, int>(output[1].AsSpan()).ToArray(), Is.All.EqualTo(-536870912));
    }

    /// <summary>
    ///     <para>逐声道冲激核对两种环绕布局的方向、中央分配、低频排除及峰值。</para>
    ///     <para>Isolated impulses check direction, center split, LFE exclusion and peak for both surround layouts.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SurroundDownmix(bool side)
    {
        var source = Mono with { Layout = side ? PcmLayout.Surround51Side : PcmLayout.Surround51Back };
        var target = Mono with { Layout = PcmLayout.Stereo };
        using var converter = new AudioResampler(source, target);
        var input = Allocate(source, 6);
        var samples = MemoryMarshal.Cast<byte, float>(input[0].AsSpan());
        for (int i = 0; i < 6; i++) samples[i * 7] = 0.5f;
        var output = Allocate(target, 6);
        Assert.That(converter.Convert(input, 6, output), Is.EqualTo(6));
        var stereo = MemoryMarshal.Cast<byte, float>(output[0].AsSpan());
        float peak = stereo[0];
        Assert.That(peak, Is.InRange(0.2f, 0.5f));
        float mixed = peak / MathF.Sqrt(2);
        float[] expected = [peak, 0, 0, peak, mixed, mixed, 0, 0, mixed, 0, 0, mixed];
        for (int i = 0; i < expected.Length; i++)
            Assert.That(stereo[i], Is.EqualTo(expected[i]).Within(0.00001f));
    }

    /// <summary>
    ///     <para>非法格式和短平面在原生调用前拒绝，重复释放安全。</para>
    ///     <para>Rejects invalid formats and short planes before native access and allows repeated disposal.</para>
    /// </summary>
    [Test]
    public void GuardsAndDisposal()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioResampler(default, Mono));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioResampler(Mono, Mono with { Layout = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioResampler(Mono with { Encoding = (PcmEncoding)99 }, Mono));
        using var converter = new AudioResampler(Mono, Mono);
        var input = Allocate(Mono, 2);
        var output = Allocate(Mono, 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => converter.Capacity(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => converter.Convert(input, 0, output));
        Assert.Throws<ArgumentException>(() => converter.Convert(input, 3, output));
        Assert.Throws<ArgumentException>(() => converter.Convert(input, 2, Allocate(Mono, 1)));
        Assert.Throws<ArgumentException>(() => converter.Convert(input, 2, input));
        Assert.Throws<ArgumentException>(() => converter.Convert([], 1, output));
        converter.Dispose();
        converter.Dispose();
        Assert.Throws<ObjectDisposedException>(() => converter.Convert(input, 2, output));
        Assert.Throws<ObjectDisposedException>(() => converter.Flush(output));
    }

    /// <summary>
    ///     <para>多块 44.1 kHz 到 48 kHz 非整比重采样并循环 Flush 至返回 0，核对累计输出帧数精确匹配采样率比。</para>
    ///     <para>Feeds multiple 44.1 kHz chunks into a 48 kHz resampler, loops Flush until zero, and checks exact total output frames.</para>
    /// </summary>
    [Test]
    public void MultiChunkNonIntegerResample_LoopFlushUntilZero_MatchesTotalFrames()
    {
        var source = new PcmFormat(44100, PcmLayout.Stereo, PcmEncoding.Float32, false);
        var target = new PcmFormat(48000, PcmLayout.Stereo, PcmEncoding.Float32, false);
        using var converter = new AudioResampler(source, target);
        byte[][] input = Allocate(source, 441);
        Span<float> srcSamples = MemoryMarshal.Cast<byte, float>(input[0].AsSpan());
        for (int i = 0; i < srcSamples.Length; i++) srcSamples[i] = 0.25f;

        int totalOut = 0;
        for (int chunk = 0; chunk < 20; chunk++)
        {
            byte[][] output = Allocate(target, converter.Capacity(441));
            totalOut += converter.Convert(input, 441, output);
        }

        int flushCalls = 0;
        int flushedTotal = 0;
        while (true)
        {
            byte[][] tail = Allocate(target, converter.Capacity(0));
            int flushed = converter.Flush(tail);
            flushCalls++;
            if (flushed == 0) break;
            flushedTotal += flushed;
        }

        Assert.That(flushedTotal, Is.Positive);
        Assert.That(flushCalls, Is.GreaterThanOrEqualTo(2));
        Assert.That(totalOut + flushedTotal, Is.EqualTo(9600));
    }

    /// <summary>
    ///     <para>验证重复平面拒绝、容量整数溢出与原生初始化失败后的资源安全回收。</para>
    ///     <para>Verifies duplicate plane rejection, capacity integer overflow and safe cleanup when native initialization fails.</para>
    /// </summary>
    [Test]
    public void DuplicatePlanesCapacityOverflowAndNativeInitFailure_CleanUpSafely()
    {
        var planar = new PcmFormat(48000, PcmLayout.Stereo, PcmEncoding.Float32, true);
        using (var converter = new AudioResampler(planar, planar))
        {
            byte[] shared = new byte[16 * planar.Stride];
            byte[][] dup = [shared, shared];
            byte[][] valid = Allocate(planar, 16);
            Assert.Throws<ArgumentException>(() => converter.Convert(dup, 16, valid));
            Assert.Throws<ArgumentException>(() => converter.Convert(valid, 16, dup));
        }

        using (var up = new AudioResampler(Mono with { Rate = 44100 }, Mono))
            Assert.Throws<OverflowException>(() => up.Capacity(int.MaxValue));

        // 超大采样率使 swr_init 失败，核对失败路径释放部分分配且不影响后续正常构造
        var invalidNative = new PcmFormat(int.MaxValue, PcmLayout.Mono, PcmEncoding.Float32, false);
        Assert.Throws<InvalidDataException>(() => _ = new AudioResampler(invalidNative, Mono));
        using var recovered = new AudioResampler(Mono, Mono);
        Assert.That(recovered.Capacity(8), Is.GreaterThanOrEqualTo(8));
    }
}
