namespace Banned.Video.Playback.Models;

/// <summary>
///     <para>设备帧半开区间与原始媒体时间的对应关系，内容静音仍计入有效时长。</para>
///     <para>Maps a half-open device frame range to raw media time, counting intentional silence as content.</para>
/// </summary>
internal readonly record struct AudioClockSegment(
    long DeviceGeneration, int SampleRate, long StartFrame, long FrameCount,
    long StartMediaTicks, long DurationTicks, bool IsUnderrun = false)
{
    /// <summary>
    ///     <para>设备帧排他终点。</para>
    ///     <para>Exclusive device frame end.</para>
    /// </summary>
    internal long EndFrame => checked(StartFrame + FrameCount);

    /// <summary>
    ///     <para>原始媒体终点，欠载段与起点相同。</para>
    ///     <para>Raw media end, equal to the start for an underrun.</para>
    /// </summary>
    internal long EndMediaTicks => checked(StartMediaTicks + DurationTicks);

    /// <summary>
    ///     <para>验证设备范围、媒体时长和相对共同原点的可表示性。</para>
    ///     <para>Checks device range, media duration and representability relative to the shared origin.</para>
    /// </summary>
    internal void Validate(long origin)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(DeviceGeneration);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SampleRate);
        ArgumentOutOfRangeException.ThrowIfNegative(StartFrame);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(FrameCount);
        if (IsUnderrun ? DurationTicks != 0 : DurationTicks <= 0)
            throw new ArgumentOutOfRangeException(nameof(DurationTicks));
        _ = EndFrame;
        _ = checked(StartMediaTicks - origin);
        _ = checked(EndMediaTicks - origin);
    }

    /// <summary>
    ///     <para>按该段实际媒体时长换算，允许恰好取终点，不额外乘播放速率。</para>
    ///     <para>Scales by actual segment duration including the exact end without applying playback speed again.</para>
    /// </summary>
    internal long Map(long frame, long origin)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frame, StartFrame);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(frame, EndFrame);
        Int128 elapsed = (Int128)(frame - StartFrame) * DurationTicks / FrameCount;
        return checked((long)((Int128)StartMediaTicks + elapsed - origin));
    }
}
