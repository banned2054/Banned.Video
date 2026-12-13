using Banned.Video.FFmpeg.Models;

namespace Banned.Video.FFmpeg.Utils;

/// <summary>
///     <para>FFmpeg 公开像素格式名称到本层可表示的 4:2:0 像素布局的映射；其余格式一律视为不可表示。</para>
///     <para>Mapping from FFmpeg public pixel format names to the 4:2:0 layouts representable by this layer; every other format counts as not representable.</para>
/// </summary>
/// <remarks>
///     <para>
///         只接受 4:2:0 的 8-bit 与 10-bit 布局：<c>yuv420p</c>、<c>yuvj420p</c>、<c>nv12</c>、<c>yuv420p10le</c> 与
///         <c>p010le</c>。10-bit 数据原样复制字节，不做位移。全部硬件像素格式、4:2:2、4:4:4、RGB 与灰度格式都被拒绝。
///     </para>
///     <para>
///         Only the 4:2:0 8-bit and 10-bit layouts are accepted: <c>yuv420p</c>, <c>yuvj420p</c>, <c>nv12</c>,
///         <c>yuv420p10le</c> and <c>p010le</c>. 10-bit data is copied byte for byte without shifting. Every hardware pixel
///         format, 4:2:2, 4:4:4, RGB and grayscale format is rejected.
///     </para>
/// </remarks>
internal static class MediaPixelFormatMapping
{
    /// <summary>
    ///     <para>尝试把像素格式名称映射为本层可表示的像素布局。</para>
    ///     <para>Attempts to map a pixel format name to a layout representable by this layer.</para>
    /// </summary>
    /// <param name="pixelFormatName">
    ///     <para>像素格式的 FFmpeg 公开名称。</para>
    ///     <para>FFmpeg public name of the pixel format.</para>
    /// </param>
    /// <param name="format">
    ///     <para>映射得到的像素布局。</para>
    ///     <para>The mapped pixel layout.</para>
    /// </param>
    /// <param name="fullRange">
    ///     <para>该格式是否隐含全量程（<c>yuvj420p</c> 为 true）。</para>
    ///     <para>Whether the format implies full range (true for <c>yuvj420p</c>).</para>
    /// </param>
    /// <returns>
    ///     <para>可表示时为 true。</para>
    ///     <para>True when representable.</para>
    /// </returns>
    internal static bool TryMap(string? pixelFormatName, out MediaPixelFormat format, out bool fullRange)
    {
        fullRange = pixelFormatName == "yuvj420p";
        MediaPixelFormat? layout = pixelFormatName switch
        {
            "yuv420p" or "yuvj420p" => MediaPixelFormat.Yuv420P,
            "nv12" => MediaPixelFormat.Nv12,
            "yuv420p10le" => MediaPixelFormat.Yuv420P10Le,
            "p010le" => MediaPixelFormat.P010,
            _ => null
        };
        format = layout.GetValueOrDefault();
        return layout.HasValue;
    }
}
