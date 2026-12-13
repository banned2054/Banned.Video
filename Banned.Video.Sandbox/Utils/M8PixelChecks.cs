using Banned.Video.FFmpeg.Models;
using Banned.Video.Sandbox.Services.M8;
using System.Globalization;
using System.Text;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>目标画面里的一个像素矩形：左上角坐标与宽高，右边界和下边界不含。</para>
///     <para>A pixel rectangle in the target picture: top-left corner plus width and height, with the right and bottom edges excluded.</para>
/// </summary>
/// <param name="Left">
///     <para>左边界（含），像素列。</para>
///     <para>Inclusive left edge in pixel columns.</para>
/// </param>
/// <param name="Top">
///     <para>上边界（含），像素行。</para>
///     <para>Inclusive top edge in pixel rows.</para>
/// </param>
/// <param name="Width">
///     <para>宽度（像素）。</para>
///     <para>Width in pixels.</para>
/// </param>
/// <param name="Height">
///     <para>高度（像素）。</para>
///     <para>Height in pixels.</para>
/// </param>
internal readonly record struct M8PixelRect(int Left, int Top, int Width, int Height)
{
    /// <summary>
    ///     <para>不含的右边界。</para>
    ///     <para>The excluded right edge.</para>
    /// </summary>
    public int Right => Left + Width;

    /// <summary>
    ///     <para>不含的下边界。</para>
    ///     <para>The excluded bottom edge.</para>
    /// </summary>
    public int Bottom => Top + Height;

    /// <summary>
    ///     <para>判断一个像素是否落在矩形内。</para>
    ///     <para>Decides whether a pixel lies inside the rectangle.</para>
    /// </summary>
    /// <param name="x">
    ///     <para>像素列。</para>
    ///     <para>Pixel column.</para>
    /// </param>
    /// <param name="y">
    ///     <para>像素行。</para>
    ///     <para>Pixel row.</para>
    /// </param>
    /// <returns>
    ///     <para>在矩形内为 true。</para>
    ///     <para>True when inside.</para>
    /// </returns>
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>
///     <para>一帧自顶向下、不透明 BGRA8888 的回读画面视图，按实际行距逐行取样。</para>
///     <para>View of one read-back picture in top-down opaque BGRA8888, sampled row by row at the actual stride.</para>
/// </summary>
internal readonly ref struct M8BgraFrame
{
    /// <summary>
    ///     <para>创建一帧视图并校验缓冲能放下全部行。</para>
    ///     <para>Creates a frame view and checks that the buffer holds every row.</para>
    /// </summary>
    /// <param name="pixels">
    ///     <para>回读缓冲。</para>
    ///     <para>Read-back buffer.</para>
    /// </param>
    /// <param name="rowBytes">
    ///     <para>每行字节数。</para>
    ///     <para>Bytes per row.</para>
    /// </param>
    /// <param name="width">
    ///     <para>像素宽度。</para>
    ///     <para>Pixel width.</para>
    /// </param>
    /// <param name="height">
    ///     <para>像素高度。</para>
    ///     <para>Pixel height.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高不是正数、行字节数小于 <paramref name="width" /> × 4，或缓冲放不下全部行。</para>
    ///     <para>Width or height is not positive, the row byte count is below <paramref name="width" /> × 4, or the buffer cannot hold every row.</para>
    /// </exception>
    public M8BgraFrame(ReadOnlySpan<byte> pixels, int rowBytes, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(rowBytes, width * 4);
        if ((long)(height - 1) * rowBytes + width * 4 > pixels.Length) throw new ArgumentOutOfRangeException(nameof(pixels), "The buffer cannot hold every row.");
        Pixels = pixels;
        RowBytes = rowBytes;
        Width = width;
        Height = height;
    }

    /// <summary>
    ///     <para>回读缓冲。</para>
    ///     <para>Read-back buffer.</para>
    /// </summary>
    public ReadOnlySpan<byte> Pixels { get; }

    /// <summary>
    ///     <para>每行字节数。</para>
    ///     <para>Bytes per row.</para>
    /// </summary>
    public int RowBytes { get; }

    /// <summary>
    ///     <para>像素宽度。</para>
    ///     <para>Pixel width.</para>
    /// </summary>
    public int Width { get; }

    /// <summary>
    ///     <para>像素高度。</para>
    ///     <para>Pixel height.</para>
    /// </summary>
    public int Height { get; }
}

/// <summary>
///     <para>受控样本在目标画面里的一个采样块，以及它在样本定义里的原始 YUV 码值。</para>
///     <para>One sampled block of a controlled sample in the target picture, together with its raw YUV codes from the sample definition.</para>
/// </summary>
/// <param name="Name">
///     <para>采样块名称。</para>
///     <para>Sample block name.</para>
/// </param>
/// <param name="X">
///     <para>块左上角的像素列。</para>
///     <para>Pixel column of the block's top-left corner.</para>
/// </param>
/// <param name="Y">
///     <para>块左上角的像素行。</para>
///     <para>Pixel row of the block's top-left corner.</para>
/// </param>
/// <param name="Width">
///     <para>块宽度（像素）。</para>
///     <para>Block width in pixels.</para>
/// </param>
/// <param name="Height">
///     <para>块高度（像素）。</para>
///     <para>Block height in pixels.</para>
/// </param>
/// <param name="LumaCode">
///     <para>亮度码值；只做通道排序检查的块为 0。</para>
///     <para>Luma code; 0 for blocks used by the channel-order check only.</para>
/// </param>
/// <param name="CbCode">
///     <para>蓝色差色度码值。</para>
///     <para>Blue-difference chroma code.</para>
/// </param>
/// <param name="CrCode">
///     <para>红色差色度码值。</para>
///     <para>Red-difference chroma code.</para>
/// </param>
internal readonly record struct M8SampleBlock(string Name, int X, int Y, int Width, int Height, int LumaCode, int CbCode, int CrCode);

/// <summary>
///     <para>一帧画面的布局实测：非黑包围盒、期望内容矩形之外的非纯黑像素、非 255 的 alpha。</para>
///     <para>Measured layout of one frame: non-black bounding box, non-pure-black pixels outside the expected content rectangle, and alphas other than 255.</para>
/// </summary>
/// <param name="Found">
///     <para>是否找到了内容像素。</para>
///     <para>Whether any content pixel was found.</para>
/// </param>
/// <param name="Left">
///     <para>包围盒左边界（含）。</para>
///     <para>Inclusive left edge of the bounding box.</para>
/// </param>
/// <param name="Top">
///     <para>包围盒上边界（含）。</para>
///     <para>Inclusive top edge of the bounding box.</para>
/// </param>
/// <param name="Right">
///     <para>包围盒右边界（不含）。</para>
///     <para>Exclusive right edge of the bounding box.</para>
/// </param>
/// <param name="Bottom">
///     <para>包围盒下边界（不含）。</para>
///     <para>Exclusive bottom edge of the bounding box.</para>
/// </param>
/// <param name="ContentPixels">
///     <para>内容像素总数。</para>
///     <para>Total number of content pixels.</para>
/// </param>
/// <param name="BarsEvaluated">
///     <para>是否检查了内容矩形之外的像素。</para>
///     <para>Whether pixels outside the content rectangle were checked.</para>
/// </param>
/// <param name="NonBlackBarPixels">
///     <para>内容矩形之外不等于纯黑不透明的像素数。</para>
///     <para>Number of pixels outside the content rectangle that are not pure black and opaque.</para>
/// </param>
/// <param name="FirstNonBlackBarX">
///     <para>第一个这样的像素的列，没有为 −1。</para>
///     <para>Column of the first such pixel, or −1.</para>
/// </param>
/// <param name="FirstNonBlackBarY">
///     <para>第一个这样的像素的行，没有为 −1。</para>
///     <para>Row of the first such pixel, or −1.</para>
/// </param>
/// <param name="NonOpaquePixels">
///     <para>alpha 不等于 255 的像素数。</para>
///     <para>Number of pixels whose alpha is not 255.</para>
/// </param>
/// <param name="FirstNonOpaqueX">
///     <para>第一个这样的像素的列，没有为 −1。</para>
///     <para>Column of the first such pixel, or −1.</para>
/// </param>
/// <param name="FirstNonOpaqueY">
///     <para>第一个这样的像素的行，没有为 −1。</para>
///     <para>Row of the first such pixel, or −1.</para>
/// </param>
internal readonly record struct M8LayoutMeasurement(
    bool Found, int Left, int Top, int Right, int Bottom, long ContentPixels,
    bool BarsEvaluated, long NonBlackBarPixels, int FirstNonBlackBarX, int FirstNonBlackBarY,
    long NonOpaquePixels, int FirstNonOpaqueX, int FirstNonOpaqueY);

/// <summary>
///     <para>一帧画面的校验结果：该帧的命名检查、每个采样点的实测与期望。</para>
///     <para>Verification result of one frame: its named checks and the measured and expected values of every sample point.</para>
/// </summary>
internal sealed class M8FrameEvaluation
{
    /// <summary>
    ///     <para>该帧的命名检查与差值明细。</para>
    ///     <para>Named checks of the frame with their difference details.</para>
    /// </summary>
    public List<M8Check> Checks { get; } = [];

    /// <summary>
    ///     <para>每个采样点的实测与期望。</para>
    ///     <para>Measured and expected values of every sample point.</para>
    /// </summary>
    public List<M8SampleResult> Samples { get; } = [];

    /// <summary>
    ///     <para>布局与不透明度的实测。</para>
    ///     <para>Measured layout and opacity.</para>
    /// </summary>
    public M8LayoutMeasurement Layout { get; init; }
}
