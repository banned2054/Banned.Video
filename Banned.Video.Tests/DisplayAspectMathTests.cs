using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Utils;
using System.Numerics;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证样本宽高比的整数校验与约分、显示宽高换算，以及换算结果在现有 Letterbox 计算中产生设计规定的布局。</para>
///     <para>Verifies integer validation and reduction of the sample aspect ratio, the display-dimension conversion, and that the converted dimensions produce the layout defined by the design in the existing letterbox calculation.</para>
/// </summary>
[TestFixture]
public sealed class DisplayAspectMathTests
{
    /// <summary>
    ///     <para>(0, 0) 表示未知，原样返回。</para>
    ///     <para>(0, 0) means unknown and is returned as is.</para>
    /// </summary>
    [Test]
    public void Normalize_UnknownRatioIsPreserved()
    {
        Assert.That(DisplayAspectMath.Normalize(0, 0), Is.EqualTo((0, 0)));
    }

    /// <summary>
    ///     <para>比例按最大公约数约分。</para>
    ///     <para>The ratio is reduced by the greatest common divisor.</para>
    /// </summary>
    [TestCase(16, 15, 16, 15)]
    [TestCase(32, 30, 16, 15)]
    [TestCase(1000, 1000, 1, 1)]
    [TestCase(1, 2, 1, 2)]
    [TestCase(117, 100, 117, 100)]
    public void Normalize_ReducesByGreatestCommonDivisor(int numerator, int denominator, int expectedNumerator, int expectedDenominator)
    {
        Assert.That(DisplayAspectMath.Normalize(numerator, denominator), Is.EqualTo((expectedNumerator, expectedDenominator)));
    }

    /// <summary>
    ///     <para>分子分母既不同时为 0、也不同时为正时拒绝：未知只能成对表达，不接受 0 或负值单独出现。</para>
    ///     <para>A ratio whose parts are neither both 0 nor both positive is rejected: unknown can only be expressed as a pair, and a lone 0 or negative value is not accepted.</para>
    /// </summary>
    [TestCase(0, 1)]
    [TestCase(1, 0)]
    [TestCase(-1, 1)]
    [TestCase(1, -2)]
    [TestCase(-4, -4)]
    public void Normalize_RejectsMismatchedOrNonPositivePairs(int numerator, int denominator)
    {
        Assert.That(() => DisplayAspectMath.Normalize(numerator, denominator), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    ///     <para>宽高比未知时显示宽高与存储宽高逐位相同，因此未设置宽高比的布局与改动前完全一致。</para>
    ///     <para>With an unknown ratio the display dimensions equal the stored dimensions bit for bit, so the layout without a ratio is exactly what it was before.</para>
    /// </summary>
    [TestCase(64, 48)]
    [TestCase(1920, 1080)]
    [TestCase(3840, 2160)]
    public void ToDisplaySize_UnknownRatioKeepsStoredDimensions(int width, int height)
    {
        Assert.That(DisplayAspectMath.ToDisplaySize(width, height, 0, 0), Is.EqualTo((width, height)));
    }

    /// <summary>
    ///     <para>显示宽度 = 存储宽度 × 分子，显示高度 = 存储高度 × 分母。</para>
    ///     <para>The display width is the stored width times the numerator and the display height the stored height times the denominator.</para>
    /// </summary>
    // 返回值是未约分的乘积：720 × 16 = 11520、576 × 15 = 8640，与 768 × 576 同为 4:3，布局只取决于比例。
    [TestCase(720, 576, 16, 15, 11520, 8640)]
    [TestCase(360, 640, 1, 1, 360, 640)]
    [TestCase(720, 576, 32, 30, 23040, 17280)]
    [TestCase(1920, 1080, 4, 3, 7680, 3240)]
    [TestCase(720, 480, 10, 11, 7200, 5280)]
    public void ToDisplaySize_AppliesRatioToDisplayDimensions(int width, int height, int numerator, int denominator,
                                                              int expectedWidth, int expectedHeight)
    {
        Assert.That(DisplayAspectMath.ToDisplaySize(width, height, numerator, denominator), Is.EqualTo((expectedWidth, expectedHeight)));
    }

    /// <summary>
    ///     <para>存储宽高不为正、或宽高比既不同时为 0 也不同时为正时拒绝。</para>
    ///     <para>Non-positive stored dimensions, or a ratio that is neither both 0 nor both positive, are rejected.</para>
    /// </summary>
    [TestCase(0, 48, 1, 1)]
    [TestCase(64, 0, 1, 1)]
    [TestCase(-64, 48, 1, 1)]
    [TestCase(64, 48, 0, 1)]
    [TestCase(64, 48, 1, 0)]
    [TestCase(64, 48, -1, 1)]
    public void ToDisplaySize_RejectsInvalidInput(int width, int height, int numerator, int denominator)
    {
        Assert.That(() => DisplayAspectMath.ToDisplaySize(width, height, numerator, denominator), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    ///     <para>大乘积能精确约分时保留完整比例。</para>
    ///     <para>Preserves the exact ratio when large products reduce to representable dimensions.</para>
    /// </summary>
    [Test]
    public void ToDisplaySize_ReducesLargeProductsExactly()
    {
        var size = DisplayAspectMath.ToDisplaySize(3840, 2160, 1_000_001, 1_000_000);
        Assert.That((long)size.Width * 9_000_000, Is.EqualTo((long)size.Height * 16_000_016));
        Assert.That(size.Width, Is.Positive);
        Assert.That(DisplayAspectMath.ToDisplaySize(int.MaxValue, 1, 1, 1), Is.EqualTo((int.MaxValue, 1)));
        Assert.That(DisplayAspectMath.ToDisplaySize(int.MaxValue, 1, 2, 1), Is.EqualTo((int.MaxValue, 1)));
        Assert.That(DisplayAspectMath.ToDisplaySize(1, int.MaxValue, 1, 2), Is.EqualTo((1, int.MaxValue)));
    }

    /// <summary>
    ///     <para>约分后仍超限时，短边舍入误差不超过半个单位。</para>
    ///     <para>When reduction is insufficient, the shorter side rounds within half a unit.</para>
    /// </summary>
    [Test]
    public void ToDisplaySize_BoundsIrreducibleProducts()
    {
        var size = DisplayAspectMath.ToDisplaySize(3, 2, int.MaxValue, int.MaxValue - 2);
        Assert.That(size.Width, Is.EqualTo(int.MaxValue));
        Assert.That(size.Height, Is.EqualTo(2d * (int.MaxValue - 2) / 3).Within(0.5));
    }

    /// <summary>
    ///     <para>设计规定的两个布局：720×576、SAR 16:15 在 1280×720 目标中为 960×720、左右各 160；360×640 方形像素为 405×720、左右相差不超过 1 像素。</para>
    ///     <para>The two layouts defined by the design: 720×576 at SAR 16:15 becomes 960×720 with 160 px bars on either side in a 1280×720 target, and square-pixel 360×640 becomes 405×720 with left and right bars differing by at most one pixel.</para>
    /// </summary>
    [Test]
    public void Layout_WideAndPortraitSamplesProduceTheDesignedContentRectangles()
    {
        // 期望值来源：Docs/M8-VideoDecoding.md §8.1 的 S06 定义，按 padX = 0.5 × (1 − 源宽高比 ÷ 目标宽高比) 独立手算。
        (int wideWidth, int wideHeight) = DisplayAspectMath.ToDisplaySize(720, 576, 16, 15);
        Vector4 wide = ColorPipelineMath.ComputeLetterboxRect(wideWidth, wideHeight, 1280, 720);
        Assert.That((wide.X, wide.Y, wide.Z, wide.W), Is.EqualTo((0.125f, 0f, 0.875f, 1f)));
        Assert.That((wide.Z - wide.X) * 1280, Is.EqualTo(960f));
        Assert.That(wide.X * 1280, Is.EqualTo(160f));

        (int portraitWidth, int portraitHeight) = DisplayAspectMath.ToDisplaySize(360, 640, 1, 1);
        Vector4 portrait = ColorPipelineMath.ComputeLetterboxRect(portraitWidth, portraitHeight, 1280, 720);
        // 0.5 × (1 − 0.5625 ÷ (16 ÷ 9)) = 0.341796875 = 175 ÷ 512，可被 float 精确表示。
        Assert.That((portrait.X, portrait.Y, portrait.Z, portrait.W), Is.EqualTo((0.341796875f, 0f, 0.658203125f, 1f)));
        Assert.That((portrait.Z - portrait.X) * 1280, Is.EqualTo(405f));
        Assert.That(Math.Abs(portrait.X * 1280 - (1f - portrait.Z) * 1280), Is.LessThanOrEqualTo(1f));
    }

    /// <summary>
    ///     <para>未设置宽高比时内容矩形与直接按存储宽高计算的结果逐位相同。</para>
    ///     <para>Without a ratio the content rectangle is bitwise identical to the one computed from the stored dimensions alone.</para>
    /// </summary>
    [TestCase(64, 48, 1280, 720)]
    [TestCase(320, 180, 1920, 1080)]
    [TestCase(1920, 1080, 1280, 720)]
    public void Layout_WithoutRatioMatchesStoredDimensionRectangle(int width, int height, int targetWidth, int targetHeight)
    {
        (int displayWidth, int displayHeight) = DisplayAspectMath.ToDisplaySize(width, height, 0, 0);
        Vector4 withStep = ColorPipelineMath.ComputeLetterboxRect(displayWidth, displayHeight, targetWidth, targetHeight);
        Vector4 direct = ColorPipelineMath.ComputeLetterboxRect(width, height, targetWidth, targetHeight);

        Assert.That(withStep, Is.EqualTo(direct));
    }
}
