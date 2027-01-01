namespace Banned.Video.FFmpeg.Models;

/// <summary>
///     <para>独占交错 PCM 的有效前缀，时间均为未经归零的百纳秒刻度。</para>
///     <para>Owns the valid prefix of interleaved PCM with unnormalized timestamps in 100 ns ticks.</para>
/// </summary>
internal sealed class DecodedAudioBlock
{
    private readonly byte[] _buffer;

    /// <summary>
    ///     <para>接管转换器输出，不再复用底层数组。</para>
    ///     <para>Takes over converter output without reusing its backing array.</para>
    /// </summary>
    internal DecodedAudioBlock(
        PcmFormat format, byte[] buffer, int frames, long pts, long duration, int generation, bool estimated, bool tail)
    {
        Format = format;
        _buffer = buffer;
        FrameCount = frames;
        PtsTicks = pts;
        DurationTicks = duration;
        FormatGeneration = generation;
        IsEstimated = estimated;
        IsResamplerTail = tail;
    }

    /// <summary>
    ///     <para>目标交错格式。</para>
    ///     <para>Target interleaved format.</para>
    /// </summary>
    internal PcmFormat Format { get; }

    /// <summary>
    ///     <para>有效帧数。</para>
    ///     <para>Valid frame count.</para>
    /// </summary>
    internal int FrameCount { get; }

    /// <summary>
    ///     <para>有效样本的只读视图。</para>
    ///     <para>Read-only view of valid samples.</para>
    /// </summary>
    internal ReadOnlySpan<byte> Samples => _buffer.AsSpan(0, checked(FrameCount * Format.Stride));

    /// <summary>
    ///     <para>首帧时间，可为负。</para>
    ///     <para>First frame time, possibly negative.</para>
    /// </summary>
    internal long PtsTicks { get; }

    /// <summary>
    ///     <para>由累计帧边界相减得到的时长。</para>
    ///     <para>Duration from cumulative frame boundaries.</para>
    /// </summary>
    internal long DurationTicks { get; }

    /// <summary>
    ///     <para>源格式世代，从一开始。</para>
    ///     <para>Source format generation starting at one.</para>
    /// </summary>
    internal int FormatGeneration { get; }

    /// <summary>
    ///     <para>时间锚点尚无有效解码时间戳。</para>
    ///     <para>Whether the anchor still lacks a valid decoded timestamp.</para>
    /// </summary>
    internal bool IsEstimated { get; }

    /// <summary>
    ///     <para>是否来自转换器排空。</para>
    ///     <para>Whether produced by draining the resampler.</para>
    /// </summary>
    internal bool IsResamplerTail { get; }
}
