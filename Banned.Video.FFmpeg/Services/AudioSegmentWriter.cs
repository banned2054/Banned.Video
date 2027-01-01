using Banned.Video.FFmpeg.Models;
using FFmpeg.AutoGen.Abstractions;

namespace Banned.Video.FFmpeg.Services;

/// <summary>
///     <para>按源格式分段转换，输入时间用于识别断点，输出时间只按累计样本推进。</para>
///     <para>Converts source segments, using input timing to identify gaps and cumulative samples for output timing.</para>
/// </summary>
internal sealed class AudioSegmentWriter : IDisposable
{
    private readonly PcmFormat _target;
    private readonly int _numerator, _denominator;
    private readonly long _tolerance;
    private PcmFormat _source;
    private AudioResampler? _converter;
    private long _anchor, _inputFrames, _outputFrames;
    private int _generation;
    private bool _estimated = true;

    /// <summary>
    ///     <para>缺失首个时间戳时暂用流起点或零。</para>
    ///     <para>Uses the stream start or zero until the first valid timestamp.</para>
    /// </summary>
    internal AudioSegmentWriter(PcmFormat target, int numerator, int denominator, long start)
    {
        if (target.Planar || target.Rate <= 0 || !Enum.IsDefined(target.Encoding))
            throw new ArgumentException("Expected interleaved PCM.", nameof(target));
        _ = target.Channels;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);
        _target = target;
        _numerator = numerator;
        _denominator = denominator;
        _anchor = start == ffmpeg.AV_NOPTS_VALUE ? 0 : Ticks(start);
        _tolerance = Ticks(1) + 1;
    }

    /// <summary>
    ///     <para>在格式变化、首个有效时间或时间断点前结清旧段。</para>
    ///     <para>Settles the old segment before format changes, the first valid timestamp or a discontinuity.</para>
    /// </summary>
    internal void Write(PcmFormat source, byte[][] planes, int count, long pts, Action<DecodedAudioBlock> emit)
    {
        bool valid = pts != ffmpeg.AV_NOPTS_VALUE;
        long timestamp = valid ? Ticks(pts) : 0;
        bool changed = _source != source;
        bool reanchor = valid && (_estimated || _converter == null);
        if (valid && !reanchor)
        {
            long expected = checked(_anchor + Samples(_inputFrames, _source.Rate));
            // 容器时间基可能粗于采样周期，量化误差不应触发重复冲洗。
            reanchor = Int128.Abs((Int128)timestamp - expected) > _tolerance;
        }

        if (_converter == null || changed || reanchor)
        {
            Flush(emit);
            if (changed) _generation++;
            _source = source;
            _converter = new AudioResampler(source, _target);
            if (valid)
            {
                _anchor = timestamp;
                _estimated = false;
            }
            _inputFrames = _outputFrames = 0;
        }

        var buffer = Allocate(count);
        int written = _converter.Convert(planes, count, buffer);
        _inputFrames = checked(_inputFrames + count);
        Emit(buffer[0], written, false, emit);
    }

    /// <summary>
    ///     <para>排空所有剩余样本后关闭当前转换段。</para>
    ///     <para>Closes the current conversion segment after delivering all remaining samples.</para>
    /// </summary>
    internal void Flush(Action<DecodedAudioBlock> emit)
    {
        if (_converter == null) return;
        while (true)
        {
            var buffer = Allocate(0);
            int written = _converter.Flush(buffer);
            if (written == 0) break;
            Emit(buffer[0], written, true, emit);
        }
        _anchor = checked(_anchor + Samples(_outputFrames, _target.Rate));
        Dispose();
    }

    /// <summary>
    ///     <para>按当前滤波延迟预留交错输出。</para>
    ///     <para>Reserves interleaved output accounting for current filter delay.</para>
    /// </summary>
    private byte[][] Allocate(int count) => [new byte[checked(_converter!.Capacity(count) * _target.Stride)]];

    /// <summary>
    ///     <para>由相邻累计边界生成块时长，避免逐块舍入误差。</para>
    ///     <para>Derives block duration from consecutive cumulative boundaries to avoid rounding drift.</para>
    /// </summary>
    private void Emit(byte[] bytes, int frames, bool tail, Action<DecodedAudioBlock> emit)
    {
        if (frames == 0) return;
        long first = Samples(_outputFrames, _target.Rate);
        _outputFrames = checked(_outputFrames + frames);
        long end = Samples(_outputFrames, _target.Rate);
        emit(new DecodedAudioBlock(_target, bytes, frames, checked(_anchor + first), end - first, _generation, _estimated, tail));
    }

    /// <summary>
    ///     <para>按有理时间基换算带符号时间戳，舍入到最近刻度。</para>
    ///     <para>Converts signed rational timestamps to the nearest tick.</para>
    /// </summary>
    private long Ticks(long pts)
    {
        Int128 scaled = (Int128)pts * _numerator * TimeSpan.TicksPerSecond;
        return checked((long)((scaled + Int128.Sign(scaled) * (_denominator / 2)) / _denominator));
    }

    /// <summary>
    ///     <para>累计样本数对应的最近刻度。</para>
    ///     <para>Nearest tick for a cumulative sample count.</para>
    /// </summary>
    private static long Samples(long frames, int rate) =>
        checked((long)(((Int128)frames * TimeSpan.TicksPerSecond + rate / 2) / rate));

    /// <summary>
    ///     <para>丢弃尚未交付的尾部并释放转换器。</para>
    ///     <para>Discards any undelivered tail and releases the converter.</para>
    /// </summary>
    public void Dispose()
    {
        _converter?.Dispose();
        _converter = null;
    }
}
