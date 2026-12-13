using Banned.Video.Playback.Models;

namespace Banned.Video.Tests;

/// <summary>
///     <para>播放调度测试的时间信息样本：统一用 1/1000 时间基，以毫秒书写 PTS 与时长。</para>
///     <para>Timing samples for playback scheduling tests: a 1/1000 time base with PTS and durations written in milliseconds.</para>
/// </summary>
internal static class PlaybackTimingSamples
{
    /// <summary>
    ///     <para>表示时间戳未知的原始 PTS。</summary>
    ///     <para>The raw PTS that marks an unknown timestamp.</para>
    /// </summary>
    public const long Unknown = long.MinValue;

    /// <summary>
    ///     <para>一毫秒的滴答数。</para>
    ///     <para>Ticks in one millisecond.</para>
    /// </summary>
    public const long MsTicks = TimeSpan.TicksPerMillisecond;

    /// <summary>
    ///     <para>时间戳已知的帧：PTS 与时长均为毫秒。</para>
    ///     <para>A frame with a known timestamp; PTS and duration in milliseconds.</para>
    /// </summary>
    public static FrameTimingInput Ms(long ptsMs, long durationMs = 0, int rateNumerator = 0, int rateDenominator = 0) =>
        new(ptsMs, 1, 1000, durationMs, rateNumerator, rateDenominator);

    /// <summary>
    ///     <para>时间戳未知的帧：可带时长与标称帧率。</para>
    ///     <para>A frame with an unknown timestamp; may carry a duration and a nominal rate.</para>
    /// </summary>
    public static FrameTimingInput MissingMs(long durationMs = 0, int rateNumerator = 0, int rateDenominator = 0) =>
        new(Unknown, 1, 1000, durationMs, rateNumerator, rateDenominator);
}
