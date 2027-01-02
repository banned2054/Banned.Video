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
    private long _timestampReanchorCount, _maxTimestampResidualTicks;
    private int _generation;
    private bool _estimated = true;

    /// <summary>
    ///     <para>缺失首个时间戳时暂用流起点或零，并将时间戳不连续重锚容差下限设为 5 ms 以容纳容器整数毫秒量化抖动。</para>
    ///     <para>Uses the stream start or zero until the first valid timestamp, with a minimum 5 ms reanchor tolerance to absorb container millisecond quantization jitter.</para>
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
        _tolerance = Math.Max(Ticks(1) + 1, TimeSpan.TicksPerMillisecond * 5);
    }

    /// <summary>
    ///     <para>排除首次建锚与格式变化后，仅因时间戳超出容差触发的重锚次数。</para>
    ///     <para>Count of pure timestamp discontinuity reanchors excluding initial anchoring and format changes.</para>
    /// </summary>
    internal long TimestampReanchorCount => Volatile.Read(ref _timestampReanchorCount);

    /// <summary>
    ///     <para>有效输入时间戳相对累计样本期望时间的最大绝对残差（百纳秒刻度）。</para>
    ///     <para>Maximum absolute residual in 100 ns ticks between valid input timestamps and cumulative sample-based expected time.</para>
    /// </summary>
    internal long MaxTimestampResidualTicks => Volatile.Read(ref _maxTimestampResidualTicks);

    /// <summary>
    ///     <para>在格式变化、首个有效时间或时间断点前结清旧段；容差内严格按累计样本推进而不冲洗或改写锚点。</para>
    ///     <para>Settles the old segment before format changes, the first valid timestamp or a discontinuity; advances strictly by cumulative samples within tolerance without flushing or rewriting the anchor.</para>
    /// </summary>
    internal void Write(PcmFormat source, byte[][] planes, int count, long pts, Action<DecodedAudioBlock> emit)
    {
        bool valid = pts != ffmpeg.AV_NOPTS_VALUE;
        long timestamp = valid ? Ticks(pts) : 0;
        bool changed = _source != source;
        bool initialAnchor = valid && (_estimated || _converter == null);
        bool timestampDiscontinuity = false;
        if (valid && !initialAnchor && !changed)
        {
            long expected = checked(_anchor + Samples(_inputFrames, _source.Rate));
            Int128 residual = Int128.Abs((Int128)timestamp - expected);
            long residualTicks = residual > long.MaxValue ? long.MaxValue : (long)residual;
            if (residualTicks > _maxTimestampResidualTicks)
                Volatile.Write(ref _maxTimestampResidualTicks, residualTicks);
            // 容器时间基可能粗于采样周期，容差内按累计样本推进，不冲洗、不重建重采样器、不漂移锚点。
            timestampDiscontinuity = residual > _tolerance;
        }

        if (_converter == null || changed || initialAnchor || timestampDiscontinuity)
        {
            if (timestampDiscontinuity)
                Volatile.Write(ref _timestampReanchorCount, _timestampReanchorCount + 1);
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
