using Banned.Video.Playback.Models;
using Banned.Video.Playback.Utils;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证交错 PCM 的增益控制与原地处理。</para>
///     <para>Verifies gain controls and in-place processing of interleaved PCM.</para>
/// </summary>
[TestFixture]
public sealed class AudioGainTests
{
    private static readonly AudioFormat Stereo = new(48000, 2, AudioSampleFormat.Float32);

    /// <summary>
    ///     <para>预静音不泄漏起始样本，解除静音才启动渐变。</para>
    ///     <para>Initial mute leaks no leading samples and only unmuting starts a ramp.</para>
    /// </summary>
    [Test]
    public void InitialMuteSilencesFirstFrame()
    {
        var gain = new AudioGain(Stereo, initialVolume: 0.5f, initiallyMuted: true);
        float[] samples = new float[480];
        Array.Fill(samples, 1f);
        gain.Apply(MemoryMarshal.AsBytes(samples.AsSpan()));
        Assert.That(samples, Is.All.Zero);
        gain.IsMuted = false;
        Array.Fill(samples, 1f);
        gain.Apply(MemoryMarshal.AsBytes(samples.AsSpan()));
        Assert.That(samples[0], Is.InRange(0.001f, 0.003f));
        Assert.That(samples[^1], Is.EqualTo(0.5f));
    }

    /// <summary>
    ///     <para>静音期间调整音量，解除时恢复最新值。</para>
    ///     <para>Changing volume while muted restores the latest value on unmute.</para>
    /// </summary>
    [Test]
    public void MutePreservesCurrentVolume()
    {
        var gain = new AudioGain(Stereo, 1) { Volume = 0.75f, IsMuted = true };
        Assert.That(gain.Volume, Is.EqualTo(0.75f));
        gain.Volume = 0.25f;
        Assert.That(gain.IsMuted, Is.True);
        float[] data = [1, -1, 1, -1];
        gain.Apply(MemoryMarshal.AsBytes(data.AsSpan(0, 2)));
        gain.IsMuted = false;
        gain.Apply(MemoryMarshal.AsBytes(data.AsSpan(2)));
        Assert.That(data, Is.EqualTo(new float[] { 0, 0, 0.25f, -0.25f }));
    }

    /// <summary>
    ///     <para>拒绝非法参数和残帧且不推进渐变。</para>
    ///     <para>Rejects invalid parameters and partial frames without advancing the ramp.</para>
    /// </summary>
    [Test]
    public void RejectsInvalidInputsBeforeProcessing()
    {
        var planar = new AudioFormat(48000, 2, AudioSampleFormat.Float32, false);
        Assert.Throws<ArgumentException>(() => new AudioGain(default));
        Assert.Throws<ArgumentException>(() => new AudioGain(planar));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioGain(Stereo, 0));
        var gain = new AudioGain(Stereo, 2) { Volume = 0 };
        foreach (float value in new[] { -0.1f, 1.1f, float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => gain.Volume = value);
        Assert.That(gain.Volume, Is.Zero);
        Assert.Throws<ArgumentException>(() => gain.Apply(new byte[12]));
        gain.Apply([]);
        float[] data = [1, 1];
        gain.Apply(MemoryMarshal.AsBytes(data.AsSpan()));
        Assert.That(data, Is.EqualTo(new float[] { 0.5f, 0.5f }));
    }

    /// <summary>
    ///     <para>跨块渐变逐帧推进，两个声道同步到达精确端点。</para>
    ///     <para>Ramps across blocks advance per frame and both channels reach the exact endpoint together.</para>
    /// </summary>
    [Test]
    public void RampContinuesAcrossBuffers()
    {
        var gain = new AudioGain(Stereo, 4) { IsMuted = true };
        float[] samples = [1, -1, 1, -1, 1, -1, 1, -1, 1, -1];
        gain.Apply(MemoryMarshal.AsBytes(samples.AsSpan(0, 2)));
        gain.Apply(MemoryMarshal.AsBytes(samples.AsSpan(2)));
        Assert.That(samples, Is.EqualTo(new float[] { 0.75f, -0.75f, 0.5f, -0.5f, 0.25f, -0.25f, 0, 0, 0, 0 }));
        gain.IsMuted = false;
        gain.Volume = 0.3f;
        Array.Fill(samples, 1f);
        gain.Apply(MemoryMarshal.AsBytes(samples.AsSpan()));
        Assert.That(samples[0], Is.EqualTo(0.075f));
        Assert.That(samples[6], Is.EqualTo(0.3f));
        Assert.That(samples[9], Is.EqualTo(0.3f));
    }

    /// <summary>
    ///     <para>渐变中途反向从当前增益连续恢复。</para>
    ///     <para>Reversing a ramp resumes continuously from the current gain.</para>
    /// </summary>
    [Test]
    public void RetargetsFromCurrentGain()
    {
        var gain = new AudioGain(Stereo, 2) { Volume = 0 };
        float[] samples = [1, 1, 1, 1, 1, 1];
        gain.Apply(MemoryMarshal.AsBytes(samples.AsSpan(0, 2)));
        gain.Volume = 1;
        gain.Apply(MemoryMarshal.AsBytes(samples.AsSpan(2)));
        Assert.That(samples, Is.EqualTo(new float[] { 0.5f, 0.5f, 0.75f, 0.75f, 1, 1 }));
    }

    /// <summary>
    ///     <para>浮点输出按增益后幅度限幅，非有限值置零。</para>
    ///     <para>Limits floating-point output after scaling and silences nonfinite values.</para>
    /// </summary>
    [Test]
    public void FloatOutputStaysFiniteAndBounded()
    {
        var gain = new AudioGain(Stereo, 1) { Volume = 0.5f };
        float[] data = [4, -4, 1.5f, -1.5f, float.NaN, float.PositiveInfinity];
        gain.Apply(MemoryMarshal.AsBytes(data.AsSpan()));
        Assert.That(data, Is.EqualTo(new float[] { 1, -1, 0.75f, -0.75f, 0, 0 }));
    }

    /// <summary>
    ///     <para>十六位整数保留满幅并按帧衰减。</para>
    ///     <para>Preserves full-scale 16-bit integers and attenuates per frame.</para>
    /// </summary>
    [Test]
    public void Int16PreservesExtremesAndRounds()
    {
        var gain = new AudioGain(new AudioFormat(48000, 2, AudioSampleFormat.Int16), 2);
        short[] data = [short.MaxValue, short.MinValue, short.MaxValue, short.MinValue, 100, -100];
        gain.Apply(MemoryMarshal.AsBytes(data.AsSpan(0, 2)));
        gain.Volume = 0;
        gain.Apply(MemoryMarshal.AsBytes(data.AsSpan(2)));
        Assert.That(data, Is.EqualTo(new short[] { short.MaxValue, short.MinValue, 16384, -16384, 0, 0 }));
    }

    /// <summary>
    ///     <para>三十二位满幅不会翻转符号或损失最低位。</para>
    ///     <para>Full-scale 32-bit values retain their sign and low bits.</para>
    /// </summary>
    [Test]
    public void Int32PreservesExtremesAndRounds()
    {
        var gain = new AudioGain(new AudioFormat(48000, 2, AudioSampleFormat.Int32), 2);
        int[] data = [int.MaxValue, int.MinValue, int.MaxValue, int.MinValue, 100, -100];
        gain.Apply(MemoryMarshal.AsBytes(data.AsSpan(0, 2)));
        gain.Volume = 0;
        gain.Apply(MemoryMarshal.AsBytes(data.AsSpan(2)));
        Assert.That(data, Is.EqualTo(new[] { int.MaxValue, int.MinValue, 1073741824, -1073741824, 0, 0 }));
    }

    /// <summary>
    ///     <para>所有样本编码的稳态渐变均不产生托管分配。</para>
    ///     <para>Steady ramps allocate no managed memory for any supported encoding.</para>
    /// </summary>
    [Test]
    public void SteadyRampsAllocateNothing()
    {
        Span<byte> data = stackalloc byte[384];
        data.Clear();
        foreach (var format in new[] { AudioSampleFormat.Float32, AudioSampleFormat.Int16, AudioSampleFormat.Int32 })
        {
            var gain = new AudioGain(new AudioFormat(48000, 2, format));
            gain.Apply(data);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                gain.IsMuted = !gain.IsMuted;
                gain.Apply(data);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(allocated, Is.Zero);
        }
    }
}
