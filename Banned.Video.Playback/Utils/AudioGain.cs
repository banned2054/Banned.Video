using Banned.Video.Playback.Models;
using System.Runtime.InteropServices;

namespace Banned.Video.Playback.Utils;

/// <summary>
///     <para>控制端独立设置音量与静音，单个音频消费者在每块开始采样目标并逐帧渐变。</para>
///     <para>Controls set volume and mute independently, and one audio consumer samples the target per block and ramps per frame.</para>
/// </summary>
internal sealed class AudioGain
{
    private readonly AudioFormat _format;
    private readonly int _rampFrames;
    private float _volume;
    private bool _muted;
    private double _current;
    private double _target;
    private double _step;
    private int _remaining;

    /// <summary>
    ///     <para>初始音量与静音从首帧生效，运行期默认渐变约五毫秒。</para>
    ///     <para>Initial volume and mute apply from frame one, with runtime ramps of about five milliseconds by default.</para>
    /// </summary>
    public AudioGain(AudioFormat format, int? rampFrames = null, float initialVolume = 1, bool initiallyMuted = false)
    {
        if (!format.IsInterleaved || format.BytesPerFrame <= 0)
            throw new ArgumentException("Expected interleaved PCM.", nameof(format));
        if (rampFrames <= 0) throw new ArgumentOutOfRangeException(nameof(rampFrames));
        _format = format;
        Volume = initialVolume;
        IsMuted = initiallyMuted;
        _current = _target = initiallyMuted ? 0 : initialVolume;
        _rampFrames = rampFrames ?? Math.Max(1, format.SampleRate / 200);
    }

    /// <summary>
    ///     <para>零到一的有限线性音量，静音期间仍可调节。</para>
    ///     <para>Finite linear volume from zero to one, adjustable while muted.</para>
    /// </summary>
    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set
        {
            if (!float.IsFinite(value) || value is < 0 or > 1)
                throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref _volume, value);
        }
    }

    /// <summary>
    ///     <para>静音仅将目标增益设为零，解除后恢复当前音量。</para>
    ///     <para>Mute targets zero gain and unmuting restores the current volume.</para>
    /// </summary>
    public bool IsMuted
    {
        get => Volatile.Read(ref _muted);
        set => Volatile.Write(ref _muted, value);
    }

    /// <summary>
    ///     <para>原地处理本机字节序的完整帧，限制输出幅度并将非有限浮点样本置零。</para>
    ///     <para>Processes whole native-endian frames in place, limiting amplitude and silencing nonfinite floating-point samples.</para>
    /// </summary>
    public void Apply(Span<byte> pcm)
    {
        if (pcm.Length % _format.BytesPerFrame != 0)
            throw new ArgumentException("Expected whole PCM frames.", nameof(pcm));
        if (pcm.IsEmpty) return;

        double target = IsMuted ? 0 : Volume;
        if (_target != target)
        {
            _target = target;
            _remaining = _rampFrames;
            _step = (target - _current) / _remaining;
        }

        int channels = _format.Channels;
        switch (_format.SampleFormat)
        {
            case AudioSampleFormat.Float32:
                Span<float> floats = MemoryMarshal.Cast<byte, float>(pcm);
                for (int i = 0; i < floats.Length; i += channels)
                {
                    double gain = NextGain();
                    for (int j = i; j < i + channels; j++)
                    {
                        float sample = floats[j];
                        floats[j] = float.IsFinite(sample) ? (float)Math.Clamp(sample * gain, -1, 1) : 0;
                    }
                }
                break;

            case AudioSampleFormat.Int16:
                Span<short> shorts = MemoryMarshal.Cast<byte, short>(pcm);
                for (int i = 0; i < shorts.Length; i += channels)
                {
                    double gain = NextGain();
                    for (int j = i; j < i + channels; j++)
                        shorts[j] = (short)Math.Clamp(Math.Round(shorts[j] * gain), short.MinValue, short.MaxValue);
                }
                break;

            case AudioSampleFormat.Int32:
                // 双精度可精确表示全部 32 位整数，避免满幅正值转浮点后越界。
                Span<int> ints = MemoryMarshal.Cast<byte, int>(pcm);
                for (int i = 0; i < ints.Length; i += channels)
                {
                    double gain = NextGain();
                    for (int j = i; j < i + channels; j++)
                        ints[j] = (int)Math.Clamp(Math.Round(ints[j] * gain), int.MinValue, int.MaxValue);
                }
                break;
        }
    }

    /// <summary>
    ///     <para>同帧共享一个增益，末帧直接取目标值消除累计误差。</para>
    ///     <para>Shares one gain per frame and assigns the exact target on the last frame to eliminate drift.</para>
    /// </summary>
    private double NextGain()
    {
        if (_remaining > 0) _current = --_remaining == 0 ? _target : _current + _step;
        return _current;
    }
}
