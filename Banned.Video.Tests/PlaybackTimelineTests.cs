using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using System.Numerics;
using static Banned.Video.Tests.PlaybackTimingSamples;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证时间轴归一化器的起点归零、缺时间戳推算、重复与回退修正，以及长序列的逐帧绝对换算。期望值按规则手算，或由独立的大整数参考给出。</para>
///     <para>Checks zero-based starts, inference of missing timestamps, duplicate and regressed corrections, and per-frame absolute conversion over a long sequence in the timeline normalizer. Expected values follow the rules by hand or come from an independent big-integer reference.</para>
/// </summary>
[TestFixture]
public sealed class PlaybackTimelineTests
{
    private const long TicksPerSecond = 10_000_000;

    /// <summary>
    ///     <para>有效起点后的缺失时间戳按精确间隔累积。</para>
    ///     <para>Missing timestamps after a valid anchor accumulate exact intervals.</para>
    /// </summary>
    [TestCase(3003)]
    [TestCase(0)]
    public void MissingAfterAnchor_DoesNotAccumulateRounding(int duration)
    {
        var timeline = new PlaybackTimeline();
        FrameTiming timing = default;
        for (int index = 0; index <= 100_000; index++)
        {
            FrameTimingInput input = new(index == 0 ? 9000 : long.MinValue, 1, 90_000, duration, 30_000, 1001);
            if (timeline.TryNormalize(input, out timing) is { } fault) Assert.Fail(fault.Message);
        }

        Assert.That(timing.StartTicks, Is.EqualTo(33_366_666_667));
    }

    /// <summary>
    ///     <para>首帧起点为 0，其后每帧按自身 PTS 相对首帧换算，原值原样保留。</para>
    ///     <para>The first frame starts at zero; every later frame is converted from its own PTS relative to the first, with raw values preserved.</para>
    /// </summary>
    [Test]
    public void ValidTimestamps_FirstFrameIsZeroAndStartsFollowAbsolutePts()
    {
        // 期望值来源：起点 = (PTS − 首帧 PTS) × 10_000 滴答/毫秒，即 0、40、100、120 毫秒。
        FrameTiming[] timing = NormalizeAll(Ms(0, 40), Ms(40, 40), Ms(100, 20), Ms(120, 20));

        AssertStarts(timing, 0, 40 * MsTicks, 100 * MsTicks, 120 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.None, TimestampCorrection.None, TimestampCorrection.None);
        Assert.That(timing.Select(frame => frame.DurationTicks), Is.EqualTo(new long[] { 40 * MsTicks, 40 * MsTicks, 20 * MsTicks, 20 * MsTicks }));
        Assert.That(timing.Select(frame => frame.FrameIndex), Is.EqualTo(new long[] { 0, 1, 2, 3 }));
        Assert.That(timing.Select(frame => frame.RawPts), Is.EqualTo(new long[] { 0, 40, 100, 120 }));
    }

    /// <summary>
    ///     <para>非零且非毫秒的时间基同样按自身 PTS 绝对换算：1/15360 时间基、间隔 512。</para>
    ///     <para>A non-zero, non-millisecond time base is also converted absolutely per PTS: time base 1/15360 with interval 512.</para>
    /// </summary>
    [Test]
    public void ValidTimestamps_OtherTimeBase_UsesAbsoluteConversion()
    {
        // 期望值来源：起点 = (PTS − 首帧 PTS) × 10_000_000 ÷ 15360。偏移 0、512、1024、1536 → 0、333333.33、666666.67、10000000，
        // 中点规则用不到，逐帧取最近整数。
        FrameTimingInput[] inputs =
        [
            new FrameTimingInput(-512, 1, 15_360, 512, 0, 0),
            new FrameTimingInput(0, 1, 15_360, 512, 0, 0),
            new FrameTimingInput(512, 1, 15_360, 512, 0, 0),
            new FrameTimingInput(1024, 1, 15_360, 512, 0, 0)
        ];
        FrameTiming[] timing = NormalizeAll(inputs);

        AssertStarts(timing, 0, 333_333, 666_667, 1_000_000);
        Assert.That(timing.Select(frame => frame.TimeBaseDenominator), Is.EqualTo(new[] { 15_360, 15_360, 15_360, 15_360 }));
        Assert.That(timing[0].RawPts, Is.EqualTo(-512));
    }

    /// <summary>
    ///     <para>已知时长加缺 PTS：用上一帧的已知时长推算并计 <see cref="TimestampCorrection.MissingLastDuration" />。</para>
    ///     <para>A known duration plus a missing PTS: the previous frame's known duration is used and counted as <see cref="TimestampCorrection.MissingLastDuration" />.</para>
    /// </summary>
    [Test]
    public void T03a_MissingTimestamp_UsesPreviousKnownDuration()
    {
        // 期望值来源：起点 = 上一帧起点 + 上一帧时长。f1 = 0 + 40 毫秒；f2 = 40 + 40 = 80 毫秒。
        FrameTiming[] timing = NormalizeAll(Ms(0, 40), MissingMs(40), MissingMs(40));

        AssertStarts(timing, 0, 40 * MsTicks, 80 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.MissingLastDuration, TimestampCorrection.MissingLastDuration);
        Assert.That(timing[1].RawPts, Is.EqualTo(Unknown));
    }

    /// <summary>
    ///     <para>上一帧时长优先于标称帧率。</para>
    ///     <para>The previous duration takes precedence over the nominal rate.</para>
    /// </summary>
    [Test]
    public void T03a_MissingTimestamp_KnownDurationWinsOverNominalRate()
    {
        // 期望值来源：上一帧时长 50 毫秒，而不是标称 25 fps 的 40 毫秒。
        FrameTiming[] timing = NormalizeAll(Ms(0, 50, 25, 1), MissingMs(0, 25, 1));

        AssertStarts(timing, 0, 50 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.MissingLastDuration);
    }

    /// <summary>
    ///     <para>缺 PTS 且上一帧时长缺失：只能用有效标称帧间隔，并计 <see cref="TimestampCorrection.MissingNominalRate" />。</para>
    ///     <para>A missing PTS with no previous duration: only the valid nominal interval can be used, counted as <see cref="TimestampCorrection.MissingNominalRate" />.</para>
    /// </summary>
    [Test]
    public void T03b_MissingTimestamp_FallsBackToNominalRate()
    {
        // 期望值来源：标称间隔 = 10_000_000 × 1 ÷ 25 = 400_000 滴答（40 毫秒）。
        FrameTiming[] timing = NormalizeAll(Ms(0, 0, 25, 1), MissingMs(0, 25, 1));

        AssertStarts(timing, 0, 40 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.MissingNominalRate);
    }

    /// <summary>
    ///     <para>规则按字面只看「上一帧」的时长：上一帧时长缺失时回退到标称帧率，不沿用更早帧的时长。</para>
    ///     <para>The rule looks only at the previous frame's duration: when it is missing the nominal rate is used, and an earlier duration is not reused.</para>
    /// </summary>
    [Test]
    public void T03b_MissingTimestamp_PreviousDurationMissing_DoesNotReuseEarlierDuration()
    {
        // 期望值来源：f1 = 0 + 50 毫秒（上一帧时长）；f2 = 50 + 40 毫秒（标称间隔，因为 f1 自身没有时长）。
        FrameTiming[] timing = NormalizeAll(Ms(0, 50), MissingMs(0, 25, 1), MissingMs(0, 25, 1));

        AssertStarts(timing, 0, 50 * MsTicks, 90 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.MissingLastDuration, TimestampCorrection.MissingNominalRate);
    }

    /// <summary>
    ///     <para>相同时间戳记录原值并计数，调度起点按上一帧时长前移。</para>
    ///     <para>An equal timestamp keeps its raw value and is counted; the scheduling start advances by the previous frame's duration.</para>
    /// </summary>
    [Test]
    public void T03c_DuplicateTimestamp_StepsByPreviousDuration()
    {
        // 期望值来源：f1 的 PTS 与 f0 相同，起点 = f0 起点 + f0 时长 40 毫秒。
        FrameTiming[] timing = NormalizeAll(Ms(0, 40), Ms(0, 40));

        AssertStarts(timing, 0, 40 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.Duplicate);
        Assert.That(timing[1].RawPts, Is.EqualTo(0));
    }

    /// <summary>
    ///     <para>上一帧时长缺失时，重复时间戳的步长取最近有效间隔。</para>
    ///     <para>When the previous duration is missing, a duplicate timestamp steps by the most recent valid interval.</para>
    /// </summary>
    [Test]
    public void T03c_DuplicateTimestamp_PreviousDurationMissing_StepsByLastValidInterval()
    {
        // 期望值来源：最近有效间隔 = 40 − 0 = 40 毫秒，f2 起点 = 40 + 40 = 80 毫秒。
        FrameTiming[] timing = NormalizeAll(Ms(0, 40), Ms(40, 0), Ms(40, 0));

        AssertStarts(timing, 0, 40 * MsTicks, 80 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.None, TimestampCorrection.Duplicate);
    }

    /// <summary>
    ///     <para>既没有上一帧时长也没有有效间隔时，重复帧的步长为 0。</para>
    ///     <para>With neither a previous duration nor a valid interval, a duplicate frame's step is zero.</para>
    /// </summary>
    [Test]
    public void T03c_DuplicateTimestamp_NoStepSources_StaysAtPreviousStart()
    {
        FrameTiming[] timing = NormalizeAll(Ms(0, 0), Ms(0, 0));

        AssertStarts(timing, 0, 0);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.Duplicate);
    }

    /// <summary>
    ///     <para>重复之后的新时间戳仍按绝对 PTS 换算，不会被永久推移。</para>
    ///     <para>A fresh timestamp after a duplicate is still converted from its absolute PTS and is not shifted for good.</para>
    /// </summary>
    [Test]
    public void T03c_DuplicateTimestamp_LaterFreshTimestampStaysAbsolute()
    {
        // 期望值来源：f1 重复，起点被前移到 40 毫秒；f2 的 PTS 140 相对首帧 100 为 40 毫秒，f3 为 80 毫秒。
        FrameTiming[] timing = NormalizeAll(Ms(100, 40), Ms(100, 40), Ms(140, 40), Ms(180, 40));

        AssertStarts(timing, 0, 40 * MsTicks, 40 * MsTicks, 80 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.Duplicate, TimestampCorrection.None, TimestampCorrection.None);
    }

    /// <summary>
    ///     <para>回退时间戳记录原值并计数，调度时间不倒退。</para>
    ///     <para>A regressed timestamp keeps its raw value and is counted; the scheduling time never moves backwards.</para>
    /// </summary>
    [Test]
    public void T03d_RegressedTimestamp_ScheduleNeverMovesBackwards()
    {
        // 期望值来源：f2 的 PTS 30 小于 f1 的 40，起点 = f1 起点 40 毫秒 + f1 时长 40 毫秒 = 80 毫秒。
        FrameTiming[] timing = NormalizeAll(Ms(0, 40), Ms(40, 40), Ms(30, 40));

        AssertStarts(timing, 0, 40 * MsTicks, 80 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.None, TimestampCorrection.Regressed);
        Assert.That(timing[2].RawPts, Is.EqualTo(30));
    }

    /// <summary>
    ///     <para>被前移之后，落后于已有调度起点的时间戳仍按回退处理。</para>
    ///     <para>After a forced step, a timestamp that falls behind the existing schedule is still treated as regressed.</para>
    /// </summary>
    [Test]
    public void T03d_RegressedTimestamp_BehindForcedSchedule_StaysMonotonic()
    {
        // 期望值来源：f1 的 PTS 10 回退，起点 = 0 + 100 毫秒；f2 的 PTS 30 绝对值为 −70 毫秒，仍落后，起点 = 100 + 100 = 200 毫秒。
        FrameTiming[] timing = NormalizeAll(Ms(100, 100), Ms(10, 100), Ms(30, 100));

        AssertStarts(timing, 0, 100 * MsTicks, 200 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.Regressed, TimestampCorrection.Regressed);
    }

    /// <summary>
    ///     <para>首帧缺 PTS：以相对 0 起步，之后出现首个有效时间戳时与已有推算对齐，不跳回开头。</para>
    ///     <para>A missing first timestamp starts at relative zero; the first valid timestamp later aligns with the existing inference instead of jumping back to the beginning.</para>
    /// </summary>
    [Test]
    public void T03e_FirstTimestampMissing_LaterValidTimestampAlignsWithInference()
    {
        // 期望值来源：f0 = 0，f1 = 40 毫秒；f2 的 PTS 1000 对齐到已推算的 80 毫秒（基准 = 1000 − 80 = 920 毫秒）；f3 = 1040 − 920 = 120 毫秒。
        FrameTiming[] timing = NormalizeAll(MissingMs(40), MissingMs(40), Ms(1000, 40), Ms(1040, 40));

        AssertStarts(timing, 0, 40 * MsTicks, 80 * MsTicks, 120 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.MissingLastDuration, TimestampCorrection.None, TimestampCorrection.None);
    }

    /// <summary>
    ///     <para>首帧缺 PTS 期间的流逝时间按精确有理数累积：每帧只在写出起点时舍入一次，不累加已舍入的间隔。</para>
    ///     <para>While the first timestamp is missing, elapsed time accumulates as an exact rational: each frame is rounded once when its start is written, never by accumulating rounded intervals.</para>
    /// </summary>
    [Test]
    public void T03e_FirstTimestampMissing_ElapsedTimeIsExactRational()
    {
        // 期望值来源：标称 30000/1001 fps 的间隔 = 10_000_000 × 1001 ÷ 30000 = 1001000/3 = 333666.67 滴答。
        // 已推算流逝时间依次为 1001000/3、2002000/3、3003000/3，起点为 333667、667333、1001000；
        // 累加舍入值会得到 667334，与精确值不符。f3 的 PTS 1000 毫秒对齐到 1001000（基准 = 10000000 − 1001000），f4 = 1401000。
        FrameTiming[] timing = NormalizeAll(MissingMs(0, 30000, 1001), MissingMs(0, 30000, 1001), MissingMs(0, 30000, 1001), Ms(1000, 0, 30000, 1001), Ms(1040, 0, 30000, 1001));

        AssertStarts(timing, 0, 333_667, 667_333, 1_001_000, 1_401_000);
        AssertCorrections(timing,
            TimestampCorrection.MissingNominalRate, TimestampCorrection.MissingNominalRate, TimestampCorrection.MissingNominalRate,
            TimestampCorrection.None, TimestampCorrection.None);
    }

    /// <summary>
    ///     <para>基准确定之后再次缺 PTS，回到「上一帧起点 + 上一帧时长」。</para>
    ///     <para>Once the origin is set, a later missing timestamp goes back to the previous start plus the previous duration.</para>
    /// </summary>
    [Test]
    public void T03e_FirstTimestampMissing_ValidThenMissing_ReturnsToLastDurationRule()
    {
        // 期望值来源：f1 的 PTS 100 对齐到 40 毫秒（基准 = 60 毫秒）；f2 = 40 + f1 时长 40 = 80 毫秒。
        FrameTiming[] timing = NormalizeAll(MissingMs(40), Ms(100, 40), MissingMs(40));

        AssertStarts(timing, 0, 40 * MsTicks, 80 * MsTicks);
        AssertCorrections(timing, TimestampCorrection.None, TimestampCorrection.None, TimestampCorrection.MissingLastDuration);
    }

    /// <summary>
    ///     <para>完全没有可推算的间隔时明确报 <see cref="PlaybackFaultStage.Timeline" /> 阶段故障，不当作 0。</para>
    ///     <para>With no inferable interval at all the normalizer reports an explicit <see cref="PlaybackFaultStage.Timeline" /> fault instead of using zero.</para>
    /// </summary>
    [Test]
    public void T03f_UninferableTimestamp_ReportsTimelineFault()
    {
        var timeline = new PlaybackTimeline();
        FrameTimingInput first = MissingMs();
        FrameTimingInput second = MissingMs();
        FrameTimingInput negativeRate = MissingMs(0, -1, 1);
        FrameTimingInput zeroRate = MissingMs(0, 1, 0);

        // 首帧缺 PTS 不需要间隔：以相对 0 起步。
        Assert.That(timeline.TryNormalize(in first, out FrameTiming firstTiming), Is.Null);
        Assert.That(firstTiming.StartTicks, Is.Zero);
        Assert.That(firstTiming.Correction, Is.EqualTo(TimestampCorrection.None));

        PlaybackFault? fault = timeline.TryNormalize(in second, out FrameTiming timing);
        Assert.That(fault, Is.Not.Null);
        Assert.That(fault!.Stage, Is.EqualTo(PlaybackFaultStage.Timeline));
        Assert.That(fault.Message, Does.Contain("推算"));
        Assert.That(timing, Is.EqualTo(default(FrameTiming)));
        Assert.That(fault.Exception, Is.Null);

        // 标称帧率分子分母不同时为正时视为未知，同样无法推算。
        foreach (FrameTimingInput input in new[] { negativeRate, zeroRate })
        {
            var fresh = new PlaybackTimeline();
            FrameTimingInput head = MissingMs();
            fresh.TryNormalize(in head, out _);
            Assert.That(fresh.TryNormalize(in input, out _), Is.Not.Null);
        }
    }

    /// <summary>
    ///     <para>时间基分子或分母不为正属于输入非法，同样报时间轴故障。</para>
    ///     <para>A time base whose numerator or denominator is not positive is invalid input and also reports a timeline fault.</para>
    /// </summary>
    [TestCase(1, 0)]
    [TestCase(0, 1000)]
    [TestCase(-1, 1000)]
    public void InvalidTimeBase_ReportsTimelineFault(int numerator, int denominator)
    {
        var timeline = new PlaybackTimeline();
        FrameTimingInput input = new(0, numerator, denominator, 0, 0, 0);

        PlaybackFault? fault = timeline.TryNormalize(in input, out FrameTiming timing);

        Assert.That(fault, Is.Not.Null);
        Assert.That(fault!.Stage, Is.EqualTo(PlaybackFaultStage.Timeline));
    }

    /// <summary>
    ///     <para>最近有效间隔跟随最后一个由时间戳给出的正间隔，供重复帧步长与末帧保持时长使用。</para>
    ///     <para>The most recent valid interval follows the last positive timestamp gap, feeding the duplicate step and the last frame's hold.</para>
    /// </summary>
    [Test]
    public void LastInterval_FollowsMostRecentValidGap()
    {
        var timeline = new PlaybackTimeline();
        FrameTimingInput[] inputs = [Ms(0, 40), Ms(40, 40), Ms(100, 0)];
        foreach (FrameTimingInput input in inputs)
            Assert.That(timeline.TryNormalize(in input, out _), Is.Null);

        // 期望值来源：最后两个有效时间戳 100 − 40 = 60 毫秒。
        Assert.That(timeline.LastIntervalTicks, Is.EqualTo(60 * MsTicks));
    }

    /// <summary>
    ///     <para>T04：1/90000 时间基、间隔 3003、连续 100001 个时间戳，每帧与精确有理数换算偏差不超过 1 滴答，且等于逐帧绝对换算。</para>
    ///     <para>T04: time base 1/90000, interval 3003, 100001 consecutive timestamps; every frame stays within one tick of the exact rational conversion and equals the per-frame absolute conversion.</para>
    /// </summary>
    [Test]
    public void T04_TimeBase1Over90000_100001Timestamps_StaysWithinOneTickOfExactRational()
    {
        // 期望值来源：精确有理数 k × 3003 × 10_000_000 ÷ 90000（中点远离零），由独立的大整数参考逐帧计算。
        var timeline = new PlaybackTimeline();
        long firstMismatch = -1;
        long maxDeviation = 0;
        long lastStartTicks = 0;
        for (long k = 0; k <= 100_000; k++)
        {
            FrameTimingInput input = new(3003 * k, 1, 90_000, 3003, 0, 0);
            PlaybackFault? fault = timeline.TryNormalize(in input, out FrameTiming timing);
            long expected = ExactTicks(3003 * k * TicksPerSecond, 90_000);
            long deviation = Math.Abs(timing.StartTicks - expected);
            if (deviation > maxDeviation) maxDeviation = deviation;
            if (fault is not null || timing.FrameIndex != k || timing.StartTicks != expected || timing.Correction != TimestampCorrection.None)
            {
                firstMismatch = k;
                break;
            }
            lastStartTicks = timing.StartTicks;
        }

        Assert.That(firstMismatch, Is.EqualTo(-1), "首个与精确有理数换算不一致的帧序号。");
        Assert.That(maxDeviation, Is.LessThanOrEqualTo(1));
        Assert.That(lastStartTicks, Is.EqualTo(33_366_666_667), "末点：round(100000 × 3003 × 10^7 / 90000)。");

        // 非累加证明：累加每帧舍入值 333667 在 k = 3 时得 1001001，k = 100000 时得 33366700000，都与逐帧绝对换算不同。
        var absolute = new PlaybackTimeline();
        long third = 0;
        for (long k = 0; k <= 3; k++)
        {
            FrameTimingInput input = new(3003 * k, 1, 90_000, 3003, 0, 0);
            absolute.TryNormalize(in input, out FrameTiming timing);
            third = timing.StartTicks;
        }
        Assert.That(third, Is.EqualTo(1_001_000));
        Assert.That(third, Is.Not.EqualTo(3 * 333_667));
        Assert.That(lastStartTicks, Is.Not.EqualTo(100_000L * 333_667));
    }

    /// <summary>
    ///     <para>依次归一化全部输入，任何一帧出现故障都视为失败。</para>
    ///     <para>Normalizes every input in order; a fault on any frame fails the test.</para>
    /// </summary>
    private static FrameTiming[] NormalizeAll(params FrameTimingInput[] inputs)
    {
        var timeline = new PlaybackTimeline();
        var result = new FrameTiming[inputs.Length];
        for (var i = 0; i < inputs.Length; i++)
        {
            PlaybackFault? fault = timeline.TryNormalize(in inputs[i], out FrameTiming timing);
            Assert.That(fault, Is.Null, $"第 {i} 帧不应产生时间轴故障：{fault?.Message}");
            result[i] = timing;
        }
        return result;
    }

    private static void AssertStarts(FrameTiming[] timing, params long[] expected)
    {
        Assert.That(timing.Select(frame => frame.StartTicks), Is.EqualTo(expected));
    }

    private static void AssertCorrections(FrameTiming[] timing, params TimestampCorrection[] expected)
    {
        Assert.That(timing.Select(frame => frame.Correction), Is.EqualTo(expected));
    }

    /// <summary>
    ///     <para>独立的精确参考：带符号整数相除，余数绝对值达到分母一半时远离零进位。</para>
    ///     <para>Independent exact reference: signed integer division, stepping away from zero once the remainder reaches half the denominator.</para>
    /// </summary>
    private static long ExactTicks(long numerator, long denominator)
    {
        BigInteger quotient = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
        if (BigInteger.Abs(remainder) * 2 >= denominator) quotient += numerator < 0 ? -1 : 1;
        return (long)quotient;
    }
}
