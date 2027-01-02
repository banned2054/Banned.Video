using System;
using System.Threading.Tasks;

namespace Banned.Video.Sandbox.Android.Services;

/// <summary>
///     <para>等待旧会话明确归还资源。</para>
///     <para>Waits for confirmed release of the previous session's resources.</para>
/// </summary>
internal static class PlaybackDrain
{
    /// <summary>
    ///     <para>后台挂起可能延迟排空。超时仅提示，重启取决于最终清理结果。</para>
    ///     <para>Background suspension can delay draining. Timeout only warns and restart depends on the final result.</para>
    /// </summary>
    internal static async Task<bool> ConfirmAsync(Task<bool> cleanup, TimeSpan warningAfter, Action pending)
    {
        try
        {
            return await cleanup.WaitAsync(warningAfter);
        }
        catch (TimeoutException) when (!cleanup.IsFaulted)
        {
            if (!cleanup.IsCompleted) pending();
            return await cleanup;
        }
    }
}

/// <summary>
///     <para>限定对照组与物理输出尺寸，未知参数保留回读。</para>
///     <para>Constrains comparison groups and pixel sizes, retaining readback for unknown groups.</para>
/// </summary>
internal readonly record struct PlaybackRun(
    char Group, int Width, int Height, long FailAfter, bool Hold, bool Skia = false, bool Audio = false)
{
    /// <summary>
    ///     <para>只有 EGL 进程的共享组可发起协商。</para>
    ///     <para>Only sharing groups in the EGL process may negotiate sharing.</para>
    /// </summary>
    internal bool Share => Group is 'C' or 'D';

    /// <summary>
    ///     <para>按活动和启动参数确定本次会话的配置。</para>
    ///     <para>Derives the session configuration from the activity and launch extras.</para>
    /// </summary>
    internal static PlaybackRun Select(
        bool egl, string? group, string? size, long failAfter, bool hold, bool skia = false, bool audio = false)
    {
        char mode = !egl ? 'A' : group switch { "C" => 'C', "D" => 'D', _ => 'B' };
        var (width, height) = size switch { "hd" => (1920, 1080), "ref" => (3008, 1743), _ => (0, 0) };
        bool share = mode is 'C' or 'D';
        return new PlaybackRun(mode, width, height, share && failAfter >= 0 ? failAfter : -1, hold, share && skia, audio);
    }
}

/// <summary>
///     <para>预分配样本交付记录，仅在会话结束时排序。</para>
///     <para>Preallocates sample delivery measurements, sorting only at session end.</para>
/// </summary>
internal sealed class DeliverySeries
{
    private readonly long[] _intervals = new long[539];
    private int _count;
    private long _lastTicks;
    private long _lastIndex = -1;
    private long _maxGap;

    /// <summary>
    ///     <para>仅记录递增的已确认帧。</para>
    ///     <para>Records only increasing confirmed frames.</para>
    /// </summary>
    internal void Record(long index, long ticks)
    {
        if (index <= _lastIndex) return;
        _maxGap = Math.Max(_maxGap, index - _lastIndex - 1);
        if (_lastIndex >= 0 && _count < _intervals.Length) _intervals[_count++] = ticks - _lastTicks;
        _lastIndex = index;
        _lastTicks = ticks;
    }

    /// <summary>
    ///     <para>按向上取整的秩返回毫秒分位数及最长连续漏帧数。</para>
    ///     <para>Returns nearest-rank percentiles in milliseconds and the longest gap.</para>
    /// </summary>
    internal (double P50, double P95, double P99, long Gap) Summarize()
    {
        Array.Sort(_intervals, 0, _count);
        return (Percentile(50), Percentile(95), Percentile(99), _maxGap);
    }

    /// <summary>
    ///     <para>无间隔时返回零。</para>
    ///     <para>Returns zero when no intervals exist.</para>
    /// </summary>
    private double Percentile(int percent) =>
        _count == 0 ? 0 : _intervals[(_count * percent - 1) / 100] / (double)TimeSpan.TicksPerMillisecond;
}
