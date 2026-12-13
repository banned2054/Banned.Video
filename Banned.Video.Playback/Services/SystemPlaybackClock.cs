using System.Diagnostics;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>基于 <see cref="Stopwatch" /> 的单调时钟，读数为 100 ns 滴答。</para>
///     <para>A <see cref="Stopwatch" /> based monotonic clock whose readings are in 100 ns ticks.</para>
/// </summary>
internal sealed class SystemPlaybackClock : IPlaybackClock
{
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();

    /// <summary>
    ///     <para>自本实例创建起的单调读数（100 ns 滴答）。</para>
    ///     <para>Monotonic reading in 100 ns ticks since this instance was created.</para>
    /// </summary>
    public long Now => Stopwatch.GetElapsedTime(_startTimestamp).Ticks;
}
