using System.Globalization;
using System.Numerics;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>验收报告使用的时间换算：以 128 位整数把时间基取值换算为 100 ns 滴答，并输出不含浮点误差的毫秒文本。</para>
///     <para>Time conversion used by verification reports: 128-bit integer arithmetic converts time base values into 100 ns ticks and emits millisecond text free of floating point error.</para>
/// </summary>
internal static class M8TimeMath
{
    /// <summary>
    ///     <para>每秒的滴答数，与 <see cref="TimeSpan.TicksPerSecond" /> 相同（100 ns 单位）。</para>
    ///     <para>Ticks per second, identical to <see cref="TimeSpan.TicksPerSecond" /> (100 ns units).</para>
    /// </summary>
    internal const long TicksPerSecond = TimeSpan.TicksPerSecond;

    private const long TicksPerMillisecond = TimeSpan.TicksPerMillisecond;
    private const long MicrosecondsPerSecond = 1_000_000;
    private const string MillisecondFractionFormat = "D4";

    /// <summary>
    ///     <para>把时间基单位的取值换算为 100 ns 滴答：<c>round(取值 × 10_000_000 × 分子 / 分母)</c>，舍入规则固定为中点远离零，与播放调度的换算规则相同。</para>
    ///     <para>Converts a time base value into 100 ns ticks: <c>round(value × 10_000_000 × numerator / denominator)</c> with midpoints always rounded away from zero, the same rule as playback scheduling.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>时间基单位的取值，可为负。</para>
    ///     <para>Value in time base units; may be negative.</para>
    /// </param>
    /// <param name="numerator">
    ///     <para>时间基分子。</para>
    ///     <para>Time base numerator.</para>
    /// </param>
    /// <param name="denominator">
    ///     <para>时间基分母。</para>
    ///     <para>Time base denominator.</para>
    /// </param>
    /// <returns>
    ///     <para>换算后的滴答数；分母不为正或结果超出 64 位整数时为 null。</para>
    ///     <para>The converted ticks, or null when the denominator is not positive or the result does not fit in a 64-bit integer.</para>
    /// </returns>
    internal static long? ToTicks(long value, int numerator, int denominator) => Scale(value, numerator, denominator, TicksPerSecond);

    /// <summary>
    ///     <para>把时间基单位的取值换算为微秒，规则与 <see cref="ToTicks" /> 相同：128 位整数中间值，中点远离零。</para>
    ///     <para>Converts a time base value into microseconds with the same rule as <see cref="ToTicks" />: 128-bit integer intermediates and midpoints rounded away from zero.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>时间基单位的取值，可为负。</para>
    ///     <para>Value in time base units; may be negative.</para>
    /// </param>
    /// <param name="numerator">
    ///     <para>时间基分子。</para>
    ///     <para>Time base numerator.</para>
    /// </param>
    /// <param name="denominator">
    ///     <para>时间基分母。</para>
    ///     <para>Time base denominator.</para>
    /// </param>
    /// <returns>
    ///     <para>换算后的微秒数；分母不为正或结果超出 64 位整数时为 null。</para>
    ///     <para>The converted microseconds, or null when the denominator is not positive or the result does not fit in a 64-bit integer.</para>
    /// </returns>
    internal static long? ToMicroseconds(long value, int numerator, int denominator) => Scale(value, numerator, denominator, MicrosecondsPerSecond);

    // 取值 × 每秒刻度数 × 分子 / 分母：128 位整数中间值，中点远离零。
    private static long? Scale(long value, int numerator, int denominator, long scale)
    {
        if (denominator <= 0) return null;

        // 乘积至多 2^118，128 位中间值不会溢出，因此只有最终结果需要做范围检查。
        Int128 product = (Int128)value * scale * numerator;
        Int128 quotient = product / denominator;
        Int128 remainder = product % denominator;
        if (remainder != 0)
        {
            // 余数与被除数同号；中点及以上的尾数向远离零的方向进位。
            if (product < 0 ? -2 * remainder >= denominator : 2 * remainder >= denominator)
                quotient += product < 0 ? -1 : 1;
        }

        try
        {
            return checked((long)quotient);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>把滴答数写成十进制毫秒文本：保留至多 4 位小数并去掉尾随零，例如 <c>40</c>、<c>33.3333</c>、<c>-0.5</c>。</para>
    ///     <para>Writes ticks as decimal millisecond text with at most 4 fractional digits and no trailing zeros, for example <c>40</c>, <c>33.3333</c> or <c>-0.5</c>.</para>
    /// </summary>
    /// <param name="ticks">
    ///     <para>100 ns 滴答数。</para>
    ///     <para>100 ns ticks.</para>
    /// </param>
    /// <returns>
    ///     <para>与区域设置无关的十进制文本。</para>
    ///     <para>Culture-independent decimal text.</para>
    /// </returns>
    internal static string ToMillisecondsText(long ticks)
    {
        long milliseconds = Math.DivRem(ticks, TicksPerMillisecond, out long fraction);
        if (fraction < 0) fraction = -fraction;
        if (fraction == 0) return milliseconds.ToString(CultureInfo.InvariantCulture);

        string digits = fraction.ToString(MillisecondFractionFormat, CultureInfo.InvariantCulture).TrimEnd('0');
        // 整数部分为 0 的负值在除法中丢失符号，这里补回。
        return string.Create(CultureInfo.InvariantCulture, $"{(ticks < 0 && milliseconds == 0 ? "-" : string.Empty)}{milliseconds}.{digits}");
    }
}
