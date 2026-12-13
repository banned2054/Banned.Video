using System.Numerics;

namespace Banned.Video.Playback.Utils;

/// <summary>
///     <para>带符号的精确有理数：分子为 128 位整数，分母恒为正且已约分。用作时间轴换算中不舍入的中间值。</para>
///     <para>A signed exact rational number with a 128-bit numerator and a reduced, strictly positive denominator. It serves as the unrounded intermediate value in timeline conversion.</para>
/// </summary>
/// <remarks>
///     <para>算术溢出一律抛出 <see cref="OverflowException" />，由调用方按时间轴故障处理；本类型不做浮点运算。</para>
///     <para>Arithmetic overflow always throws <see cref="OverflowException" /> for the caller to report as a timeline fault; this type performs no floating-point arithmetic.</para>
/// </remarks>
internal readonly struct PlaybackRational
{
    /// <summary>
    ///     <para>精确的零。</para>
    ///     <para>Exact zero.</para>
    /// </summary>
    public static readonly PlaybackRational Zero = new(Int128.Zero, Int128.One);

    /// <summary>
    ///     <para>分子。</para>
    ///     <para>The numerator.</para>
    /// </summary>
    public Int128 Numerator { get; }

    /// <summary>
    ///     <para>分母，恒为正。</para>
    ///     <para>The denominator; always positive.</para>
    /// </summary>
    public Int128 Denominator { get; }

    private PlaybackRational(Int128 numerator, Int128 denominator)
    {
        Numerator = numerator;
        Denominator = denominator;
    }

    /// <summary>
    ///     <para>是否恰好为零。</para>
    ///     <para>Whether the value is exactly zero.</para>
    /// </summary>
    public bool IsZero => Numerator == 0;

    /// <summary>
    ///     <para>由分子分母构造并约分；分母为负时把符号归到分子上。</para>
    ///     <para>Creates a reduced value from a numerator and a denominator; a negative denominator moves its sign to the numerator.</para>
    /// </summary>
    /// <param name="numerator">
    ///     <para>分子。</para>
    ///     <para>The numerator.</para>
    /// </param>
    /// <param name="denominator">
    ///     <para>分母，不得为零。</para>
    ///     <para>The denominator; must not be zero.</para>
    /// </param>
    /// <returns>
    ///     <para>约分后的有理数。</para>
    ///     <para>The reduced rational number.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="denominator" /> 为零。</para>
    ///     <para><paramref name="denominator" /> is zero.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>取反最小值时溢出。</para>
    ///     <para>Negating the minimum value overflowed.</para>
    /// </exception>
    public static PlaybackRational FromRatio(Int128 numerator, Int128 denominator)
    {
        ArgumentOutOfRangeException.ThrowIfZero(denominator);
        checked
        {
            if (denominator < 0)
            {
                numerator = -numerator;
                denominator = -denominator;
            }

            // 整除时无需求最大公约数，这是时长与常见时间基的多数情况。
            Int128 divisor = numerator % denominator == 0 ? denominator : GreatestCommonDivisor(numerator, denominator);
            return new PlaybackRational(numerator / divisor, denominator / divisor);
        }
    }

    /// <summary>
    ///     <para>精确相加并约分。</para>
    ///     <para>Adds exactly and reduces.</para>
    /// </summary>
    /// <param name="left">
    ///     <para>左操作数。</para>
    ///     <para>The left operand.</para>
    /// </param>
    /// <param name="right">
    ///     <para>右操作数。</para>
    ///     <para>The right operand.</para>
    /// </param>
    /// <returns>
    ///     <para>约分后的和。</para>
    ///     <para>The reduced sum.</para>
    /// </returns>
    public static PlaybackRational Add(in PlaybackRational left, in PlaybackRational right)
    {
        if (left.IsZero) return right;
        if (right.IsZero) return left;
        return FromRatio(
            checked(left.Numerator * right.Denominator + right.Numerator * left.Denominator),
            checked(left.Denominator * right.Denominator));
    }

    /// <summary>
    ///     <para>精确相减并约分。</para>
    ///     <para>Subtracts exactly and reduces.</para>
    /// </summary>
    /// <param name="left">
    ///     <para>被减数。</para>
    ///     <para>The minuend.</para>
    /// </param>
    /// <param name="right">
    ///     <para>减数。</para>
    ///     <para>The subtrahend.</para>
    /// </param>
    /// <returns>
    ///     <para>约分后的差。</para>
    ///     <para>The reduced difference.</para>
    /// </returns>
    public static PlaybackRational Subtract(in PlaybackRational left, in PlaybackRational right)
    {
        // 任一侧为零时结果已是约分形式，直接返回以免多余的除法与最大公约数计算。
        if (right.IsZero) return left;
        return FromRatio(
            checked(left.Numerator * right.Denominator - right.Numerator * left.Denominator),
            checked(left.Denominator * right.Denominator));
    }

    /// <summary>
    ///     <para>精确比较大小。</para>
    ///     <para>Compares exactly.</para>
    /// </summary>
    /// <param name="other">
    ///     <para>另一操作数。</para>
    ///     <para>The other operand.</para>
    /// </param>
    /// <returns>
    ///     <para>小于、等于、大于时分别为负数、零、正数。</para>
    ///     <para>Negative, zero or positive when this value is less than, equal to, or greater than the other.</para>
    /// </returns>
    public int CompareTo(in PlaybackRational other) => checked(Numerator * other.Denominator).CompareTo(checked(other.Numerator * Denominator));

    /// <summary>
    ///     <para>舍入到 64 位整数，中点远离零。</para>
    ///     <para>Rounds to a 64-bit integer with midpoints rounded away from zero.</para>
    /// </summary>
    /// <returns>
    ///     <para>舍入后的整数值。</para>
    ///     <para>The rounded integer value.</para>
    /// </returns>
    /// <exception cref="OverflowException">
    ///     <para>结果超出 64 位整数范围。</para>
    ///     <para>The result does not fit in a 64-bit integer.</para>
    /// </exception>
    public long RoundToInt64()
    {
        checked
        {
            Int128 quotient = Numerator / Denominator;
            Int128 remainder = Numerator % Denominator;
            if ((remainder < 0 ? -remainder : remainder) * 2 >= Denominator)
                quotient += Numerator < 0 ? -1 : 1;
            if (quotient < long.MinValue || quotient > long.MaxValue)
                throw new OverflowException("有理数舍入结果超出 64 位整数范围。");
            return (long)quotient;
        }
    }

    /// <summary>
    ///     <para>求两个 128 位整数的最大公约数。</para>
    ///     <para>Computes the greatest common divisor of two 128-bit integers.</para>
    /// </summary>
    private static Int128 GreatestCommonDivisor(Int128 left, Int128 right)
    {
        left = left < 0 ? -left : left;
        while (right != 0) (left, right) = (right, left % right);
        return left;
    }
}
