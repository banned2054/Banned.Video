using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="SyntheticTestBench" /> 的固定调色板、CPU 参考管线语义与零分配约束。</para>
///     <para>Verifies the fixed palette, CPU reference pipeline semantics, and zero-allocation constraints of <see cref="SyntheticTestBench" />.</para>
/// </summary>
[TestFixture]
public sealed class SyntheticTestBenchTests
{
    private const float Tolerance = 1e-6f;

    // 暗场渐变图真值函数的 float 舍入级容差，以及"条中心处理想斜坡等于条值"的容差。
    private const float DarkTruthTolerance  = 1e-7f;
    private const float DarkCenterTolerance = 1e-6f;

    // 暗场渐变图底区文字行与 5×7 字模单元的文档布局常量，供按文档重建笔画图案使用。
    private const string DarkTextLine   = "BANNED.VIDEO 10-BIT DEBAND + BLUE-NOISE DITHER 0123456789";
    private const int    DarkGlyphWidth  = 5;
    private const int    DarkGlyphHeight = 7;

    /// <summary>
    ///     <para>验证 Pass 1 四个象限的固定线性颜色。</para>
    ///     <para>Verifies the fixed linear colors of the four Pass 1 quadrants.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_QuadrantColorsAreRedGreenBlueWhite()
    {
        Assert.That(SyntheticTestBench.TopLeftColor, Is.EqualTo(new ColorRgbLinear(1f, 0f, 0f)));
        Assert.That(SyntheticTestBench.TopRightColor, Is.EqualTo(new ColorRgbLinear(0f, 1f, 0f)));
        Assert.That(SyntheticTestBench.BottomLeftColor, Is.EqualTo(new ColorRgbLinear(0f, 0f, 1f)));
        Assert.That(SyntheticTestBench.BottomRightColor, Is.EqualTo(new ColorRgbLinear(1f, 1f, 1f)));

        Assert.That(SyntheticTestBench.GetQuadrantColor(SyntheticQuadrant.TopLeft), Is.EqualTo(SyntheticTestBench.TopLeftColor));
        Assert.That(SyntheticTestBench.GetQuadrantColor(SyntheticQuadrant.TopRight), Is.EqualTo(SyntheticTestBench.TopRightColor));
        Assert.That(SyntheticTestBench.GetQuadrantColor(SyntheticQuadrant.BottomLeft), Is.EqualTo(SyntheticTestBench.BottomLeftColor));
        Assert.That(SyntheticTestBench.GetQuadrantColor(SyntheticQuadrant.BottomRight), Is.EqualTo(SyntheticTestBench.BottomRightColor));
    }

    /// <summary>
    ///     <para>验证像素到象限的分类使用像素中心，并覆盖奇偶宽高的边界归属。</para>
    ///     <para>Verifies pixel-to-quadrant classification uses pixel centers and covers the boundary ownership of odd and even sizes.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_QuadrantClassificationHonorsPixelCenters()
    {
        // 偶数尺寸：4x2，左右各 2 列，上下各 1 行。
        Assert.That(SyntheticTestBench.GetQuadrant(0, 0, 4, 2), Is.EqualTo(SyntheticQuadrant.TopLeft));
        Assert.That(SyntheticTestBench.GetQuadrant(1, 0, 4, 2), Is.EqualTo(SyntheticQuadrant.TopLeft));
        Assert.That(SyntheticTestBench.GetQuadrant(2, 0, 4, 2), Is.EqualTo(SyntheticQuadrant.TopRight));
        Assert.That(SyntheticTestBench.GetQuadrant(3, 0, 4, 2), Is.EqualTo(SyntheticQuadrant.TopRight));
        Assert.That(SyntheticTestBench.GetQuadrant(0, 1, 4, 2), Is.EqualTo(SyntheticQuadrant.BottomLeft));
        Assert.That(SyntheticTestBench.GetQuadrant(3, 1, 4, 2), Is.EqualTo(SyntheticQuadrant.BottomRight));

        // 奇数尺寸：5x3，多出的列/行归入右半/下半。
        Assert.That(SyntheticTestBench.GetQuadrant(1, 0, 5, 3), Is.EqualTo(SyntheticQuadrant.TopLeft));
        Assert.That(SyntheticTestBench.GetQuadrant(2, 0, 5, 3), Is.EqualTo(SyntheticQuadrant.TopRight));
        Assert.That(SyntheticTestBench.GetQuadrant(0, 1, 5, 3), Is.EqualTo(SyntheticQuadrant.BottomLeft));
        Assert.That(SyntheticTestBench.GetQuadrant(4, 2, 5, 3), Is.EqualTo(SyntheticQuadrant.BottomRight));
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.CreatePatternPixels" /> 与逐点分类一致。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.CreatePatternPixels" /> agrees with per-pixel classification.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_CreatePatternPixelsMatchesPerPixelQuery()
    {
        const int width  = 7;
        const int height = 5;
        ColorRgbLinear[] pixels = new ColorRgbLinear[width * height];

        SyntheticTestBench.CreatePatternPixels(pixels, width, height);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                ColorRgbLinear expected = SyntheticTestBench.GetPatternColor(x, y, width, height);
                Assert.That(pixels[y * width + x], Is.EqualTo(expected), $"pixel ({x},{y})");
            }
        }
    }

    /// <summary>
    ///     <para>验证 Pass 2 水平翻转对偶数宽度正确镜像每一列。</para>
    ///     <para>Verifies the Pass 2 horizontal flip mirrors every column for an even width.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HorizontalFlipMirrorsEvenWidth()
    {
        const int width = 4;
        ColorRgbLinear[] pixels = new ColorRgbLinear[width];
        for (int x = 0; x < width; x++) pixels[x] = new ColorRgbLinear(x, 0f, 0f);

        SyntheticTestBench.ApplyHorizontalFlip(pixels, width);

        for (int x = 0; x < width; x++)
            Assert.That(pixels[x].R, Is.EqualTo(width - 1 - x), $"column {x}");
    }

    /// <summary>
    ///     <para>验证 Pass 2 水平翻转对奇数宽度保留中间列并正确镜像两侧。</para>
    ///     <para>Verifies the Pass 2 horizontal flip keeps the middle column and mirrors both sides for an odd width.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HorizontalFlipMirrorsOddWidth()
    {
        const int width = 5;
        ColorRgbLinear[] pixels = new ColorRgbLinear[width];
        for (int x = 0; x < width; x++) pixels[x] = new ColorRgbLinear(x, 0f, 0f);

        SyntheticTestBench.ApplyHorizontalFlip(pixels, width);

        Assert.That(pixels[2].R, Is.EqualTo(2f));
        Assert.That(pixels[0].R, Is.EqualTo(4f));
        Assert.That(pixels[1].R, Is.EqualTo(3f));
        Assert.That(pixels[3].R, Is.EqualTo(1f));
        Assert.That(pixels[4].R, Is.EqualTo(0f));
    }

    /// <summary>
    ///     <para>验证整幅图像翻转只改变列顺序、不改变行与行内其他分量。</para>
    ///     <para>Verifies whole-image flipping changes only column order and preserves rows and the other components.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HorizontalFlipPreservesRowStructure()
    {
        const int width  = 3;
        const int height = 2;
        ColorRgbLinear[] pixels = new ColorRgbLinear[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                pixels[y * width + x] = new ColorRgbLinear(x, y, x + y);
        }

        SyntheticTestBench.ApplyHorizontalFlip(pixels, width, height);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                ColorRgbLinear mirrored = pixels[y * width + x];
                int sourceX = width - 1 - x;
                Assert.That(mirrored.R, Is.EqualTo(sourceX), $"red at ({x},{y})");
                Assert.That(mirrored.G, Is.EqualTo(y), $"green at ({x},{y})");
                Assert.That(mirrored.B, Is.EqualTo(sourceX + y), $"blue at ({x},{y})");
            }
        }
    }

    /// <summary>
    ///     <para>验证 Pass 3 的线性缩放把每个分量乘以 0.5，并保留其他分量关系。</para>
    ///     <para>Verifies the Pass 3 linear scale multiplies every component by 0.5 and keeps component relationships.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_ScaleLinearHalvesEveryComponent()
    {
        ColorRgbLinear[] pixels =
        [
            new ColorRgbLinear(1f, 0.25f, 0f),
            new ColorRgbLinear(0.8f, 0.6f, 0.4f),
        ];

        SyntheticTestBench.ScaleLinear(pixels, SyntheticTestBench.PassThreeScale);

        Assert.That(pixels[0].R, Is.EqualTo(0.5f).Within(Tolerance));
        Assert.That(pixels[0].G, Is.EqualTo(0.125f).Within(Tolerance));
        Assert.That(pixels[0].B, Is.EqualTo(0f).Within(Tolerance));
        Assert.That(pixels[1].R, Is.EqualTo(0.4f).Within(Tolerance));
        Assert.That(pixels[1].G, Is.EqualTo(0.3f).Within(Tolerance));
        Assert.That(pixels[1].B, Is.EqualTo(0.2f).Within(Tolerance));
    }

    /// <summary>
    ///     <para>
    ///         验证最终屏幕从左上起按行是绿、红、白、蓝，且线性分量为 Pass 2 的一半；
    ///         代表点包含每个象限内两个相邻像素。
    ///     </para>
    ///     <para>
    ///         Verifies the final screen reads green, red, white, blue row-major from the top-left with linear components
    ///         at half of Pass 2, sampling two adjacent pixels inside every quadrant.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_FinalScreenReadsGreenRedWhiteBlue()
    {
        const int width  = 8;
        const int height = 6;
        ColorRgbLinear[] pixels = new ColorRgbLinear[width * height];

        SyntheticTestBench.CreateReferencePixels(pixels, width, height);

        ColorRgbLinear green = new(0f, 0.5f, 0f);
        ColorRgbLinear red   = new(0.5f, 0f, 0f);
        ColorRgbLinear white = new(0.5f, 0.5f, 0.5f);
        ColorRgbLinear blue  = new(0f, 0f, 0.5f);

        // 顶行：左侧两列绿色，右侧两列红色。
        AssertColorNear(pixels[0 * width + 0], green, "top-left pixel 0");
        AssertColorNear(pixels[0 * width + 1], green, "top-left pixel 1");
        AssertColorNear(pixels[0 * width + width / 2], red, "top-right pixel 0");
        AssertColorNear(pixels[0 * width + width - 1], red, "top-right last pixel");

        // 底行：左侧两列白色，右侧两列蓝色。
        AssertColorNear(pixels[(height - 1) * width + 0], white, "bottom-left pixel 0");
        AssertColorNear(pixels[(height - 1) * width + 1], white, "bottom-left pixel 1");
        AssertColorNear(pixels[(height - 1) * width + width / 2], blue, "bottom-right pixel 0");
        AssertColorNear(pixels[(height - 1) * width + width - 1], blue, "bottom-right last pixel");

        // 逐行扫描确认整行结构，而不只是代表点。
        for (int y = 0; y < height; y++)
        {
            bool topRow = y < height / 2;
            for (int x = 0; x < width; x++)
            {
                ColorRgbLinear expected = (topRow, x < width / 2) switch
                {
                    (true, true)   => green,
                    (true, false)  => red,
                    (false, true)  => white,
                    (false, false) => blue,
                };

                AssertColorNear(pixels[y * width + x], expected, $"pixel ({x},{y})");
            }
        }
    }

    /// <summary>
    ///     <para>验证手动执行 Pass 1 图案、Pass 2 翻转与 Pass 3 缩放后与参考生成完全一致。</para>
    ///     <para>Verifies the manual Pass 1 pattern, Pass 2 flip, and Pass 3 scale sequence exactly matches reference generation.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_ReferenceMatchesManualPipeline()
    {
        const int width  = 9;
        const int height = 5;
        ColorRgbLinear[] expected = new ColorRgbLinear[width * height];
        ColorRgbLinear[] actual   = new ColorRgbLinear[width * height];

        SyntheticTestBench.CreateReferencePixels(expected, width, height);

        SyntheticTestBench.CreatePatternPixels(actual, width, height);
        SyntheticTestBench.ApplyHorizontalFlip(actual, width, height);
        SyntheticTestBench.ScaleLinear(actual, SyntheticTestBench.PassThreeScale);

        for (int i = 0; i < actual.Length; i++) Assert.That(actual[i], Is.EqualTo(expected[i]), $"pixel index {i}");
    }

    /// <summary>
    ///     <para>验证每个公开入口对零或负尺寸抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Verifies every public entry point throws <see cref="ArgumentOutOfRangeException" /> for zero or negative sizes.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_RejectsNonPositiveSizes()
    {
        ColorRgbLinear[] buffer = new ColorRgbLinear[16];

        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreatePatternPixels(buffer, 0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreatePatternPixels(buffer, 4, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreatePatternPixels(buffer, -1, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreatePatternPixels(buffer, 4, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreateReferencePixels(buffer, 0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreateReferencePixels(buffer, 4, -2));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreateReferenceRowPixels(0, 4, 0, buffer));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreateReferenceRowPixels(4, 0, 0, buffer));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.ApplyHorizontalFlip(buffer, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.ApplyHorizontalFlip(buffer, 4, 0));
    }

    /// <summary>
    ///     <para>验证像素与行索引越界，以及目标缓冲区不足时抛出对应异常。</para>
    ///     <para>Verifies out-of-range pixel or row indices and undersized destination buffers raise the expected exceptions.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_RejectsInvalidPixelAndBufferArguments()
    {
        ColorRgbLinear[] buffer = new ColorRgbLinear[4];

        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.GetQuadrant(4, 0, 4, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.GetQuadrant(0, 4, 4, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.GetQuadrant(-1, 0, 4, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticTestBench.CreateReferenceRowPixels(4, 4, 4, buffer));
        Assert.Throws<ArgumentException>(() => SyntheticTestBench.CreatePatternPixels(buffer, 3, 2));
        Assert.Throws<ArgumentException>(() => SyntheticTestBench.CreateReferencePixels(buffer, 3, 2));
        Assert.Throws<ArgumentException>(() => SyntheticTestBench.ApplyHorizontalFlip(buffer, 5));
        Assert.Throws<ArgumentException>(() => SyntheticTestBench.ApplyHorizontalFlip(buffer, 3, 2));
        Assert.Throws<ArgumentException>(() => SyntheticTestBench.CreateReferenceRowPixels(5, 2, 0, buffer));
    }

    /// <summary>
    ///     <para>验证 CPU 参考生成在预热后不产生托管分配。</para>
    ///     <para>Verifies CPU reference generation produces no managed allocations after warm-up.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_ReferenceGenerationDoesNotAllocate()
    {
        const int width         = 128;
        const int height        = 96;
        const int warmupRounds  = 2000;
        const int measureRounds = 200;
        ColorRgbLinear[] buffer = new ColorRgbLinear[width * height];

        for (int i = 0; i < warmupRounds; i++)
        {
            SyntheticTestBench.CreateReferencePixels(buffer, width, height);
            SyntheticTestBench.CreateReferenceRowPixels(width, height, i % height, buffer.AsSpan(0, width));
            SyntheticTestBench.ApplyHorizontalFlip(buffer.AsSpan(0, width), width);
            SyntheticTestBench.ScaleLinear(buffer.AsSpan(0, width), SyntheticTestBench.PassThreeScale);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < measureRounds; i++)
        {
            SyntheticTestBench.CreateReferencePixels(buffer, width, height);
            SyntheticTestBench.CreateReferenceRowPixels(width, height, i % height, buffer.AsSpan(0, width));
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.Zero, "reference generation must not allocate on the managed heap");
    }

    /// <summary>
    ///     <para>验证 SMPTE 彩条在全部 4 种像素格式、3 种色彩矩阵与 2 种范围下生成的像素均可准确还原为参考彩条与灰阶颜色。</para>
    ///     <para>Verifies SMPTE color bars generated across all 4 pixel formats, 3 color matrices, and 2 ranges decode accurately to the reference bar and ramp colors.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_SmpteBarsDecodeAccuratelyAcrossAllFormatsMatricesAndRanges()
    {
        const int   width          = 56;
        const int   height         = 32;
        const float eightBitLimit  = 1.5f / 255f;
        const float tenBitLimit    = 1.5f / 1023f;

        PixelFormat[] formats  = [PixelFormat.Yuv420P, PixelFormat.Nv12, PixelFormat.Yuv420P10Le, PixelFormat.P010];
        ColorMatrix[] matrices = [ColorMatrix.Bt601, ColorMatrix.Bt709, ColorMatrix.Bt2020];
        ColorRange[]  ranges   = [ColorRange.Limited, ColorRange.Full];

        foreach (PixelFormat format in formats)
        {
            foreach (ColorMatrix matrix in matrices)
            {
                foreach (ColorRange range in ranges)
                {
                    VideoFrameDescriptor descriptor = new(width, height, format, matrix, ColorPrimaries.Bt709, TransferFunction.Bt1886, range);
                    int stride0 = descriptor.GetPlaneRowBytes(0);
                    int stride1 = descriptor.GetPlaneRowBytes(1);
                    int stride2 = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

                    byte[] plane0 = new byte[descriptor.GetCompactPlaneSize(0)];
                    byte[] plane1 = new byte[descriptor.GetCompactPlaneSize(1)];
                    byte[] plane2 = descriptor.PlaneCount == 3 ? new byte[descriptor.GetCompactPlaneSize(2)] : [];

                    SyntheticTestBench.GenerateSmpteBars(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);

                    YuvToRgbTransform transform = ColorPipelineMath.ComputeYuvToRgbMatrix(matrix, range, descriptor.BitDepth);
                    float             limit     = descriptor.BitDepth == 8 ? eightBitLimit : tenBitLimit;
                    string            combo     = $"{format}/{matrix}/{range}";

                    // 顶区 7 条彩条（每条宽 8 px，顶区高 24 px），采样中心偶数像素避免跨边界色度混合。
                    for (int bar = 0; bar < SyntheticTestBench.SmpteBarCount; bar++)
                    {
                        int     px       = bar * 8 + 4;
                        int     py       = 12;
                        Vector3 yuvNorm  = ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, px, py);
                        Vector3 actual   = transform.Transform(yuvNorm);
                        Vector3 expected = SyntheticTestBench.GetSmpteBarRgb(bar);

                        AssertVector3Within(actual, expected, limit, $"{combo} bar[{bar}]");

                        // 第 0 条为 75% 中性灰白：另外要求三通道离散不超过一个量化步长。
                        if (bar == 0) Assert.That(ChannelSpread(actual), Is.LessThanOrEqualTo(limit), $"{combo} bar[{bar}] neutral spread");
                    }

                    // 底区 4 阶灰阶块（每块宽 14 px，底区 y=24..31），采样中心偶数像素；灰阶为中性灰，R、G、B 各自断言并要求三通道离散不超过容差。
                    for (int step = 0; step < 4; step++)
                    {
                        int     px       = step * 14 + 6;
                        int     py       = 28;
                        Vector3 yuvNorm  = ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, px, py);
                        Vector3 actual   = transform.Transform(yuvNorm);
                        Vector3 expected = SyntheticTestBench.GetSmpteRampRgb(step);

                        AssertNeutralWithin(actual, expected.X, limit, $"{combo} ramp[{step}]");
                    }
                }
            }
        }
    }

    /// <summary>
    ///     <para>验证 4 种像素格式在非紧凑行步长下生成 SMPTE 彩条与斜线网格时，不踩踏行尾 <c>0xAA</c> 哨兵且有效区与紧凑输出逐字节一致。</para>
    ///     <para>Verifies generating SMPTE bars and diagonal grids with padded strides preserves trailing <c>0xAA</c> sentinel bytes and matches compact output byte-for-byte across all 4 formats.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_PaddedStridePreservesSentinelsAndMatchesCompactOutput()
    {
        const byte sentinel = 0xAA;
        const int  width    = 56;
        const int  height   = 32;
        const int  pad0     = 17;
        const int  pad1     = 13;
        const int  pad2     = 11;

        PixelFormat[] formats = [PixelFormat.Yuv420P, PixelFormat.Nv12, PixelFormat.Yuv420P10Le, PixelFormat.P010];

        foreach (PixelFormat format in formats)
        {
            VideoFrameDescriptor descriptor = new(width, height, format, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited);
            AssertPaddedMatchesCompact(descriptor, pad0, pad1, pad2, sentinel, isDiagonalGrid: false);
            AssertPaddedMatchesCompact(descriptor, pad0, pad1, pad2, sentinel, isDiagonalGrid: true);
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 4 种像素格式生成的斜线网格帧包含预期暗灰背景与高对比度亮线：亮度码值的极小值与极大值等于按 BT.709 窄范围独立推导的背景与亮线码值，
    ///         最暗与最亮像素解码后的 R、G、B 各自等于对应灰度，全帧每个像素三通道离散不超过一个量化步长，且全部色度采样均为中性码值。
    ///     </para>
    ///     <para>
    ///         Verifies diagonal grid frames generated in all 4 pixel formats contain the expected dark background and high-contrast bright strokes:
    ///         the minimum and maximum luma codes equal the background and line codes derived independently from the BT.709 narrow range,
    ///         the darkest and brightest pixels decode to R, G, B each matching their gray level, the channel spread of every pixel stays within one quantization step,
    ///         and every chroma sample carries the neutral code.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DiagonalGridHasExpectedContrastAndNeutralChroma()
    {
        const int width  = 128;
        const int height = 96;

        PixelFormat[] formats = [PixelFormat.Yuv420P, PixelFormat.Nv12, PixelFormat.Yuv420P10Le, PixelFormat.P010];

        foreach (PixelFormat format in formats)
        {
            VideoFrameDescriptor descriptor = new(width, height, format, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited);
            int stride0 = descriptor.GetPlaneRowBytes(0);
            int stride1 = descriptor.GetPlaneRowBytes(1);
            int stride2 = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

            byte[] plane0 = new byte[descriptor.GetCompactPlaneSize(0)];
            byte[] plane1 = new byte[descriptor.GetCompactPlaneSize(1)];
            byte[] plane2 = descriptor.PlaneCount == 3 ? new byte[descriptor.GetCompactPlaneSize(2)] : [];

            SyntheticTestBench.GenerateDiagonalGrid(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);

            // 期望码值按 ITU-R BT.709 窄范围独立推导：灰阶 g 的 R'G'B' 三通道相等，Y' = g，
            // 8-bit 码值 = round(16 + 219·g)，10-bit 码值 = round(64 + 876·g)，中性色度恒为 128 / 512。
            // 背景 0.12 → 42 / 169，亮线 0.95 → 224 / 896。
            bool   is8Bit      = descriptor.BitDepth == 8;
            int    backgroundY = is8Bit ? 42 : 169;
            int    lineY       = is8Bit ? 224 : 896;
            ushort neutral     = is8Bit ? (ushort)128 : (ushort)512;
            float  limit       = is8Bit ? 1.5f / 255f : 1.5f / 1023f;

            YuvToRgbTransform transform = ColorPipelineMath.ComputeYuvToRgbMatrix(descriptor.ColorMatrix, descriptor.ColorRange, descriptor.BitDepth);

            ushort minY = ushort.MaxValue;
            ushort maxY = 0;
            (int X, int Y) darkest   = (0, 0);
            (int X, int Y) brightest = (0, 0);
            float maxChannelDeviation = 0f;
            float maxSpread           = 0f;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    ushort lumaCode = ReadLumaCodeAndValidateStorage(descriptor, plane0, stride0, x, y);
                    if (lumaCode < minY)
                    {
                        minY    = lumaCode;
                        darkest = (x, y);
                    }
                    if (lumaCode > maxY)
                    {
                        maxY       = lumaCode;
                        brightest = (x, y);
                    }

                    // 逐像素解码并记录最大通道偏差与最大离散，循环结束后统一断言，避免逐像素断言开销。
                    // 期望灰度信号取自该像素自身的亮度码值经窄范围反量化：8-bit 为 (D − 16) / 219，10-bit 为 (D − 64) / 876。
                    Vector3 decoded = transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, x, y));
                    float   gray    = is8Bit ? (lumaCode - 16) / 219f : (lumaCode - 64) / 876f;

                    maxChannelDeviation = MathF.Max(maxChannelDeviation, MathF.Max(MathF.Abs(decoded.X - gray), MathF.Max(MathF.Abs(decoded.Y - gray), MathF.Abs(decoded.Z - gray))));
                    maxSpread           = MathF.Max(maxSpread, ChannelSpread(decoded));
                }
            }

            Assert.That(minY, Is.EqualTo(backgroundY), $"{format} background luma");
            Assert.That(maxY, Is.EqualTo(lineY), $"{format} bright stroke luma");

            // 最暗像素为背景灰 0.12，最亮像素为亮线灰 0.95：R、G、B 各自断言，并要求三通道离散不超过一个量化步长。
            AssertNeutralWithin(transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, darkest.X, darkest.Y)),
                                0.12f, limit, $"{format} darkest pixel at ({darkest.X},{darkest.Y})");
            AssertNeutralWithin(transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, brightest.X, brightest.Y)),
                                0.95f, limit, $"{format} brightest pixel at ({brightest.X},{brightest.Y})");

            // 全帧为中性灰阶：每个像素的 R、G、B 各自与该像素亮度信号的偏差、以及三通道离散都不超过一个量化步长。
            Assert.That(maxChannelDeviation, Is.LessThanOrEqualTo(limit), $"{format} per-pixel channel deviation from luma");
            Assert.That(maxSpread, Is.LessThanOrEqualTo(limit), $"{format} per-pixel neutral spread");

            // 检查全部色度采样严格为中性码值（8-bit: 128，10-bit: 512）。
            for (int cy = 0; cy < descriptor.ChromaHeight; cy++)
            {
                for (int cx = 0; cx < descriptor.ChromaWidth; cx++)
                {
                    (ushort cbCode, ushort crCode) = ReadChromaCodesAndValidateStorage(descriptor, plane1, stride1, plane2, stride2, cx, cy);
                    Assert.That(cbCode, Is.EqualTo(neutral), $"{format} Cb at ({cx},{cy})");
                    Assert.That(crCode, Is.EqualTo(neutral), $"{format} Cr at ({cx},{cy})");
                }
            }
        }
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GenerateSmpteBars" /> 与 <see cref="SyntheticTestBench.GenerateDiagonalGrid" /> 在 4 种格式轮换预热后托管堆分配为 0 字节。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GenerateSmpteBars" /> and <see cref="SyntheticTestBench.GenerateDiagonalGrid" /> allocate zero managed bytes after warm-up across all 4 pixel formats.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_YuvGeneratorsDoNotAllocateAfterWarmup()
    {
        const int width         = 64;
        const int height        = 36;
        const int warmupRounds  = 200;
        const int measureRounds = 40;

        VideoFrameDescriptor[] descriptors =
        [
            new(width, height, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited),
            new(width, height, PixelFormat.Nv12, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited),
            new(width, height, PixelFormat.Yuv420P10Le, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited),
            new(width, height, PixelFormat.P010, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Full),
        ];

        // 预分配足以容纳最大 10-bit 平面的复用缓冲区。
        byte[] plane0 = new byte[width * height * 2];
        byte[] plane1 = new byte[width * height];
        byte[] plane2 = new byte[width * height / 2];

        for (int round = 0; round < warmupRounds; round++)
        {
            for (int i = 0; i < descriptors.Length; i++)
            {
                VideoFrameDescriptor desc    = descriptors[i];
                int                  stride0 = desc.GetPlaneRowBytes(0);
                int                  stride1 = desc.GetPlaneRowBytes(1);
                int                  stride2 = desc.PlaneCount == 3 ? desc.GetPlaneRowBytes(2) : 0;

                SyntheticTestBench.GenerateSmpteBars(desc, plane0, stride0, plane1, stride1, plane2, stride2);
                SyntheticTestBench.GenerateDiagonalGrid(desc, plane0, stride0, plane1, stride1, plane2, stride2);
            }
        }

        long beforeSmpte = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < measureRounds; round++)
        {
            for (int i = 0; i < descriptors.Length; i++)
            {
                VideoFrameDescriptor desc    = descriptors[i];
                int                  stride0 = desc.GetPlaneRowBytes(0);
                int                  stride1 = desc.GetPlaneRowBytes(1);
                int                  stride2 = desc.PlaneCount == 3 ? desc.GetPlaneRowBytes(2) : 0;

                SyntheticTestBench.GenerateSmpteBars(desc, plane0, stride0, plane1, stride1, plane2, stride2);
            }
        }

        long smpteAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeSmpte;

        long beforeGrid = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < measureRounds; round++)
        {
            for (int i = 0; i < descriptors.Length; i++)
            {
                VideoFrameDescriptor desc    = descriptors[i];
                int                  stride0 = desc.GetPlaneRowBytes(0);
                int                  stride1 = desc.GetPlaneRowBytes(1);
                int                  stride2 = desc.PlaneCount == 3 ? desc.GetPlaneRowBytes(2) : 0;

                SyntheticTestBench.GenerateDiagonalGrid(desc, plane0, stride0, plane1, stride1, plane2, stride2);
            }
        }

        long gridAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeGrid;

        Assert.That(smpteAllocated, Is.Zero, "GenerateSmpteBars must not allocate on the managed heap");
        Assert.That(gridAllocated, Is.Zero, "GenerateDiagonalGrid must not allocate on the managed heap");
    }

    /// <summary>
    ///     <para>
    ///         验证 PQ 阶梯图与 HLG 测试图公开的参考表和常量与设计文档一致：14 阶 PQ 亮度、10 阶场景线性光、
    ///         7 个色块及其幅度，且按索引查询与只读表逐项相同。
    ///     </para>
    ///     <para>
    ///         Verifies the public reference tables and constants of the PQ step chart and the HLG test chart match the design document:
    ///         14 PQ luminance steps, 10 scene-linear steps, and 7 color patches with their amplitudes, with index-based lookups equal to the read-only tables.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HdrChartTablesExposeDesignReferenceValues()
    {
        Assert.That(SyntheticTestBench.PqStepCount, Is.EqualTo(14));
        Assert.That(SyntheticTestBench.PqStepLuminances.Length, Is.EqualTo(SyntheticTestBench.PqStepCount));
        Assert.That(SyntheticTestBench.PqStepLuminances.ToArray(), Is.EqualTo(new float[] { 0f, 1f, 5f, 10f, 25f, 50f, 100f, 203f, 400f, 600f, 1000f, 2000f, 4000f, 10000f }));

        Assert.That(SyntheticTestBench.HlgStepCount, Is.EqualTo(10));
        Assert.That(SyntheticTestBench.HlgStepSceneLinear.Length, Is.EqualTo(SyntheticTestBench.HlgStepCount));
        Assert.That(SyntheticTestBench.HlgStepSceneLinear.ToArray(), Is.EqualTo(new float[] { 0f, 0.02f, 0.05f, 0.1f, 0.2f, 0.35f, 0.5f, 0.7f, 0.85f, 1f }));

        Assert.That(SyntheticTestBench.HdrColorPatchCount, Is.EqualTo(7));
        Assert.That(SyntheticTestBench.PqColorPatchNits, Is.EqualTo(1000f));
        Assert.That(SyntheticTestBench.HlgColorPatchAmplitude, Is.EqualTo(0.75f));

        for (int i = 0; i < SyntheticTestBench.PqStepCount; i++)
            Assert.That(SyntheticTestBench.GetPqStepNits(i), Is.EqualTo(SyntheticTestBench.PqStepLuminances[i]), $"PQ step {i}");

        for (int i = 0; i < SyntheticTestBench.HlgStepCount; i++)
            Assert.That(SyntheticTestBench.GetHlgStepSceneLinear(i), Is.EqualTo(SyntheticTestBench.HlgStepSceneLinear[i]), $"HLG step {i}");

        // 色块掩码依次为白、黄、青、绿、品红、红、蓝，仅含 0 与各自幅度两种分量值。
        Vector3[] masks =
        [
            new Vector3(1f, 1f, 1f),
            new Vector3(1f, 1f, 0f),
            new Vector3(0f, 1f, 1f),
            new Vector3(0f, 1f, 0f),
            new Vector3(1f, 0f, 1f),
            new Vector3(1f, 0f, 0f),
            new Vector3(0f, 0f, 1f),
        ];

        Assert.That(masks, Has.Length.EqualTo(SyntheticTestBench.HdrColorPatchCount));
        for (int i = 0; i < masks.Length; i++)
        {
            Assert.That(SyntheticTestBench.GetPqColorPatchLinearNits(i), Is.EqualTo(masks[i] * SyntheticTestBench.PqColorPatchNits), $"PQ patch {i}");
            Assert.That(SyntheticTestBench.GetHlgColorPatchSceneLinear(i), Is.EqualTo(masks[i] * SyntheticTestBench.HlgColorPatchAmplitude), $"HLG patch {i}");
        }
    }

    /// <summary>
    ///     <para>验证 HDR 测试图的按索引查询对越界索引（负数、等于阶数或色块数、极值）抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Verifies the index-based lookups of the HDR test charts throw <see cref="ArgumentOutOfRangeException" /> for out-of-range indices (negative, equal to the step or patch count, and extreme values).</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HdrChartLookupsRejectOutOfRangeIndices()
    {
        foreach (int index in new[] { -1, SyntheticTestBench.PqStepCount, int.MinValue, int.MaxValue })
        {
            Assert.That(() => SyntheticTestBench.GetPqStepNits(index), Throws.TypeOf<ArgumentOutOfRangeException>(), $"PQ step {index}");
            Assert.That(() => SyntheticTestBench.GetHlgStepSceneLinear(index), Throws.TypeOf<ArgumentOutOfRangeException>(), $"HLG step {index}");
        }

        foreach (int index in new[] { -1, SyntheticTestBench.HdrColorPatchCount, int.MinValue, int.MaxValue })
        {
            Assert.That(() => SyntheticTestBench.GetPqColorPatchLinearNits(index), Throws.TypeOf<ArgumentOutOfRangeException>(), $"PQ patch {index}");
            Assert.That(() => SyntheticTestBench.GetHlgColorPatchSceneLinear(index), Throws.TypeOf<ArgumentOutOfRangeException>(), $"HLG patch {index}");
        }

        // HLG 只有 10 阶：索引 10 已越界；色块上限是色块数而不是阶梯数。
        Assert.That(() => SyntheticTestBench.GetHlgStepSceneLinear(SyntheticTestBench.HlgStepCount), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(SyntheticTestBench.GetPqStepNits(SyntheticTestBench.PqStepCount - 1), Is.EqualTo(10000f));
    }

    /// <summary>
    ///     <para>
    ///         验证 PQ 阶梯图与 HLG 测试图的推荐描述符：1280×720、BT.2020 色域与矩阵、Limited 范围；
    ///         PQ 图携带母版峰值 10000 nits、MaxCLL 10000 nits 以及按 1280×720 布局推导的 MaxFALL 1232.4337890625 nits，HLG 图不携带元数据，两者均通过校验。
    ///     </para>
    ///     <para>
    ///         Verifies the recommended descriptors of the PQ step chart and the HLG test chart: 1280×720, BT.2020 primaries and matrix, limited range;
    ///         the PQ chart carries a 10000-nit mastering peak, a 10000-nit MaxCLL, and a 1232.4337890625-nit MaxFALL derived from the 1280×720 layout,
    ///         the HLG chart carries none, and both pass validation.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HdrChartDescriptorsMatchRecommendedSetup()
    {
        VideoFrameDescriptor pq  = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010);
        VideoFrameDescriptor hlg = SyntheticTestBench.CreateHlgTestChartDescriptor(PixelFormat.Yuv420P10Le);

        Assert.That(() => pq.Validate(), Throws.Nothing);
        Assert.That(() => hlg.Validate(), Throws.Nothing);

        Assert.That(pq.Width, Is.EqualTo(1280));
        Assert.That(pq.Height, Is.EqualTo(720));
        Assert.That(pq.PixelFormat, Is.EqualTo(PixelFormat.P010));
        Assert.That(pq.ColorMatrix, Is.EqualTo(ColorMatrix.Bt2020));
        Assert.That(pq.ColorPrimaries, Is.EqualTo(ColorPrimaries.Bt2020));
        Assert.That(pq.TransferFunction, Is.EqualTo(TransferFunction.Pq));
        Assert.That(pq.ColorRange, Is.EqualTo(ColorRange.Limited));
        Assert.That(pq.HdrMetadata, Is.EqualTo(new HdrMetadata(10000f, 0f, 10000f, 1232.4337890625f)));

        Assert.That(hlg.Width, Is.EqualTo(1280));
        Assert.That(hlg.Height, Is.EqualTo(720));
        Assert.That(hlg.PixelFormat, Is.EqualTo(PixelFormat.Yuv420P10Le));
        Assert.That(hlg.ColorMatrix, Is.EqualTo(ColorMatrix.Bt2020));
        Assert.That(hlg.ColorPrimaries, Is.EqualTo(ColorPrimaries.Bt2020));
        Assert.That(hlg.TransferFunction, Is.EqualTo(TransferFunction.Hlg));
        Assert.That(hlg.ColorRange, Is.EqualTo(ColorRange.Limited));
        Assert.That(hlg.HdrMetadata, Is.EqualTo(HdrMetadata.None));

        // 尺寸可按需指定，并可用 with 表达式派生其他格式或范围的描述符。
        VideoFrameDescriptor small = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.Yuv420P, 64, 36) with { ColorRange = ColorRange.Full };
        Assert.That((small.Width, small.Height, small.PixelFormat, small.ColorRange), Is.EqualTo((64, 36, PixelFormat.Yuv420P, ColorRange.Full)));
        Assert.That(() => small.Validate(), Throws.Nothing);
    }

    /// <summary>
    ///     <para>验证带状测试帧的顶区高度：约为高度的 75% 并向下取偶，高度为 2 时整帧都是顶区。</para>
    ///     <para>Verifies the top-region height of the banded test frames: about 75% of the height rounded down to an even number, or the whole frame when the height is 2.</para>
    /// </summary>
    /// <param name="height">
    ///     <para>帧高度（像素）。</para>
    ///     <para>Frame height in pixels.</para>
    /// </param>
    /// <param name="expectedTopHeight">
    ///     <para>预期的顶区行数。</para>
    ///     <para>Expected top-region row count.</para>
    /// </param>
    [TestCase(2, 2)]
    [TestCase(4, 2)]
    [TestCase(6, 4)]
    [TestCase(8, 6)]
    [TestCase(10, 6)]
    [TestCase(12, 8)]
    [TestCase(720, 540)]
    [TestCase(1080, 810)]
    public void SyntheticTestBench_GetHdrChartTopHeightRoundsThreeQuartersDownToEven(int height, int expectedTopHeight)
    {
        Assert.That(SyntheticTestBench.GetHdrChartTopHeight(height), Is.EqualTo(expectedTopHeight));
    }

    /// <summary>
    ///     <para>验证顶区高度查询拒绝非正或奇数的高度。</para>
    ///     <para>Verifies the top-region height query rejects non-positive or odd heights.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_GetHdrChartTopHeightRejectsNonPositiveOrOddHeights()
    {
        foreach (int height in new[] { 0, -2, 1, 3, 715 })
        {
            Assert.That(() => SyntheticTestBench.GetHdrChartTopHeight(height), Throws.TypeOf<ArgumentOutOfRangeException>(), $"height {height}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证条带索引查询在任意宽度下都落在有效范围内、单调不减；宽度不小于条带数时每个条带至少占一列，
    ///         首列属于第 0 条、末列属于最后一条，且越界列与非正宽度被拒绝。
    ///     </para>
    ///     <para>
    ///         Verifies the band-index lookups stay in range and never decrease at any width; when the width is at least the band count every band
    ///         occupies at least one column, the first column belongs to band 0 and the last to the final band, and out-of-range columns or non-positive widths are rejected.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HdrChartBandIndicesCoverFullWidthAndRejectInvalidColumns()
    {
        (int BandCount, Func<int, int, int> Resolve)[] lookups =
        [
            (SyntheticTestBench.PqStepCount, SyntheticTestBench.GetPqStepIndex),
            (SyntheticTestBench.HlgStepCount, SyntheticTestBench.GetHlgStepIndex),
            (SyntheticTestBench.HdrColorPatchCount, SyntheticTestBench.GetHdrColorPatchIndex),
        ];

        foreach ((int bandCount, Func<int, int, int> resolve) in lookups)
        {
            // 1280 不能被 14、10 或 7 整除：条带宽度相差不超过 1 像素时上述性质仍须成立。
            foreach (int width in new[] { 1, 7, 28, 1279, 1280 })
            {
                bool[] seen     = new bool[bandCount];
                int    previous = -1;

                for (int x = 0; x < width; x++)
                {
                    int index = resolve(x, width);

                    Assert.That(index, Is.InRange(0, bandCount - 1), $"band index at column {x} of width {width}");
                    Assert.That(index, Is.GreaterThanOrEqualTo(previous), $"band index at column {x} of width {width}");
                    seen[index] = true;
                    previous     = index;
                }

                if (width >= bandCount)
                {
                    Assert.That(seen, Has.All.True, $"every band is represented at width {width}");
                    Assert.That(resolve(0, width), Is.Zero, $"first column at width {width}");
                    Assert.That(resolve(width - 1, width), Is.EqualTo(bandCount - 1), $"last column at width {width}");
                }
            }

            Assert.That(() => resolve(-1, 1280), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => resolve(1280, 1280), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => resolve(0, 0), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => resolve(0, -4), Throws.TypeOf<ArgumentOutOfRangeException>());
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 4 种像素格式与 2 种量化范围下生成的 HDR 测试帧与参考编码逐像素一致：
    ///         全帧每个亮度采样等于该像素所属条带参考信号的 Y' 码值，顶区色度全部中性，
    ///         顶区每个像素解码后的 R、G、B 各自等于该阶梯的参考信号且三通道离散不超过位深量化容差，
    ///         每个阶梯与色块都能解码回经 PQ/HLG 编码的参考信号（误差在位深量化容差内）。
    ///     </para>
    ///     <para>
    ///         Verifies the generated HDR test frames agree with the reference encoding pixel by pixel across 4 pixel formats and 2 ranges:
    ///         every luma sample equals the Y' code of the reference signal of the band that owns the pixel, the top-region chroma is neutral everywhere,
    ///         every top-region pixel decodes to R, G, B each equal to the step's reference signal with a channel spread within the bit-depth quantization tolerance,
    ///         and every step and color patch decodes back to the PQ/HLG-encoded reference signal within the bit-depth quantization tolerance.
    ///     </para>
    /// </summary>
    /// <param name="isHlgChart">
    ///     <para>为 <see langword="true" /> 时测试 HLG 测试图，否则测试 PQ 阶梯图。</para>
    ///     <para>Tests the HLG test chart when <see langword="true" />; otherwise the PQ step chart.</para>
    /// </param>
    /// <param name="format">
    ///     <para>测试像素格式。</para>
    ///     <para>Pixel format under test.</para>
    /// </param>
    /// <param name="range">
    ///     <para>测试量化范围。</para>
    ///     <para>Quantized range under test.</para>
    /// </param>
    [TestCase(false, PixelFormat.Yuv420P, ColorRange.Limited)]
    [TestCase(false, PixelFormat.Yuv420P, ColorRange.Full)]
    [TestCase(false, PixelFormat.Nv12, ColorRange.Limited)]
    [TestCase(false, PixelFormat.Nv12, ColorRange.Full)]
    [TestCase(false, PixelFormat.Yuv420P10Le, ColorRange.Limited)]
    [TestCase(false, PixelFormat.Yuv420P10Le, ColorRange.Full)]
    [TestCase(false, PixelFormat.P010, ColorRange.Limited)]
    [TestCase(false, PixelFormat.P010, ColorRange.Full)]
    [TestCase(true, PixelFormat.Yuv420P, ColorRange.Limited)]
    [TestCase(true, PixelFormat.Yuv420P, ColorRange.Full)]
    [TestCase(true, PixelFormat.Nv12, ColorRange.Limited)]
    [TestCase(true, PixelFormat.Nv12, ColorRange.Full)]
    [TestCase(true, PixelFormat.Yuv420P10Le, ColorRange.Limited)]
    [TestCase(true, PixelFormat.Yuv420P10Le, ColorRange.Full)]
    [TestCase(true, PixelFormat.P010, ColorRange.Limited)]
    [TestCase(true, PixelFormat.P010, ColorRange.Full)]
    public void SyntheticTestBench_HdrChartsWriteExactLumaCodesAndDecodeToReferenceSignals(bool isHlgChart, PixelFormat format, ColorRange range)
    {
        VideoFrameDescriptor                      descriptor = CreateHdrChartDescriptor(isHlgChart, format, range);
        (byte[] plane0, byte[] plane1, byte[] plane2) = GenerateHdrChartCompact(descriptor, isHlgChart);

        int               width      = descriptor.Width;
        int               height     = descriptor.Height;
        int               stride0    = descriptor.GetPlaneRowBytes(0);
        int               stride1    = descriptor.GetPlaneRowBytes(1);
        int               stride2    = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;
        YuvToRgbTransform transform  = ColorPipelineMath.ComputeYuvToRgbMatrix(descriptor.ColorMatrix, range, descriptor.BitDepth);
        float             limit      = descriptor.BitDepth == 8 ? 1.5f / 255f : 1.5f / 1023f;
        int               stepCount  = isHlgChart ? SyntheticTestBench.HlgStepCount : SyntheticTestBench.PqStepCount;
        int               topHeight  = SyntheticTestBench.GetHdrChartTopHeight(height);
        string            chart      = isHlgChart ? "HlgTestChart" : "PqStepChart";

        // 全帧亮度：每个采样等于所属条带的参考信号经同一矩阵、范围与位深编码得到的 Y' 码值。
        ushort[] stepY  = EncodeBandLumaCodes(isHlgChart, descriptor, stepCount, isStepBand: true);
        ushort[] patchY = EncodeBandLumaCodes(isHlgChart, descriptor, SyntheticTestBench.HdrColorPatchCount, isStepBand: false);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool   isTop    = y < topHeight;
                int    index    = isTop ? GetStepIndex(isHlgChart, x, width) : SyntheticTestBench.GetHdrColorPatchIndex(x, width);
                ushort expected = isTop ? stepY[index] : patchY[index];

                Assert.That(ReadLumaCodeAndValidateStorage(descriptor, plane0, stride0, x, y), Is.EqualTo(expected), $"{chart}/{format}/{range} luma at ({x},{y})");

                // 顶区为中性灰：每个像素解码后 R、G、B 各自等于该阶参考信号，三通道离散不超过位深量化容差。
                if (isTop)
                {
                    Vector3 decoded = transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, x, y));
                    AssertNeutralWithin(decoded, GetHdrStepSignal(isHlgChart, index).X, limit, $"{chart}/{format}/{range} step {index} at ({x},{y})");
                }
            }
        }

        // 顶区色度全部为中性码值（8-bit 128，10-bit 512）。
        ushort neutral = (ushort)(descriptor.BitDepth == 8 ? 128 : 512);
        for (int cy = 0; cy < topHeight / 2; cy++)
        {
            for (int cx = 0; cx < descriptor.ChromaWidth; cx++)
            {
                (ushort cb, ushort cr) = ReadChromaCodesAndValidateStorage(descriptor, plane1, stride1, plane2, stride2, cx, cy);
                Assert.That(cb, Is.EqualTo(neutral), $"{chart}/{format}/{range} top Cb at ({cx},{cy})");
                Assert.That(cr, Is.EqualTo(neutral), $"{chart}/{format}/{range} top Cr at ({cx},{cy})");
            }
        }

        // 每个阶梯：在条带起始处的偶数列解码，使 2x2 色度块不跨条带。
        int stepWidth = width / stepCount;
        for (int i = 0; i < stepCount; i++)
        {
            int     x      = EvenColumnInsideBand(stepWidth * i);
            Vector3 actual = transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, x, 2));

            AssertNeutralWithin(actual, GetHdrStepSignal(isHlgChart, i).X, limit, $"{chart}/{format}/{range} step {i}");
        }

        // 底区色块：在块内远离边界的偶数列解码。
        int patchWidth = width / SyntheticTestBench.HdrColorPatchCount;
        for (int i = 0; i < SyntheticTestBench.HdrColorPatchCount; i++)
        {
            int     x      = EvenColumnInsideBand(patchWidth * i) + 2;
            Vector3 actual = transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, x, topHeight));

            AssertVector3Within(actual, GetHdrColorPatchSignal(isHlgChart, i), limit, $"{chart}/{format}/{range} patch {i}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 10-bit 合成帧解码并做传输函数逆变换后与阶梯真值一致：PQ 阶梯图还原出各阶绝对亮度（nits），
    ///         HLG 测试图还原出各阶场景线性光；R、G、B 三通道各自还原并与真值比较，相对误差不超过 3%（10-bit 量化引入的误差约 0.75%），
    ///         各阶三通道均严格递增，且解码信号的通道离散（最大值减最小值）不超过一个量化步长。
    ///     </para>
    ///     <para>
    ///         Verifies the decoded inverse transfer of the 10-bit synthetic frames matches the step ground truth: the PQ step chart recovers each
    ///         absolute luminance in nits and the HLG test chart recovers each scene-linear level, with R, G, and B each restored and compared against the truth
    ///         within a 3% relative error (10-bit quantization contributes about 0.75%); every channel increases strictly from step to step, and the decoded signal's
    ///         channel spread (maximum minus minimum) stays within one quantization step.
    ///     </para>
    /// </summary>
    /// <param name="isHlgChart">
    ///     <para>为 <see langword="true" /> 时测试 HLG 测试图，否则测试 PQ 阶梯图。</para>
    ///     <para>Tests the HLG test chart when <see langword="true" />; otherwise the PQ step chart.</para>
    /// </param>
    /// <param name="format">
    ///     <para>测试像素格式。</para>
    ///     <para>Pixel format under test.</para>
    /// </param>
    /// <param name="range">
    ///     <para>测试量化范围。</para>
    ///     <para>Quantized range under test.</para>
    /// </param>
    [TestCase(false, PixelFormat.Yuv420P10Le, ColorRange.Limited)]
    [TestCase(false, PixelFormat.Yuv420P10Le, ColorRange.Full)]
    [TestCase(false, PixelFormat.P010, ColorRange.Limited)]
    [TestCase(false, PixelFormat.P010, ColorRange.Full)]
    [TestCase(true, PixelFormat.Yuv420P10Le, ColorRange.Limited)]
    [TestCase(true, PixelFormat.Yuv420P10Le, ColorRange.Full)]
    [TestCase(true, PixelFormat.P010, ColorRange.Limited)]
    [TestCase(true, PixelFormat.P010, ColorRange.Full)]
    public void SyntheticTestBench_HdrChartsDecodeBackToStepTruthWithinTenBitQuantization(bool isHlgChart, PixelFormat format, ColorRange range)
    {
        const float relativeTolerance = 0.03f;

        VideoFrameDescriptor                      descriptor = CreateHdrChartDescriptor(isHlgChart, format, range);
        (byte[] plane0, byte[] plane1, byte[] plane2) = GenerateHdrChartCompact(descriptor, isHlgChart);

        int               width     = descriptor.Width;
        int               stride0   = descriptor.GetPlaneRowBytes(0);
        int               stride1   = descriptor.GetPlaneRowBytes(1);
        int               stride2   = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;
        YuvToRgbTransform transform = ColorPipelineMath.ComputeYuvToRgbMatrix(descriptor.ColorMatrix, range, descriptor.BitDepth);
        int               stepCount = isHlgChart ? SyntheticTestBench.HlgStepCount : SyntheticTestBench.PqStepCount;
        string            chart     = isHlgChart ? "HlgTestChart" : "PqStepChart";

        // 0 阶附近相对误差没有意义，改用绝对下限：PQ 为 0.01 nits，HLG 为 0.001。
        float absoluteFloor = isHlgChart ? 0.001f : 0.01f;
        float previous      = -1f;

        for (int i = 0; i < stepCount; i++)
        {
            int     x        = EvenColumnInsideBand(width / stepCount * i);
            Vector3 decoded  = transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, x, 2));
            float   expected = isHlgChart ? SyntheticTestBench.GetHlgStepSceneLinear(i) : SyntheticTestBench.GetPqStepNits(i);

            // R、G、B 三通道各自经逆传输函数还原后与阶梯真值比较，而不是只取 R 通道。
            float actualR   = isHlgChart ? ColorPipelineMath.HlgInverseOetf(decoded.X) : ColorPipelineMath.PqEotf(decoded.X);
            float actualG   = isHlgChart ? ColorPipelineMath.HlgInverseOetf(decoded.Y) : ColorPipelineMath.PqEotf(decoded.Y);
            float actualB   = isHlgChart ? ColorPipelineMath.HlgInverseOetf(decoded.Z) : ColorPipelineMath.PqEotf(decoded.Z);
            float tolerance = MathF.Max(expected * relativeTolerance, absoluteFloor);

            Assert.That(MathF.Abs(actualR - expected), Is.LessThanOrEqualTo(tolerance), $"{chart}/{format}/{range} step {i} R");
            Assert.That(MathF.Abs(actualG - expected), Is.LessThanOrEqualTo(tolerance), $"{chart}/{format}/{range} step {i} G");
            Assert.That(MathF.Abs(actualB - expected), Is.LessThanOrEqualTo(tolerance), $"{chart}/{format}/{range} step {i} B");

            // 三通道都严格高于上一阶的最大值，保证灰阶单调递增。
            Assert.That(MathF.Min(actualR, MathF.Min(actualG, actualB)), Is.GreaterThan(previous), $"{chart}/{format}/{range} step {i}");

            // 灰阶的色度为中性：解码信号的三通道离散（最大值减最小值）不超过一个量化步长。
            Assert.That(ChannelSpread(decoded), Is.LessThanOrEqualTo(1.5f / 1023f), $"{chart}/{format}/{range} step {i} neutral spread");

            previous = MathF.Max(actualR, MathF.Max(actualG, actualB));
        }
    }

    /// <summary>
    ///     <para>
    ///         验证推荐尺寸 1280×720 的 PQ 阶梯图：条带数不能整除宽度时 14 阶与 7 个色块仍全部出现，
    ///         每个条带中心都能解码回参考 PQ 信号（灰阶的 R、G、B 各自断言，三通道离散不超过量化容差），顶区高度为 540 行。
    ///     </para>
    ///     <para>
    ///         Verifies the PQ step chart at the recommended 1280×720 size: all 14 steps and 7 color patches are still present although the
    ///         band counts do not divide the width, the center of every band decodes back to the reference PQ signal (R, G, and B each asserted for gray steps,
    ///         with a channel spread within the quantization tolerance), and the top region spans 540 rows.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_PqStepChartAtRecommendedSizeDecodesEveryStepAndPatch()
    {
        VideoFrameDescriptor                      descriptor = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010);
        (byte[] plane0, byte[] plane1, byte[] plane2) = GenerateHdrChartCompact(descriptor, isHlgChart: false);

        int               width      = descriptor.Width;
        int               stride0    = descriptor.GetPlaneRowBytes(0);
        int               stride1    = descriptor.GetPlaneRowBytes(1);
        int               stride2    = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;
        int               topHeight  = SyntheticTestBench.GetHdrChartTopHeight(descriptor.Height);
        YuvToRgbTransform transform  = ColorPipelineMath.ComputeYuvToRgbMatrix(descriptor.ColorMatrix, descriptor.ColorRange, descriptor.BitDepth);
        float             limit      = 1.5f / 1023f;

        Assert.That((descriptor.Width, descriptor.Height, topHeight), Is.EqualTo((1280, 720, 540)));

        // 顶区：逐列记录每阶覆盖的首末列，确认 14 阶全部出现，并在每阶中心的偶数列解码。
        int[] firstX = new int[SyntheticTestBench.PqStepCount];
        int[] lastX  = new int[SyntheticTestBench.PqStepCount];
        Array.Fill(firstX, -1);
        for (int x = 0; x < width; x++)
        {
            int step = SyntheticTestBench.GetPqStepIndex(x, width);
            if (firstX[step] < 0) firstX[step] = x;
            lastX[step] = x;
        }

        for (int step = 0; step < SyntheticTestBench.PqStepCount; step++)
        {
            Assert.That(firstX[step], Is.GreaterThanOrEqualTo(0), $"step {step} is present");

            int     x      = EvenColumnInsideBand(firstX[step] + (lastX[step] - firstX[step]) / 2);
            Vector3 actual = transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, x, 270));

            AssertNeutralWithin(actual, GetHdrStepSignal(isHlgChart: false, step).X, limit, $"step {step} at column {x}");
        }

        // 底区：同样确认 7 个色块全部出现，并在每块中心的偶数列解码（底区中部 y = 630）。
        Array.Fill(firstX, -1, 0, SyntheticTestBench.HdrColorPatchCount);
        for (int x = 0; x < width; x++)
        {
            int patch = SyntheticTestBench.GetHdrColorPatchIndex(x, width);
            if (firstX[patch] < 0) firstX[patch] = x;
            lastX[patch] = x;
        }

        for (int patch = 0; patch < SyntheticTestBench.HdrColorPatchCount; patch++)
        {
            Assert.That(firstX[patch], Is.GreaterThanOrEqualTo(0), $"patch {patch} is present");

            int     x      = EvenColumnInsideBand(firstX[patch] + (lastX[patch] - firstX[patch]) / 2);
            Vector3 actual = transform.Transform(ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, x, 630));

            AssertVector3Within(actual, GetHdrColorPatchSignal(isHlgChart: false, patch), limit, $"patch {patch} at column {x}");
        }
    }

    /// <summary>
    ///     <para>验证 4 种像素格式在非紧凑行步长下生成 PQ 阶梯图与 HLG 测试图时，不踩踏行尾 <c>0xAA</c> 哨兵且有效区与紧凑输出逐字节一致。</para>
    ///     <para>Verifies generating the PQ step chart and the HLG test chart with padded strides preserves trailing <c>0xAA</c> sentinel bytes and matches compact output byte-for-byte across all 4 formats.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HdrChartsPreserveTrailingPaddingSentinelsAndMatchCompactOutput()
    {
        const byte sentinel = 0xAA;
        const int  pad0     = 17;
        const int  pad1     = 13;
        const int  pad2     = 11;

        PixelFormat[] formats = [PixelFormat.Yuv420P, PixelFormat.Nv12, PixelFormat.Yuv420P10Le, PixelFormat.P010];

        foreach (PixelFormat format in formats)
        {
            VideoFrameDescriptor pq  = SyntheticTestBench.CreatePqStepChartDescriptor(format, 56, 32);
            VideoFrameDescriptor hlg = SyntheticTestBench.CreateHlgTestChartDescriptor(format, 56, 32);

            AssertPaddedMatchesCompact(pq, pad0, pad1, pad2, sentinel, "PqStepChart", SyntheticTestBench.GeneratePqStepChart);
            AssertPaddedMatchesCompact(hlg, pad0, pad1, pad2, sentinel, "HlgTestChart", SyntheticTestBench.GenerateHlgTestChart);
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="SyntheticTestBench.GeneratePqStepChart" /> 与 <see cref="SyntheticTestBench.GenerateHlgTestChart" />
    ///         在 4 种像素格式轮换预热后托管堆分配为 0 字节。
    ///     </para>
    ///     <para>
    ///         Verifies <see cref="SyntheticTestBench.GeneratePqStepChart" /> and <see cref="SyntheticTestBench.GenerateHlgTestChart" />
    ///         allocate zero managed bytes after warm-up across all 4 pixel formats.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HdrChartGeneratorsDoNotAllocateAfterWarmup()
    {
        const int width         = 64;
        const int height        = 36;
        const int warmupRounds  = 200;
        const int measureRounds = 40;

        VideoFrameDescriptor[] pqDescriptors =
        [
            SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.Yuv420P, width, height),
            SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.Nv12, width, height),
            SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.Yuv420P10Le, width, height),
            SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010, width, height),
        ];
        VideoFrameDescriptor[] hlgDescriptors =
        [
            SyntheticTestBench.CreateHlgTestChartDescriptor(PixelFormat.Yuv420P, width, height),
            SyntheticTestBench.CreateHlgTestChartDescriptor(PixelFormat.Nv12, width, height),
            SyntheticTestBench.CreateHlgTestChartDescriptor(PixelFormat.Yuv420P10Le, width, height),
            SyntheticTestBench.CreateHlgTestChartDescriptor(PixelFormat.P010, width, height),
        ];

        // 预分配足以容纳最大 10-bit 平面的复用缓冲区。
        byte[] plane0 = new byte[width * height * 2];
        byte[] plane1 = new byte[width * height];
        byte[] plane2 = new byte[width * height / 2];

        for (int round = 0; round < warmupRounds; round++)
        {
            GenerateHdrChartInto(pqDescriptors, isHlgChart: false, plane0, plane1, plane2);
            GenerateHdrChartInto(hlgDescriptors, isHlgChart: true, plane0, plane1, plane2);
        }

        long beforePq = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < measureRounds; round++) GenerateHdrChartInto(pqDescriptors, isHlgChart: false, plane0, plane1, plane2);
        long pqAllocated = GC.GetAllocatedBytesForCurrentThread() - beforePq;

        long beforeHlg = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < measureRounds; round++) GenerateHdrChartInto(hlgDescriptors, isHlgChart: true, plane0, plane1, plane2);
        long hlgAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeHlg;

        Assert.That(pqAllocated, Is.Zero, "GeneratePqStepChart must not allocate on the managed heap");
        Assert.That(hlgAllocated, Is.Zero, "GenerateHlgTestChart must not allocate on the managed heap");
    }

    /// <summary>
    ///     <para>
    ///         验证 HDR 测试图的全部公开查询在预热后托管堆分配为 0 字节：阶梯真值表与按索引查询、色块查询、
    ///         顶区高度与条带索引查询、推荐描述符工厂。
    ///     </para>
    ///     <para>
    ///         Verifies every public lookup of the HDR test charts allocates zero managed bytes after warm-up: the step truth tables and index-based
    ///         lookups, the color patch lookups, the top-region height and band-index queries, and the recommended descriptor factories.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HdrChartLookupsDoNotAllocateAfterWarmup()
    {
        const int warmupRounds  = 20;
        const int measureRounds = 20;

        // 查询是无副作用的纯函数调用，优化构建可能对循环内的调用重新调度。预热与测量统一经由不内联的
        // SumHdrChartLookups(int) 执行同一份已编译代码，任何首次执行的运行时开销都落在预热区间；
        // 预热结果必须被读取，否则整个预热循环会被当作死代码消除。
        float warmup = 0f;
        for (int round = 0; round < warmupRounds; round++) warmup += SumHdrChartLookups(measureRounds);
        Assert.That(warmup, Is.GreaterThan(0f), "warm-up must actually run");

        long  before    = GC.GetAllocatedBytesForCurrentThread();
        float checksum  = SumHdrChartLookups(measureRounds);
        long  allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // 读取校验和，确保查询结果没有被当作无用代码消除。
        Assert.That(checksum, Is.GreaterThan(0f));
        Assert.That(allocated, Is.Zero, "HDR test-chart lookups must not allocate on the managed heap");
    }

    /// <summary>
    ///     <para>
    ///         验证两个 HDR 测试图生成器拒绝非法帧描述符（奇数宽度）、小于有效行宽的步长、容量不足的平面缓冲区，
    ///         以及 3 平面格式缺失的 V 平面，并接受 2 平面格式的默认 plane2。
    ///     </para>
    ///     <para>
    ///         Verifies both HDR test-chart generators reject an invalid frame descriptor (odd width), a stride smaller than the active row,
    ///         an undersized plane buffer, and a missing V plane for three-plane formats, while accepting the default plane2 of two-plane formats.
    ///     </para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_HdrChartGeneratorsRejectInvalidDescriptorsAndBuffers()
    {
        VideoFrameDescriptor yuv420P10 = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.Yuv420P10Le, 16, 8);
        VideoFrameDescriptor nv12      = SyntheticTestBench.CreateHlgTestChartDescriptor(PixelFormat.Nv12, 16, 8);

        int    stride0 = yuv420P10.GetPlaneRowBytes(0);
        int    stride1 = yuv420P10.GetPlaneRowBytes(1);
        int    stride2 = yuv420P10.GetPlaneRowBytes(2);
        byte[] p0      = new byte[yuv420P10.GetCompactPlaneSize(0)];
        byte[] p1      = new byte[yuv420P10.GetCompactPlaneSize(1)];
        byte[] p2      = new byte[yuv420P10.GetCompactPlaneSize(2)];
        byte[] uv      = new byte[nv12.GetCompactPlaneSize(1)];

        foreach (bool isHlgChart in new[] { false, true })
        {
            string chart = isHlgChart ? "HlgTestChart" : "PqStepChart";

            Assert.That(() => GenerateHdrChart(yuv420P10 with { Width = 15 }, isHlgChart, p0, stride0, p1, stride1, p2, stride2),
                        Throws.TypeOf<ArgumentOutOfRangeException>(), $"{chart} odd width");
            Assert.That(() => GenerateHdrChart(yuv420P10, isHlgChart, p0, stride0 - 1, p1, stride1, p2, stride2),
                        Throws.TypeOf<ArgumentOutOfRangeException>(), $"{chart} undersized stride");
            Assert.That(() => GenerateHdrChart(yuv420P10, isHlgChart, p0.AsSpan(0, p0.Length - 1), stride0, p1, stride1, p2, stride2),
                        Throws.TypeOf<ArgumentException>(), $"{chart} undersized plane0");
            Assert.That(() => GenerateHdrChart(yuv420P10, isHlgChart, p0, stride0, p1, stride1),
                        Throws.TypeOf<ArgumentOutOfRangeException>(), $"{chart} missing plane2");
            Assert.That(() => GenerateHdrChart(nv12, isHlgChart, p0, nv12.GetPlaneRowBytes(0), uv, nv12.GetPlaneRowBytes(1)),
                        Throws.Nothing, $"{chart} two-plane format");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证两个 HDR 测试图生成器拒绝无法让每个阶梯/色块至少占 1 列、底区至少占 1 行的帧尺寸：
    ///         12×8 的 PQ 阶梯图（14 阶分 12 列）与 8×8 的 HLG 测试图（10 阶分 8 列）因宽度不足被拒绝，
    ///         高度为 2 的帧因整帧都是顶区、底区色块没有行可写被拒绝；异常的 ParamName 指出出错的维度，
    ///         消息写明最小尺寸，且被拒绝的帧不写入任何采样。
    ///     </para>
    ///     <para>
    ///         Verifies both HDR test-chart generators reject frame sizes that cannot give every step and color patch at least one column and the bottom
    ///         region at least one row: a 12×8 PQ step chart (14 steps over 12 columns) and an 8×8 HLG test chart (10 steps over 8 columns) are rejected for
    ///         insufficient width, and frames of height 2 are rejected because the whole frame is the top region and no row remains for the bottom patches;
    ///         the exception ParamName names the offending dimension, the message states the minimum size, and no sample is written into the rejected frame.
    ///     </para>
    /// </summary>
    /// <param name="format">
    ///     <para>测试像素格式。</para>
    ///     <para>Pixel format under test.</para>
    /// </param>
    [TestCase(PixelFormat.Yuv420P10Le)]
    [TestCase(PixelFormat.P010)]
    public void SyntheticTestBench_HdrChartGeneratorsRejectFramesTooSmallForEveryBand(PixelFormat format)
    {
        AssertHdrChartSizeRejected(format, isHlgChart: false, width: 12, height: 8, "descriptor.Width", "at least 14 pixels");
        AssertHdrChartSizeRejected(format, isHlgChart: false, width: 14, height: 2, "descriptor.Height", "at least 4 pixels");
        AssertHdrChartSizeRejected(format, isHlgChart: true, width: 8, height: 8, "descriptor.Width", "at least 10 pixels");
        AssertHdrChartSizeRejected(format, isHlgChart: true, width: 10, height: 2, "descriptor.Height", "at least 4 pixels");
    }

    /// <summary>
    ///     <para>在最小尺寸下，生成入口决定阶梯与色块的编码，描述符中的传输标记不改变输出。</para>
    ///     <para>At minimum dimensions the chart entry point determines step and patch encoding regardless of the transfer tag.</para>
    /// </summary>
    [TestCase(false, 14, 195, 723)]
    [TestCase(true, 10, 279, 894)]
    public void HdrChart_UsesRequestedEncodingAtMinimumSize(bool isHlgChart, int width, int secondStep, int whitePatch)
    {
        TransferFunction tag = isHlgChart ? TransferFunction.Pq : TransferFunction.Hlg;
        VideoFrameDescriptor descriptor = new(width, 4, PixelFormat.P010, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, tag, ColorRange.Limited);
        (byte[] luma, _, _) = GenerateHdrChartCompact(descriptor, isHlgChart);
        int stride = descriptor.GetPlaneRowBytes(0);
        Assert.That(ReadRawSample(PixelFormat.P010, luma, stride, 1, 1), Is.EqualTo(secondStep << 6));
        Assert.That(ReadRawSample(PixelFormat.P010, luma, stride, 0, 2), Is.EqualTo(whitePatch << 6));
    }

    /// <summary>
    ///     <para>
    ///         验证最小合法尺寸下每个声明的阶梯/色块都出现，且写入的采样与按公开标准独立推导的参考码值逐像素一致：
    ///         PQ 阶梯图为 14×8（14 阶各占 1 列，7 个色块各占 2 列），HLG 测试图为 10×8（10 阶各占 1 列，7 个彩条按 2,1,2,1,2,1,1 列分配）。
    ///         顶区（6 行）每个像素的 Y 等于该阶参考码值、色度为中性 512；底区（2 行）每个像素的 Y 等于该块参考码值，
    ///         不跨色块的色度采样等于该块的参考色度，跨色块的色度采样等于相邻两块参考色度的平均值。
    ///     </para>
    ///     <para>
    ///         Verifies every declared step and color patch is present at the minimum legal size and that the written samples match reference codes derived
    ///         independently from public standards pixel by pixel: the PQ step chart is 14×8 (each of the 14 steps spans 1 column and each of the 7 patches 2 columns)
    ///         and the HLG test chart is 10×8 (each of the 10 steps spans 1 column; the 7 bars take 2,1,2,1,2,1,1 columns). In the top region (6 rows) every luma
    ///         sample equals the step's reference code with neutral 512 chroma; in the bottom region (2 rows) every luma sample equals the patch's reference code,
    ///         a chroma sample inside one patch equals that patch's reference chroma, and a sample straddling two patches equals the mean of their reference chroma.
    ///     </para>
    /// </summary>
    /// <param name="isHlgChart">
    ///     <para>为 <see langword="true" /> 时测试 HLG 测试图，否则测试 PQ 阶梯图。</para>
    ///     <para>Tests the HLG test chart when <see langword="true" />; otherwise the PQ step chart.</para>
    /// </param>
    /// <param name="format">
    ///     <para>测试像素格式。</para>
    ///     <para>Pixel format under test.</para>
    /// </param>
    [TestCase(false, PixelFormat.Yuv420P10Le)]
    [TestCase(false, PixelFormat.P010)]
    [TestCase(true, PixelFormat.Yuv420P10Le)]
    [TestCase(true, PixelFormat.P010)]
    public void SyntheticTestBench_HdrChartsAtMinimumSizeKeepEveryBandAndMatchReferenceCodes(bool isHlgChart, PixelFormat format)
    {
        // 参考码值独立于 ColorPipelineMath 推导：非线性信号按 SMPTE ST.2084 逆 EOTF 或 ITU-R BT.2100 HLG OETF 得到 R'G'B'，
        // 再按 ITU-R BT.2020 非恒定亮度 Y'CbCr（Kr = 0.2627、Kb = 0.0593）与 10-bit 窄范围量化：
        // Y = round(64 + 876·Y')，Cb = round(512 + 896·(B' − Y') / 1.8814)，Cr = round(512 + 896·(R' − Y') / 1.4746)。
        // 灰阶 R' = G' = B' = E'，故 Y = round(64 + 876·E')、Cb = Cr = 512；例：100 nits → E' = 0.508078 → Y = 509。
        // 各阶梯的亮度码值（nits 从左到右为 0, 1, 5, 10, 25, 50, 100, 203, 400, 600, 1000, 2000, 4000, 10000；
        // HLG 场景线性光为 0, 0.02, 0.05, 0.1, 0.2, 0.35, 0.5, 0.7, 0.85, 1.0）。
        ushort[] pqStepLumaCodes  = [64, 195, 281, 327, 394, 450, 509, 573, 636, 674, 723, 789, 855, 940];
        ushort[] hlgStepLumaCodes = [64, 279, 403, 541, 672, 768, 828, 882, 914, 940];

        // 底区色块/彩条 (Y, Cb, Cr)，从左到右为白、黄、青、绿、品红、红、蓝；PQ 各激活通道为 1000 nits，HLG 各激活通道为场景线性光 0.75。
        (ushort Y, ushort Cb, ushort Cr)[] pqPatches =
        [
            (723, 512, 512), (684, 175, 539), (550, 606, 175), (511, 269, 202), (276, 755, 822), (237, 418, 849), (103, 849, 485),
        ];
        (ushort Y, ushort Cb, ushort Cr)[] hlgBars =
        [
            (894, 512, 512), (844, 88, 546), (676, 630, 88), (627, 206, 122), (331, 818, 902), (282, 394, 936), (113, 936, 478),
        ];

        // 列到条带的归属按等宽竖条 floor(x·条带数/宽度) 手工推出：列 → 顶区阶梯索引、列 → 底区色块索引。
        int[] stepOfColumn  = isHlgChart ? [0, 1, 2, 3, 4, 5, 6, 7, 8, 9] : [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];
        int[] patchOfColumn = isHlgChart ? [0, 0, 1, 2, 2, 3, 4, 4, 5, 6] : [0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6];

        const int    height          = 8;
        int          width           = stepOfColumn.Length;
        string       chart           = isHlgChart ? "HlgTestChart" : "PqStepChart";
        ushort[]     stepLumaCodes   = isHlgChart ? hlgStepLumaCodes : pqStepLumaCodes;
        const int    topHeight       = 6; // 8 行的 75% 向下取偶
        (ushort Y, ushort Cb, ushort Cr)[] patches = isHlgChart ? hlgBars : pqPatches;

        VideoFrameDescriptor descriptor = isHlgChart
            ? SyntheticTestBench.CreateHlgTestChartDescriptor(format, width, height)
            : SyntheticTestBench.CreatePqStepChartDescriptor(format, width, height);
        (byte[] plane0, byte[] plane1, byte[] plane2) = GenerateHdrChartCompact(descriptor, isHlgChart);

        int stride0 = descriptor.GetPlaneRowBytes(0);
        int stride1 = descriptor.GetPlaneRowBytes(1);
        int stride2 = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        bool[] stepSeen  = new bool[stepLumaCodes.Length];
        bool[] patchSeen = new bool[patches.Length];

        // 全帧亮度：顶区 6 行每个像素的 Y 等于该阶梯的参考码值，底区 2 行每个像素的 Y 等于该色块的参考码值；每个阶梯与色块都至少出现一次。
        for (int y = 0; y < height; y++)
        {
            bool isTop = y < topHeight;

            for (int x = 0; x < width; x++)
            {
                int    index    = isTop ? stepOfColumn[x] : patchOfColumn[x];
                ushort expected = isTop ? stepLumaCodes[index] : patches[index].Y;

                if (isTop) stepSeen[index] = true;
                else patchSeen[index] = true;

                Assert.That(ReadLumaCodeAndValidateStorage(descriptor, plane0, stride0, x, y), Is.EqualTo(expected), $"{chart}/{format} luma at ({x},{y})");
            }
        }

        Assert.That(stepSeen, Has.All.True, $"{chart}: every step is present");
        Assert.That(patchSeen, Has.All.True, $"{chart}: every color patch is present");

        // 色度：每个色度采样覆盖水平相邻的两列。两列同处顶区（灰阶色度恒为中性）或同属一个色块时等于参考色度；
        // 跨越两个色块时等于相邻两块参考色度的平均值（误差不超过半个码值）。
        (ushort Cb, ushort Cr) expectedChroma(int column, bool isTop) =>
            isTop ? ((ushort)512, (ushort)512) : (patches[patchOfColumn[column]].Cb, patches[patchOfColumn[column]].Cr);

        for (int cy = 0; cy < height / 2; cy++)
        {
            bool isTop = cy < topHeight / 2;

            for (int cx = 0; cx < width / 2; cx++)
            {
                (ushort cb, ushort cr)       = ReadChromaCodesAndValidateStorage(descriptor, plane1, stride1, plane2, stride2, cx, cy);
                (ushort Cb, ushort Cr) left  = expectedChroma(cx * 2, isTop);
                (ushort Cb, ushort Cr) right = expectedChroma(cx * 2 + 1, isTop);

                if (left.Cb == right.Cb && left.Cr == right.Cr)
                {
                    Assert.That(cb, Is.EqualTo(left.Cb), $"{chart}/{format} Cb at ({cx},{cy})");
                    Assert.That(cr, Is.EqualTo(left.Cr), $"{chart}/{format} Cr at ({cx},{cy})");
                }
                else
                {
                    Assert.That(cb, Is.EqualTo((left.Cb + right.Cb) / 2f).Within(0.5f), $"{chart}/{format} Cb at ({cx},{cy}) straddles two patches");
                    Assert.That(cr, Is.EqualTo((left.Cr + right.Cr) / 2f).Within(0.5f), $"{chart}/{format} Cr at ({cx},{cy}) straddles two patches");
                }
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 PQ 阶梯图推荐描述符的光照级别元数据与按布局独立推导的值一致：
    ///         母版峰值为 10000 nits、最小亮度为 0，MaxCLL 等于峰值阶梯 10000 nits，
    ///         MaxFALL 等于帧内各像素线性亮度 max(R,G,B) 的平均值，对默认尺寸与两个非默认尺寸都成立。
    ///     </para>
    ///     <para>
    ///         Verifies the light-level metadata of the recommended PQ step chart descriptor matches values derived independently from the layout:
    ///         a 10000-nit mastering peak with a 0-nit minimum, a MaxCLL equal to the 10000-nit peak step,
    ///         and a MaxFALL equal to the frame average of the per-pixel linear max(R,G,B), at the default size and at two non-default sizes.
    ///     </para>
    /// </summary>
    /// <param name="width">
    ///     <para>帧宽度（像素）。</para>
    ///     <para>Frame width in pixels.</para>
    /// </param>
    /// <param name="height">
    ///     <para>帧高度（像素）。</para>
    ///     <para>Frame height in pixels.</para>
    /// </param>
    /// <param name="expectedMaxFall">
    ///     <para>按布局手算的 MaxFALL（nits）。</para>
    ///     <para>The hand-derived MaxFALL in nits.</para>
    /// </param>
    [TestCase(1280, 720, 1232.4337890625f)]
    [TestCase(100, 100, 1214.3114f)]
    [TestCase(14, 8, 1235.3928571428571f)]
    public void SyntheticTestBench_PqStepChartDescriptorLightLevelsMatchLayoutDerivedValues(int width, int height, float expectedMaxFall)
    {
        // MaxFALL 为帧内各像素线性亮度 max(R,G,B) 的平均值（图案静止，各帧相同）。阶梯亮度依次为
        // 0, 1, 5, 10, 25, 50, 100, 203, 400, 600, 1000, 2000, 4000, 10000 nits，底区 7 个色块的 max(R,G,B) 均为 1000 nits。
        // 1280×720：顶区 540 行、底区 180 行，14 阶宽度依次为 92, 91, 92, 91, 92, 91, 91, 92, 91, 92, 91, 92, 91, 91 列，
        //           顶区每行求和 = 1676687 nits·列；MaxFALL = (1676687×540 + 1280×1000×180) / (1280×720) = 1135810980 / 921600 = 1232.4337890625。
        // 100×100：顶区 74 行、底区 26 行，阶梯宽度依次为 8, 7, 7, 7, 7, 7, 7, 8, 7, 7, 7, 7, 7, 7 列，顶区每行求和 = 128961；
        //          MaxFALL = (128961×74 + 100×1000×26) / 10000 = 1214.3114。
        // 14×8：顶区 6 行、底区 2 行，每阶 1 列，顶区每行求和 = 18394；MaxFALL = (18394×6 + 14×1000×2) / 112 = 1235.392857…。
        VideoFrameDescriptor pq = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010, width, height);

        Assert.That(pq.HdrMetadata.MasteringDisplayMaxLuminance, Is.EqualTo(10000f));
        Assert.That(pq.HdrMetadata.MasteringDisplayMinLuminance, Is.Zero);
        Assert.That(pq.HdrMetadata.MaxContentLightLevel, Is.EqualTo(10000f));
        Assert.That(pq.HdrMetadata.MaxFrameAverageLightLevel, Is.EqualTo(expectedMaxFall).Within(0.001f));
        Assert.That(pq.HdrMetadata.MaxFrameAverageLightLevel, Is.LessThanOrEqualTo(pq.HdrMetadata.MaxContentLightLevel));
    }

    /// <summary>
    ///     <para>验证暗场渐变图的 9 个公开常量与 <see cref="SyntheticTestBench.DarkTextElement" /> 的 4 个枚举值等于设计文档规定的数值。</para>
    ///     <para>Verifies the 9 public constants of the dark gradient chart and the 4 values of <see cref="SyntheticTestBench.DarkTextElement" /> equal the numbers specified by the design document.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkChartConstantsMatchDocumentedValues()
    {
        Assert.That(SyntheticTestBench.DarkGradientMaxValue, Is.EqualTo(32f / 255f));
        Assert.That(SyntheticTestBench.DarkGradientHdrMaxValue, Is.EqualTo(0.25f));
        Assert.That(SyntheticTestBench.DarkBandedStepCount, Is.EqualTo(64));
        Assert.That(SyntheticTestBench.DarkBandedStepHeight, Is.EqualTo(2f / 255f));
        Assert.That(SyntheticTestBench.DarkTextBackgroundValue, Is.EqualTo(12f / 255f));
        Assert.That(SyntheticTestBench.DarkTextMidContrastValue, Is.EqualTo(48f / 255f));
        Assert.That(SyntheticTestBench.DarkTextHighContrastValue, Is.EqualTo(220f / 255f));
        Assert.That(SyntheticTestBench.DarkGradientChartMinWidth, Is.EqualTo(64));
        Assert.That(SyntheticTestBench.DarkGradientChartMinHeight, Is.EqualTo(320));

        Assert.That((int)SyntheticTestBench.DarkTextElement.HighContrast1Px, Is.Zero);
        Assert.That((int)SyntheticTestBench.DarkTextElement.Grid, Is.EqualTo(1));
        Assert.That((int)SyntheticTestBench.DarkTextElement.MidContrast1Px, Is.EqualTo(2));
        Assert.That((int)SyntheticTestBench.DarkTextElement.HighContrast2Px, Is.EqualTo(3));
    }

    /// <summary>
    ///     <para>验证暗场渐变图顶区与中区的行数：结果为偶数、不超过高度的 40% / 35%、不小于该比例减去 2 像素，并与独立整数算式（按 2/5 与 7/20 缩放后向下取整再向下取偶）逐个相等；底区至少 80 行，720 高时顶区 288 行、中区 252 行。</para>
    ///     <para>Verifies the row counts of the top and middle regions of the dark gradient chart: they are even, do not exceed 40% / 35% of the height, are not below that ratio minus 2 pixels, and equal an independent integer formula (scale by 2/5 and 7/20, truncate, then round down to even); the bottom region holds at least 80 rows, and at height 720 the top spans 288 rows and the middle 252.</para>
    /// </summary>
    /// <param name="height">
    ///     <para>待测的正偶数帧高度。</para>
    ///     <para>Positive even frame height under test.</para>
    /// </param>
    [TestCase(320)]
    [TestCase(322)]
    [TestCase(400)]
    [TestCase(542)]
    [TestCase(720)]
    [TestCase(1080)]
    [TestCase(2160)]
    public void SyntheticTestBench_DarkChartRegionHeightsAreEvenAndFollowTheDocumentedRatios(int height)
    {
        int top    = SyntheticTestBench.GetDarkGradientTopHeight(height);
        int banded = SyntheticTestBench.GetDarkBandedHeight(height);

        // 独立参考：按 2/5 与 7/20 缩放后向下取整，再向下取偶；与实现的 40/100、35/100 写法互为独立算式。
        int expectedTop    = height * 2 / 5 / 2 * 2;
        int expectedBanded = height * 7 / 20 / 2 * 2;

        // 比例上下界用整数先乘后除，避免 0.35 × 720 = 251.9999… 一类的 double 舍入把恰好等于 35% 的结果判成越界。
        double topRatioLimit    = height * 40 / 100.0;
        double bandedRatioLimit = height * 35 / 100.0;

        Assert.That(top, Is.EqualTo(expectedTop), $"top region height at H = {height}");
        Assert.That(banded, Is.EqualTo(expectedBanded), $"middle region height at H = {height}");
        Assert.That(top & 1, Is.Zero, $"top region height at H = {height} must be even, got {top}");
        Assert.That(banded & 1, Is.Zero, $"middle region height at H = {height} must be even, got {banded}");
        Assert.That(top, Is.LessThanOrEqualTo(topRatioLimit), $"top region height at H = {height} must not exceed 40%, got {top}");
        Assert.That(top, Is.GreaterThanOrEqualTo(topRatioLimit - 2), $"top region ratio at H = {height} must be at least 0.4 − 2/H, got {top}");
        Assert.That(banded, Is.LessThanOrEqualTo(bandedRatioLimit), $"middle region height at H = {height} must not exceed 35%, got {banded}");
        Assert.That(banded, Is.GreaterThanOrEqualTo(bandedRatioLimit - 2), $"middle region ratio at H = {height} must be at least 0.35 − 2/H, got {banded}");
        Assert.That(height - top - banded, Is.GreaterThanOrEqualTo(80), $"bottom region rows at H = {height}");

        if (height != 720) return;
        Assert.That((top, banded), Is.EqualTo((288, 252)), "region heights at the recommended 720");
    }

    /// <summary>
    ///     <para>验证暗场渐变图的分区行数查询拒绝非正或奇数的帧高度。</para>
    ///     <para>Verifies the region-row queries of the dark gradient chart reject non-positive or odd frame heights.</para>
    /// </summary>
    /// <param name="height">
    ///     <para>待测的非法帧高度。</para>
    ///     <para>Invalid frame height under test.</para>
    /// </param>
    [TestCase(0)]
    [TestCase(-2)]
    [TestCase(1)]
    [TestCase(319)]
    [TestCase(721)]
    public void SyntheticTestBench_DarkChartRegionHeightsRejectNonPositiveOrOddHeights(int height)
    {
        Assert.That(() => SyntheticTestBench.GetDarkGradientTopHeight(height), Throws.TypeOf<ArgumentOutOfRangeException>(), $"GetDarkGradientTopHeight({height})");
        Assert.That(() => SyntheticTestBench.GetDarkBandedHeight(height), Throws.TypeOf<ArgumentOutOfRangeException>(), $"GetDarkBandedHeight({height})");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GetDarkBandedBarIndex(int, int)" /> 在宽 1280 下把画幅分成 64 条各恰 20 列的竖条：每个竖条索引恰覆盖 20 列，条边界列 20k − 1 属于第 k − 1 条、列 20k 属于第 k 条。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GetDarkBandedBarIndex(int, int)" /> splits width 1280 into 64 bars of exactly 20 columns: every bar index owns exactly 20 columns, and at a bar boundary column 20k − 1 belongs to bar k − 1 while column 20k belongs to bar k.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkBandedBarIndexSplitsTheRecommendedWidthIntoTwentyPixelBars()
    {
        const int width = 1280;

        int[] counts            = new int[SyntheticTestBench.DarkBandedStepCount];
        int   unexpectedColumns = 0;
        int   firstUnexpected   = -1;
        for (int x = 0; x < width; x++)
        {
            int bar = SyntheticTestBench.GetDarkBandedBarIndex(x, width);
            counts[bar]++;

            // 独立推导：宽 1280 时第 k 条占列 [20k, 20k + 20)，即条索引等于 x / 20。
            if (bar == x / 20) continue;
            if (firstUnexpected < 0) firstUnexpected = x;
            unexpectedColumns++;
        }

        Assert.That(unexpectedColumns, Is.Zero, $"columns whose bar index differs from x / 20: {unexpectedColumns}, first at x = {firstUnexpected}");
        Assert.That(counts, Is.All.EqualTo(20), "each of the 64 bars must span exactly 20 columns at width 1280");

        int boundaryErrors = 0;
        for (int bar = 1; bar < SyntheticTestBench.DarkBandedStepCount; bar++)
        {
            if (SyntheticTestBench.GetDarkBandedBarIndex(bar * 20 - 1, width) != bar - 1) boundaryErrors++;
            if (SyntheticTestBench.GetDarkBandedBarIndex(bar * 20, width) != bar) boundaryErrors++;
        }

        Assert.That(boundaryErrors, Is.Zero, $"bar boundary columns assigned to the wrong bar: {boundaryErrors}");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GetDarkBandedBarIndex(int, int)" /> 在条数不能整除宽度的 66 宽下仍让索引 0..63 全部出现，且逐列单调不减、每次最多前进 1。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GetDarkBandedBarIndex(int, int)" /> still covers every index 0..63 at width 66, where the bar count does not divide the width, advancing monotonically by at most one index per column.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkBandedBarIndexCoversEveryBarWhenWidthIsNotAMultipleOfSixtyFour()
    {
        const int width = 66;

        bool[] seen          = new bool[SyntheticTestBench.DarkBandedStepCount];
        int    outOfRange    = 0;
        int    nonMonotonic  = 0;
        int    previous      = 0;
        for (int x = 0; x < width; x++)
        {
            int bar = SyntheticTestBench.GetDarkBandedBarIndex(x, width);
            if ((uint)bar >= (uint)seen.Length)
            {
                outOfRange++;
                continue;
            }

            seen[bar] = true;
            if (x > 0 && (bar < previous || bar > previous + 1)) nonMonotonic++;
            previous = bar;
        }

        Assert.That(outOfRange, Is.Zero, $"bar indices outside 0..63 at width 66: {outOfRange}");
        Assert.That(seen, Is.All.True, "at width 66 every bar index 0..63 must own at least one column");
        Assert.That(nonMonotonic, Is.Zero, $"columns where the bar index goes backwards or jumps by more than 1: {nonMonotonic}");
    }

    /// <summary>
    ///     <para>验证暗场渐变图的三个按列查询（条索引、顶区真值、理想斜坡）对越界的列索引或非正的宽度抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Verifies the three per-column queries of the dark gradient chart (bar index, top-region truth, ideal ramp) throw an <see cref="ArgumentOutOfRangeException" /> for an out-of-range column or a non-positive width.</para>
    /// </summary>
    /// <param name="x">
    ///     <para>待测的列索引。</para>
    ///     <para>Column index under test.</para>
    /// </param>
    /// <param name="width">
    ///     <para>待测的图案宽度。</para>
    ///     <para>Pattern width under test.</para>
    /// </param>
    [TestCase(-1, 1280)]
    [TestCase(1280, 1280)]
    [TestCase(64, 64)]
    [TestCase(0, 0)]
    [TestCase(0, -1280)]
    public void SyntheticTestBench_DarkChartColumnQueriesRejectOutOfRangeColumnsAndWidths(int x, int width)
    {
        Assert.That(() => SyntheticTestBench.GetDarkBandedBarIndex(x, width), Throws.TypeOf<ArgumentOutOfRangeException>(), $"GetDarkBandedBarIndex({x}, {width})");
        Assert.That(() => SyntheticTestBench.GetDarkGradientTopValue(x, width, TransferFunction.Srgb), Throws.TypeOf<ArgumentOutOfRangeException>(), $"GetDarkGradientTopValue({x}, {width})");
        Assert.That(() => SyntheticTestBench.GetDarkBandedIdealValue(x, width, TransferFunction.Srgb), Throws.TypeOf<ArgumentOutOfRangeException>(), $"GetDarkBandedIdealValue({x}, {width})");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GetDarkGradientTopValue(int, int, TransferFunction)" /> 是从最左列 0 线性递增到最右列峰值的斜坡：最左列恰为 0，最右列等于峰值，逐列与 <c>peak × x / (W − 1)</c> 一致且单调不减，奇数宽度的正中列为半幅。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GetDarkGradientTopValue(int, int, TransferFunction)" /> is a linear ramp from exactly 0 at the leftmost column to the peak at the rightmost column: every column matches <c>peak × x / (W − 1)</c>, the ramp never decreases, and the middle column of an odd width is half the peak.</para>
    /// </summary>
    /// <param name="transfer">
    ///     <para>选择 SDR 或 PQ 数值模式的传输函数。</para>
    ///     <para>Transfer function selecting the SDR or PQ numeric mode.</para>
    /// </param>
    /// <param name="peak">
    ///     <para>最右列应有的峰值。</para>
    ///     <para>Peak value expected at the rightmost column.</para>
    /// </param>
    [TestCase(TransferFunction.Srgb, 32f / 255f)]
    [TestCase(TransferFunction.Bt1886, 32f / 255f)]
    [TestCase(TransferFunction.Pq, 0.25f)]
    public void SyntheticTestBench_DarkGradientTopValueIsALinearRampFromZeroToThePeak(TransferFunction transfer, float peak)
    {
        const int width = 1280;

        double maxDeviation = 0.0;
        int    drops       = 0;
        float  previous    = float.NegativeInfinity;
        for (int x = 0; x < width; x++)
        {
            float value = SyntheticTestBench.GetDarkGradientTopValue(x, width, transfer);
            if (value < previous) drops++;
            previous = value;

            // 独立参考（double）：peak × x / (W − 1)。
            maxDeviation = Math.Max(maxDeviation, Math.Abs(value - peak * (double)x / (width - 1)));
        }

        Assert.That(SyntheticTestBench.GetDarkGradientTopValue(0, width, transfer), Is.Zero, $"{transfer}: leftmost column must be exactly 0");
        Assert.That(SyntheticTestBench.GetDarkGradientTopValue(width - 1, width, transfer), Is.EqualTo(peak).Within(DarkTruthTolerance), $"{transfer}: rightmost column must reach the peak {peak:R}");
        Assert.That(maxDeviation, Is.LessThanOrEqualTo(DarkTruthTolerance), $"{transfer}: largest deviation from peak·x/(W − 1) = {maxDeviation:G6}");
        Assert.That(drops, Is.Zero, $"{transfer}: columns where the ramp decreases = {drops}");

        // 线性：奇数宽度 129 的正中列恰为半幅；宽 1280 时跨中点的两列之和为峰值。
        Assert.That(SyntheticTestBench.GetDarkGradientTopValue(64, 129, transfer), Is.EqualTo(peak / 2f).Within(DarkTruthTolerance), $"{transfer}: the middle column of width 129 must be half the peak");
        Assert.That(SyntheticTestBench.GetDarkGradientTopValue(639, width, transfer) + SyntheticTestBench.GetDarkGradientTopValue(640, width, transfer),
                    Is.EqualTo(peak).Within(2 * DarkTruthTolerance), $"{transfer}: columns 639 and 640 must sum to the peak");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GetDarkBandedStepValue(int, TransferFunction)" /> 是关于中线对称的三角阶梯：最外侧两条（0 与 63）为 0，中间两条（31 与 32）为 31 倍步进，<c>step(bar)</c> 与 <c>step(63 − bar)</c> 逐位相等，逐条等于 <c>step × min(bar, 63 − bar)</c>；PQ 模式的步进为 <c>1/128</c>。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GetDarkBandedStepValue(int, TransferFunction)" /> is a symmetric triangular staircase: the outermost bars (0 and 63) are 0, the middle pair (31 and 32) is 31 steps, <c>step(bar)</c> equals <c>step(63 − bar)</c> bit for bit, and every bar equals <c>step × min(bar, 63 − bar)</c>; the PQ step is <c>1/128</c>.</para>
    /// </summary>
    /// <param name="transfer">
    ///     <para>选择 SDR 或 PQ 数值模式的传输函数。</para>
    ///     <para>Transfer function selecting the SDR or PQ numeric mode.</para>
    /// </param>
    /// <param name="step">
    ///     <para>该模式的相邻竖条阶跃。</para>
    ///     <para>Step between neighboring bars in that mode.</para>
    /// </param>
    [TestCase(TransferFunction.Srgb, 2f / 255f)]
    [TestCase(TransferFunction.Bt1886, 2f / 255f)]
    [TestCase(TransferFunction.Pq, 1f / 128f)]
    public void SyntheticTestBench_DarkBandedStepValueIsASymmetricTriangleWithUnitStep(TransferFunction transfer, float step)
    {
        int   asymmetricPairs  = 0;
        float maxDeviation     = 0f;
        for (int bar = 0; bar < SyntheticTestBench.DarkBandedStepCount; bar++)
        {
            float value = SyntheticTestBench.GetDarkBandedStepValue(bar, transfer);

            // 对称性要求逐位相等：两条的 min(bar, 63 − bar) 相同，实现不应引入舍入差。
            if (BitConverter.SingleToInt32Bits(value) != BitConverter.SingleToInt32Bits(SyntheticTestBench.GetDarkBandedStepValue(63 - bar, transfer))) asymmetricPairs++;

            // 独立参考（float 之外的 double 比较）：step × min(bar, 63 − bar)。
            maxDeviation = MathF.Max(maxDeviation, MathF.Abs(value - step * Math.Min(bar, 63 - bar)));
        }

        Assert.That(asymmetricPairs, Is.Zero, $"{transfer}: bar pairs whose values differ from their mirror image = {asymmetricPairs}");
        Assert.That(maxDeviation, Is.LessThanOrEqualTo(DarkTruthTolerance), $"{transfer}: largest deviation from step·min(bar, 63 − bar) = {maxDeviation:G6}");
        Assert.That(SyntheticTestBench.GetDarkBandedStepValue(0, transfer), Is.Zero, $"{transfer}: bar 0 must be 0");
        Assert.That(SyntheticTestBench.GetDarkBandedStepValue(63, transfer), Is.Zero, $"{transfer}: bar 63 must be 0");
        Assert.That(SyntheticTestBench.GetDarkBandedStepValue(31, transfer), Is.EqualTo(31f * step).Within(DarkTruthTolerance), $"{transfer}: bar 31 must be 31 steps");
        Assert.That(SyntheticTestBench.GetDarkBandedStepValue(32, transfer), Is.EqualTo(31f * step).Within(DarkTruthTolerance), $"{transfer}: bar 32 must be 31 steps");
        Assert.That(SyntheticTestBench.GetDarkBandedStepValue(1, transfer), Is.EqualTo(step), $"{transfer}: bar 1 must be exactly one step");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GetDarkBandedIdealValue(int, int, TransferFunction)" /> 是与竖条中心对齐的三角斜坡：宽 1280 时 <c>x ∈ {10, 30, 630, 640, 0, 1279}</c> 依次为 <c>{0, step, 31·step, 31.5·step, 0, 0}</c>，对 <c>x ∈ [1, W − 1]</c> 的全部整数满足 <c>ideal(x) == ideal(W − x)</c>（逐位相等），且每条中心列 <c>20·bar + 10</c>（<c>bar ∈ [0, 32]</c>）处等于该条的值。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GetDarkBandedIdealValue(int, int, TransferFunction)" /> is the bar-center-aligned triangular ramp: at width 1280, <c>x ∈ {10, 30, 630, 640, 0, 1279}</c> give <c>{0, step, 31·step, 31.5·step, 0, 0}</c>, <c>ideal(x) == ideal(W − x)</c> holds bit for bit for every integer <c>x ∈ [1, W − 1]</c>, and every bar center column <c>20·bar + 10</c> (<c>bar ∈ [0, 32]</c>) equals that bar's value.</para>
    /// </summary>
    /// <param name="transfer">
    ///     <para>选择 SDR 或 PQ 数值模式的传输函数。</para>
    ///     <para>Transfer function selecting the SDR or PQ numeric mode.</para>
    /// </param>
    [TestCase(TransferFunction.Srgb)]
    [TestCase(TransferFunction.Bt1886)]
    [TestCase(TransferFunction.Pq)]
    public void SyntheticTestBench_DarkBandedIdealValueIsCenterAlignedWithTheBars(TransferFunction transfer)
    {
        const int width = 1280;
        float step = transfer == TransferFunction.Pq ? 1f / 128f : SyntheticTestBench.DarkBandedStepHeight;

        int[]   probeColumns = [10, 30, 630, 640, 0, 1279];
        float[] probeValues  = [0f, step, 31f * step, 31.5f * step, 0f, 0f];
        for (int probe = 0; probe < probeColumns.Length; probe++)
            Assert.That(SyntheticTestBench.GetDarkBandedIdealValue(probeColumns[probe], width, transfer), Is.EqualTo(probeValues[probe]).Within(DarkTruthTolerance),
                        $"{transfer}: ideal value at x = {probeColumns[probe]}");

        int symmetryMismatches = 0;
        int firstAsymmetricX   = -1;
        for (int x = 1; x < width; x++)
        {
            float left  = SyntheticTestBench.GetDarkBandedIdealValue(x, width, transfer);
            float right = SyntheticTestBench.GetDarkBandedIdealValue(width - x, width, transfer);
            if (BitConverter.SingleToInt32Bits(left) == BitConverter.SingleToInt32Bits(right)) continue;
            if (firstAsymmetricX < 0) firstAsymmetricX = x;
            symmetryMismatches++;
        }

        Assert.That(symmetryMismatches, Is.Zero, $"{transfer}: columns where ideal(x) differs from ideal(W − x) = {symmetryMismatches}, first at x = {firstAsymmetricX}");

        // 每条竖条的中心列处，理想斜坡恰等于该条的值（容差 1e-6）。
        float maxCenterDeviation = 0f;
        int   worstBar           = 0;
        for (int bar = 0; bar <= 32; bar++)
        {
            float deviation = MathF.Abs(SyntheticTestBench.GetDarkBandedIdealValue(bar * 20 + 10, width, transfer) - SyntheticTestBench.GetDarkBandedStepValue(bar, transfer));
            if (deviation > maxCenterDeviation) worstBar = bar;
            maxCenterDeviation = MathF.Max(maxCenterDeviation, deviation);
        }

        Assert.That(maxCenterDeviation, Is.LessThanOrEqualTo(DarkCenterTolerance), $"{transfer}: largest |ideal(bar center) − bar value| = {maxCenterDeviation:G6} at bar {worstBar}");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat, TransferFunction, int, int)" /> 的色彩配置：SDR（sRGB / BT.1886）对应 BT.709 矩阵与色域、Limited 范围且不带 HDR 元数据，PQ 对应 BT.2020 矩阵与色域、PQ 传输函数、Limited 范围并携带 <c>HdrMetadata(10000, 0, 10000, 400)</c>；像素格式与宽高原样透传，描述符通过校验。</para>
    ///     <para>Verifies the color setup of <see cref="SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat, TransferFunction, int, int)" />: SDR (sRGB / BT.1886) selects the BT.709 matrix and primaries with limited range and no HDR metadata, while PQ selects the BT.2020 matrix and primaries, the PQ transfer function, limited range, and <c>HdrMetadata(10000, 0, 10000, 400)</c>; the pixel format and dimensions pass through unchanged and the descriptor validates.</para>
    /// </summary>
    /// <param name="transfer">
    ///     <para>测试传输函数。</para>
    ///     <para>Transfer function under test.</para>
    /// </param>
    /// <param name="matrix">
    ///     <para>预期的色彩矩阵。</para>
    ///     <para>Expected color matrix.</para>
    /// </param>
    /// <param name="primaries">
    ///     <para>预期的色域。</para>
    ///     <para>Expected color primaries.</para>
    /// </param>
    /// <param name="carriesHdr">
    ///     <para>预期是否携带 HDR 元数据。</para>
    ///     <para>Whether HDR metadata is expected.</para>
    /// </param>
    [TestCase(TransferFunction.Srgb, ColorMatrix.Bt709, ColorPrimaries.Bt709, false)]
    [TestCase(TransferFunction.Bt1886, ColorMatrix.Bt709, ColorPrimaries.Bt709, false)]
    [TestCase(TransferFunction.Pq, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, true)]
    public void SyntheticTestBench_CreateDarkGradientChartDescriptorMatchesTheDocumentedColorSetup(
        TransferFunction transfer, ColorMatrix matrix, ColorPrimaries primaries, bool carriesHdr)
    {
        VideoFrameDescriptor descriptor = SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.Yuv420P10Le, transfer, 1920, 1080);

        Assert.That(descriptor.Width, Is.EqualTo(1920));
        Assert.That(descriptor.Height, Is.EqualTo(1080));
        Assert.That(descriptor.PixelFormat, Is.EqualTo(PixelFormat.Yuv420P10Le));
        Assert.That(descriptor.TransferFunction, Is.EqualTo(transfer));
        Assert.That(descriptor.ColorMatrix, Is.EqualTo(matrix));
        Assert.That(descriptor.ColorPrimaries, Is.EqualTo(primaries));
        Assert.That(descriptor.ColorRange, Is.EqualTo(ColorRange.Limited));

        if (carriesHdr)
        {
            Assert.That(descriptor.HdrMetadata, Is.EqualTo(new HdrMetadata(10000f, 0f, 10000f, 400f)), $"{transfer}: HDR metadata");
        }
        else
        {
            Assert.That(descriptor.HdrMetadata, Is.EqualTo(HdrMetadata.None), $"{transfer}: SDR descriptors carry no HDR metadata");
            Assert.That(descriptor.HdrMetadata.MasteringDisplayMaxLuminance
                        + descriptor.HdrMetadata.MasteringDisplayMinLuminance
                        + descriptor.HdrMetadata.MaxContentLightLevel
                        + descriptor.HdrMetadata.MaxFrameAverageLightLevel, Is.Zero, $"{transfer}: every HDR metadata field is 0");
        }

        Assert.That(() => descriptor.Validate(), Throws.Nothing, $"{transfer}: descriptor validation");

        // 默认参数为 1280×720 的 SDR（sRGB）配置。
        VideoFrameDescriptor defaults = SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.Yuv420P);
        Assert.That((defaults.Width, defaults.Height, defaults.TransferFunction), Is.EqualTo((1280, 720, TransferFunction.Srgb)), "default arguments");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat, TransferFunction, int, int)" /> 拒绝 HLG 传输函数。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat, TransferFunction, int, int)" /> rejects the HLG transfer function.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_CreateDarkGradientChartDescriptorRejectsHlg()
    {
        Assert.That(() => SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.P010, TransferFunction.Hlg), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    ///     <para>验证 5×7 点阵字模：26 个大写字母、10 个数字与 <c>.</c>、<c>-</c>、<c>+</c> 共 39 个字形互不相同、每个至少有 1 个笔画像素且不含 2×2 全亮块（笔画均为 1 px）；空格与表外字符（小写字母、<c>?</c>）在全部 35 个字形坐标上返回 <see langword="false" />。</para>
    ///     <para>Verifies the 5x7 dot-matrix font: the 39 glyphs made of 26 uppercase letters, 10 digits, and <c>.</c>, <c>-</c>, <c>+</c> are pairwise distinct, each has at least one stroke pixel and no solid 2x2 block (1 px strokes only); the space and characters outside the font (lowercase letters, <c>?</c>) return <see langword="false" /> at all 35 glyph coordinates.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkTextGlyphsAreDistinctOnePixelStrokes()
    {
        const string glyphs = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.+-";

        Dictionary<ulong, char> patterns = [];
        foreach (char character in glyphs)
        {
            ulong bits    = 0;
            int   onCount = 0;
            for (int glyphY = 0; glyphY < DarkGlyphHeight; glyphY++)
            {
                for (int glyphX = 0; glyphX < DarkGlyphWidth; glyphX++)
                {
                    if (!SyntheticTestBench.GetDarkTextGlyphPixel(character, glyphX, glyphY)) continue;
                    bits |= 1UL << (glyphY * DarkGlyphWidth + glyphX);
                    onCount++;
                }
            }

            Assert.That(onCount, Is.GreaterThan(0), $"'{character}' must have at least one stroke pixel");

            // 无 2×2 全亮块：任取相邻两列与相邻两行，四个像素不同时为笔画。
            int solidBlocks = 0;
            for (int glyphY = 0; glyphY < DarkGlyphHeight - 1; glyphY++)
            {
                for (int glyphX = 0; glyphX < DarkGlyphWidth - 1; glyphX++)
                {
                    if (SyntheticTestBench.GetDarkTextGlyphPixel(character, glyphX, glyphY) &&
                        SyntheticTestBench.GetDarkTextGlyphPixel(character, glyphX + 1, glyphY) &&
                        SyntheticTestBench.GetDarkTextGlyphPixel(character, glyphX, glyphY + 1) &&
                        SyntheticTestBench.GetDarkTextGlyphPixel(character, glyphX + 1, glyphY + 1)) solidBlocks++;
                }
            }

            Assert.That(solidBlocks, Is.Zero, $"'{character}' contains {solidBlocks} solid 2x2 blocks; strokes must be 1 px");

            bool added = patterns.TryAdd(bits, character);
            Assert.That(added, Is.True, $"'{character}' has the same glyph pattern as '{patterns[bits]}'");
        }

        Assert.That(patterns.Count, Is.EqualTo(39), "distinct glyphs");

        // 空格与表外字符：全部 35 个字形坐标都不是笔画。
        int foreignStrokes = 0;
        foreach (char blank in "azm?_/")
        {
            for (int glyphY = 0; glyphY < DarkGlyphHeight; glyphY++)
            {
                for (int glyphX = 0; glyphX < DarkGlyphWidth; glyphX++)
                {
                    if (SyntheticTestBench.GetDarkTextGlyphPixel(blank, glyphX, glyphY)) foreignStrokes++;
                }
            }
        }

        Assert.That(foreignStrokes, Is.Zero, $"stroke pixels reported for the space or characters outside the font: {foreignStrokes}");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GetDarkTextGlyphPixel(char, int, int)" /> 对越界的字形列或行索引抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GetDarkTextGlyphPixel(char, int, int)" /> throws an <see cref="ArgumentOutOfRangeException" /> for an out-of-range glyph column or row index.</para>
    /// </summary>
    /// <param name="glyphX">
    ///     <para>待测的字形列索引。</para>
    ///     <para>Glyph column index under test.</para>
    /// </param>
    /// <param name="glyphY">
    ///     <para>待测的字形行索引。</para>
    ///     <para>Glyph row index under test.</para>
    /// </param>
    [TestCase(-1, 0)]
    [TestCase(5, 0)]
    [TestCase(int.MinValue, 0)]
    [TestCase(0, -1)]
    [TestCase(0, 7)]
    [TestCase(0, int.MaxValue)]
    public void SyntheticTestBench_DarkTextGlyphPixelRejectsOutOfRangeCoordinates(int glyphX, int glyphY)
    {
        Assert.That(() => SyntheticTestBench.GetDarkTextGlyphPixel('A', glyphX, glyphY), Throws.TypeOf<ArgumentOutOfRangeException>(), $"glyph coordinates ({glyphX}, {glyphY})");
    }

    /// <summary>
    ///     <para>验证暗场渐变图底区四个细线元素在 1280×720 下的名义矩形、笔画真值与文字串：<c>HighContrast1Px → (8, 548, 341, 7)</c>、<c>Grid → (8, 564, 256, 16)</c>、<c>MidContrast1Px → (8, 588, 341, 7)</c>、<c>HighContrast2Px → (8, 604, 682, 14)</c>；三个高对比元素的笔画为 220/255、中等对比文字为 48/255；文字串长 57，1 px 版行宽 341 = 57×6−1、2 px 版 682 = 57×12−2；未定义的元素值被拒绝。</para>
    ///     <para>Verifies the nominal rectangles, stroke truth, and text line of the four fine-line elements of the dark gradient chart at 1280x720: <c>HighContrast1Px → (8, 548, 341, 7)</c>, <c>Grid → (8, 564, 256, 16)</c>, <c>MidContrast1Px → (8, 588, 341, 7)</c>, and <c>HighContrast2Px → (8, 604, 682, 14)</c>; the three high-contrast elements use the 220/255 stroke and the medium-contrast text 48/255; the text line is 57 characters, giving a 1 px line width of 341 = 57×6−1 and a 2 px width of 682 = 57×12−2; undefined element values are rejected.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkTextRegionsAndStrokeValuesMatchTheDocumentedLayout()
    {
        (SyntheticTestBench.DarkTextElement Element, int X, int Y, int Width, int Height, float Stroke)[] expected =
        [
            (SyntheticTestBench.DarkTextElement.HighContrast1Px, 8, 548, 341, 7, 220f / 255f),
            (SyntheticTestBench.DarkTextElement.Grid, 8, 564, 256, 16, 220f / 255f),
            (SyntheticTestBench.DarkTextElement.MidContrast1Px, 8, 588, 341, 7, 48f / 255f),
            (SyntheticTestBench.DarkTextElement.HighContrast2Px, 8, 604, 682, 14, 220f / 255f),
        ];

        foreach ((SyntheticTestBench.DarkTextElement element, int x, int y, int width, int height, float stroke) in expected)
        {
            Assert.That(SyntheticTestBench.GetDarkTextRegion(1280, 720, element), Is.EqualTo((x, y, width, height)), $"{element} region");
            Assert.That(SyntheticTestBench.GetDarkTextStrokeValue(element), Is.EqualTo(stroke), $"{element} stroke");
        }

        // 文字串只含字模表覆盖的字符：57 个字符 × (5 + 1) px 字距，减去末尾的 1 px 间隔即 341；2 px 版把字距放大一倍并减去 2 px 间隔即 682。
        Assert.That(DarkTextLine.Length, Is.EqualTo(57), "text line length");
        Assert.That(DarkTextLine.Length * (DarkGlyphWidth + 1) - 1, Is.EqualTo(341), "1 px line width");
        Assert.That(DarkTextLine.Length * (DarkGlyphWidth + 1) * 2 - 2, Is.EqualTo(682), "2 px line width");

        Assert.That(() => SyntheticTestBench.GetDarkTextRegion(1280, 720, (SyntheticTestBench.DarkTextElement)4), Throws.TypeOf<ArgumentOutOfRangeException>(), "undefined element in GetDarkTextRegion");
        Assert.That(() => SyntheticTestBench.GetDarkTextStrokeValue((SyntheticTestBench.DarkTextElement)99), Throws.TypeOf<ArgumentOutOfRangeException>(), "undefined element in GetDarkTextStrokeValue");
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> 在 1280×720、4 种像素格式与 SDR / PQ 两种数值模式下的分区真值：
    ///         期望亮度码由公开真值函数给出非线性信号值、再经 <see cref="ColorPipelineMath.RgbToYuvCode(float, float, float, ColorMatrix, ColorRange, int)" /> 独立编码；
    ///         整帧逐像素与分区真值一致，10-bit 存储值合法，全部色度采样为中性码值；顶区若干列（含 x = 0、6、640、1279）、中区每条的中心列与条边界、底区背景与笔画另以手算码值锚定；
    ///         三行文字的 ROI 用字模表按文档布局重建并逐像素比对，高对比 1 px 文字 ROI 内笔画像素数大于 0。
    ///     </para>
    ///     <para>
    ///         Verifies the region truth of <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> at 1280x720 across the 4 pixel formats and the SDR / PQ numeric modes:
    ///         expected luma codes take the non-linear signal from the public truth functions and encode it independently through <see cref="ColorPipelineMath.RgbToYuvCode(float, float, float, ColorMatrix, ColorRange, int)" />;
    ///         the whole frame matches the region truth pixel by pixel, 10-bit storage values are legal, and every chroma sample is the neutral code; several top columns (including x = 0, 6, 640, 1279),
    ///         the center column and both boundaries of every middle bar, and the bottom background and strokes are additionally anchored by hand-derived codes;
    ///         the ROIs of the three text lines are rebuilt from the glyph table following the documented layout and compared pixel by pixel, and the high-contrast 1 px text ROI holds more than 0 stroke pixels.
    ///     </para>
    /// </summary>
    /// <param name="format">
    ///     <para>测试像素格式。</para>
    ///     <para>Pixel format under test.</para>
    /// </param>
    /// <param name="transfer">
    ///     <para>选择 SDR 或 PQ 数值模式的传输函数。</para>
    ///     <para>Transfer function selecting the SDR or PQ numeric mode.</para>
    /// </param>
    [TestCase(PixelFormat.Yuv420P, TransferFunction.Srgb)]
    [TestCase(PixelFormat.Nv12, TransferFunction.Srgb)]
    [TestCase(PixelFormat.Yuv420P10Le, TransferFunction.Srgb)]
    [TestCase(PixelFormat.P010, TransferFunction.Srgb)]
    [TestCase(PixelFormat.Yuv420P, TransferFunction.Pq)]
    [TestCase(PixelFormat.Nv12, TransferFunction.Pq)]
    [TestCase(PixelFormat.Yuv420P10Le, TransferFunction.Pq)]
    [TestCase(PixelFormat.P010, TransferFunction.Pq)]
    public void SyntheticTestBench_DarkGradientChartWritesExactRegionTruthInAllFormats(PixelFormat format, TransferFunction transfer)
    {
        VideoFrameDescriptor                      descriptor = SyntheticTestBench.CreateDarkGradientChartDescriptor(format, transfer);
        (byte[] plane0, byte[] plane1, byte[] plane2) = GenerateDarkGradientChartCompact(descriptor);

        int    width        = descriptor.Width;
        int    height       = descriptor.Height;
        int    stride0      = descriptor.GetPlaneRowBytes(0);
        int    stride1      = descriptor.GetPlaneRowBytes(1);
        int    stride2      = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;
        int    topHeight    = SyntheticTestBench.GetDarkGradientTopHeight(height);
        int    bandedHeight = SyntheticTestBench.GetDarkBandedHeight(height);
        int    bottomTop    = topHeight + bandedHeight;
        ushort neutral      = (ushort)(descriptor.BitDepth == 8 ? 128 : 512);
        string label        = $"{format}/{transfer}";

        Assert.That((width, height, topHeight, bandedHeight, bottomTop), Is.EqualTo((1280, 720, 288, 252, 540)), $"{label}: layout");

        // 期望亮度码：公开真值函数给出非线性信号值，RgbToYuvCode 按描述符的矩阵、范围与位深编码（中性灰的 Y' 与矩阵无关）。
        ushort[] topCodes    = new ushort[width];
        ushort[] bandedCodes = new ushort[width];
        for (int x = 0; x < width; x++)
        {
            topCodes[x]    = EncodeGrayLumaCode(descriptor, SyntheticTestBench.GetDarkGradientTopValue(x, width, transfer));
            bandedCodes[x] = EncodeGrayLumaCode(descriptor, SyntheticTestBench.GetDarkBandedStepValue(SyntheticTestBench.GetDarkBandedBarIndex(x, width), transfer));
        }

        ushort backgroundCode = EncodeGrayLumaCode(descriptor, SyntheticTestBench.DarkTextBackgroundValue);
        ushort[] strokeCodes =
        [
            EncodeGrayLumaCode(descriptor, SyntheticTestBench.GetDarkTextStrokeValue(SyntheticTestBench.DarkTextElement.HighContrast1Px)),
            EncodeGrayLumaCode(descriptor, SyntheticTestBench.GetDarkTextStrokeValue(SyntheticTestBench.DarkTextElement.Grid)),
            EncodeGrayLumaCode(descriptor, SyntheticTestBench.GetDarkTextStrokeValue(SyntheticTestBench.DarkTextElement.MidContrast1Px)),
            EncodeGrayLumaCode(descriptor, SyntheticTestBench.GetDarkTextStrokeValue(SyntheticTestBench.DarkTextElement.HighContrast2Px)),
        ];
        (int X, int Y, int Width, int Height)[] regions =
        [
            SyntheticTestBench.GetDarkTextRegion(width, height, SyntheticTestBench.DarkTextElement.HighContrast1Px),
            SyntheticTestBench.GetDarkTextRegion(width, height, SyntheticTestBench.DarkTextElement.Grid),
            SyntheticTestBench.GetDarkTextRegion(width, height, SyntheticTestBench.DarkTextElement.MidContrast1Px),
            SyntheticTestBench.GetDarkTextRegion(width, height, SyntheticTestBench.DarkTextElement.HighContrast2Px),
        ];

        // 整帧亮度：逐像素与分区真值比较，只累计不一致数并记录首个位置，循环后断言一次。
        int    lumaMismatches    = 0;
        (int X, int Y) firstLumaMismatch = (-1, -1);
        ushort firstExpected     = 0;
        ushort firstActual       = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                ushort expected    = y < topHeight ? topCodes[x] : y < bottomTop ? bandedCodes[x] : backgroundCode;
                bool   eitherLevel = false;
                if (y >= bottomTop)
                {
                    for (int element = 0; element < regions.Length; element++)
                    {
                        (int regionX, int regionY, int regionWidth, int regionHeight) = regions[element];
                        if (x < regionX || x >= regionX + regionWidth || y < regionY || y >= regionY + regionHeight) continue;

                        // 细网格：斜线的确切间距不属于公开契约，只要求取值为背景或高对比笔画之一（下方另查水平/垂直格线）。
                        if (element == (int)SyntheticTestBench.DarkTextElement.Grid) eitherLevel = true;
                        else if (IsDarkTextStroke((SyntheticTestBench.DarkTextElement)element, x - regionX, y - regionY)) expected = strokeCodes[element];
                        break;
                    }
                }

                ushort actual = ReadLumaCode(format, plane0, stride0, x, y);
                if (actual == expected || (eitherLevel && actual == strokeCodes[(int)SyntheticTestBench.DarkTextElement.Grid])) continue;
                if (lumaMismatches == 0)
                {
                    firstLumaMismatch = (x, y);
                    firstExpected     = expected;
                    firstActual       = actual;
                }
                lumaMismatches++;
            }
        }

        Assert.That(lumaMismatches, Is.Zero,
                    $"{label}: luma samples differing from the region truth = {lumaMismatches}, first at ({firstLumaMismatch.X}, {firstLumaMismatch.Y}) expected {firstExpected} got {firstActual}");

        // 10-bit 存储值合法：Yuv420P10Le 不超过 1023，P010 的低 6 位为 0。
        int invalidStorage = CountInvalidTenBitStorage(format, plane0) + CountInvalidTenBitStorage(format, plane1) + CountInvalidTenBitStorage(format, plane2);
        Assert.That(invalidStorage, Is.Zero, $"{label}: 16-bit storage values that violate the 10-bit format = {invalidStorage}");

        // 全部色度采样为中性码值（8-bit: 128，10-bit: 512）。
        int    chromaSamples    = 0;
        int    nonNeutralChroma = 0;
        (int Cx, int Cy) firstNonNeutral = (-1, -1);
        for (int cy = 0; cy < descriptor.ChromaHeight; cy++)
        {
            for (int cx = 0; cx < descriptor.ChromaWidth; cx++)
            {
                (ushort cb, ushort cr) = ReadChromaCode(format, plane1, stride1, plane2, stride2, cx, cy);
                chromaSamples++;
                if (cb == neutral && cr == neutral) continue;
                if (nonNeutralChroma == 0) firstNonNeutral = (cx, cy);
                nonNeutralChroma++;
            }
        }

        Assert.That(chromaSamples, Is.EqualTo(640 * 360), $"{label}: chroma sample count");
        Assert.That(nonNeutralChroma, Is.Zero, $"{label}: chroma samples that are not the neutral code {neutral} = {nonNeutralChroma}, first at ({firstNonNeutral.Cx}, {firstNonNeutral.Cy})");

        // 手算锚点（独立于 RgbToYuvCode）：中性灰的 Y' 等于信号本身，窄范围 8-bit 为 round(16 + 219·v)、10-bit 为 round(64 + 876·v)。
        int    bitDepth = descriptor.BitDepth;
        double peak     = transfer == TransferFunction.Pq ? 0.25 : 32.0 / 255.0;
        double step     = transfer == TransferFunction.Pq ? 1.0 / 128.0 : 2.0 / 255.0;
        (int X, int Y, double Value, string What)[] anchors =
        [
            (0, 100, 0.0, "leftmost top column"),
            (1279, 100, peak, "rightmost top column"),
            (640, 0, peak * 640.0 / 1279.0, "middle top column"),
            (630, topHeight, 31 * step, "bar 31 center"),
            (630, bottomTop - 1, 31 * step, "bar 31 center in the last middle row"),
            (30, (topHeight + bottomTop) / 2, step, "bar 1 center"),
            (1250, (topHeight + bottomTop) / 2, step, "bar 62 center"),
            (400, 700, 12.0 / 255.0, "bottom background"),
            (9, 548, 220.0 / 255.0, "high-contrast 1 px stroke"),
            (9, 588, 48.0 / 255.0, "medium-contrast 1 px stroke"),
        ];
        foreach ((int x, int y, double value, string what) in anchors)
            Assert.That(ReadLumaCode(format, plane0, stride0, x, y), Is.EqualTo(HandDerivedGrayLumaCode(value, bitDepth)), $"{label} hand-derived: {what} at ({x}, {y})");

        // 顶区若干列（含 x = 0、6、640、1279）在首行、中间行与末行都等于该列的期望码值。
        int[] probeColumns = [0, 6, 640, 1279];
        int[] probeRows    = [0, 143, 287];
        foreach (int x in probeColumns)
        {
            foreach (int y in probeRows)
                Assert.That(ReadLumaCode(format, plane0, stride0, x, y), Is.EqualTo(topCodes[x]), $"{label} top column {x} row {y}");
        }

        if (descriptor.BitDepth == 10 && transfer != TransferFunction.Pq)
        {
            // 手算：Y = round(64 + 876·(32/255)·x/1279)，每列约 0.0859 个码值，x ≤ 5 时仍为 64，x = 6 首次到达 65。
            for (int x = 0; x <= 5; x++) Assert.That(ReadLumaCode(format, plane0, stride0, x, 0), Is.EqualTo(64), $"{label} hand-derived: top column {x} must still be code 64");
            Assert.That(ReadLumaCode(format, plane0, stride0, 6, 0), Is.EqualTo(65), $"{label} hand-derived: top column 6 must be code 65");
        }

        if (descriptor.BitDepth == 8 && transfer != TransferFunction.Pq)
        {
            // 手算：Y = round(16 + 219·(32/255)·x/1279)，每列约 0.0215 个码值，x ≤ 23 时仍为 16，x = 24 首次到达 17。
            for (int x = 0; x <= 23; x++) Assert.That(ReadLumaCode(format, plane0, stride0, x, 0), Is.EqualTo(16), $"{label} hand-derived: top column {x} must still be code 16");
            Assert.That(ReadLumaCode(format, plane0, stride0, 24, 0), Is.EqualTo(17), $"{label} hand-derived: top column 24 must be code 17");
        }

        // 中区每条（64 条）：中心列 x = 20k + 10 在中区首行与末行都等于该条的手算码值；条边界列 20k − 1 属于第 k − 1 条、列 20k 属于第 k 条。
        int    barProbeErrors = 0;
        string firstBarError  = string.Empty;
        int    middleRow      = (topHeight + bottomTop) / 2;
        int[]  barRows        = [topHeight, bottomTop - 1];
        for (int bar = 0; bar < SyntheticTestBench.DarkBandedStepCount; bar++)
        {
            ushort barCode = HandDerivedGrayLumaCode(step * Math.Min(bar, 63 - bar), bitDepth);
            foreach (int y in barRows)
            {
                if (ReadLumaCode(format, plane0, stride0, bar * 20 + 10, y) == barCode) continue;
                if (firstBarError.Length == 0) firstBarError = $"bar {bar} center at y = {y}";
                barProbeErrors++;
            }

            if (bar == 0) continue;

            ushort previousBarCode = HandDerivedGrayLumaCode(step * Math.Min(bar - 1, 63 - (bar - 1)), bitDepth);
            if (ReadLumaCode(format, plane0, stride0, bar * 20 - 1, middleRow) != previousBarCode)
            {
                if (firstBarError.Length == 0) firstBarError = $"column {bar * 20 - 1} before bar {bar}";
                barProbeErrors++;
            }
            if (ReadLumaCode(format, plane0, stride0, bar * 20, middleRow) != barCode)
            {
                if (firstBarError.Length == 0) firstBarError = $"column {bar * 20} at the start of bar {bar}";
                barProbeErrors++;
            }
        }

        Assert.That(barProbeErrors, Is.Zero, $"{label}: bar center or boundary probes differing from the hand-derived codes = {barProbeErrors}, first at {firstBarError}");

        // 三行文字的 ROI：用字模表按文档布局重建期望图案逐像素比对，并确认 ROI 内确有笔画像素。
        SyntheticTestBench.DarkTextElement[] textElements =
        [
            SyntheticTestBench.DarkTextElement.HighContrast1Px,
            SyntheticTestBench.DarkTextElement.MidContrast1Px,
            SyntheticTestBench.DarkTextElement.HighContrast2Px,
        ];
        foreach (SyntheticTestBench.DarkTextElement element in textElements)
        {
            (int regionX, int regionY, int regionWidth, int regionHeight) = SyntheticTestBench.GetDarkTextRegion(width, height, element);
            int    roiMismatches  = 0;
            int    strokeCount    = 0;
            (int X, int Y) firstRoiMismatch = (-1, -1);
            int    roiRight       = Math.Min(regionX + regionWidth, width);
            for (int y = regionY; y < regionY + regionHeight; y++)
            {
                for (int x = regionX; x < roiRight; x++)
                {
                    bool   stroke   = IsDarkTextStroke(element, x - regionX, y - regionY);
                    ushort expected = stroke ? strokeCodes[(int)element] : backgroundCode;
                    if (stroke) strokeCount++;

                    if (ReadLumaCode(format, plane0, stride0, x, y) == expected) continue;
                    if (firstRoiMismatch.X < 0) firstRoiMismatch = (x, y);
                    roiMismatches++;
                }
            }

            Assert.That(roiMismatches, Is.Zero, $"{label}: {element} ROI pixels differing from the glyph-rebuilt pattern = {roiMismatches}, first at ({firstRoiMismatch.X}, {firstRoiMismatch.Y})");
            Assert.That(strokeCount, Is.GreaterThan(0), $"{label}: {element} ROI must contain stroke pixels");
        }

        // 细网格：水平/垂直格线（局部坐标逢 4 的列与行）必须全部是笔画，其余位置只能是背景或笔画，且格线之外确有斜线笔画。
        (int gridX, int gridY, int gridWidth, int gridHeight) = regions[(int)SyntheticTestBench.DarkTextElement.Grid];
        ushort gridStroke = strokeCodes[(int)SyntheticTestBench.DarkTextElement.Grid];
        int    latticeErrors      = 0;
        int    offLatticeStrokes  = 0;
        int    foreignValues      = 0;
        for (int localY = 0; localY < gridHeight; localY++)
        {
            for (int localX = 0; localX < gridWidth; localX++)
            {
                ushort actual = ReadLumaCode(format, plane0, stride0, gridX + localX, gridY + localY);
                if (actual != backgroundCode && actual != gridStroke) foreignValues++;
                if (localX % 4 == 0 || localY % 4 == 0)
                {
                    if (actual != gridStroke) latticeErrors++;
                }
                else if (actual == gridStroke)
                {
                    offLatticeStrokes++;
                }
            }
        }

        Assert.That(foreignValues, Is.Zero, $"{label}: grid pixels that are neither background nor stroke = {foreignValues}");
        Assert.That(latticeErrors, Is.Zero, $"{label}: horizontal/vertical grid-line pixels that are not stroke = {latticeErrors}");
        Assert.That(offLatticeStrokes, Is.GreaterThan(0), $"{label}: the grid must contain diagonal strokes off the 4 px lattice");
        TestContext.Out.WriteLine($"DarkGradientChart {label}: grid strokes off the 4 px lattice = {offLatticeStrokes} of {gridWidth * gridHeight}");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> 在 4 种像素格式与 SDR / PQ 两种数值模式下，以非紧凑行步长生成时不踩踏行尾 <c>0xAA</c> 哨兵且有效区与紧凑输出逐字节一致。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> preserves trailing <c>0xAA</c> sentinel bytes and matches compact output byte-for-byte across the 4 pixel formats and the SDR / PQ numeric modes when generated with padded strides.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkGradientChartPreservesTrailingPaddingSentinelsAndMatchesCompactOutput()
    {
        const byte sentinel = 0xAA;
        const int  pad0     = 17;
        const int  pad1     = 13;
        const int  pad2     = 11;

        PixelFormat[] formats = [PixelFormat.Yuv420P, PixelFormat.Nv12, PixelFormat.Yuv420P10Le, PixelFormat.P010];

        foreach (PixelFormat format in formats)
        {
            // 取最小合法尺寸 64×320：文字矩形伸出画幅右边界，同时覆盖"越界笔画被丢弃"的路径。
            VideoFrameDescriptor sdr = SyntheticTestBench.CreateDarkGradientChartDescriptor(format, TransferFunction.Srgb, 64, 320);
            VideoFrameDescriptor pq  = SyntheticTestBench.CreateDarkGradientChartDescriptor(format, TransferFunction.Pq, 64, 320);

            AssertPaddedMatchesCompact(sdr, pad0, pad1, pad2, sentinel, "DarkGradientChart/Srgb", SyntheticTestBench.GenerateDarkGradientChart);
            AssertPaddedMatchesCompact(pq, pad0, pad1, pad2, sentinel, "DarkGradientChart/Pq", SyntheticTestBench.GenerateDarkGradientChart);
        }
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> 接受最小合法尺寸 64×320（4 种像素格式）：顶区 128 行、中区 112 行、底区 80 行，越出右边界的文字笔画被丢弃而不报错，若干像素的手算码值正确。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> accepts the minimum legal size 64x320 in the 4 pixel formats: 128 top rows, 112 middle rows, 80 bottom rows, text strokes beyond the right frame edge are dropped without error, and several pixels carry the hand-derived codes.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkGradientChartAcceptsTheMinimumSizeInAllFormats()
    {
        PixelFormat[] formats = [PixelFormat.Yuv420P, PixelFormat.Nv12, PixelFormat.Yuv420P10Le, PixelFormat.P010];

        foreach (PixelFormat format in formats)
        {
            VideoFrameDescriptor descriptor = SyntheticTestBench.CreateDarkGradientChartDescriptor(format, TransferFunction.Srgb,
                                                                                                   SyntheticTestBench.DarkGradientChartMinWidth, SyntheticTestBench.DarkGradientChartMinHeight);
            byte[] plane0 = new byte[descriptor.GetCompactPlaneSize(0)];
            byte[] plane1 = new byte[descriptor.GetCompactPlaneSize(1)];
            byte[] plane2 = descriptor.PlaneCount == 3 ? new byte[descriptor.GetCompactPlaneSize(2)] : [];

            Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(descriptor,
                                                                           plane0, descriptor.GetPlaneRowBytes(0),
                                                                           plane1, descriptor.GetPlaneRowBytes(1),
                                                                           plane2, descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0),
                        Throws.Nothing, $"{format} at the minimum size 64x320");

            int    stride0   = descriptor.GetPlaneRowBytes(0);
            int    bitDepth  = descriptor.BitDepth;
            double peak      = 32.0 / 255.0;

            // 分区行数：顶区 128、中区 112、底区 80。
            Assert.That(SyntheticTestBench.GetDarkGradientTopHeight(descriptor.Height), Is.EqualTo(128), $"{format}: top rows");
            Assert.That(SyntheticTestBench.GetDarkBandedHeight(descriptor.Height), Is.EqualTo(112), $"{format}: middle rows");

            // 最右列 x = 63 是顶区峰值；中区最右一条（索引 63）为 0；底区背景与仍落在画幅内的 'B' 首行笔画（第 9 列）取手算码值。
            Assert.That(ReadLumaCode(format, plane0, stride0, 63, 0), Is.EqualTo(HandDerivedGrayLumaCode(peak, bitDepth)), $"{format}: top right column at the minimum width");
            Assert.That(ReadLumaCode(format, plane0, stride0, 63, 200), Is.EqualTo(HandDerivedGrayLumaCode(0.0, bitDepth)), $"{format}: rightmost middle bar at the minimum width");
            Assert.That(ReadLumaCode(format, plane0, stride0, 63, 319), Is.EqualTo(HandDerivedGrayLumaCode(12.0 / 255.0, bitDepth)), $"{format}: bottom background at the minimum width");
            Assert.That(ReadLumaCode(format, plane0, stride0, 9, 248), Is.EqualTo(HandDerivedGrayLumaCode(220.0 / 255.0, bitDepth)), $"{format}: 'B' stroke inside the frame");
        }
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> 拒绝低于下限的帧尺寸（4 种像素格式）：宽 62 高 720 抛出 <see cref="ArgumentOutOfRangeException" /> 且 <c>ParamName</c> 为 <c>descriptor.Width</c>，宽 1280 高 318 的 <c>ParamName</c> 为 <c>descriptor.Height</c>；被拒绝的帧不写入任何字节。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> rejects frame sizes below the minimum in the 4 pixel formats: 62x720 throws an <see cref="ArgumentOutOfRangeException" /> with <c>ParamName</c> <c>descriptor.Width</c> and 1280x318 one with <c>descriptor.Height</c>; a rejected frame is not written at all.</para>
    /// </summary>
    /// <param name="format">
    ///     <para>测试像素格式。</para>
    ///     <para>Pixel format under test.</para>
    /// </param>
    [TestCase(PixelFormat.Yuv420P)]
    [TestCase(PixelFormat.Nv12)]
    [TestCase(PixelFormat.Yuv420P10Le)]
    [TestCase(PixelFormat.P010)]
    public void SyntheticTestBench_DarkGradientChartRejectsFramesBelowTheMinimumSize(PixelFormat format)
    {
        AssertDarkChartSizeRejected(format, 62, 720, "descriptor.Width", $"at least {SyntheticTestBench.DarkGradientChartMinWidth} pixels");
        AssertDarkChartSizeRejected(format, 1280, 318, "descriptor.Height", $"at least {SyntheticTestBench.DarkGradientChartMinHeight} pixels");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> 对奇数高度（1280×319）抛出 <see cref="ArgumentOutOfRangeException" />（来自描述符自身的 4:2:0 偶数校验，只断言异常类型），且被拒绝的帧不写入任何字节。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> throws an <see cref="ArgumentOutOfRangeException" /> for an odd height (1280x319), which comes from the descriptor's own 4:2:0 even-dimension check so only the exception type is asserted, and that a rejected frame is not written at all.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkGradientChartRejectsOddHeightThroughTheDescriptorValidation()
    {
        PixelFormat[] formats = [PixelFormat.Yuv420P, PixelFormat.Nv12, PixelFormat.Yuv420P10Le, PixelFormat.P010];

        foreach (PixelFormat format in formats) AssertDarkChartSizeRejected(format, 1280, 319, null, null);
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> 的缓冲校验：步长小于有效行宽抛出 <see cref="ArgumentOutOfRangeException" />，平面缓冲区不足抛出 <see cref="ArgumentException" />（<c>ParamName</c> 指向出错的平面或步长），3 平面格式缺失 V 平面被拒绝，2 平面格式可省略 <c>plane2</c>。</para>
    ///     <para>Verifies the buffer validation of <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" />: a stride smaller than the active row throws an <see cref="ArgumentOutOfRangeException" />, an undersized plane buffer throws an <see cref="ArgumentException" /> (with <c>ParamName</c> naming the offending plane or stride), a missing V plane of a three-plane format is rejected, and a two-plane format may omit <c>plane2</c>.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkGradientChartRejectsUndersizedStridesAndBuffers()
    {
        VideoFrameDescriptor threePlane = SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.Yuv420P10Le, TransferFunction.Srgb, 64, 320);
        VideoFrameDescriptor twoPlane   = SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.P010, TransferFunction.Srgb, 64, 320);

        int    stride0 = threePlane.GetPlaneRowBytes(0);
        int    stride1 = threePlane.GetPlaneRowBytes(1);
        int    stride2 = threePlane.GetPlaneRowBytes(2);
        byte[] p0      = new byte[threePlane.GetCompactPlaneSize(0)];
        byte[] p1      = new byte[threePlane.GetCompactPlaneSize(1)];
        byte[] p2      = new byte[threePlane.GetCompactPlaneSize(2)];
        byte[] uv      = new byte[twoPlane.GetCompactPlaneSize(1)];

        Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(threePlane, p0, stride0 - 1, p1, stride1, p2, stride2),
                    Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("stride0"), "stride0 below the active row");
        Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(threePlane, p0, stride0, p1, stride1 - 1, p2, stride2),
                    Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("stride1"), "stride1 below the active row");
        Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(threePlane, p0, stride0, p1, stride1, p2, stride2 - 1),
                    Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("stride2"), "stride2 below the active row");

        Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(threePlane, p0.AsSpan(0, p0.Length - 1), stride0, p1, stride1, p2, stride2),
                    Throws.TypeOf<ArgumentException>().With.Property(nameof(ArgumentException.ParamName)).EqualTo("plane0"), "plane0 one byte short");
        Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(threePlane, p0, stride0, p1.AsSpan(0, p1.Length - 1), stride1, p2, stride2),
                    Throws.TypeOf<ArgumentException>().With.Property(nameof(ArgumentException.ParamName)).EqualTo("plane1"), "plane1 one byte short");
        Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(threePlane, p0, stride0, p1, stride1, p2.AsSpan(0, p2.Length - 1), stride2),
                    Throws.TypeOf<ArgumentException>().With.Property(nameof(ArgumentException.ParamName)).EqualTo("plane2"), "plane2 one byte short");

        // 3 平面格式缺失 V 平面：stride2 = 0 小于有效行宽；2 平面格式保持默认 plane2 即可。
        Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(threePlane, p0, stride0, p1, stride1), Throws.TypeOf<ArgumentOutOfRangeException>(), "missing V plane");
        Assert.That(() => SyntheticTestBench.GenerateDarkGradientChart(twoPlane, p0, twoPlane.GetPlaneRowBytes(0), uv, twoPlane.GetPlaneRowBytes(1)), Throws.Nothing, "two-plane format without plane2");
    }

    /// <summary>
    ///     <para>验证 <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> 与全部 <c>Dark*</c> 查询方法（常量、分区行数、条索引、顶区真值、条值、理想斜坡、笔画真值、元素矩形、字模像素、描述符工厂）在预热后托管堆分配为 0 字节。</para>
    ///     <para>Verifies <see cref="SyntheticTestBench.GenerateDarkGradientChart(VideoFrameDescriptor, Span{byte}, int, Span{byte}, int, Span{byte}, int)" /> and every <c>Dark*</c> query (constants, region rows, bar index, top truth, bar value, ideal ramp, stroke truth, element rectangles, glyph pixels, the descriptor factory) allocate zero managed bytes after warm-up.</para>
    /// </summary>
    [Test]
    public void SyntheticTestBench_DarkGradientChartGeneratorAndLookupsDoNotAllocateAfterWarmup()
    {
        const int width         = 64;
        const int height        = 320;
        const int warmupRounds  = 200;
        const int measureRounds = 40;

        VideoFrameDescriptor[] descriptors =
        [
            SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.Yuv420P, TransferFunction.Srgb, width, height),
            SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.Nv12, TransferFunction.Pq, width, height),
            SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.Yuv420P10Le, TransferFunction.Srgb, width, height),
            SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.P010, TransferFunction.Pq, width, height),
        ];

        // 预分配足以容纳最大平面的复用缓冲区（按 10-bit 亮度与色度平面的最大行宽估计），并预填 0xEE 以便确认生成器确实改写了缓冲区。
        byte[] plane0 = new byte[width * height * 2];
        byte[] plane1 = new byte[width * height];
        byte[] plane2 = new byte[width * height / 2];
        Array.Fill(plane0, (byte)0xEE);
        Array.Fill(plane1, (byte)0xEE);
        Array.Fill(plane2, (byte)0xEE);

        byte warmup = 0xEE;
        for (int round = 0; round < warmupRounds; round++) warmup = GenerateDarkCharts(descriptors, 1, plane0, plane1, plane2);
        Assert.That(warmup, Is.Not.EqualTo(0xEE), "warm-up must actually overwrite the reused buffers");

        long before         = GC.GetAllocatedBytesForCurrentThread();
        byte generatorByte  = GenerateDarkCharts(descriptors, measureRounds, plane0, plane1, plane2);
        long generatorBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // 查询是无副作用的纯函数调用，优化构建可能对循环内的调用重新调度：预热与测量经由不内联的同一份已编译代码执行。
        float lookupWarmup = 0f;
        for (int round = 0; round < 20; round++) lookupWarmup += SumDarkChartLookups(measureRounds);
        Assert.That(lookupWarmup, Is.GreaterThan(0f), "lookup warm-up must actually run");

        long  beforeLookups = GC.GetAllocatedBytesForCurrentThread();
        float lookupSum     = SumDarkChartLookups(measureRounds);
        long  lookupBytes   = GC.GetAllocatedBytesForCurrentThread() - beforeLookups;

        Assert.That(generatorByte, Is.Not.EqualTo(0xEE), "measured generator rounds must actually run");
        Assert.That(generatorBytes, Is.Zero, $"GenerateDarkGradientChart allocated {generatorBytes} bytes on the managed heap over {measureRounds} rounds x {descriptors.Length} formats");
        Assert.That(lookupSum, Is.GreaterThan(0f), "measured lookups must actually run");
        Assert.That(lookupBytes, Is.Zero, $"the Dark* lookups allocated {lookupBytes} bytes on the managed heap over {measureRounds} rounds");
    }

    // 以紧凑步长生成暗场渐变图，返回三个平面（2 平面格式的 plane2 为空数组）。
    private static (byte[] Plane0, byte[] Plane1, byte[] Plane2) GenerateDarkGradientChartCompact(VideoFrameDescriptor descriptor)
    {
        byte[] plane0 = new byte[descriptor.GetCompactPlaneSize(0)];
        byte[] plane1 = new byte[descriptor.GetCompactPlaneSize(1)];
        byte[] plane2 = descriptor.PlaneCount == 3 ? new byte[descriptor.GetCompactPlaneSize(2)] : [];
        int    stride2 = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        SyntheticTestBench.GenerateDarkGradientChart(descriptor,
                                                     plane0, descriptor.GetPlaneRowBytes(0),
                                                     plane1, descriptor.GetPlaneRowBytes(1),
                                                     plane2, stride2);

        return (plane0, plane1, plane2);
    }

    // 中性灰 v 按描述符的矩阵、范围与位深编码后的 Y' 码值；中性灰三通道相等，Y' 与所用矩阵无关。
    private static ushort EncodeGrayLumaCode(VideoFrameDescriptor descriptor, float value) =>
        ColorPipelineMath.RgbToYuvCode(value, value, value, descriptor.ColorMatrix, descriptor.ColorRange, descriptor.BitDepth).Y;

    // 独立手算的灰度 Y' 码值（不经 RgbToYuvCode）：窄范围 8-bit 为 round(16 + 219·v)，10-bit 为 round(64 + 876·v)。
    private static ushort HandDerivedGrayLumaCode(double nonLinearValue, int bitDepth) =>
        (ushort)Math.Round(bitDepth == 8 ? 16.0 + 219.0 * nonLinearValue : 64.0 + 876.0 * nonLinearValue, MidpointRounding.AwayFromZero);

    /// <summary>
    ///     <para>按样本列和字节步长读取原始存储值，保留 P010 的全部 16 位。</para>
    ///     <para>Reads a stored sample by column and byte stride, preserving all 16 bits of P010.</para>
    /// </summary>
    private static ushort ReadRawSample(PixelFormat format, ReadOnlySpan<byte> plane, int stride, int x, int y) => format switch
    {
        PixelFormat.Yuv420P or PixelFormat.Nv12 => plane[y * stride + x],
        PixelFormat.Yuv420P10Le or PixelFormat.P010 => BinaryPrimitives.ReadUInt16LittleEndian(plane.Slice(y * stride + x * 2, 2)),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Undefined pixel format."),
    };

    /// <summary>
    ///     <para>以色度坐标读取分平面或交错存储的原始 Cb、Cr。</para>
    ///     <para>Reads raw planar or interleaved Cb and Cr at chroma coordinates.</para>
    /// </summary>
    private static (ushort Cb, ushort Cr) ReadRawChroma(
        PixelFormat format, ReadOnlySpan<byte> plane1, int stride1, ReadOnlySpan<byte> plane2, int stride2, int cx, int cy)
    {
        if (format is PixelFormat.Nv12 or PixelFormat.P010)
            return (ReadRawSample(format, plane1, stride1, cx * 2, cy), ReadRawSample(format, plane1, stride1, cx * 2 + 1, cy));

        return (ReadRawSample(format, plane1, stride1, cx, cy), ReadRawSample(format, plane2, stride2, cx, cy));
    }

    /// <summary>
    ///     <para>将存储值还原为码值，仅 P010 需要右移。</para>
    ///     <para>Restores the sample code from storage, shifting only P010.</para>
    /// </summary>
    private static ushort UnpackCode(PixelFormat format, ushort raw) => format == PixelFormat.P010 ? (ushort)(raw >> 6) : raw;

    /// <summary>
    ///     <para>读取暗场亮度码值，存储合法性由整平面统计检查。</para>
    ///     <para>Reads a dark chart luma code with storage checked separately across the entire plane.</para>
    /// </summary>
    private static ushort ReadLumaCode(PixelFormat format, ReadOnlySpan<byte> plane0, int stride0, int x, int y) =>
        UnpackCode(format, ReadRawSample(format, plane0, stride0, x, y));

    /// <summary>
    ///     <para>读取暗场色度码值，存储合法性由整平面统计检查。</para>
    ///     <para>Reads dark chart chroma codes with storage checked separately across the entire plane.</para>
    /// </summary>
    private static (ushort Cb, ushort Cr) ReadChromaCode(
        PixelFormat format, ReadOnlySpan<byte> plane1, int stride1, ReadOnlySpan<byte> plane2, int stride2, int cx, int cy)
    {
        (ushort cb, ushort cr) = ReadRawChroma(format, plane1, stride1, plane2, stride2, cx, cy);
        return (UnpackCode(format, cb), UnpackCode(format, cr));
    }

    // 统计 10-bit 平面中不合规的 16 位存储值个数：Yuv420P10Le 要求不超过 1023，P010 要求低 6 位为 0；8-bit 格式恒为 0。
    private static int CountInvalidTenBitStorage(PixelFormat format, ReadOnlySpan<byte> plane)
    {
        if (format is PixelFormat.Yuv420P or PixelFormat.Nv12) return 0;

        int invalid = 0;
        for (int offset = 0; offset + 1 < plane.Length; offset += 2)
        {
            ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(plane.Slice(offset, 2));
            if (format == PixelFormat.Yuv420P10Le ? raw > 1023 : (raw & 0x3F) != 0) invalid++;
        }

        return invalid;
    }

    // 按文档布局重建一行文字的笔画图案：字模 5×7；1 px 版每个字模像素占 1 px、字符间距 1 px，
    // 2 px 版每个字模像素放大为 2×2、字符间距 2 px；超出最后一个字符的列不是笔画。
    private static bool IsDarkTextStroke(SyntheticTestBench.DarkTextElement element, int localX, int localY)
    {
        int scale       = element == SyntheticTestBench.DarkTextElement.HighContrast2Px ? 2 : 1;
        int pitch       = (DarkGlyphWidth + 1) * scale;
        int charIndex   = localX / pitch;
        int glyphColumn = localX % pitch / scale;

        return charIndex < DarkTextLine.Length && glyphColumn < DarkGlyphWidth &&
               SyntheticTestBench.GetDarkTextGlyphPixel(DarkTextLine[charIndex], glyphColumn, localY / scale);
    }

    // 用预填 0xAA 哨兵、按格式手工估算容量的缓冲区调用暗场渐变图生成器，断言其拒绝该帧尺寸且未写入任何字节。
    // expectedParamName 非空时（来自生成器自身的尺寸校验）另断言异常的 ParamName 与消息片段；
    // 为空时只断言异常类型（奇数高度来自 VideoFrameDescriptor.Validate()）。
    private static void AssertDarkChartSizeRejected(
        PixelFormat format, int width, int height, string? expectedParamName, string? expectedMessageFragment)
    {
        const byte sentinel = 0xAA;

        VideoFrameDescriptor descriptor = SyntheticTestBench.CreateDarkGradientChartDescriptor(format, TransferFunction.Srgb, width, height);

        // 奇数高度的描述符无法经 GetPlaneRowBytes 求行宽（它同样校验偶数尺寸），缓冲容量按格式手工估算。
        bool isThreePlane  = format is PixelFormat.Yuv420P or PixelFormat.Yuv420P10Le;
        int bytesPerSample = format is PixelFormat.Yuv420P10Le or PixelFormat.P010 ? 2 : 1;
        int chromaRowBytes = format switch
        {
            PixelFormat.Yuv420P     => width / 2,
            PixelFormat.Nv12        => width,
            PixelFormat.Yuv420P10Le => width,
            _                       => width * 2,
        };
        int chromaRows = (height + 1) / 2;
        int stride0    = width * bytesPerSample;
        int stride1    = chromaRowBytes;
        int stride2    = isThreePlane ? chromaRowBytes : 0;

        byte[][] planes =
        [
            new byte[stride0 * height],
            new byte[stride1 * chromaRows],
            isThreePlane ? new byte[stride2 * chromaRows] : [],
        ];
        foreach (byte[] plane in planes) Array.Fill(plane, sentinel);

        string                       label    = $"{format} {width}x{height}";
        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            SyntheticTestBench.GenerateDarkGradientChart(descriptor, planes[0], stride0, planes[1], stride1, planes[2], stride2))!;
        Assert.That(exception, Is.Not.Null, $"{label}: an ArgumentOutOfRangeException must be thrown");

        if (expectedParamName is not null)
        {
            Assert.That(exception.ParamName, Is.EqualTo(expectedParamName), $"{label}: ParamName");
            Assert.That(exception.Message, Does.Contain(expectedMessageFragment), $"{label}: message");
        }

        int overwritten = 0;
        foreach (byte[] plane in planes) overwritten += CountBytesOtherThan(plane, sentinel);
        Assert.That(overwritten, Is.Zero, $"{label}: bytes written into a rejected frame = {overwritten}");
    }

    // 统计字节中不等于 value 的个数（汇总后一次断言，避免对整帧逐字节断言）。
    private static int CountBytesOtherThan(ReadOnlySpan<byte> bytes, byte value)
    {
        int count = 0;
        foreach (byte b in bytes)
        {
            if (b != value) count++;
        }

        return count;
    }

    // 把 4 种像素格式的最小尺寸暗场渐变图依次写入预分配缓冲区（紧凑步长），重复 rounds 轮，返回缓冲区的第 2 个字节。
    // 不内联使预热与测量执行同一份已编译代码，任何首次执行的运行时开销都落在预热区间。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte GenerateDarkCharts(VideoFrameDescriptor[] descriptors, int rounds, byte[] plane0, byte[] plane1, byte[] plane2)
    {
        for (int round = 0; round < rounds; round++)
        {
            foreach (VideoFrameDescriptor descriptor in descriptors)
            {
                SyntheticTestBench.GenerateDarkGradientChart(descriptor,
                                                             plane0, descriptor.GetPlaneRowBytes(0),
                                                             plane1, descriptor.GetPlaneRowBytes(1),
                                                             plane2, descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0);
            }
        }

        return plane0[1];
    }

    // 连续执行若干轮查询并累加结果。不内联使预热与测量执行同一份已编译代码。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float SumDarkChartLookups(int rounds)
    {
        float sum = 0f;
        for (int round = 0; round < rounds; round++) sum += SumDarkChartLookups();
        return sum;
    }

    // 对暗场渐变图的全部公开查询各取一个返回值求和，用于分配量测量；元素枚举不用反射，逐项列出。
    private static float SumDarkChartLookups()
    {
        float sum = 0f;

        sum += SyntheticTestBench.DarkGradientMaxValue + SyntheticTestBench.DarkGradientHdrMaxValue + SyntheticTestBench.DarkBandedStepHeight;
        sum += SyntheticTestBench.DarkTextBackgroundValue + SyntheticTestBench.DarkTextMidContrastValue + SyntheticTestBench.DarkTextHighContrastValue;
        sum += SyntheticTestBench.DarkBandedStepCount + SyntheticTestBench.DarkGradientChartMinWidth + SyntheticTestBench.DarkGradientChartMinHeight;

        sum += SyntheticTestBench.GetDarkGradientTopHeight(720) + SyntheticTestBench.GetDarkBandedHeight(720);

        for (int x = 0; x < 1280; x += 7)
        {
            sum += SyntheticTestBench.GetDarkBandedBarIndex(x, 1280);
            sum += SyntheticTestBench.GetDarkGradientTopValue(x, 1280, TransferFunction.Srgb);
            sum += SyntheticTestBench.GetDarkGradientTopValue(x, 1280, TransferFunction.Pq);
            sum += SyntheticTestBench.GetDarkBandedIdealValue(x, 1280, TransferFunction.Srgb);
        }

        for (int bar = 0; bar < SyntheticTestBench.DarkBandedStepCount; bar++) sum += SyntheticTestBench.GetDarkBandedStepValue(bar, TransferFunction.Pq);

        // 四个元素逐项列出：不用反射，也不在查询路径上分配数组。
        sum += SumDarkTextElement(SyntheticTestBench.DarkTextElement.HighContrast1Px);
        sum += SumDarkTextElement(SyntheticTestBench.DarkTextElement.Grid);
        sum += SumDarkTextElement(SyntheticTestBench.DarkTextElement.MidContrast1Px);
        sum += SumDarkTextElement(SyntheticTestBench.DarkTextElement.HighContrast2Px);

        for (int glyphY = 0; glyphY < DarkGlyphHeight; glyphY++)
        {
            for (int glyphX = 0; glyphX < DarkGlyphWidth; glyphX++)
            {
                if (SyntheticTestBench.GetDarkTextGlyphPixel(DarkTextLine[glyphY], glyphX, glyphY)) sum += 1;
            }
        }

        VideoFrameDescriptor descriptor = SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.P010, TransferFunction.Pq);
        sum += descriptor.Width + descriptor.Height + descriptor.HdrMetadata.MaxContentLightLevel;

        return sum;
    }

    // 单个细线元素的矩形与笔画真值之和，用于分配量测量。
    private static float SumDarkTextElement(SyntheticTestBench.DarkTextElement element)
    {
        (int x, int y, int width, int height) = SyntheticTestBench.GetDarkTextRegion(1280, 720, element);
        return x + y + width + height + SyntheticTestBench.GetDarkTextStrokeValue(element);
    }

    // 构造 28×8 的 PQ 阶梯图描述符（每阶 2 px、每块 4 px）或 70×8 的 HLG 测试图描述符（每阶 7 px、每块 10 px）。
    private static VideoFrameDescriptor CreateHdrChartDescriptor(bool isHlgChart, PixelFormat format, ColorRange range) =>
        (isHlgChart
            ? SyntheticTestBench.CreateHlgTestChartDescriptor(format, 70, 8)
            : SyntheticTestBench.CreatePqStepChartDescriptor(format, 28, 8)) with { ColorRange = range };

    // 顶区指定阶梯经各自传输函数编码后的非线性 R'G'B' 参考信号（三通道相等）。
    private static Vector3 GetHdrStepSignal(bool isHlgChart, int stepIndex)
    {
        float value = isHlgChart
            ? ColorPipelineMath.HlgOetf(SyntheticTestBench.GetHlgStepSceneLinear(stepIndex))
            : ColorPipelineMath.PqOetf(SyntheticTestBench.GetPqStepNits(stepIndex));

        return new Vector3(value);
    }

    // 底区指定色块经各自传输函数编码后的非线性 R'G'B' 参考信号。
    private static Vector3 GetHdrColorPatchSignal(bool isHlgChart, int patchIndex)
    {
        Vector3 amplitude = isHlgChart ? SyntheticTestBench.GetHlgColorPatchSceneLinear(patchIndex) : SyntheticTestBench.GetPqColorPatchLinearNits(patchIndex);

        return isHlgChart
            ? new Vector3(ColorPipelineMath.HlgOetf(amplitude.X), ColorPipelineMath.HlgOetf(amplitude.Y), ColorPipelineMath.HlgOetf(amplitude.Z))
            : new Vector3(ColorPipelineMath.PqOetf(amplitude.X), ColorPipelineMath.PqOetf(amplitude.Y), ColorPipelineMath.PqOetf(amplitude.Z));
    }

    // 每个条带的参考信号按描述符的矩阵、范围与位深编码后的 Y' 码值，与生成器写入的值逐位可比。
    private static ushort[] EncodeBandLumaCodes(bool isHlgChart, VideoFrameDescriptor descriptor, int bandCount, bool isStepBand)
    {
        ushort[] codes = new ushort[bandCount];
        for (int i = 0; i < bandCount; i++)
        {
            Vector3 signal = isStepBand ? GetHdrStepSignal(isHlgChart, i) : GetHdrColorPatchSignal(isHlgChart, i);
            (codes[i], _, _) = ColorPipelineMath.RgbToYuvCode(signal.X, signal.Y, signal.Z, descriptor.ColorMatrix, descriptor.ColorRange, descriptor.BitDepth);
        }

        return codes;
    }

    // 不小于 start 的最小偶数列：与相邻列构成不跨条带边界的 2x2 色度块。
    private static int EvenColumnInsideBand(int start) => start + (start & 1);

    private static int GetStepIndex(bool isHlgChart, int x, int width) =>
        isHlgChart ? SyntheticTestBench.GetHlgStepIndex(x, width) : SyntheticTestBench.GetPqStepIndex(x, width);

    private static void GenerateHdrChart(
        VideoFrameDescriptor descriptor, bool isHlgChart,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2 = default, int stride2 = 0)
    {
        if (isHlgChart)
            SyntheticTestBench.GenerateHlgTestChart(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);
        else
            SyntheticTestBench.GeneratePqStepChart(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);
    }

    // 以紧凑步长生成指定的 HDR 测试图，返回三个平面（2 平面格式的 plane2 为空数组）。
    private static (byte[] Plane0, byte[] Plane1, byte[] Plane2) GenerateHdrChartCompact(VideoFrameDescriptor descriptor, bool isHlgChart)
    {
        byte[] plane0 = new byte[descriptor.GetCompactPlaneSize(0)];
        byte[] plane1 = new byte[descriptor.GetCompactPlaneSize(1)];
        byte[] plane2 = descriptor.PlaneCount == 3 ? new byte[descriptor.GetCompactPlaneSize(2)] : [];
        int    stride2 = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        GenerateHdrChart(descriptor, isHlgChart,
                         plane0, descriptor.GetPlaneRowBytes(0),
                         plane1, descriptor.GetPlaneRowBytes(1),
                         plane2, stride2);

        return (plane0, plane1, plane2);
    }

    // 把一组同类型描述符的 HDR 测试图依次写入预分配缓冲区（紧凑步长），用于分配量测量。
    private static void GenerateHdrChartInto(VideoFrameDescriptor[] descriptors, bool isHlgChart, byte[] plane0, byte[] plane1, byte[] plane2)
    {
        foreach (VideoFrameDescriptor descriptor in descriptors)
        {
            GenerateHdrChart(descriptor, isHlgChart,
                             plane0, descriptor.GetPlaneRowBytes(0),
                             plane1, descriptor.GetPlaneRowBytes(1),
                             plane2, descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0);
        }
    }

    // 连续执行若干轮查询并累加结果。不内联使预热与测量执行同一份已编译代码，
    // 任何首次执行的运行时开销都落在预热区间，测量区间只反映查询本身的分配。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float SumHdrChartLookups(int rounds)
    {
        float sum = 0f;
        for (int round = 0; round < rounds; round++) sum += SumHdrChartLookups();
        return sum;
    }

    // 对 HDR 测试图的全部公开查询各取一个返回值求和，用于分配量测量。
    private static float SumHdrChartLookups()
    {
        float sum = 0f;

        foreach (float nits in SyntheticTestBench.PqStepLuminances) sum += nits;
        foreach (float sceneLinear in SyntheticTestBench.HlgStepSceneLinear) sum += sceneLinear;

        for (int i = 0; i < SyntheticTestBench.PqStepCount; i++) sum += SyntheticTestBench.GetPqStepNits(i);
        for (int i = 0; i < SyntheticTestBench.HlgStepCount; i++) sum += SyntheticTestBench.GetHlgStepSceneLinear(i);

        for (int i = 0; i < SyntheticTestBench.HdrColorPatchCount; i++)
        {
            sum += SyntheticTestBench.GetPqColorPatchLinearNits(i).X;
            sum += SyntheticTestBench.GetHlgColorPatchSceneLinear(i).Y;
        }

        sum += SyntheticTestBench.GetHdrChartTopHeight(720);

        for (int x = 0; x < 1280; x++)
        {
            sum += SyntheticTestBench.GetPqStepIndex(x, 1280);
            sum += SyntheticTestBench.GetHlgStepIndex(x, 1280);
            sum += SyntheticTestBench.GetHdrColorPatchIndex(x, 1280);
        }

        sum += SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010).HdrMetadata.MaxFrameAverageLightLevel;
        sum += SyntheticTestBench.CreateHlgTestChartDescriptor(PixelFormat.P010).Height;

        return sum;
    }

    private static void AssertColorNear(ColorRgbLinear actual, ColorRgbLinear expected, string because)
    {
        Assert.That(actual.R, Is.EqualTo(expected.R).Within(Tolerance), $"{because} (red)");
        Assert.That(actual.G, Is.EqualTo(expected.G).Within(Tolerance), $"{because} (green)");
        Assert.That(actual.B, Is.EqualTo(expected.B).Within(Tolerance), $"{because} (blue)");
    }

    private static void AssertVector3Within(Vector3 actual, Vector3 expected, float limit, string because)
    {
        Assert.That(MathF.Abs(actual.X - expected.X), Is.LessThanOrEqualTo(limit), $"{because} R");
        Assert.That(MathF.Abs(actual.Y - expected.Y), Is.LessThanOrEqualTo(limit), $"{because} G");
        Assert.That(MathF.Abs(actual.Z - expected.Z), Is.LessThanOrEqualTo(limit), $"{because} B");
    }

    // 中性灰断言：R、G、B 各自与期望灰度比较，并要求三通道离散（最大值减最小值）不超过同一容差。
    private static void AssertNeutralWithin(Vector3 actual, float expectedGray, float limit, string because)
    {
        Assert.That(MathF.Abs(actual.X - expectedGray), Is.LessThanOrEqualTo(limit), $"{because} R");
        Assert.That(MathF.Abs(actual.Y - expectedGray), Is.LessThanOrEqualTo(limit), $"{because} G");
        Assert.That(MathF.Abs(actual.Z - expectedGray), Is.LessThanOrEqualTo(limit), $"{because} B");
        Assert.That(ChannelSpread(actual), Is.LessThanOrEqualTo(limit), $"{because} neutral spread");
    }

    // 三通道离散：最大值减最小值。以 R 通道为基准的两两之差在中通道处于中间时会低估离散，不能代替本式。
    private static float ChannelSpread(Vector3 value) =>
        MathF.Max(value.X, MathF.Max(value.Y, value.Z)) - MathF.Min(value.X, MathF.Min(value.Y, value.Z));

    // 用预填 0xAA 哨兵的紧凑缓冲区调用指定的 HDR 测试图生成器，断言其因尺寸不足抛出 ArgumentOutOfRangeException，
    // ParamName 指向出错的维度、消息包含最小尺寸，且被拒绝的帧未写入任何采样。
    private static void AssertHdrChartSizeRejected(
        PixelFormat format, bool isHlgChart, int width, int height, string expectedParamName, string expectedMessageFragment)
    {
        const byte sentinel = 0xAA;

        VideoFrameDescriptor descriptor = isHlgChart
            ? SyntheticTestBench.CreateHlgTestChartDescriptor(format, width, height)
            : SyntheticTestBench.CreatePqStepChartDescriptor(format, width, height);
        int stride2 = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        byte[][] planes =
        [
            new byte[descriptor.GetCompactPlaneSize(0)],
            new byte[descriptor.GetCompactPlaneSize(1)],
            descriptor.PlaneCount == 3 ? new byte[descriptor.GetCompactPlaneSize(2)] : [],
        ];
        foreach (byte[] plane in planes) Array.Fill(plane, sentinel);

        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            GenerateHdrChart(descriptor, isHlgChart,
                             planes[0], descriptor.GetPlaneRowBytes(0),
                             planes[1], descriptor.GetPlaneRowBytes(1),
                             planes[2], stride2))!;

        Assert.That(exception.ParamName, Is.EqualTo(expectedParamName), $"{isHlgChart}/{format} {width}x{height}");
        Assert.That(exception.Message, Does.Contain(expectedMessageFragment), $"{isHlgChart}/{format} {width}x{height}");
        foreach (byte[] plane in planes) Assert.That(plane, Has.All.EqualTo(sentinel), $"{isHlgChart}/{format} {width}x{height} must not be written");
    }

    /// <summary>
    ///     <para>校验存储后归一化原始 YUV，10 位归一化函数接收未解包的值。</para>
    ///     <para>Validates storage and normalizes raw YUV, passing packed samples to the 10-bit normalizer.</para>
    /// </summary>
    private static Vector3 ReadNormalizedYuvSample(
        VideoFrameDescriptor descriptor,
        ReadOnlySpan<byte> plane0, int stride0,
        ReadOnlySpan<byte> plane1, int stride1,
        ReadOnlySpan<byte> plane2, int stride2,
        int x, int y)
    {
        PixelFormat format = descriptor.PixelFormat;
        ushort rawY = ReadRawSample(format, plane0, stride0, x, y);
        (ushort rawCb, ushort rawCr) = ReadRawChroma(format, plane1, stride1, plane2, stride2, x / 2, y / 2);
        if (descriptor.BitDepth == 8) return new Vector3(rawY / 255f, rawCb / 255f, rawCr / 255f);

        ValidateTenBitStorage(format, rawY, $"Y at ({x},{y})");
        ValidateTenBitStorage(format, rawCb, $"Cb at ({x / 2},{y / 2})");
        ValidateTenBitStorage(format, rawCr, $"Cr at ({x / 2},{y / 2})");
        return new Vector3(ColorPipelineMath.Normalize10BitSample(rawY, format),
                           ColorPipelineMath.Normalize10BitSample(rawCb, format),
                           ColorPipelineMath.Normalize10BitSample(rawCr, format));
    }

    /// <summary>
    ///     <para>读取亮度码值，解包前校验 10 位存储。</para>
    ///     <para>Reads a luma code, checking 10-bit storage before unpacking.</para>
    /// </summary>
    private static ushort ReadLumaCodeAndValidateStorage(
        VideoFrameDescriptor descriptor, ReadOnlySpan<byte> plane0, int stride0, int x, int y)
    {
        PixelFormat format = descriptor.PixelFormat;
        ushort raw = ReadRawSample(format, plane0, stride0, x, y);
        if (descriptor.BitDepth == 10) ValidateTenBitStorage(format, raw, $"Y at ({x},{y})");
        return UnpackCode(format, raw);
    }

    /// <summary>
    ///     <para>读取色度码值，解包前分别校验两个通道的 10 位存储。</para>
    ///     <para>Reads chroma codes, checking both channels' 10-bit storage before unpacking.</para>
    /// </summary>
    private static (ushort Cb, ushort Cr) ReadChromaCodesAndValidateStorage(
        VideoFrameDescriptor descriptor, ReadOnlySpan<byte> plane1, int stride1, ReadOnlySpan<byte> plane2, int stride2, int cx, int cy)
    {
        PixelFormat format = descriptor.PixelFormat;
        (ushort cb, ushort cr) = ReadRawChroma(format, plane1, stride1, plane2, stride2, cx, cy);
        if (descriptor.BitDepth == 10)
        {
            ValidateTenBitStorage(format, cb, $"Cb at ({cx},{cy})");
            ValidateTenBitStorage(format, cr, $"Cr at ({cx},{cy})");
        }

        return (UnpackCode(format, cb), UnpackCode(format, cr));
    }

    private static void ValidateTenBitStorage(PixelFormat format, ushort raw, string context)
    {
        if (format == PixelFormat.Yuv420P10Le)
            Assert.That(raw, Is.LessThanOrEqualTo((ushort)1023), $"{format} {context} must fit in low 10 bits");
        else if (format == PixelFormat.P010)
            Assert.That(raw & 0x3F, Is.Zero, $"{format} {context} low 6 bits must be zero");
    }

    private static void AssertPaddedMatchesCompact(
        VideoFrameDescriptor descriptor, int pad0, int pad1, int pad2, byte sentinel, bool isDiagonalGrid)
    {
        if (isDiagonalGrid)
        {
            AssertPaddedMatchesCompact(descriptor, pad0, pad1, pad2, sentinel, "DiagonalGrid", SyntheticTestBench.GenerateDiagonalGrid);
            return;
        }

        AssertPaddedMatchesCompact(descriptor, pad0, pad1, pad2, sentinel, "SmpteBars", SyntheticTestBench.GenerateSmpteBars);
    }

    // YUV 测试帧生成器的统一调用形态，供带哨兵的步长比对复用于任意生成器。
    private delegate void GenerateYuvChart(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2, int stride2);

    // 用指定生成器分别写入紧凑与非紧凑步长的缓冲区，再逐行比对有效区字节与行尾哨兵。
    private static void AssertPaddedMatchesCompact(
        VideoFrameDescriptor descriptor, int pad0, int pad1, int pad2, byte sentinel, string chartName, GenerateYuvChart generate)
    {
        int rowBytes0 = descriptor.GetPlaneRowBytes(0);
        int rowBytes1 = descriptor.GetPlaneRowBytes(1);
        int rowBytes2 = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        int height0 = descriptor.GetPlaneHeight(0);
        int height1 = descriptor.GetPlaneHeight(1);
        int height2 = descriptor.PlaneCount == 3 ? descriptor.GetPlaneHeight(2) : 0;

        int stride0 = rowBytes0 + pad0;
        int stride1 = rowBytes1 + pad1;
        int stride2 = descriptor.PlaneCount == 3 ? rowBytes2 + pad2 : 0;

        byte[] compact0 = new byte[descriptor.GetCompactPlaneSize(0)];
        byte[] compact1 = new byte[descriptor.GetCompactPlaneSize(1)];
        byte[] compact2 = descriptor.PlaneCount == 3 ? new byte[descriptor.GetCompactPlaneSize(2)] : [];

        byte[] padded0 = new byte[stride0 * height0];
        byte[] padded1 = new byte[stride1 * height1];
        byte[] padded2 = descriptor.PlaneCount == 3 ? new byte[stride2 * height2] : [];
        Array.Fill(padded0, sentinel);
        Array.Fill(padded1, sentinel);
        Array.Fill(padded2, sentinel);

        generate(descriptor, compact0, rowBytes0, compact1, rowBytes1, compact2, rowBytes2);
        generate(descriptor, padded0, stride0, padded1, stride1, padded2, stride2);

        string label = $"{descriptor.PixelFormat}/{chartName}";
        AssertPlaneActiveAndSentinels(compact0, padded0, rowBytes0, stride0, height0, sentinel, $"{label} plane0");
        AssertPlaneActiveAndSentinels(compact1, padded1, rowBytes1, stride1, height1, sentinel, $"{label} plane1");

        if (descriptor.PlaneCount == 3)
            AssertPlaneActiveAndSentinels(compact2, padded2, rowBytes2, stride2, height2, sentinel, $"{label} plane2");
    }

    private static void AssertPlaneActiveAndSentinels(
        byte[] compact, byte[] padded, int rowBytes, int stride, int height, byte sentinel, string context)
    {
        for (int y = 0; y < height; y++)
        {
            int compactOffset = y * rowBytes;
            int paddedOffset  = y * stride;

            for (int x = 0; x < rowBytes; x++)
                Assert.That(padded[paddedOffset + x], Is.EqualTo(compact[compactOffset + x]), $"{context} active byte ({x},{y})");

            for (int x = rowBytes; x < stride; x++)
                Assert.That(padded[paddedOffset + x], Is.EqualTo(sentinel), $"{context} sentinel byte ({x},{y})");
        }
    }
}
