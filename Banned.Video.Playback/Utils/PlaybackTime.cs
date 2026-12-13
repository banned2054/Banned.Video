using System.Numerics;

namespace Banned.Video.Playback.Utils;

/// <summary>
///     <para>播放调度使用的时间换算。全部为纯整数函数：以 128 位整数作中间值，不使用浮点。</para>
///     <para>Time conversion used by playback scheduling. Pure integer functions with 128-bit intermediates and no floating point.</para>
/// </summary>
internal static class PlaybackTime
{
    /// <summary>
    ///     <para>每秒的滴答数，与 <see cref="TimeSpan.TicksPerSecond" /> 相同。</para>
    ///     <para>Ticks per second, identical to <see cref="TimeSpan.TicksPerSecond" />.</para>
    /// </summary>
    public const long TicksPerSecond = TimeSpan.TicksPerSecond;

    /// <summary>
    ///     <para>把时间基单位的值换算为 100 ns 滴答：<c>round(value × 10_000_000 × numerator / denominator)</c>，舍入规则固定为中点远离零。</para>
    ///     <para>Converts a value in time base units to 100 ns ticks: <c>round(value × 10_000_000 × numerator / denominator)</c>, with midpoints always rounded away from zero.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>时间基单位的值，可为负。</para>
    ///     <para>Value in time base units; may be negative.</para>
    /// </param>
    /// <param name="numerator">
    ///     <para>比例因子分子。</para>
    ///     <para>Numerator of the scale factor.</para>
    /// </param>
    /// <param name="denominator">
    ///     <para>比例因子分母，必须为正。</para>
    ///     <para>Denominator of the scale factor; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>换算后的滴答数。</para>
    ///     <para>The converted ticks.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="denominator" /> 不为正。</para>
    ///     <para><paramref name="denominator" /> is not positive.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>换算结果超出 64 位整数范围。</para>
    ///     <para>The converted result does not fit in a 64-bit integer.</para>
    /// </exception>
    public static long ToTicks(long value, int numerator, int denominator)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);
        // 乘积至多 2^118，128 位中间值不会溢出，因此只有最终结果需要做范围检查。
        return PlaybackRational.FromRatio((Int128)value * TicksPerSecond * numerator, denominator).RoundToInt64();
    }
}
