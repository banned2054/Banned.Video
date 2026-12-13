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

/// <summary>
///     <para>回读画面的校验（纯逻辑，不依赖 GPU）：输入一帧 BGRA 缓冲与样本标识，输出非黑包围盒、留黑、不透明度、采样块与独立参考的逐通道差值。期望值全部来自 <see cref="M8PixelReference" /> 与样本定义的几何，不用被测输出反推。</para>
///     <para>Verification of read-back pictures (pure logic, no GPU): given one BGRA buffer and a sample id it yields the non-black bounding box, black bars, opacity and the per-channel differences between sampled blocks and the independent reference. Every expected value comes from <see cref="M8PixelReference" /> and the sample geometry, never inferred from the output under test.</para>
/// </summary>
/// <remarks>
///     <para>
///         采样几何只在 1280×720 的目标尺寸下定义，一律取在平坦区域内部并远离任何边界（Catmull-Rom 的支撑为 ±2 源像素）。
///         内容像素的判据是 <c>max(B, G, R) &gt; 8</c>。
///     </para>
///     <para>
///         The sample geometry is defined for the 1280×720 target size only, always inside flat regions and away from every edge
///         (Catmull-Rom has a ±2 source pixel support). A pixel counts as content when <c>max(B, G, R) &gt; 8</c>.
///     </para>
/// </remarks>
internal static class M8PixelChecks
{
    /// <summary>
    ///     <para>采样几何所定义的目标宽度（像素）。</para>
    ///     <para>Target width in pixels for which the sample geometry is defined.</para>
    /// </summary>
    internal const int DefinedWidth = M8Arguments.DefaultReadbackWidth;

    /// <summary>
    ///     <para>采样几何所定义的目标高度（像素）。</para>
    ///     <para>Target height in pixels for which the sample geometry is defined.</para>
    /// </summary>
    internal const int DefinedHeight = M8Arguments.DefaultReadbackHeight;

    /// <summary>
    ///     <para>内容像素判据：<c>max(B, G, R)</c> 严格大于该码值即为内容像素。</para>
    ///     <para>Content rule: a pixel is content when <c>max(B, G, R)</c> is strictly greater than this code.</para>
    /// </summary>
    internal const int ContentThreshold = 8;

    /// <summary>
    ///     <para>内容像素判据的文本形式，写入报告。</para>
    ///     <para>Text form of the content rule, written to the report.</para>
    /// </summary>
    internal const string ContentCriterionText = "max(B,G,R) > 8";

    /// <summary>
    ///     <para>布局边界允许的最大偏差（像素）。</para>
    ///     <para>Largest permitted layout edge deviation in pixels.</para>
    /// </summary>
    internal const int LayoutTolerancePixels = 1;

    /// <summary>
    ///     <para>通用样本单通道允许的最大差值（码）。</para>
    ///     <para>Largest permitted per-channel difference in codes for general samples.</para>
    /// </summary>
    internal const int GeneralChannelTolerance = 2;

    /// <summary>
    ///     <para>S03c 参考样本单通道允许的最大差值（码）：与参考精确相等为预期，差 1 码判通过但必须列出。</para>
    ///     <para>Largest permitted per-channel difference in codes for the S03c reference sample: exact equality is expected, and a one-code difference passes but must be listed.</para>
    /// </summary>
    internal const int S03cChannelTolerance = 1;

    /// <summary>
    ///     <para>通道排序检查里主导通道至少要领先的码值数。</para>
    ///     <para>Minimum lead in codes of the dominant channel in the channel-order check.</para>
    /// </summary>
    internal const int ChannelOrderDominance = 32;

    /// <summary>
    ///     <para>每个采样块最多记录多少条与参考不相等的像素通道。</para>
    ///     <para>How many deviating pixel channels are recorded at most per sampled block.</para>
    /// </summary>
    internal const int MaxRecordedDeviations = 16;

    private const byte OpaqueAlpha = 255;

    // 逐帧记录 checks 里出现的检查名称。
    internal const string FrameWithinToleranceCheck = "WithinTolerance";
    internal const string FrameChannelOrderCheck = "ChannelOrder";
    internal const string FrameLayoutCheck = "Layout";
    internal const string FrameBarsPureBlackCheck = "BarsPureBlack";
    internal const string FrameAlphaOpaqueCheck = "AlphaOpaque";
    internal const string FrameMarkerIncreasingCheck = "MarkerIncreasing";

    private const string S01 = "s01";
    private const string S03a = "s03a";
    private const string S03c = "s03c";
    private const string S06a = "s06a";
    private const string S06b = "s06b";

    /// <summary>
    ///     <para>受控样本必须完整回读，普通输入不限定帧数。</para>
    ///     <para>Requires complete controlled samples and leaves ordinary inputs unrestricted.</para>
    /// </summary>
    internal static bool MatchesFrameCount(string expect, long count) => expect switch
    {
        S01 => count == 8,
        S03a => count == 4,
        S03c => count == 2,
        S06a or S06b => count == 5,
        M8Arguments.NoExpect => true,
        _ => false
    };

    /// <summary>
    ///     <para>按样本定义核对解码帧元数据，独立于输出像素参考值。</para>
    ///     <para>Checks decoded metadata against the sample definition independently of output pixel references.</para>
    /// </summary>
    internal static bool MatchesSource(
        string expect, int width, int height, int sarNumerator, int sarDenominator,
        MediaPixelFormat format, MediaColorInfo color, MediaHdrMetadata hdr)
    {
        if (expect == M8Arguments.NoExpect) return true;
        if (expect == S06a) return (width, height, sarNumerator, sarDenominator) == (720, 576, 16, 15);
        if (expect == S06b) return (width, height, sarNumerator, sarDenominator) == (360, 640, 1, 1);
        if ((sarNumerator, sarDenominator) != (1, 1)) return false;
        if (expect == S01 && (width, height) != (64, 48)) return false;
        if (expect == S03a && (width, height) != (96, 64)) return false;
        if (expect == S03c && (width, height) != (128, 64)) return false;

        bool pq = expect is S03a or S03c;
        var standard = pq ? MediaColorValue.Bt2020 : MediaColorValue.Bt601;
        return color.Matrix.Value == standard &&
               color.Primaries.Value == standard &&
               color.Transfer.Value == (pq ? MediaColorValue.Pq : MediaColorValue.Bt1886) &&
               color.Range.Value == MediaColorValue.Limited &&
               format == (pq ? MediaPixelFormat.Yuv420P10Le : MediaPixelFormat.Yuv420P) &&
               hdr.MaxContentLightLevel == 0 && hdr.MasteringDisplayMaxLuminance == 0;
    }

    // S01 背景：源右下区域内部（亮度 128、色度 128），目标 [700,940) × [400,620)。
    private static readonly M8SampleBlock S01BackgroundBlock = new("background", 700, 400, 240, 220, 128, 128, 128);

    // S01 角标：源左上 16×16 → 目标 [160,400) × [0,240)，取其中心的 40×40；亮度码值随帧号变化。
    private static readonly M8SampleBlock S01MarkerBlock = new("marker", 260, 100, 40, 40, 32, 128, 128);

    // S03a 通道排序：左半 U=256、V=768 应偏红，右半 U=768、V=256 应偏蓝。块取在源第 2 条（码值 64）与第 3 条（码值 512）的中心。
    private static readonly M8SampleBlock S03aLeftBlock = new("left", 520, 340, 60, 40, 64, 256, 768);
    private static readonly M8SampleBlock S03aRightBlock = new("right", 700, 340, 60, 40, 512, 768, 256);

    /// <summary>
    ///     <para>单帧检查一帧回读画面：先量布局与不透明度，再按样本做通道排序或与独立参考的逐通道比对。</para>
    ///     <para>Verifies one read-back frame: measures the layout and opacity first, then runs the channel-order check or the per-channel comparison against the independent reference for the sample.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>回读画面。</para>
    ///     <para>Read-back picture.</para>
    /// </param>
    /// <param name="expect">
    ///     <para>受控样本标识（小写），<c>none</c> 表示只做通用检查。</para>
    ///     <para>Controlled sample id in lowercase; <c>none</c> runs the generic checks only.</para>
    /// </param>
    /// <param name="frameIndex">
    ///     <para>帧序号，从零开始。</para>
    ///     <para>Frame index starting at zero.</para>
    /// </param>
    /// <param name="color">
    ///     <para>参与参考计算的色彩输入；为 null 时数值比对无法进行，相应检查记为未运行（判为失败）。</para>
    ///     <para>Color input of the reference computation; when null the numeric comparison cannot run and its check is recorded as not run, which counts as failure.</para>
    /// </param>
    /// <param name="previousMarker">
    ///     <para>仅 S01：上一帧角标采样块的结果，用于断言角标随帧号严格递增。</para>
    ///     <para>S01 only: the previous frame's marker sample, used to assert that the marker increases strictly with the frame index.</para>
    /// </param>
    /// <returns>
    ///     <para>该帧的校验结果。</para>
    ///     <para>The verification result of the frame.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="expect" /> 为 null。</para>
    ///     <para><paramref name="expect" /> is null.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="expect" /> 声明了受控样本，而画面尺寸不是 1280×720，采样几何无法套用。</para>
    ///     <para><paramref name="expect" /> declares a controlled sample but the picture is not 1280×720, so the sample geometry does not apply.</para>
    /// </exception>
    internal static M8FrameEvaluation Evaluate(in M8BgraFrame frame, string expect, int frameIndex, in M8ReferenceColor? color, M8SampleResult? previousMarker = null)
    {
        ArgumentNullException.ThrowIfNull(expect);
        bool declared = expect != M8Arguments.NoExpect;
        // 采样几何只在 1280×720 下有定义；未声明样本的通用检查（实测包围盒、不透明度）对任意尺寸都成立。
        if (declared) RequireDefinedGeometry(in frame);
        M8PixelRect? content = declared ? ContentRect(expect) : null;
        var evaluation = new M8FrameEvaluation { Layout = Measure(frame, content) };

        evaluation.Checks.Add(AlphaCheck(evaluation.Layout));
        if (content is null) return evaluation;

        AddLayoutChecks(evaluation, expect, evaluation.Layout);
        if (expect == S03a)
        {
            AddChannelOrderChecks(evaluation, in frame);
            return evaluation;
        }

        AddReferenceChecks(evaluation, in frame, expect, frameIndex, in color, previousMarker);
        return evaluation;
    }

    /// <summary>
    ///     <para>单遍扫描一帧画面：实测非黑包围盒，统计期望内容矩形之外的非纯黑不透明像素与 alpha 不等于 255 的像素。</para>
    ///     <para>Scans one frame once: measures the non-black bounding box and counts the pixels outside the expected content rectangle that are not pure black and opaque, and the pixels whose alpha is not 255.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>回读画面。</para>
    ///     <para>Read-back picture.</para>
    /// </param>
    /// <param name="content">
    ///     <para>期望内容矩形；为 null 时不检查留黑。</para>
    ///     <para>Expected content rectangle; the black bars are not checked when null.</para>
    /// </param>
    /// <returns>
    ///     <para>布局实测。</para>
    ///     <para>The measured layout.</para>
    /// </returns>
    internal static M8LayoutMeasurement Measure(in M8BgraFrame frame, M8PixelRect? content)
    {
        int left = frame.Width, top = frame.Height, right = -1, bottom = -1;
        long contentPixels = 0, nonBlackBar = 0, nonOpaque = 0;
        int firstBarX = -1, firstBarY = -1, firstAlphaX = -1, firstAlphaY = -1;
        ReadOnlySpan<byte> pixels = frame.Pixels;
        for (int y = 0; y < frame.Height; y++)
        {
            ReadOnlySpan<byte> row = pixels.Slice(y * frame.RowBytes, frame.Width * 4);
            for (int x = 0; x < frame.Width; x++)
            {
                int offset = x * 4;
                byte b = row[offset], g = row[offset + 1], r = row[offset + 2], a = row[offset + 3];

                if (Math.Max(b, Math.Max(g, r)) > ContentThreshold)
                {
                    contentPixels++;
                    if (x < left) left = x;
                    if (x > right) right = x;
                    if (y < top) top = y;
                    bottom = y;
                }

                if (a != OpaqueAlpha)
                {
                    nonOpaque++;
                    if (firstAlphaX < 0) (firstAlphaX, firstAlphaY) = (x, y);
                }

                // 留黑必须是精确的 (0,0,0,255)：内容矩形之外出现任何非零分量都算污染。
                if (content is { } rect && !rect.Contains(x, y) && (b != 0 || g != 0 || r != 0 || a != OpaqueAlpha))
                {
                    nonBlackBar++;
                    if (firstBarX < 0) (firstBarX, firstBarY) = (x, y);
                }
            }
        }

        return new M8LayoutMeasurement(contentPixels > 0, left, top, right + 1, bottom + 1, contentPixels,
                                      content is not null, nonBlackBar, firstBarX, firstBarY, nonOpaque, firstAlphaX, firstAlphaY);
    }

    /// <summary>
    ///     <para>把一个采样块的三通道逐像素与参考比对，统计块内各通道的最小 / 最大值、是否平坦、最大差值与不相等的像素通道。</para>
    ///     <para>Compares every pixel of one sampled block on all three channels against the reference, gathering the per-channel minimum / maximum, flatness, largest difference and the deviating pixel channels.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>回读画面。</para>
    ///     <para>Read-back picture.</para>
    /// </param>
    /// <param name="block">
    ///     <para>采样块。</para>
    ///     <para>Sampled block.</para>
    /// </param>
    /// <param name="expected">
    ///     <para>独立参考得出的显示值。</para>
    ///     <para>Display value from the independent reference.</para>
    /// </param>
    /// <param name="tolerance">
    ///     <para>单通道允许的最大差值（码）。</para>
    ///     <para>Largest permitted per-channel difference in codes.</para>
    /// </param>
    /// <returns>
    ///     <para>比对结果。</para>
    ///     <para>The comparison result.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>采样块超出画面，或 <paramref name="tolerance" /> 为负。</para>
    ///     <para>The block lies outside the picture, or <paramref name="tolerance" /> is negative.</para>
    /// </exception>
    internal static M8SampleResult SampleReference(in M8BgraFrame frame, in M8SampleBlock block, in M8ReferenceValue expected, int tolerance)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);
        M8ReferenceCodes codes = M8PixelReference.Round(in expected);
        BlockScan scan = Scan(in frame, in block, codes);
        return new M8SampleResult(block.Name, block.X, block.Y, block.Width, block.Height, true,
                                  codes.R, codes.G, codes.B, expected.R, expected.G, expected.B,
                                  scan.MinR, scan.MaxR, scan.MinG, scan.MaxG, scan.MinB, scan.MaxB, scan.Flat, scan.MaxAbsDiff, tolerance,
                                  scan.MaxAbsDiff <= tolerance, scan.Deviations);
    }

    /// <summary>
    ///     <para>对只做通道排序检查的采样块统计红、蓝通道的最小 / 最大值：不给数值参考，只判断主导关系是否成立。</para>
    ///     <para>Gathers the red and blue minimum / maximum of a block used by the channel-order check only: no numeric reference, it only decides whether the dominance relation holds.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>回读画面。</para>
    ///     <para>Read-back picture.</para>
    /// </param>
    /// <param name="block">
    ///     <para>采样块。</para>
    ///     <para>Sampled block.</para>
    /// </param>
    /// <param name="redDominant">
    ///     <para>为 true 时要求 <c>min(R) − max(B) ≥ 32</c>，否则要求 <c>min(B) − max(R) ≥ 32</c>。</para>
    ///     <para>When true, <c>min(R) − max(B) ≥ 32</c> is required; otherwise <c>min(B) − max(R) ≥ 32</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>比对结果，其中 <c>WithinTolerance</c> 表示通道排序检查是否通过。</para>
    ///     <para>The comparison result, where <c>WithinTolerance</c> tells whether the channel-order check passed.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>采样块超出画面。</para>
    ///     <para>The block lies outside the picture.</para>
    /// </exception>
    internal static M8SampleResult SampleChannelOrder(in M8BgraFrame frame, in M8SampleBlock block, bool redDominant)
    {
        BlockScan scan = Scan(in frame, in block, null);
        int lead = redDominant ? scan.MinR - scan.MaxB : scan.MinB - scan.MaxR;
        return new M8SampleResult(block.Name, block.X, block.Y, block.Width, block.Height, false, 0, 0, 0, null, null, null,
                                  scan.MinR, scan.MaxR, scan.MinG, scan.MaxG, scan.MinB, scan.MaxB, scan.Flat, null, null,
                                  lead >= ChannelOrderDominance, null);
    }

    /// <summary>
    ///     <para>只量不断：取得一个采样块内三通道的最小 / 最大值与是否平坦，不做任何比对。</para>
    ///     <para>Measures without judging: gets the per-channel minimum / maximum and the flatness of one sampled block without comparing anything.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>回读画面。</para>
    ///     <para>Read-back picture.</para>
    /// </param>
    /// <param name="block">
    ///     <para>采样块。</para>
    ///     <para>Sampled block.</para>
    /// </param>
    /// <returns>
    ///     <para>不含期望值与结论的采样结果。</para>
    ///     <para>A sample result without expected values or a verdict.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>采样块超出画面。</para>
    ///     <para>The block lies outside the picture.</para>
    /// </exception>
    internal static M8SampleResult MeasureBlock(in M8BgraFrame frame, in M8SampleBlock block)
    {
        BlockScan scan = Scan(in frame, in block, null);
        return new M8SampleResult(block.Name, block.X, block.Y, block.Width, block.Height, false, 0, 0, 0, null, null, null,
                                  scan.MinR, scan.MaxR, scan.MinG, scan.MaxG, scan.MinB, scan.MaxB, scan.Flat, null, null, false, null);
    }

    /// <summary>
    ///     <para>取得受控样本的期望内容矩形：保持显示宽高比、在 1280×720 里居中适配后的像素范围。</para>
    ///     <para>Gets the expected content rectangle of a controlled sample: the pixel extent after fitting its display aspect centered into 1280×720.</para>
    /// </summary>
    /// <param name="expect">
    ///     <para>受控样本标识（小写）。</para>
    ///     <para>Controlled sample id in lowercase.</para>
    /// </param>
    /// <returns>
    ///     <para>期望内容矩形。</para>
    ///     <para>The expected content rectangle.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="expect" /> 不是带期望矩形的样本标识。</para>
    ///     <para><paramref name="expect" /> is not a sample id with an expected rectangle.</para>
    /// </exception>
    internal static M8PixelRect ContentRect(string expect) => expect switch
    {
        // 64×48 → 15 倍 → 960×720，左右各 160。
        S01 => new M8PixelRect(160, 0, 960, 720),
        // 96×64 → 11.25 倍 → 1080×720，左右各 100。
        S03a => new M8PixelRect(100, 0, 1080, 720),
        // 128×64 → 10 倍 → 1280×640，上下各 40。
        S03c => new M8PixelRect(0, 40, 1280, 640),
        // 720×576、像素宽高比 16:15 → 显示 768×576 → 1.25 倍 → 960×720，左右各 160。
        "s06a" => new M8PixelRect(160, 0, 960, 720),
        // 显示区间 [437.5, 842.5] 两端都包含像素中心，留黑检查从第 843 列开始。
        S06b => new M8PixelRect(437, 0, 406, 720),
        _ => throw new ArgumentOutOfRangeException(nameof(expect), expect, "The sample has no expected content rectangle.")
    };

    /// <summary>
    ///     <para>取得几何布局参考。竖屏样本按 360 × 720 ÷ 640 得到 405 像素宽。</para>
    ///     <para>Gets the geometric layout reference. The portrait width is 360 × 720 ÷ 640 = 405 pixels.</para>
    /// </summary>
    /// <param name="expect">
    ///     <para>受控样本标识（小写）。</para>
    ///     <para>Controlled sample id in lowercase.</para>
    /// </param>
    /// <returns>
    ///     <para>期望矩形。</para>
    ///     <para>The expected rectangle.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="expect" /> 不是带期望矩形的样本标识。</para>
    ///     <para><paramref name="expect" /> is not a sample id with an expected rectangle.</para>
    /// </exception>
    internal static M8PixelRect ExpectedBox(string expect) => expect == S06b ? new M8PixelRect(437, 0, 405, 720) : ContentRect(expect);

    /// <summary>
    ///     <para>计算一次布局实测相对期望矩形的最大单边偏差（像素）。</para>
    ///     <para>Computes the largest single-edge deviation in pixels of one measured layout against the expected rectangle.</para>
    /// </summary>
    /// <param name="layout">
    ///     <para>布局实测。</para>
    ///     <para>Measured layout.</para>
    /// </param>
    /// <param name="box">
    ///     <para>期望矩形。</para>
    ///     <para>Expected rectangle.</para>
    /// </param>
    /// <returns>
    ///     <para>左、上、右、下四个偏差的最大值；没有找到内容像素时为 <see cref="int.MaxValue" />。</para>
    ///     <para>The largest of the left, top, right and bottom deviations; <see cref="int.MaxValue" /> when no content pixel was found.</para>
    /// </returns>
    internal static int EdgeDeviation(in M8LayoutMeasurement layout, M8PixelRect box)
    {
        if (!layout.Found) return int.MaxValue;
        return Math.Max(Math.Max(Math.Abs(layout.Left - box.Left), Math.Abs(layout.Top - box.Top)),
                        Math.Max(Math.Abs(layout.Right - box.Right), Math.Abs(layout.Bottom - box.Bottom)));
    }

    /// <summary>
    ///     <para>由一次布局实测得出不透明度检查项。</para>
    ///     <para>Derives the opacity check from one measured layout.</para>
    /// </summary>
    /// <param name="layout">
    ///     <para>布局实测。</para>
    ///     <para>Measured layout.</para>
    /// </param>
    /// <returns>
    ///     <para>不透明度检查项。</para>
    ///     <para>The opacity check.</para>
    /// </returns>
    internal static M8Check AlphaCheck(in M8LayoutMeasurement layout)
    {
        bool opaque = layout.NonOpaquePixels == 0;
        return new M8Check(FrameAlphaOpaqueCheck, opaque ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                           opaque
                               ? "全部像素 alpha 为 255。 / Every pixel has alpha 255."
                               : $"有 {layout.NonOpaquePixels} 个像素的 alpha 不是 255，第一个在 ({layout.FirstNonOpaqueX}, {layout.FirstNonOpaqueY})。 / {layout.NonOpaquePixels} pixels do not have alpha 255; the first one is at ({layout.FirstNonOpaqueX}, {layout.FirstNonOpaqueY}).");
    }

    /// <summary>
    ///     <para>取得期望矩形的来历说明。</para>
    ///     <para>Gets the derivation of the expected rectangle.</para>
    /// </summary>
    /// <param name="expect">
    ///     <para>受控样本标识（小写）。</para>
    ///     <para>Controlled sample id in lowercase.</para>
    /// </param>
    /// <returns>
    ///     <para>中英双语说明。</para>
    ///     <para>Bilingual description.</para>
    /// </returns>
    internal static string LayoutBasis(string expect)
    {
        if (expect == S06b)
            return "几何宽度 405，像素中心落在闭区间 [437.5, 842.5] 的列为 437 至 842。 / " +
                   "The geometric width is 405. Columns 437 through 842 have centers in the closed interval [437.5, 842.5].";
        string content = Describe(ContentRect(expect));
        return $"按显示宽高比在 1280×720 内居中适配，非黑包围盒应为 {content}。 / The expected non-black bounds are {content} after aspect fitting and centering in 1280×720.";
    }

    /// <summary>
    ///     <para>取得受控样本中除角标外参与数值比对的采样块（含样本定义里的原始码值）。S01 的角标随帧号变化，另见 <see cref="S01Marker" />。</para>
    ///     <para>Gets the sampled blocks of a controlled sample that take part in the numeric comparison, apart from the marker, with their raw codes from the sample definition. The S01 marker varies with the frame index, see <see cref="S01Marker" />.</para>
    /// </summary>
    /// <param name="expect">
    ///     <para>受控样本标识（小写）。</para>
    ///     <para>Controlled sample id in lowercase.</para>
    /// </param>
    /// <returns>
    ///     <para>采样块清单；没有数值比对的样本为空。</para>
    ///     <para>The sampled blocks; empty for samples without a numeric comparison.</para>
    /// </returns>
    internal static IReadOnlyList<M8SampleBlock> ReferenceBlocks(string expect) => expect switch
    {
        S01 => [S01BackgroundBlock],
        S03c => S03cBlocks(),
        _ => []
    };

    /// <summary>
    ///     <para>取得某受控样本单通道允许的最大差值（码）。</para>
    ///     <para>Gets the largest permitted per-channel difference in codes for a controlled sample.</para>
    /// </summary>
    /// <param name="expect">
    ///     <para>受控样本标识（小写）。</para>
    ///     <para>Controlled sample id in lowercase.</para>
    /// </param>
    /// <returns>
    ///     <para>S03c 为 1，其余为 2。</para>
    ///     <para>1 for S03c, 2 otherwise.</para>
    /// </returns>
    internal static int ChannelTolerance(string expect) => expect == S03c ? S03cChannelTolerance : GeneralChannelTolerance;

    /// <summary>
    ///     <para>取得 S01 角标采样块在指定帧号的定义：角标亮度码值为 32 + 20 × 帧号。</para>
    ///     <para>Gets the S01 marker sample for a frame index: the marker luma code is 32 + 20 × frame index.</para>
    /// </summary>
    /// <param name="frameIndex">
    ///     <para>帧序号，从零开始。</para>
    ///     <para>Frame index starting at zero.</para>
    /// </param>
    /// <returns>
    ///     <para>角标采样块。</para>
    ///     <para>The marker sample block.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="frameIndex" /> 为负。</para>
    ///     <para><paramref name="frameIndex" /> is negative.</para>
    /// </exception>
    internal static M8SampleBlock S01Marker(int frameIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        return S01MarkerBlock with { LumaCode = 32 + 20 * frameIndex };
    }

    /// <summary>
    ///     <para>取得 S03a 左右两个只做通道排序检查的采样块：左块应偏红，右块应偏蓝。</para>
    ///     <para>Gets the two channel-order-only sample blocks of S03a: the left one should lean red and the right one blue.</para>
    /// </summary>
    /// <returns>
    ///     <para>左块与右块。</para>
    ///     <para>The left and the right block.</para>
    /// </returns>
    internal static IReadOnlyList<M8SampleBlock> S03aChannelOrderBlocks() => [S03aLeftBlock, S03aRightBlock];

    private static void AddLayoutChecks(M8FrameEvaluation evaluation, string expect, in M8LayoutMeasurement layout)
    {
        M8PixelRect content = ContentRect(expect);
        M8PixelRect box = ExpectedBox(expect);
        if (!layout.Found)
        {
            const string noContent = "画面里没有找到任何内容像素。 / No content pixel was found in the picture.";
            evaluation.Checks.Add(new M8Check(FrameLayoutCheck, M8CheckStatus.Fail, noContent));
            evaluation.Checks.Add(new M8Check(FrameBarsPureBlackCheck, M8CheckStatus.Fail, noContent));
            return;
        }

        int leftDeviation = Math.Abs(layout.Left - box.Left), topDeviation = Math.Abs(layout.Top - box.Top);
        int rightDeviation = Math.Abs(layout.Right - box.Right), bottomDeviation = Math.Abs(layout.Bottom - box.Bottom);
        int maxDeviation = Math.Max(Math.Max(leftDeviation, topDeviation), Math.Max(rightDeviation, bottomDeviation));
        string measured = $"({layout.Left}, {layout.Top}, {layout.Right - layout.Left}, {layout.Bottom - layout.Top})";
        evaluation.Checks.Add(new M8Check(FrameLayoutCheck, maxDeviation <= LayoutTolerancePixels ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                                          $"实测包围盒 {measured}，期望 {Describe(box)}；边偏差 左 {leftDeviation} / 上 {topDeviation} / 右 {rightDeviation} / 下 {bottomDeviation} px，上限 {LayoutTolerancePixels} px。 / " +
                                          $"Measured bounding box {measured}, expected {Describe(box)}; edge deviations left {leftDeviation} / top {topDeviation} / right {rightDeviation} / bottom {bottomDeviation} px, limit {LayoutTolerancePixels} px."));

        bool pure = layout.NonBlackBarPixels == 0;
        evaluation.Checks.Add(new M8Check(FrameBarsPureBlackCheck, pure ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                                          pure
                                              ? $"内容矩形 {Describe(content)} 之外全部是纯黑不透明 (0,0,0,255)。 / Every pixel outside the content rectangle {Describe(content)} is pure black and opaque (0,0,0,255)."
                                              : $"内容矩形 {Describe(content)} 之外有 {layout.NonBlackBarPixels} 个像素不是纯黑不透明，第一个在 ({layout.FirstNonBlackBarX}, {layout.FirstNonBlackBarY})。 / {layout.NonBlackBarPixels} pixels outside the content rectangle {Describe(content)} are not pure black and opaque; the first one is at ({layout.FirstNonBlackBarX}, {layout.FirstNonBlackBarY})."));
    }

    private static void AddChannelOrderChecks(M8FrameEvaluation evaluation, in M8BgraFrame frame)
    {
        foreach (M8SampleBlock block in S03aChannelOrderBlocks())
        {
            bool redDominant = block.CbCode < block.CrCode;
            M8SampleResult sample = SampleChannelOrder(in frame, in block, redDominant);
            evaluation.Samples.Add(sample);
            string relation = redDominant
                ? $"min(R) − max(B) = {sample.MinR} − {sample.MaxB} = {sample.MinR - sample.MaxB}"
                : $"min(B) − max(R) = {sample.MinB} − {sample.MaxR} = {sample.MinB - sample.MaxR}";
            evaluation.Checks.Add(new M8Check(FrameChannelOrderCheck, sample.WithinTolerance ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                                              $"块 {sample.Name}：{relation}，要求 ≥ {ChannelOrderDominance}；实测 R {sample.MinR}..{sample.MaxR} / G {sample.MinG}..{sample.MaxG} / B {sample.MinB}..{sample.MaxB}。 / " +
                                              $"Block {sample.Name}: {relation}, required ≥ {ChannelOrderDominance}; measured R {sample.MinR}..{sample.MaxR} / G {sample.MinG}..{sample.MaxG} / B {sample.MinB}..{sample.MaxB}."));
        }
    }

    private static void AddReferenceChecks(M8FrameEvaluation evaluation, in M8BgraFrame frame, string expect, int frameIndex,
                                           in M8ReferenceColor? color, M8SampleResult? previousMarker)
    {
        // S06 按定义只做布局：没有参考块，不生成数值比对项，避免空集合得出无依据的通过。
        if (expect is S06a or S06b) return;
        if (color is not { } reference)
        {
            evaluation.Checks.Add(new M8Check(FrameWithinToleranceCheck, M8CheckStatus.NotRun,
                                              "缺少样本色彩定义。 / The sample color definition is unavailable."));
            return;
        }

        // 采样顺序：S01 先角标后背景，S03c 为 8 条灰阶与 8 个色块；逐帧记录按这个顺序列出。
        List<M8SampleBlock> blocks = new(ReferenceBlocks(expect));
        if (expect == S01) blocks.Insert(0, S01Marker(frameIndex));
        var tally = new ReferenceTally();
        int tolerance = ChannelTolerance(expect);
        foreach (M8SampleBlock block in blocks)
        {
            M8ReferenceValue value = M8PixelReference.ToDisplay(in reference, block.LumaCode, block.CbCode, block.CrCode);
            if (value.HasReference)
            {
                M8SampleResult sample = SampleReference(in frame, in block, value, tolerance);
                evaluation.Samples.Add(sample);
                tally.Add(sample);
                continue;
            }

            // 落在 BT.709 色域之外：引擎改用自研的去饱和算法，没有独立参考；声明了样本却无法比对，按失败处理，实测值照样保留。
            M8SampleResult measured = MeasureBlock(in frame, in block);
            evaluation.Samples.Add(measured);
            tally.OutOfRange(block.Name, value);
        }

        evaluation.Checks.Add(new M8Check(FrameWithinToleranceCheck, tally.Passed ? M8CheckStatus.Pass : M8CheckStatus.Fail, tally.Describe(tolerance)));

        if (expect != S01 || previousMarker is null) return;

        // 角标随帧号严格递增：本块三个通道的最小值都要高于上一帧对应通道的最大值。
        M8SampleResult current = evaluation.Samples[0];
        bool increasing = current.MinR > previousMarker.MaxR && current.MinG > previousMarker.MaxG && current.MinB > previousMarker.MaxB;
        evaluation.Checks.Add(new M8Check(FrameMarkerIncreasingCheck, increasing ? M8CheckStatus.Pass : M8CheckStatus.Fail,
                                          increasing
                                              ? $"角标 R {current.MinR}..{current.MaxR} 高于上一帧上界 {previousMarker.MaxR}（G、B 同）。 / Marker R {current.MinR}..{current.MaxR} exceeds the previous frame's upper bound {previousMarker.MaxR} (likewise for G and B)."
                                              : $"角标没有随帧号严格递增：本帧 R {current.MinR}..{current.MaxR}，上一帧 R {previousMarker.MinR}..{previousMarker.MaxR}。 / The marker does not increase strictly with the frame index: this frame R {current.MinR}..{current.MaxR}, previous frame R {previousMarker.MinR}..{previousMarker.MaxR}."));
    }

    // S03c：128×64 → 10 倍 → 1280×640。第 k 条占目标列 [160k, 160k+160)；灰阶带取行 184..215，色块带取行 504..535，列取 160k+64..160k+95。
    private static M8SampleBlock[] S03cBlocks()
    {
        int[] greyCodes = [64, 195, 327, 450, 509, 573, 657, 723];
        (int U, int V)[] patches = [(474, 512), (558, 512), (512, 487), (512, 538), (484, 540), (550, 474), (488, 488), (539, 539)];
        var blocks = new M8SampleBlock[greyCodes.Length + patches.Length];
        for (int k = 0; k < greyCodes.Length; k++)
        {
            blocks[k] = new M8SampleBlock($"grey{k}", 160 * k + 64, 184, 32, 32, greyCodes[k], 512, 512);
            blocks[greyCodes.Length + k] = new M8SampleBlock($"patch{k}", 160 * k + 64, 504, 32, 32, 509, patches[k].U, patches[k].V);
        }

        return blocks;
    }

    // 扫描一个采样块：各通道最小 / 最大值、是否平坦；给出参考码值时同时累计最大差值并记下不相等的像素通道（有界）。
    private static BlockScan Scan(in M8BgraFrame frame, in M8SampleBlock block, M8ReferenceCodes? expected)
    {
        RequireInside(in frame, in block);
        var scan = new BlockScan { Flat = true, MinR = 255, MinG = 255, MinB = 255 };
        int b0 = -1, g0 = -1, r0 = -1, a0 = -1;
        ReadOnlySpan<byte> pixels = frame.Pixels;
        for (int y = block.Y; y < block.Y + block.Height; y++)
        {
            ReadOnlySpan<byte> row = pixels.Slice(y * frame.RowBytes, frame.Width * 4);
            for (int x = block.X; x < block.X + block.Width; x++)
            {
                int offset = x * 4;
                byte b = row[offset], g = row[offset + 1], r = row[offset + 2], a = row[offset + 3];
                if (b0 < 0)
                {
                    (b0, g0, r0, a0) = (b, g, r, a);
                }
                else if (b != b0 || g != g0 || r != r0 || a != a0)
                {
                    scan.Flat = false;
                }

                scan.MinB = Math.Min(scan.MinB, b); scan.MaxB = Math.Max(scan.MaxB, b);
                scan.MinG = Math.Min(scan.MinG, g); scan.MaxG = Math.Max(scan.MaxG, g);
                scan.MinR = Math.Min(scan.MinR, r); scan.MaxR = Math.Max(scan.MaxR, r);
                if (expected is not { } codes) continue;

                Note(r, codes.R, "R", x, y, ref scan);
                Note(g, codes.G, "G", x, y, ref scan);
                Note(b, codes.B, "B", x, y, ref scan);
            }
        }

        return scan;
    }

    // 单个像素通道与参考的比较：差值绝对值参与最大差值；不相等时记入清单（有界）。
    private static void Note(int measured, int expected, string channel, int x, int y, ref BlockScan scan)
    {
        int difference = measured - expected;
        scan.MaxAbsDiff = Math.Max(scan.MaxAbsDiff, Math.Abs(difference));
        if (difference == 0) return;

        scan.Deviations ??= new List<M8SampleDeviation>(MaxRecordedDeviations);
        if (scan.Deviations.Count < MaxRecordedDeviations) scan.Deviations.Add(new M8SampleDeviation(x, y, channel, measured, expected, difference));
    }

    private static string Describe(M8PixelRect rect) => $"({rect.Left}, {rect.Top}, {rect.Width}, {rect.Height})";

    private static void RequireDefinedGeometry(in M8BgraFrame frame)
    {
        if (frame.Width == DefinedWidth && frame.Height == DefinedHeight) return;
        throw new ArgumentOutOfRangeException(nameof(frame), $"The sample geometry is defined for {DefinedWidth}x{DefinedHeight} only, but the picture is {frame.Width}x{frame.Height}.");
    }

    private static void RequireInside(in M8BgraFrame frame, in M8SampleBlock block)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(block.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(block.Height);
        if (block.X < 0 || block.Y < 0 || (long)block.X + block.Width > frame.Width || (long)block.Y + block.Height > frame.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(block), $"The block {block.Name} lies outside the {frame.Width}x{frame.Height} picture.");
        }
    }

    private struct BlockScan
    {
        public bool Flat;
        public int MaxAbsDiff;
        public byte MinR;
        public byte MaxR;
        public byte MinG;
        public byte MaxG;
        public byte MinB;
        public byte MaxB;
        public List<M8SampleDeviation>? Deviations;
    }

    // 一帧里全部数值采样点的汇总：是否全在容差内、最大差值、以及必须在明细里列出的采样点。
    private sealed class ReferenceTally
    {
        private readonly List<M8SampleResult> _compared = [];
        private readonly List<string> _outOfRange = [];

        public bool Passed => _outOfRange.Count == 0 && _compared.All(sample => sample.WithinTolerance);

        public void Add(M8SampleResult sample) => _compared.Add(sample);

        // 参考值落在色域外：没有独立参考，记为不通过并保留未取整的参考值供离线判断。
        public void OutOfRange(string name, M8ReferenceValue value) =>
            _outOfRange.Add($"块 {name} 的参考值落在 BT.709 色域之外（{Nits(value.R)}, {Nits(value.G)}, {Nits(value.B)}），没有独立参考。 / " +
                            $"The reference of block {name} lies outside the BT.709 gamut ({Nits(value.R)}, {Nits(value.G)}, {Nits(value.B)}), so there is no independent reference.");

        public string Describe(int tolerance)
        {
            int maxDifference = _compared.Count == 0 ? 0 : _compared.Max(sample => sample.MaxAbsDiff ?? 0);
            string summary = $"共 {_compared.Count} 个采样块，单通道最大差值 {maxDifference} 码，容差 {tolerance} 码。 / {_compared.Count} sampled blocks; largest per-channel difference {maxDifference} codes, tolerance {tolerance} codes.";
            var text = new StringBuilder(summary);
            foreach (string problem in _outOfRange) text.Append(' ').Append(problem);

            List<M8SampleResult> offending = _compared.Where(sample => !sample.WithinTolerance).ToList();
            if (offending.Count > 0)
            {
                text.Append(" 超差 / out of tolerance：").Append(string.Join("；", offending.Select(sample => $"{sample.Name} {sample.MaxAbsDiff} 码 / codes")));
                text.Append("。 / ");
            }

            // 与参考不相等或块内不平坦的采样点：差值在容差内判通过，但必须逐项列出。
            List<M8SampleResult> listed = _compared.Where(sample => sample.MaxAbsDiff != 0 || !sample.Flat).ToList();
            if (listed.Count == 0) return text.Append(" 无差值。 / No difference.").ToString();

            text.Append(" 需列出 / listed：");
            text.Append(string.Join(" | ", listed.Select(DescribeSample)));
            return text.Append("。").ToString();
        }

        private static string DescribeSample(M8SampleResult sample)
        {
            string deviations = sample.Deviations is { Count: > 0 }
                ? "；差值 / deviations " + string.Join("; ", sample.Deviations.Select(deviation => $"{deviation.Channel} {deviation.Measured}−{deviation.Expected}={deviation.Difference:+0;-0} @ ({deviation.X},{deviation.Y})"))
                : string.Empty;
            return $"块 {sample.Name}：期望 / expected ({sample.ExpectedR},{sample.ExpectedG},{sample.ExpectedB})，实测 / measured R {sample.MinR}..{sample.MaxR} / G {sample.MinG}..{sample.MaxG} / B {sample.MinB}..{sample.MaxB}，平坦 / flat = {sample.Flat}{deviations}";
        }

        private static string Nits(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
