using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using System.Numerics;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="ColorPipelineMath" /> 的色彩矩阵精度、10-bit 解包一致性、Catmull-Rom 核性质与平面拷贝行为。</para>
///     <para>Verifies color matrix precision, 10-bit unpacking consistency, Catmull-Rom kernel properties, and plane copy behavior of <see cref="ColorPipelineMath" />.</para>
/// </summary>
[TestFixture]
public sealed class ColorPipelineMathTests
{
    private const float TightTolerance = 1e-6f;
    private const float EightBitRoundTripTolerance = 1.5f / 255f;
    private const float TenBitRoundTripTolerance = 1.5f / 1023f;

    private static readonly ColorMatrix[] AllMatrices =
    [
        ColorMatrix.Bt601,
        ColorMatrix.Bt709,
        ColorMatrix.Bt2020,
    ];

    private static readonly ColorRange[] AllRanges =
    [
        ColorRange.Limited,
        ColorRange.Full,
    ];

    /// <summary>
    ///     <para>验证 3 种色彩矩阵、2 种量化范围与 2 种位深共 12 组组合在 11 种参考色上的往返还原误差满足容差要求。</para>
    ///     <para>Verifies round-trip recovery error across all 12 combinations of 3 color matrices, 2 ranges, and 2 bit depths over 11 reference colors.</para>
    /// </summary>
    [Test]
    public void ColorPipelineMath_RoundTripMatrixAccuracyMeetsBitDepthTolerances()
    {
        Vector3[] testColors = BuildReferenceColors();
        Assert.That(testColors, Has.Length.EqualTo(11));

        float maxError8Bit  = 0f;
        float maxError10Bit = 0f;

        foreach (ColorMatrix matrix in AllMatrices)
        {
            foreach (ColorRange range in AllRanges)
            {
                foreach (int bitDepth in (ReadOnlySpan<int>)[8, 10])
                {
                    float maxCode   = bitDepth == 8 ? 255f : 1023f;
                    float tolerance = bitDepth == 8 ? EightBitRoundTripTolerance : TenBitRoundTripTolerance;
                    YuvToRgbTransform transform = ColorPipelineMath.ComputeYuvToRgbMatrix(matrix, range, bitDepth);

                    for (int i = 0; i < testColors.Length; i++)
                    {
                        Vector3 reference = testColors[i];
                        (ushort y, ushort cb, ushort cr) =
                            ColorPipelineMath.RgbToYuvCode(reference.X, reference.Y, reference.Z, matrix, range, bitDepth);

                        Vector3 normalized = new(y / maxCode, cb / maxCode, cr / maxCode);
                        Vector3 recovered  = transform.Transform(normalized);

                        float errR = MathF.Abs(recovered.X - reference.X);
                        float errG = MathF.Abs(recovered.Y - reference.Y);
                        float errB = MathF.Abs(recovered.Z - reference.Z);
                        float err  = MathF.Max(errR, MathF.Max(errG, errB));

                        if (bitDepth == 8)
                            maxError8Bit = MathF.Max(maxError8Bit, err);
                        else
                            maxError10Bit = MathF.Max(maxError10Bit, err);

                        string context = $"{matrix}/{range}/{bitDepth}-bit color[{i}]";
                        Assert.That(errR, Is.LessThanOrEqualTo(tolerance), $"{context} R");
                        Assert.That(errG, Is.LessThanOrEqualTo(tolerance), $"{context} G");
                        Assert.That(errB, Is.LessThanOrEqualTo(tolerance), $"{context} B");
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"Max round-trip error 8-bit:  {maxError8Bit:E6} (limit {EightBitRoundTripTolerance:E6})");
        TestContext.Out.WriteLine($"Max round-trip error 10-bit: {maxError10Bit:E6} (limit {TenBitRoundTripTolerance:E6})");
    }

    /// <summary>
    ///     <para>验证 Limited 与 Full 范围在 8-bit 和 10-bit 下的黑白码值及中性色度还原精确性。</para>
    ///     <para>Verifies black/white code levels and neutral-chroma recovery precision for Limited and Full ranges at 8-bit and 10-bit.</para>
    /// </summary>
    [Test]
    public void ColorPipelineMath_LimitedAndFullBlackWhiteLevelsAreExact()
    {
        foreach (ColorMatrix matrix in AllMatrices)
        {
            AssertBlackWhiteLevels(matrix, ColorRange.Limited, 8, 16, 235, 128, 255f);
            AssertBlackWhiteLevels(matrix, ColorRange.Limited, 10, 64, 940, 512, 1023f);
            AssertBlackWhiteLevels(matrix, ColorRange.Full, 8, 0, 255, 128, 255f);
            AssertBlackWhiteLevels(matrix, ColorRange.Full, 10, 0, 1023, 512, 1023f);
        }
    }

    /// <summary>
    ///     <para>验证 BT.601、BT.709 与 BT.2020 的亮度权重系数符合 ITU-R 标准且三项之和为 1。</para>
    ///     <para>Verifies BT.601, BT.709, and BT.2020 luma weighting coefficients match ITU-R standards and sum to 1.</para>
    /// </summary>
    [Test]
    public void ColorPipelineMath_LumaCoefficientsMatchStandardsAndSumToOne()
    {
        AssertLumaCoefficients(ColorMatrix.Bt601, 0.299f, 0.587f, 0.114f);
        AssertLumaCoefficients(ColorMatrix.Bt709, 0.2126f, 0.7152f, 0.0722f);
        AssertLumaCoefficients(ColorMatrix.Bt2020, 0.2627f, 0.6780f, 0.0593f);
    }

    /// <summary>
    ///     <para>穷举全部 0..1023 码值，验证两种 10-bit 内存布局的编码、原生归一化与 <c>R8G8_UNORM</c> 字节解包一致性。</para>
    ///     <para>Exhaustively verifies encoding, native normalization, and <c>R8G8_UNORM</c> byte unpacking consistency across all codes 0..1023 for both 10-bit layouts.</para>
    /// </summary>
    [Test]
    public void ColorPipelineMath_TenBitStorageAndR8G8UnpackMatchAcrossAllCodes()
    {
        float maxUnpackDiff = 0f;
        float maxLayoutDiff = 0f;

        for (ushort code10 = 0; code10 <= 1023; code10++)
        {
            float expected = code10 / 1023.0f;

            ushort raw10Le = ColorPipelineMath.Encode10BitStorage(code10, PixelFormat.Yuv420P10Le);
            ushort rawP010 = ColorPipelineMath.Encode10BitStorage(code10, PixelFormat.P010);

            Assert.That(raw10Le, Is.EqualTo(code10), $"Yuv420P10Le storage for {code10}");
            Assert.That(rawP010, Is.EqualTo((ushort)(code10 << 6)), $"P010 storage for {code10}");
            Assert.That(rawP010 & 0x3F, Is.Zero, $"P010 low 6 bits must be zero for {code10}");

            byte low10Le  = (byte)(raw10Le & 0xFF);
            byte high10Le = (byte)(raw10Le >> 8);
            byte lowP010  = (byte)(rawP010 & 0xFF);
            byte highP010 = (byte)(rawP010 >> 8);

            float norm10Le   = ColorPipelineMath.Normalize10BitSample(raw10Le, PixelFormat.Yuv420P10Le);
            float unpack10Le = ColorPipelineMath.UnpackR8G8To10BitNormalized(low10Le, high10Le, PixelFormat.Yuv420P10Le);
            float normP010   = ColorPipelineMath.Normalize10BitSample(rawP010, PixelFormat.P010);
            float unpackP010 = ColorPipelineMath.UnpackR8G8To10BitNormalized(lowP010, highP010, PixelFormat.P010);

            float diff10Le   = MathF.Abs(norm10Le - unpack10Le);
            float diffP010   = MathF.Abs(normP010 - unpackP010);
            float diffLayout = MathF.Abs(norm10Le - normP010);

            maxUnpackDiff = MathF.Max(maxUnpackDiff, MathF.Max(diff10Le, diffP010));
            maxLayoutDiff = MathF.Max(maxLayoutDiff, diffLayout);

            Assert.That(diff10Le, Is.LessThan(TightTolerance), $"Yuv420P10Le unpack diff for {code10}");
            Assert.That(diffP010, Is.LessThan(TightTolerance), $"P010 unpack diff for {code10}");
            Assert.That(MathF.Abs(norm10Le - expected), Is.LessThan(TightTolerance), $"Yuv420P10Le expected diff for {code10}");
            Assert.That(MathF.Abs(normP010 - expected), Is.LessThan(TightTolerance), $"P010 expected diff for {code10}");
            Assert.That(diffLayout, Is.LessThan(TightTolerance), $"Cross-layout diff for {code10}");
        }

        TestContext.Out.WriteLine($"Max R8G8 vs native 10-bit diff: {maxUnpackDiff:E6}; cross-layout diff: {maxLayoutDiff:E6}");
    }

    /// <summary>
    ///     <para>验证 Catmull-Rom 核函数的整数点插值保真、偶对称性、单位分解以及常数/线性多项式精确重现。</para>
    ///     <para>Verifies Catmull-Rom kernel cardinal interpolation, even symmetry, partition of unity, and constant/linear polynomial reproduction.</para>
    /// </summary>
    [Test]
    public void ColorPipelineMath_CatmullRomKernelSatisfiesMathematicalProperties()
    {
        Assert.That(ColorPipelineMath.CatmullRomWeight(0f), Is.EqualTo(1f).Within(TightTolerance));
        Assert.That(ColorPipelineMath.CatmullRomWeight(1f), Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(ColorPipelineMath.CatmullRomWeight(-1f), Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(ColorPipelineMath.CatmullRomWeight(2f), Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(ColorPipelineMath.CatmullRomWeight(-2f), Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(ColorPipelineMath.CatmullRomWeight(2.5f), Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(ColorPipelineMath.CatmullRomWeight(-2.5f), Is.EqualTo(0f).Within(TightTolerance));

        // 偶对称性：W(t) == W(-t)。
        for (int i = 0; i <= 300; i++)
        {
            float t = i * 0.01f;
            Assert.That(ColorPipelineMath.CatmullRomWeight(t),
                        Is.EqualTo(ColorPipelineMath.CatmullRomWeight(-t)).Within(TightTolerance),
                        $"symmetry at t={t}");
        }

        // 单位分解与常数/线性多项式重现。
        const float constantValue = 0.637f;
        const float slope         = 1.35f;
        const float intercept     = -4.25f;
        const float baseIndex     = 7f;
        float       maxSumError   = 0f;

        for (int i = 0; i < 1000; i++)
        {
            float   f = i / 1000f;
            Vector4 w = ColorPipelineMath.CatmullRomWeights(f);

            float weightSum = w.X + w.Y + w.Z + w.W;
            float sumError  = MathF.Abs(weightSum - 1f);
            maxSumError = MathF.Max(maxSumError, sumError);
            Assert.That(sumError, Is.LessThan(TightTolerance), $"partition of unity at f={f}");

            float constantReconstructed = constantValue * (w.X + w.Y + w.Z + w.W);
            Assert.That(constantReconstructed, Is.EqualTo(constantValue).Within(1e-5f), $"constant field at f={f}");

            float gM1       = slope * (baseIndex - 1f) + intercept;
            float g0        = slope * baseIndex + intercept;
            float gP1       = slope * (baseIndex + 1f) + intercept;
            float gP2       = slope * (baseIndex + 2f) + intercept;
            float linearOut = w.X * gM1 + w.Y * g0 + w.Z * gP1 + w.W * gP2;
            float linearRef = slope * (baseIndex + f) + intercept;

            Assert.That(linearOut, Is.EqualTo(linearRef).Within(1e-5f), $"linear reproduction at f={f}");
        }

        TestContext.Out.WriteLine($"Max Catmull-Rom weight sum error: {maxSumError:E6}");
    }

    /// <summary>
    ///     <para>验证同宽高比、宽源入方目标（Letterbox）与窄源入宽目标（Pillarbox）的内容矩形计算。</para>
    ///     <para>Verifies content rectangle computation for matching aspect ratios, wide-into-narrow letterboxing, and narrow-into-wide pillarboxing.</para>
    /// </summary>
    [Test]
    public void ColorPipelineMath_ComputeLetterboxRectHandlesMatchLetterboxAndPillarbox()
    {
        Vector4 exact = ColorPipelineMath.ComputeLetterboxRect(1920, 1080, 1280, 720);
        Assert.That(exact.X, Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(exact.Y, Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(exact.Z, Is.EqualTo(1f).Within(TightTolerance));
        Assert.That(exact.W, Is.EqualTo(1f).Within(TightTolerance));

        // 16:9 -> 4:3：上下居中黑边（Letterbox）。
        Vector4 letterbox = ColorPipelineMath.ComputeLetterboxRect(1920, 1080, 1200, 900);
        Assert.That(letterbox.X, Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(letterbox.Z, Is.EqualTo(1f).Within(TightTolerance));
        Assert.That(letterbox.Y, Is.GreaterThan(0f));
        Assert.That(letterbox.Y + letterbox.W, Is.EqualTo(1f).Within(TightTolerance));
        float letterboxAspect = (letterbox.Z - letterbox.X) * 1200f / ((letterbox.W - letterbox.Y) * 900f);
        Assert.That(letterboxAspect, Is.EqualTo(1920f / 1080f).Within(1e-5f));

        // 4:3 -> 16:9：左右居中黑边（Pillarbox）。
        Vector4 pillarbox = ColorPipelineMath.ComputeLetterboxRect(1200, 900, 1920, 1080);
        Assert.That(pillarbox.Y, Is.EqualTo(0f).Within(TightTolerance));
        Assert.That(pillarbox.W, Is.EqualTo(1f).Within(TightTolerance));
        Assert.That(pillarbox.X, Is.GreaterThan(0f));
        Assert.That(pillarbox.X + pillarbox.Z, Is.EqualTo(1f).Within(TightTolerance));
        float pillarboxAspect = (pillarbox.Z - pillarbox.X) * 1920f / ((pillarbox.W - pillarbox.Y) * 1080f);
        Assert.That(pillarboxAspect, Is.EqualTo(1200f / 900f).Within(1e-5f));
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.CopyPlaneCompact" /> 剥离非紧凑行步长填充、不越界读取末行且无哨兵渗入。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.CopyPlaneCompact" /> strips non-compact row padding without reading past the final row or leaking sentinel bytes.</para>
    /// </summary>
    [Test]
    public void ColorPipelineMath_CopyPlaneCompactStripsPaddingWithoutSentinelLeak()
    {
        const byte sentinel = 0xAA;
        const int  rowBytes = 10;
        const int  stride   = 16;
        const int  height   = 4;

        // 源缓冲区长度精确等于 stride * (height - 1) + rowBytes，末行之后无 padding。
        byte[] source      = new byte[stride * (height - 1) + rowBytes];
        byte[] expected    = new byte[rowBytes * height];
        byte[] destination = new byte[rowBytes * height];
        Array.Fill(source, sentinel);
        Array.Fill(destination, (byte)0x55);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < rowBytes; x++)
            {
                byte value = (byte)(y * 16 + x + 1);
                source[y * stride + x]   = value;
                expected[y * rowBytes + x] = value;
            }
        }

        ColorPipelineMath.CopyPlaneCompact(source, stride, destination, rowBytes, height);

        Assert.That(destination, Is.EqualTo(expected));
        Assert.That(destination, Does.Not.Contain(sentinel));

        // 同步验证紧凑快速路径（sourceStride == rowBytes）。
        byte[] fastDestination = new byte[rowBytes * height];
        ColorPipelineMath.CopyPlaneCompact(expected, rowBytes, fastDestination, rowBytes, height);
        Assert.That(fastDestination, Is.EqualTo(expected));
    }

    /// <summary>
    ///     <para>验证非法位深、未定义枚举、非 10-bit 格式、越界码值、非正尺寸与无效平面拷贝参数抛出精确异常类型。</para>
    ///     <para>Verifies invalid bit depths, undefined enums, non-10-bit formats, out-of-range codes, non-positive sizes, and invalid plane copy arguments throw the exact expected exception types.</para>
    /// </summary>
    [Test]
    public void ColorPipelineMath_RejectsInvalidArgumentsWithExpectedExceptions()
    {
        const ColorMatrix invalidMatrix = (ColorMatrix)99;
        const ColorRange  invalidRange  = (ColorRange)99;
        const PixelFormat invalidFormat = (PixelFormat)99;

        Assert.That(() => ColorPipelineMath.GetLumaCoefficients(invalidMatrix), Throws.TypeOf<ArgumentOutOfRangeException>());

        Assert.That(() => ColorPipelineMath.ComputeYuvToRgbMatrix(ColorMatrix.Bt709, ColorRange.Limited, 12), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeYuvToRgbMatrix(ColorMatrix.Bt709, ColorRange.Limited, 0), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeYuvToRgbMatrix(invalidMatrix, ColorRange.Limited, 8), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeYuvToRgbMatrix(ColorMatrix.Bt709, invalidRange, 8), Throws.TypeOf<ArgumentOutOfRangeException>());

        Assert.That(() => ColorPipelineMath.RgbToYuvCode(0.5f, 0.5f, 0.5f, ColorMatrix.Bt709, ColorRange.Limited, 12), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.RgbToYuvCode(0.5f, 0.5f, 0.5f, invalidMatrix, ColorRange.Limited, 8), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.RgbToYuvCode(0.5f, 0.5f, 0.5f, ColorMatrix.Bt709, invalidRange, 10), Throws.TypeOf<ArgumentOutOfRangeException>());

        Assert.That(() => ColorPipelineMath.Encode10BitStorage(1024, PixelFormat.Yuv420P10Le), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.Encode10BitStorage(512, PixelFormat.Yuv420P), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.Encode10BitStorage(512, PixelFormat.Nv12), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.Encode10BitStorage(512, invalidFormat), Throws.TypeOf<ArgumentOutOfRangeException>());

        Assert.That(() => ColorPipelineMath.Normalize10BitSample(512, PixelFormat.Yuv420P), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.Normalize10BitSample(512, PixelFormat.Nv12), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.Normalize10BitSample(512, invalidFormat), Throws.TypeOf<ArgumentOutOfRangeException>());

        Assert.That(() => ColorPipelineMath.UnpackR8G8To10BitNormalized(0, 0, PixelFormat.Yuv420P), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.UnpackR8G8To10BitNormalized(0, 0, PixelFormat.Nv12), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.UnpackR8G8To10BitNormalized(0, 0, invalidFormat), Throws.TypeOf<ArgumentOutOfRangeException>());

        Assert.That(() => ColorPipelineMath.ComputeLetterboxRect(0, 1080, 1280, 720), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeLetterboxRect(1920, -1, 1280, 720), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeLetterboxRect(1920, 1080, 0, 720), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeLetterboxRect(1920, 1080, 1280, -2), Throws.TypeOf<ArgumentOutOfRangeException>());

        byte[] source      = new byte[32];
        byte[] destination = new byte[32];

        Assert.That(() => ColorPipelineMath.CopyPlaneCompact(source, 8, destination, 0, 2), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.CopyPlaneCompact(source, 8, destination, 8, 0), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.CopyPlaneCompact(source, 6, destination, 8, 2), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.CopyPlaneCompact(source.AsSpan(0, 15), 10, destination, 8, 2), Throws.TypeOf<ArgumentException>());
        Assert.That(() => ColorPipelineMath.CopyPlaneCompact(source, 10, destination.AsSpan(0, 15), 8, 2), Throws.TypeOf<ArgumentException>());
    }

    private static Vector3[] BuildReferenceColors()
    {
        Vector3[] colors = new Vector3[SyntheticTestBench.SmpteBarCount + 4];

        for (int i = 0; i < SyntheticTestBench.SmpteBarCount; i++)
            colors[i] = SyntheticTestBench.GetSmpteBarRgb(i);

        for (int i = 0; i < 4; i++)
            colors[SyntheticTestBench.SmpteBarCount + i] = SyntheticTestBench.GetSmpteRampRgb(i);

        return colors;
    }

    private static void AssertBlackWhiteLevels(
        ColorMatrix matrix, ColorRange range, int bitDepth,
        ushort expectedBlackY, ushort expectedWhiteY, ushort expectedNeutralC, float maxCode)
    {
        (ushort blackY, ushort blackCb, ushort blackCr) =
            ColorPipelineMath.RgbToYuvCode(0f, 0f, 0f, matrix, range, bitDepth);
        (ushort whiteY, ushort whiteCb, ushort whiteCr) =
            ColorPipelineMath.RgbToYuvCode(1f, 1f, 1f, matrix, range, bitDepth);

        string context = $"{matrix}/{range}/{bitDepth}-bit";
        Assert.That(blackY, Is.EqualTo(expectedBlackY), $"{context} black Y");
        Assert.That(blackCb, Is.EqualTo(expectedNeutralC), $"{context} black Cb");
        Assert.That(blackCr, Is.EqualTo(expectedNeutralC), $"{context} black Cr");
        Assert.That(whiteY, Is.EqualTo(expectedWhiteY), $"{context} white Y");
        Assert.That(whiteCb, Is.EqualTo(expectedNeutralC), $"{context} white Cb");
        Assert.That(whiteCr, Is.EqualTo(expectedNeutralC), $"{context} white Cr");

        YuvToRgbTransform transform = ColorPipelineMath.ComputeYuvToRgbMatrix(matrix, range, bitDepth);
        Vector3 recoveredBlack = transform.Transform(new Vector3(expectedBlackY / maxCode, expectedNeutralC / maxCode, expectedNeutralC / maxCode));
        Vector3 recoveredWhite = transform.Transform(new Vector3(expectedWhiteY / maxCode, expectedNeutralC / maxCode, expectedNeutralC / maxCode));

        Assert.That(recoveredBlack.X, Is.EqualTo(0f).Within(TightTolerance), $"{context} black R");
        Assert.That(recoveredBlack.Y, Is.EqualTo(0f).Within(TightTolerance), $"{context} black G");
        Assert.That(recoveredBlack.Z, Is.EqualTo(0f).Within(TightTolerance), $"{context} black B");
        Assert.That(recoveredWhite.X, Is.EqualTo(1f).Within(TightTolerance), $"{context} white R");
        Assert.That(recoveredWhite.Y, Is.EqualTo(1f).Within(TightTolerance), $"{context} white G");
        Assert.That(recoveredWhite.Z, Is.EqualTo(1f).Within(TightTolerance), $"{context} white B");
    }

    private static void AssertLumaCoefficients(ColorMatrix matrix, float expectedKr, float expectedKg, float expectedKb)
    {
        (float kr, float kg, float kb) = ColorPipelineMath.GetLumaCoefficients(matrix);

        Assert.That(kr, Is.EqualTo(expectedKr).Within(TightTolerance), $"{matrix} Kr");
        Assert.That(kg, Is.EqualTo(expectedKg).Within(TightTolerance), $"{matrix} Kg");
        Assert.That(kb, Is.EqualTo(expectedKb).Within(TightTolerance), $"{matrix} Kb");
        Assert.That(kr + kg + kb, Is.EqualTo(1f).Within(TightTolerance), $"{matrix} Kr + Kg + Kb");
    }
}
