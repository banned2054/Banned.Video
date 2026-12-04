using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using System.Buffers.Binary;
using System.Numerics;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="SyntheticTestBench" /> 的固定调色板、CPU 参考管线语义与零分配约束。</para>
///     <para>Verifies the fixed palette, CPU reference pipeline semantics, and zero-allocation constraints of <see cref="SyntheticTestBench" />.</para>
/// </summary>
[TestFixture]
public sealed class SyntheticTestBenchTests
{
    private const float Tolerance = 1e-6f;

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
                    }

                    // 底区 4 阶灰阶块（每块宽 14 px，底区 y=24..31），采样中心偶数像素。
                    for (int step = 0; step < 4; step++)
                    {
                        int     px       = step * 14 + 6;
                        int     py       = 28;
                        Vector3 yuvNorm  = ReadNormalizedYuvSample(descriptor, plane0, stride0, plane1, stride1, plane2, stride2, px, py);
                        Vector3 actual   = transform.Transform(yuvNorm);
                        Vector3 expected = SyntheticTestBench.GetSmpteRampRgb(step);

                        AssertVector3Within(actual, expected, limit, $"{combo} ramp[{step}]");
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
    ///     <para>验证 4 种像素格式生成的斜线网格帧包含预期暗灰背景与高对比度亮线，且全部色度采样均为中性码值。</para>
    ///     <para>Verifies diagonal grid frames generated in all 4 pixel formats contain dark background and high-contrast bright strokes with strictly neutral chroma everywhere.</para>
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

            (ushort expectedBgY, ushort expectedNeutralCb, ushort expectedNeutralCr) =
                ColorPipelineMath.RgbToYuvCode(0.12f, 0.12f, 0.12f, descriptor.ColorMatrix, descriptor.ColorRange, descriptor.BitDepth);
            (ushort brightThresholdY, _, _) =
                ColorPipelineMath.RgbToYuvCode(0.80f, 0.80f, 0.80f, descriptor.ColorMatrix, descriptor.ColorRange, descriptor.BitDepth);

            ushort minY = ushort.MaxValue;
            ushort maxY = 0;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    ushort lumaCode = ReadLumaCodeAndValidateStorage(descriptor, plane0, stride0, x, y);
                    if (lumaCode < minY) minY = lumaCode;
                    if (lumaCode > maxY) maxY = lumaCode;
                }
            }

            Assert.That(minY, Is.EqualTo(expectedBgY), $"{format} background luma");
            Assert.That(maxY, Is.GreaterThan(brightThresholdY), $"{format} bright stroke luma");

            // 检查全部色度采样严格为中性码值（8-bit: 128，10-bit: 512）。
            ushort expectedNeutral = descriptor.BitDepth == 8 ? (ushort)128 : (ushort)512;
            Assert.That(expectedNeutralCb, Is.EqualTo(expectedNeutral));
            Assert.That(expectedNeutralCr, Is.EqualTo(expectedNeutral));

            for (int cy = 0; cy < descriptor.ChromaHeight; cy++)
            {
                for (int cx = 0; cx < descriptor.ChromaWidth; cx++)
                {
                    (ushort cbCode, ushort crCode) = ReadChromaCodesAndValidateStorage(descriptor, plane1, stride1, plane2, stride2, cx, cy);
                    Assert.That(cbCode, Is.EqualTo(expectedNeutral), $"{format} Cb at ({cx},{cy})");
                    Assert.That(crCode, Is.EqualTo(expectedNeutral), $"{format} Cr at ({cx},{cy})");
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

    private static Vector3 ReadNormalizedYuvSample(
        VideoFrameDescriptor descriptor,
        ReadOnlySpan<byte> plane0, int stride0,
        ReadOnlySpan<byte> plane1, int stride1,
        ReadOnlySpan<byte> plane2, int stride2,
        int x, int y)
    {
        int cx = x / 2;
        int cy = y / 2;

        if (descriptor.BitDepth == 8)
        {
            byte yVal = plane0[y * stride0 + x];
            (ushort cbVal, ushort crVal) = ReadChromaCodesAndValidateStorage(descriptor, plane1, stride1, plane2, stride2, cx, cy);
            return new Vector3(yVal / 255f, cbVal / 255f, crVal / 255f);
        }

        ushort rawY = BinaryPrimitives.ReadUInt16LittleEndian(plane0.Slice(y * stride0 + x * 2, 2));
        ValidateTenBitStorage(descriptor.PixelFormat, rawY, $"Y at ({x},{y})");

        ushort rawCb;
        ushort rawCr;
        if (descriptor.PixelFormat == PixelFormat.Yuv420P10Le)
        {
            rawCb = BinaryPrimitives.ReadUInt16LittleEndian(plane1.Slice(cy * stride1 + cx * 2, 2));
            rawCr = BinaryPrimitives.ReadUInt16LittleEndian(plane2.Slice(cy * stride2 + cx * 2, 2));
        }
        else
        {
            int uvOffset = cy * stride1 + cx * 4;
            rawCb = BinaryPrimitives.ReadUInt16LittleEndian(plane1.Slice(uvOffset, 2));
            rawCr = BinaryPrimitives.ReadUInt16LittleEndian(plane1.Slice(uvOffset + 2, 2));
        }

        ValidateTenBitStorage(descriptor.PixelFormat, rawCb, $"Cb at ({cx},{cy})");
        ValidateTenBitStorage(descriptor.PixelFormat, rawCr, $"Cr at ({cx},{cy})");

        return new Vector3(ColorPipelineMath.Normalize10BitSample(rawY, descriptor.PixelFormat),
                           ColorPipelineMath.Normalize10BitSample(rawCb, descriptor.PixelFormat),
                           ColorPipelineMath.Normalize10BitSample(rawCr, descriptor.PixelFormat));
    }

    private static ushort ReadLumaCodeAndValidateStorage(
        VideoFrameDescriptor descriptor, ReadOnlySpan<byte> plane0, int stride0, int x, int y)
    {
        if (descriptor.BitDepth == 8) return plane0[y * stride0 + x];

        ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(plane0.Slice(y * stride0 + x * 2, 2));
        ValidateTenBitStorage(descriptor.PixelFormat, raw, $"Y at ({x},{y})");
        return descriptor.PixelFormat == PixelFormat.P010 ? (ushort)(raw >> 6) : raw;
    }

    private static (ushort Cb, ushort Cr) ReadChromaCodesAndValidateStorage(
        VideoFrameDescriptor descriptor,
        ReadOnlySpan<byte> plane1, int stride1,
        ReadOnlySpan<byte> plane2, int stride2,
        int cx, int cy)
    {
        switch (descriptor.PixelFormat)
        {
            case PixelFormat.Yuv420P:
                return (plane1[cy * stride1 + cx], plane2[cy * stride2 + cx]);

            case PixelFormat.Nv12:
            {
                int offset = cy * stride1 + cx * 2;
                return (plane1[offset], plane1[offset + 1]);
            }

            case PixelFormat.Yuv420P10Le:
            {
                ushort cb = BinaryPrimitives.ReadUInt16LittleEndian(plane1.Slice(cy * stride1 + cx * 2, 2));
                ushort cr = BinaryPrimitives.ReadUInt16LittleEndian(plane2.Slice(cy * stride2 + cx * 2, 2));
                ValidateTenBitStorage(PixelFormat.Yuv420P10Le, cb, $"Cb at ({cx},{cy})");
                ValidateTenBitStorage(PixelFormat.Yuv420P10Le, cr, $"Cr at ({cx},{cy})");
                return (cb, cr);
            }

            case PixelFormat.P010:
            {
                int    offset = cy * stride1 + cx * 4;
                ushort rawCb  = BinaryPrimitives.ReadUInt16LittleEndian(plane1.Slice(offset, 2));
                ushort rawCr  = BinaryPrimitives.ReadUInt16LittleEndian(plane1.Slice(offset + 2, 2));
                ValidateTenBitStorage(PixelFormat.P010, rawCb, $"Cb at ({cx},{cy})");
                ValidateTenBitStorage(PixelFormat.P010, rawCr, $"Cr at ({cx},{cy})");
                return ((ushort)(rawCb >> 6), (ushort)(rawCr >> 6));
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(descriptor), descriptor.PixelFormat, "Undefined pixel format.");
        }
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

        if (isDiagonalGrid)
        {
            SyntheticTestBench.GenerateDiagonalGrid(descriptor, compact0, rowBytes0, compact1, rowBytes1, compact2, rowBytes2);
            SyntheticTestBench.GenerateDiagonalGrid(descriptor, padded0, stride0, padded1, stride1, padded2, stride2);
        }
        else
        {
            SyntheticTestBench.GenerateSmpteBars(descriptor, compact0, rowBytes0, compact1, rowBytes1, compact2, rowBytes2);
            SyntheticTestBench.GenerateSmpteBars(descriptor, padded0, stride0, padded1, stride1, padded2, stride2);
        }

        string label = $"{descriptor.PixelFormat}/{(isDiagonalGrid ? "DiagonalGrid" : "SmpteBars")}";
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
