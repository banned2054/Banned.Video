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
