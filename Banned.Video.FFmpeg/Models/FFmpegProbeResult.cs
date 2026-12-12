namespace Banned.Video.FFmpeg.Models;

/// <summary>
///     <para>已加载的原生库及其运行时版本、许可与构建参数。</para>
///     <para>A loaded library with its runtime version, license and build options.</para>
/// </summary>
internal sealed record FFmpegLibraryInfo(string Name, string Path, Version Version, string License, string Configuration);

/// <summary>
///     <para>受控样本的首帧探测结果，所有值均独立于原生资源。</para>
///     <para>First-frame diagnostics for a controlled sample, independent of native resources.</para>
/// </summary>
internal sealed record FFmpegProbeResult
{
    /// <summary>
    ///     <para>是否成功解出首帧。</para>
    ///     <para>Whether decoding produced the first frame.</para>
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    ///     <para>完成或失败的阶段。</para>
    ///     <para>The completed or failed stage.</para>
    /// </summary>
    public string Stage { get; init; } = string.Empty;

    /// <summary>
    ///     <para>错误位置和原因。</para>
    ///     <para>The error location and reason.</para>
    /// </summary>
    public string Error { get; init; } = string.Empty;

    /// <summary>
    ///     <para>已核验的原生库。</para>
    ///     <para>The validated native libraries.</para>
    /// </summary>
    public IReadOnlyList<FFmpegLibraryInfo> Libraries { get; init; } = [];

    /// <summary>
    ///     <para>输入流数量。</para>
    ///     <para>The number of input streams.</para>
    /// </summary>
    public int StreamCount { get; init; }

    /// <summary>
    ///     <para>视频流序号。</para>
    ///     <para>The video stream index.</para>
    /// </summary>
    public int StreamIndex { get; init; } = -1;

    /// <summary>
    ///     <para>首帧宽度。</para>
    ///     <para>The first frame width.</para>
    /// </summary>
    public int Width { get; init; }

    /// <summary>
    ///     <para>首帧高度。</para>
    ///     <para>The first frame height.</para>
    /// </summary>
    public int Height { get; init; }

    /// <summary>
    ///     <para>解码像素格式。</para>
    ///     <para>The decoded pixel format.</para>
    /// </summary>
    public string PixelFormat { get; init; } = string.Empty;

    /// <summary>
    ///     <para>以流时间基表示的帧 PTS。</para>
    ///     <para>The frame PTS in stream time base units.</para>
    /// </summary>
    public long Timestamp { get; init; }

    /// <summary>
    ///     <para>有效亮度样本的总和，排除行填充。</para>
    ///     <para>The sum of active luma samples excluding padding.</para>
    /// </summary>
    public long LumaChecksum { get; init; }
}
