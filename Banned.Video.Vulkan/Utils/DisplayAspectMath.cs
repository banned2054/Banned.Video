namespace Banned.Video.Vulkan.Utils;

/// <summary>
///     <para>样本宽高比（SAR）的整数校验、约分与显示宽高换算。布局只借用显示宽高比，帧的存储宽高、行距与采样尺寸保持不变。</para>
///     <para>Integer validation, reduction, and display-dimension conversion for the sample aspect ratio (SAR). Layout only borrows the display aspect ratio; the stored dimensions, strides, and sampling sizes of a frame stay unchanged.</para>
/// </summary>
internal static class DisplayAspectMath
{
    /// <summary>
    ///     <para>校验并约分样本宽高比。</para>
    ///     <para>Validates and reduces a sample aspect ratio.</para>
    /// </summary>
    /// <param name="numerator">
    ///     <para>样本宽高比的分子。</para>
    ///     <para>Numerator of the sample aspect ratio.</para>
    /// </param>
    /// <param name="denominator">
    ///     <para>样本宽高比的分母。</para>
    ///     <para>Denominator of the sample aspect ratio.</para>
    /// </param>
    /// <returns>
    ///     <para>约分后的宽高比；(0, 0) 表示未知，调用方按 1:1 布局。</para>
    ///     <para>The reduced ratio; (0, 0) means unknown and callers lay out as 1:1.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="numerator" /> 与 <paramref name="denominator" /> 既不同时为 0，也不同时为正数。</para>
    ///     <para><paramref name="numerator" /> and <paramref name="denominator" /> are neither both 0 nor both positive.</para>
    /// </exception>
    internal static (int Numerator, int Denominator) Normalize(int numerator, int denominator)
    {
        if (numerator == 0 && denominator == 0) return (0, 0);

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);

        int divisor = (int)GreatestCommonDivisor(numerator, denominator);
        return (numerator / divisor, denominator / divisor);
    }

    /// <summary>
    ///     <para>把帧的存储宽高换算为显示宽高：宽度乘以宽高比的分子，高度乘以宽高比的分母。</para>
    ///     <para>Converts stored frame dimensions to display dimensions: the width times the ratio numerator and the height times the ratio denominator.</para>
    /// </summary>
    /// <remarks>
    ///     <para>乘积超出整数范围时先精确约分，仍超限时等比缩放并取整，最小为 1。</para>
    ///     <para>Oversized products are reduced exactly first, then scaled together and rounded to at least one if needed.</para>
    /// </remarks>
    /// <param name="width">
    ///     <para>帧的存储宽度（像素），必须大于 0。</para>
    ///     <para>Stored width of the frame in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>帧的存储高度（像素），必须大于 0。</para>
    ///     <para>Stored height of the frame in pixels; must be positive.</para>
    /// </param>
    /// <param name="numerator">
    ///     <para>已约分的宽高比分子；与分母同为 0 表示未知。</para>
    ///     <para>Reduced ratio numerator; both 0 with the denominator means unknown.</para>
    /// </param>
    /// <param name="denominator">
    ///     <para>已约分的宽高比分母；与分子同为 0 表示未知。</para>
    ///     <para>Reduced ratio denominator; both 0 with the numerator means unknown.</para>
    /// </param>
    /// <returns>
    ///     <para>显示 (宽度, 高度)。</para>
    ///     <para>The display (width, height).</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽度或高度不大于 0，或宽高比既不同时为 0，也不同时为正数。</para>
    ///     <para>The width or height is not positive, or the ratio is neither both 0 nor both positive.</para>
    /// </exception>
    internal static (int Width, int Height) ToDisplaySize(int width, int height, int numerator, int denominator)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        // 未知宽高比按 1:1 布局：直接返回存储宽高，结果与未设置宽高比时逐位相同。
        if (numerator == 0 && denominator == 0) return (width, height);

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);

        long x = (long)width * numerator;
        long y = (long)height * denominator;
        if (x <= int.MaxValue && y <= int.MaxValue) return ((int)x, (int)y);

        long divisor = GreatestCommonDivisor(x, y);
        x /= divisor;
        y /= divisor;
        if (x <= int.MaxValue && y <= int.MaxValue) return ((int)x, (int)y);

        // 固定长边，避免两次取整引入额外误差。
        int shorter = Math.Max(1, (int)Math.Round((double)Math.Min(x, y) / Math.Max(x, y) * int.MaxValue));
        return x > y ? (int.MaxValue, shorter) : (shorter, int.MaxValue);
    }

    /// <summary>
    ///     <para>用欧几里得算法计算两个正整数的最大公约数。</para>
    ///     <para>Computes the greatest common divisor of two positive integers using Euclid's algorithm.</para>
    /// </summary>
    private static long GreatestCommonDivisor(long left, long right)
    {
        while (right != 0)
        {
            (left, right) = (right, left % right);
        }

        return left;
    }
}
