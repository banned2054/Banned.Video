using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;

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

    private static void AssertColorNear(ColorRgbLinear actual, ColorRgbLinear expected, string because)
    {
        Assert.That(actual.R, Is.EqualTo(expected.R).Within(Tolerance), $"{because} (red)");
        Assert.That(actual.G, Is.EqualTo(expected.G).Within(Tolerance), $"{because} (green)");
        Assert.That(actual.B, Is.EqualTo(expected.B).Within(Tolerance), $"{because} (blue)");
    }
}
