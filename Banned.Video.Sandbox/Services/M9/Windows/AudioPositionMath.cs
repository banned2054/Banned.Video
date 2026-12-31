using Banned.Video.Playback.Models;

namespace Banned.Video.Sandbox.Services.M9.Windows;

/// <summary>
///     <para>将设备位置和同次采样的 QPC 映射到播放时钟。</para>
///     <para>Maps device position and its associated QPC reading to playback time.</para>
/// </summary>
internal static class AudioPositionMath
{
    /// <summary>
    ///     <para>以整数向下换算位置，不缓存跨设备频率。</para>
    ///     <para>Scales position down with integer arithmetic without caching frequency across devices.</para>
    /// </summary>
    public static long Scale(long position, long frequency, long unitsPerSecond = TimeSpan.TicksPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frequency);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(unitsPerSecond);
        return checked((long)((Int128)position * unitsPerSecond / frequency));
    }

    /// <summary>
    ///     <para>将设备报告的百纳秒 QPC 时刻关联至同一单调时钟，拒绝未来和负值。</para>
    ///     <para>Correlates device QPC in 100 ns units with the monotonic clock, rejecting future and negative readings.</para>
    /// </summary>
    public static long SampleTime(long deviceQpc, long nowQpc, long now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deviceQpc);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(deviceQpc, nowQpc);
        ArgumentOutOfRangeException.ThrowIfLessThan(now, nowQpc - deviceQpc);
        return now - (nowQpc - deviceQpc);
    }
}
