using Banned.Video.Playback.Models;
using Banned.Video.Playback.Utils;
using System.Numerics;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>将原始时间戳换算为相对指定或推算原点的呈现时间，保留精确有理数直到写出帧起点。</para>
///     <para>Converts timestamps relative to a supplied or inferred origin, retaining exact rationals until emitting frame starts.</para>
/// </summary>
/// <remarks>
///     <para>
///         不是线程安全的：只由生产者线程使用。输入非法或溢出时不抛出异常，而是返回 <see cref="PlaybackFaultStage.Timeline" /> 阶段的故障。
///         有效时间戳一律按「每帧绝对 PTS − 基准」换算，不累加已舍入的帧间隔。
///     </para>
///     <para>
///         Not thread-safe: used by the producer thread only. Invalid input and overflow do not throw here; they return a <see cref="PlaybackFaultStage.Timeline" /> fault instead.
///         Every valid timestamp is converted from its own absolute PTS minus the origin and never by accumulating rounded frame intervals.
///     </para>
/// </remarks>
internal sealed class PlaybackTimeline
{
    private long _nextFrameIndex;
    private bool _originSet;
    // 有理数的默认值是 0/0，不可参与运算，因此一律显式初始化为零。
    private PlaybackRational _origin = PlaybackRational.Zero;
    private PlaybackRational _elapsed = PlaybackRational.Zero;
    private bool _hasPrevious;
    private long _previousStartTicks;
    private PlaybackRational _previousDuration = PlaybackRational.Zero;
    private long _lastIntervalTicks;
    private bool _previousExactValid;
    private PlaybackRational _previousExact = PlaybackRational.Zero;

    /// <summary>
    ///     <para>指定共同原点时保留首帧偏移，省略时沿用视频自身的时间基准。</para>
    ///     <para>Preserves the first frame offset with a shared origin, otherwise inferring the video origin as before.</para>
    /// </summary>
    internal PlaybackTimeline(long? sharedOriginTicks = null)
    {
        if (sharedOriginTicks is not long origin) return;
        _origin = PlaybackRational.FromRatio(origin, 1);
        _originSet = true;
    }

    /// <summary>
    ///     <para>最近一次有效帧间隔（滴答）：相邻两帧之间由时间戳、已知时长或标称帧率得到的最后一个正间隔；未知时为 0。</para>
    ///     <para>The most recent valid frame interval in ticks: the last positive gap between adjacent frames derived from timestamps, a known duration or the nominal rate; 0 when unknown.</para>
    /// </summary>
    public long LastIntervalTicks => _lastIntervalTicks;

    /// <summary>
    ///     <para>归一化下一帧的时间信息。</para>
    ///     <para>Normalizes the timing of the next frame.</para>
    /// </summary>
    /// <param name="input">
    ///     <para>帧源给出的原始时间信息。</para>
    ///     <para>Raw timing information from the frame source.</para>
    /// </param>
    /// <param name="timing">
    ///     <para>归一化结果；失败时为默认值。</para>
    ///     <para>The normalized timing; the default value on failure.</para>
    /// </param>
    /// <returns>
    ///     <para>成功时为 <see langword="null" />；时间基非法、时间戳无法推算或换算溢出时为 <see cref="PlaybackFaultStage.Timeline" /> 阶段的故障。</para>
    ///     <para><see langword="null" /> on success; otherwise a <see cref="PlaybackFaultStage.Timeline" /> fault for an invalid time base, an uninferable timestamp or an arithmetic overflow.</para>
    /// </returns>
    public PlaybackFault? TryNormalize(in FrameTimingInput input, out FrameTiming timing)
    {
        try
        {
            timing = Normalize(in input);
            return null;
        }
        catch (PlaybackTimelineException exception)
        {
            // 输入非法：没有底层异常，原因写在消息里。
            timing = default;
            return new PlaybackFault(PlaybackFaultStage.Timeline, exception.Message, null, 0);
        }
        catch (OverflowException exception)
        {
            timing = default;
            return new PlaybackFault(PlaybackFaultStage.Timeline, $"第 {_nextFrameIndex} 帧的时间轴换算溢出。", exception, 0);
        }
    }

    private FrameTiming Normalize(in FrameTimingInput input)
    {
        checked
        {
            long frameIndex = _nextFrameIndex;
            int numerator = input.TimeBaseNumerator;
            int denominator = input.TimeBaseDenominator;
            if (numerator <= 0 || denominator <= 0)
                throw new PlaybackTimelineException($"第 {frameIndex} 帧的时间基 {numerator}/{denominator} 无效。");

            // 先约分时间基，缩小后续 128 位中间值。
            int common = GreatestCommonDivisor(numerator, denominator);
            numerator /= common;
            denominator /= common;

            PlaybackRational duration = input.Duration > 0
                ? PlaybackRational.FromRatio((Int128)input.Duration * PlaybackTime.TicksPerSecond * numerator, denominator)
                : PlaybackRational.Zero;
            long durationTicks = duration.IsZero ? 0 : duration.RoundToInt64();
            bool hasNominalRate = input.NominalRateNumerator > 0 && input.NominalRateDenominator > 0;

            TimestampCorrection correction;
            long startTicks;
            PlaybackRational exact = PlaybackRational.Zero;
            if (input.RawPts != long.MinValue)
            {
                // 时间戳有效：该帧相对会话起点的精确值。
                exact = PlaybackRational.FromRatio((Int128)input.RawPts * PlaybackTime.TicksPerSecond * numerator, denominator);
                if (_originSet)
                {
                    PlaybackRational relative = PlaybackRational.Subtract(in exact, in _origin);
                    startTicks = relative.RoundToInt64();
                    correction = Classify(in exact, startTicks);
                    if (correction != TimestampCorrection.None)
                    {
                        PlaybackRational step = !_previousDuration.IsZero
                            ? _previousDuration
                            : PlaybackRational.FromRatio(_lastIntervalTicks, 1);
                        relative = PlaybackRational.Add(in _elapsed, in step);
                        startTicks = relative.RoundToInt64();
                    }

                    _elapsed = relative;
                }
                else
                {
                    // 基准首次确定：首帧以自身为基准；此前一直在推算时，基准取「该 PTS − 已推算的流逝时间」，使该帧与已有推算对齐。
                    // 基准一旦确定不再改变。
                    PlaybackRational relative = _hasPrevious ? _elapsed : PlaybackRational.Zero;
                    _origin = PlaybackRational.Subtract(in exact, in relative);
                    _originSet = true;
                    startTicks = relative.RoundToInt64();
                    correction = TimestampCorrection.None;
                }
            }
            else
            {
                // 时间戳未知：依次用上一帧已知时长、有效标称帧间隔；首帧只以相对 0 起步，其余情况两者都没有则明确报错。
                PlaybackRational step = PlaybackRational.Zero;
                if (!_hasPrevious)
                {
                    correction = hasNominalRate ? TimestampCorrection.MissingNominalRate : TimestampCorrection.None;
                }
                else if (!_previousDuration.IsZero)
                {
                    correction = TimestampCorrection.MissingLastDuration;
                    step = _previousDuration;
                }
                else if (hasNominalRate)
                {
                    correction = TimestampCorrection.MissingNominalRate;
                    step = NominalInterval(in input);
                }
                else
                {
                    throw new PlaybackTimelineException($"第 {frameIndex} 帧时间戳未知，且没有上一帧时长或有效的标称帧率可供推算。");
                }

                // 保留精确起点，避免逐帧累加已舍入的间隔。
                if (_originSet) _elapsed = PlaybackRational.Add(in _elapsed, in step);
                startTicks = _elapsed.RoundToInt64();
            }

            // 只有时间戳本身给出的前进才成为「最近有效间隔」；被强制前移的重复或回退帧不产生新间隔。
            if (_hasPrevious && correction is not (TimestampCorrection.Duplicate or TimestampCorrection.Regressed) &&
                startTicks > _previousStartTicks)
            {
                _lastIntervalTicks = startTicks - _previousStartTicks;
            }

            var timing = new FrameTiming(frameIndex, input.RawPts, input.TimeBaseNumerator, input.TimeBaseDenominator, startTicks, durationTicks, correction);
            _nextFrameIndex = frameIndex + 1;
            _hasPrevious = true;
            _previousStartTicks = startTicks;
            _previousDuration = duration;
            _previousExactValid = input.RawPts != long.MinValue;
            _previousExact = exact;

            // 基准仍未确定（本帧时间戳缺失）：把本帧自身的时长计入已推算的流逝时间，之后的帧据此对齐。
            if (!_originSet)
            {
                PlaybackRational own = !duration.IsZero ? duration : hasNominalRate ? NominalInterval(in input) : PlaybackRational.Zero;
                _elapsed = PlaybackRational.Add(in _elapsed, in own);
            }
            return timing;
        }
    }

    private static PlaybackRational NominalInterval(in FrameTimingInput input) =>
        PlaybackRational.FromRatio((Int128)PlaybackTime.TicksPerSecond * input.NominalRateDenominator, input.NominalRateNumerator);

    /// <summary>
    ///     <para>与上一帧比较，判定时间戳是否重复或回退。</para>
    ///     <para>Compares with the previous frame to decide whether the timestamp is a duplicate or regressed.</para>
    /// </summary>
    /// <param name="exact">
    ///     <para>该帧时间戳的精确值。</para>
    ///     <para>The exact value of this frame's timestamp.</para>
    /// </param>
    /// <param name="startTicks">
    ///     <para>按绝对换算得到的调度起点。</para>
    ///     <para>The scheduling start obtained by absolute conversion.</para>
    /// </param>
    /// <returns>
    ///     <para>修正类别。</para>
    ///     <para>The correction category.</para>
    /// </returns>
    private TimestampCorrection Classify(in PlaybackRational exact, long startTicks)
    {
        if (!_hasPrevious) return TimestampCorrection.None;
        if (_previousExactValid)
        {
            int order = exact.CompareTo(in _previousExact);
            if (order < 0) return TimestampCorrection.Regressed;
            if (order == 0) return TimestampCorrection.Duplicate;
        }

        // 时间戳本身没有回退，但上一帧曾被前移或为推算值：以调度时间不倒退为准，落后于上一调度起点的仍按回退处理。
        return startTicks < _previousStartTicks ? TimestampCorrection.Regressed : TimestampCorrection.None;
    }

    /// <summary>
    ///     <para>计算正整数时间基分子和分母的最大公约数。</para>
    ///     <para>Computes the greatest common divisor of the positive time base terms.</para>
    /// </summary>
    private static int GreatestCommonDivisor(int left, int right)
    {
        while (right != 0) (left, right) = (right, left % right);
        return left;
    }

    /// <summary>
    ///     <para>时间轴输入非法。只在归一化器内部抛出，由 <see cref="TryNormalize" /> 转换为故障。</para>
    ///     <para>Invalid timeline input. Thrown only inside the normalizer and converted to a fault by <see cref="TryNormalize" />.</para>
    /// </summary>
    private sealed class PlaybackTimelineException(string message) : Exception(message);
}
