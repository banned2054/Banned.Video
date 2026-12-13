using Banned.Video.Playback.Utils;
using System.Numerics;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="PlaybackTime.ToTicks" /> 的参数校验、中点舍入、长序列无漂移与溢出检测。期望值由定义式独立算出。</para>
///     <para>Checks argument validation, midpoint rounding, drift-free long sequences and overflow detection of <see cref="PlaybackTime.ToTicks" />. Expected values are derived independently from the defining formula.</para>
/// </summary>
[TestFixture]
public sealed class PlaybackTimeTests
{
    private const long TicksPerSecond = 10_000_000;

    /// <summary>
    ///     <para>分母不为正时抛出 <see cref="ArgumentOutOfRangeException" />，不进行任何换算。</para>
    ///     <para>A non-positive denominator throws <see cref="ArgumentOutOfRangeException" /> without converting anything.</para>
    /// </summary>
    [Test]
    public void ToTicks_DenominatorNotPositive_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackTime.ToTicks(1, 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackTime.ToTicks(1, 1, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackTime.ToTicks(0, 1, int.MinValue));
    }

    /// <summary>
    ///     <para>恰好落在中点（小数部分 0.5）时远离零舍入；其余情况取最近整数。</para>
    ///     <para>Values exactly halfway (fractional part 0.5) round away from zero; other values round to the nearest integer.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         期望值来源：定义式 round(value × 10_000_000 × numerator / denominator)。
    ///         例：1 ÷ 4_000_000 × 10_000_000 = 2.5，中点远离零得 3；−2.5 得 −3；5 ÷ 20_000_000 × 10_000_000 = 2.5 得 3；
    ///         3003 ÷ 90000 × 10_000_000 = 333666.667 得 333667。
    ///     </para>
    ///     <para>
    ///         Expected values come from the defining formula round(value × 10_000_000 × numerator / denominator).
    ///         For example 1 ÷ 4_000_000 × 10_000_000 = 2.5, which rounds away from zero to 3; −2.5 gives −3; 5 ÷ 20_000_000 × 10_000_000 = 2.5 gives 3;
    ///         3003 ÷ 90000 × 10_000_000 = 333666.667, which gives 333667.
    ///     </para>
    /// </remarks>
    [TestCase(1, 1, 2_000_000, 5)]
    [TestCase(1, 1, 4_000_000, 3)]
    [TestCase(-1, 1, 4_000_000, -3)]
    [TestCase(1, 1, 8_000_000, 1)]
    [TestCase(3, 1, 8_000_000, 4)]
    [TestCase(-3, 1, 8_000_000, -4)]
    [TestCase(3, 1, 20_000_000, 2)]
    [TestCase(5, 1, 20_000_000, 3)]
    [TestCase(7, 3, 2_000_000, 105)]
    [TestCase(1, 1, 3, 3_333_333)]
    [TestCase(2, 1, 3, 6_666_667)]
    [TestCase(3003, 1, 90_000, 333_667)]
    [TestCase(-3003, 1, 90_000, -333_667)]
    public void ToTicks_MidpointRoundsAwayFromZero(long value, int numerator, int denominator, long expected)
    {
        Assert.That(PlaybackTime.ToTicks(value, numerator, denominator), Is.EqualTo(expected));
    }

    /// <summary>
    ///     <para>以 128 位整数作中间值：乘积远超 64 位而商仍在范围内时结果精确，与独立的大整数参考一致。</para>
    ///     <para>With a 128-bit intermediate the result is exact when the product far exceeds 64 bits but the quotient still fits, matching an independent big-integer reference.</para>
    /// </summary>
    [Test]
    public void ToTicks_WideIntermediate_MatchesExactRational()
    {
        // (2^63 − 1) × 10^7 ≈ 9.2 × 10^25，超出 64 位；除以 int.MaxValue 后约 4.29 × 10^16，仍在 64 位范围内。
        long positive = ExactTicks(BigInteger.One * long.MaxValue * TicksPerSecond, int.MaxValue);
        long negative = ExactTicks(BigInteger.One * long.MinValue * TicksPerSecond, int.MaxValue);
        Assert.That(PlaybackTime.ToTicks(long.MaxValue, 1, int.MaxValue), Is.EqualTo(positive));
        Assert.That(PlaybackTime.ToTicks(long.MinValue, 1, int.MaxValue), Is.EqualTo(negative));
    }

    /// <summary>
    ///     <para>超长序列逐点等于精确有理数换算，没有累加舍入带来的漂移。</para>
    ///     <para>Every point of a very long sequence equals the exact rational conversion; accumulating rounded values would drift.</para>
    /// </summary>
    [Test]
    public void ToTicks_LongSequence_HasNoDriftAgainstExactRational()
    {
        // 29.97 fps：间隔 3003 个 1/90000 单位 = 333666.67 滴答，逐次相乘的精确值不可能与累加 round(333666.67) 一致。
        long firstMismatch = -1;
        for (long k = 0; k <= 100_000; k++)
        {
            long value = 3003 * k;
            long expected = ExactTicks(value * TicksPerSecond, 90_000);
            if (PlaybackTime.ToTicks(value, 1, 90_000) != expected)
            {
                firstMismatch = k;
                break;
            }
        }
        Assert.That(firstMismatch, Is.EqualTo(-1), "首个与精确有理数换算不一致的帧序号。");

        // 末点：精确值 round(100000 × 3003 × 10^7 / 90000) = 33366666667，而累加每帧舍入值得到 100000 × 333667 = 33366700000。
        Assert.That(PlaybackTime.ToTicks(3003L * 100_000, 1, 90_000), Is.EqualTo(33_366_666_667));
        Assert.That(PlaybackTime.ToTicks(3003L * 100_000, 1, 90_000), Is.Not.EqualTo(100_000L * 333_667));
    }

    /// <summary>
    ///     <para>换算结果超出 64 位整数范围时抛出 <see cref="OverflowException" />，不回绕。</para>
    ///     <para>A result outside the 64-bit integer range throws <see cref="OverflowException" /> instead of wrapping around.</para>
    /// </summary>
    [TestCase(long.MaxValue, 1, 1)]
    [TestCase(long.MinValue, 1, 1)]
    [TestCase(long.MaxValue, int.MaxValue, 1)]
    [TestCase(922_337_203_686L, 1, 1)]
    [TestCase(-922_337_203_686L, 1, 1)]
    public void ToTicks_ResultOutsideInt64_ThrowsOverflow(long value, int numerator, int denominator)
    {
        Assert.Throws<OverflowException>(() => PlaybackTime.ToTicks(value, numerator, denominator));
    }

    /// <summary>
    ///     <para>恰好落在 64 位边界内的最大换算结果保持精确，边界之外才报溢出。</para>
    ///     <para>The largest conversions that still fit in 64 bits stay exact; only values beyond the boundary report overflow.</para>
    /// </summary>
    [Test]
    public void ToTicks_Int64Boundary_IsExact()
    {
        // long.MaxValue = 9223372036854775807；922337203685 × 10^7 = 9223372036850000000 不越界，再多 1 即越界。
        Assert.That(PlaybackTime.ToTicks(922_337_203_685L, 1, 1), Is.EqualTo(9_223_372_036_850_000_000L));
        Assert.That(PlaybackTime.ToTicks(-922_337_203_685L, 1, 1), Is.EqualTo(-9_223_372_036_850_000_000L));
    }

    /// <summary>
    ///     <para>独立的精确参考：带符号整数相除，余数绝对值达到分母一半时远离零进位。</para>
    ///     <para>Independent exact reference: signed integer division, stepping away from zero once the remainder reaches half the denominator.</para>
    /// </summary>
    private static long ExactTicks(BigInteger numerator, BigInteger denominator)
    {
        BigInteger quotient = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
        if (BigInteger.Abs(remainder) * 2 >= denominator) quotient += numerator < 0 ? -1 : 1;
        return (long)quotient;
    }
}
