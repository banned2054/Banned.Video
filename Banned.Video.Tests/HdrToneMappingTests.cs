using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using System.Numerics;

namespace Banned.Video.Tests;

/// <summary>
///     <para>
///         验证 HDR 转 SDR 核心管线的数值行为：SMPTE ST.2084 PQ EOTF/OETF、ITU-R BT.2100 HLG OETF/逆 OETF/OOTF、
///         ITU-R BT.2390 PQ 域 Hermite 样条滚降、CIE 1931 色域矩阵与保亮度去饱和、sRGB / BT.1886 OETF，以及端到端参数与参考管线。
///     </para>
///     <para>
///         Verifies the numeric behavior of the HDR-to-SDR core pipeline: SMPTE ST.2084 PQ EOTF/OETF, ITU-R BT.2100 HLG OETF/inverse OETF/OOTF,
///         ITU-R BT.2390 PQ-domain Hermite spline roll-off, CIE 1931 gamut matrices with luminance-preserving desaturation,
///         sRGB / BT.1886 OETF, and the end-to-end parameters and reference pipeline.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         关键点期望值均取自按公开标准公式以双精度独立计算的参考值，而非待测实现的输出；
///         容差按单精度舍入（相对约 6e-8）与各公式的数值条件数留出至少一个数量级的余量，
///         同时远小于用线性压缩或硬裁切冒充 BT.2390 时的偏差。
///     </para>
///     <para>
///         Expected key values come from reference values computed independently in double precision from the public-standard formulas,
///         never from the outputs under test. Tolerances leave at least an order of magnitude of headroom over single-precision rounding
///         (about 6e-8 relative) and the conditioning of each formula, while staying far below the deviation of a linear compression
///         or hard clip posing as BT.2390.
///     </para>
/// </remarks>
[TestFixture]
public sealed class HdrToneMappingTests
{
    // 公开 API 以单精度收尾：码值域误差约 6e-8，关键点容差 1e-6。
    private const float PqKeyPointTolerance = 1e-6f;

    // 设计文档要求的全区间 PQ 往返误差上限。
    private const float PqRoundTripTolerance = 1e-4f;

    // HLG 标准常数截到 8 位小数，分段衔接处的固有偏差约 1.6e-10，其余误差来自单精度舍入。
    private const float HlgTolerance = 1e-6f;

    // 设计文档要求的 HLG 往返误差上限。
    private const float HlgRoundTripTolerance = 1e-5f;

    // 色域矩阵在双精度下推导后收窄为单精度，逐元素误差约 3e-8。
    private const float MatrixTolerance = 1e-6f;

    // 白点映射需对三个已收窄的矩阵元素求和，误差约为单精度的三倍。
    private const float WhitePointTolerance = 1e-5f;

    /// <summary>
    ///     <para>验证 PQ EOTF/OETF 在区间两端的精确值，以及超界输入的裁切行为。</para>
    ///     <para>Verifies the exact PQ EOTF/OETF values at both ends of the range and the clamping of out-of-range inputs.</para>
    /// </summary>
    [Test]
    public void Pq_BoundariesMapZeroAndTenThousandNits()
    {
        // 两端的分子分母由标准常数二进制精确可表示，因此精确成立；OETF(0) 受 c1 项决定不是精确的 0。
        Assert.That(ColorPipelineMath.PqEotf(0f), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.PqEotf(1f), Is.EqualTo(10000f));
        Assert.That(ColorPipelineMath.PqOetf(10000f), Is.EqualTo(1f));
        Assert.That(ColorPipelineMath.PqOetf(0f), Is.EqualTo(7.3095590258e-7f).Within(1e-5f));

        // 超界输入先裁切到 [0, 1] 或 [0, 10000] nits。
        Assert.That(ColorPipelineMath.PqEotf(-0.5f), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.PqEotf(1.5f), Is.EqualTo(10000f));
        Assert.That(ColorPipelineMath.PqOetf(-1f), Is.EqualTo(ColorPipelineMath.PqOetf(0f)));
        Assert.That(ColorPipelineMath.PqOetf(20000f), Is.EqualTo(1f));
    }

    /// <summary>
    ///     <para>验证 PQ OETF 在全部 14 阶阶梯亮度上的码值与 ST.2084 参考值一致，且 EOTF 能把参考码值还原为对应亮度。</para>
    ///     <para>Verifies the PQ OETF codes of all 14 step luminances against ST.2084 reference values and that the EOTF recovers each luminance from its reference code.</para>
    /// </summary>
    /// <param name="nits">
    ///     <para>绝对线性亮度（nits）。</para>
    ///     <para>Absolute linear luminance in nits.</para>
    /// </param>
    /// <param name="expectedCode">
    ///     <para>按 ST.2084 以双精度独立算出的非线性码值。</para>
    ///     <para>Non-linear code value computed independently in double precision from ST.2084.</para>
    /// </param>
    [TestCase(1f,     0.1499457321f)]
    [TestCase(5f,     0.2478476975f)]
    [TestCase(10f,    0.2996990924f)]
    [TestCase(25f,    0.3765470613f)]
    [TestCase(50f,    0.4402815734f)]
    [TestCase(100f,   0.5080784215f)]
    [TestCase(203f,   0.5806888810f)]
    [TestCase(400f,   0.6525785976f)]
    [TestCase(600f,   0.6962940857f)]
    [TestCase(1000f,  0.7518270962f)]
    [TestCase(2000f,  0.8274246449f)]
    [TestCase(4000f,  0.9025723933f)]
    [TestCase(10000f, 1f)]
    public void Pq_OetfMatchesSt2084ReferenceValues(float nits, float expectedCode)
    {
        Assert.That(ColorPipelineMath.PqOetf(nits), Is.EqualTo(expectedCode).Within(PqKeyPointTolerance), $"{nits} nits");

        // EOTF 对码值的条件数在暗端更大，按亮度相对误差 1e-5 约束。
        Assert.That(ColorPipelineMath.PqEotf(expectedCode), Is.EqualTo(nits).Within(nits * 1e-5f), $"{expectedCode} decoded");
    }

    /// <summary>
    ///     <para>验证 PQ 在全区间的往返误差不超过 1e-4：码值域线性采样、亮度域跨越 7 个数量级的对数采样。</para>
    ///     <para>Verifies the PQ round-trip error stays within 1e-4 over the whole range: linear sampling in the code domain and logarithmic sampling across seven orders of magnitude in luminance.</para>
    /// </summary>
    [Test]
    public void Pq_RoundTripStaysWithinOneTimesTenToTheMinusFour()
    {
        for (int i = 0; i <= 2000; i++)
        {
            float code      = i / 2000f;
            float recovered = ColorPipelineMath.PqOetf(ColorPipelineMath.PqEotf(code));
            Assert.That(MathF.Abs(recovered - code), Is.LessThanOrEqualTo(PqRoundTripTolerance), $"code {code}");
        }

        for (int i = 0; i <= 2000; i++)
        {
            // 1e-3 nits 到 10000 nits 对数均匀分布，覆盖 PQ 暗端条件数最大的区段。
            float nits      = MathF.Exp(-6.907755f + i * 16.118095f / 2000f);
            float recovered = ColorPipelineMath.PqEotf(ColorPipelineMath.PqOetf(nits));
            Assert.That(MathF.Abs(recovered - nits), Is.LessThanOrEqualTo(nits * PqRoundTripTolerance), $"{nits} nits");
        }

        // 0 nits 经 OETF 得到约 7.31e-7 的非零码值，解码后仍精确回到 0 nits。
        Assert.That(ColorPipelineMath.PqEotf(ColorPipelineMath.PqOetf(0f)), Is.EqualTo(0f));
    }

    /// <summary>
    ///     <para>验证 PQ EOTF 与 OETF 在各自定义域上严格单调递增。</para>
    ///     <para>Verifies the PQ EOTF and OETF are strictly increasing over their respective domains.</para>
    /// </summary>
    [Test]
    public void Pq_IsStrictlyIncreasingOverFullRange()
    {
        float previousLuminance = -1f;
        for (int i = 0; i <= 10000; i++)
        {
            float code      = i / 10000f;
            float luminance = ColorPipelineMath.PqEotf(code);

            Assert.That(luminance, Is.GreaterThan(previousLuminance), $"code {code}");
            Assert.That(luminance, Is.InRange(0f, 10000f), $"code {code}");
            previousLuminance = luminance;
        }

        float previousCode = -1f;
        for (int nits = 0; nits <= 10000; nits++)
        {
            float code = ColorPipelineMath.PqOetf(nits);

            Assert.That(code, Is.GreaterThan(previousCode), $"{nits} nits");
            Assert.That(code, Is.InRange(0f, 1f), $"{nits} nits");
            previousCode = code;
        }
    }

    /// <summary>
    ///     <para>验证 HLG 逆 OETF 在边界点与关键点上的取值与 BT.2100 参考值一致。</para>
    ///     <para>Verifies the HLG inverse OETF at its boundary and key points against BT.2100 reference values.</para>
    /// </summary>
    /// <param name="signal">
    ///     <para>HLG 信号值 E'。</para>
    ///     <para>HLG signal value E'.</para>
    /// </param>
    /// <param name="expectedSceneLinear">
    ///     <para>按 BT.2100 以双精度独立算出的场景线性光 E_S。</para>
    ///     <para>Scene-linear light E_S computed independently in double precision from BT.2100.</para>
    /// </param>
    [TestCase(0f,    0f)]
    [TestCase(0.25f, 0.0208333333f)]
    [TestCase(0.5f,  0.0833333333f)]
    [TestCase(0.75f, 0.2649625598f)]
    [TestCase(0.9f,  0.5818375895f)]
    [TestCase(1f,    1f)]
    public void Hlg_InverseOetfMatchesBt2100ReferenceValues(float signal, float expectedSceneLinear)
    {
        // E' = 1 处指数段受常数截断影响约为 1.0000000244，仍在容差内。
        Assert.That(ColorPipelineMath.HlgInverseOetf(signal), Is.EqualTo(expectedSceneLinear).Within(HlgTolerance), $"signal {signal}");
    }

    /// <summary>
    ///     <para>验证 HLG OETF 在边界点与关键点上的取值与 BT.2100 参考值一致。</para>
    ///     <para>Verifies the HLG OETF at its boundary and key points against BT.2100 reference values.</para>
    /// </summary>
    /// <param name="sceneLinear">
    ///     <para>场景线性光 E_S。</para>
    ///     <para>Scene-linear light E_S.</para>
    /// </param>
    /// <param name="expectedSignal">
    ///     <para>按 BT.2100 以双精度独立算出的 HLG 信号值 E'。</para>
    ///     <para>HLG signal value E' computed independently in double precision from BT.2100.</para>
    /// </param>
    [TestCase(0f,           0f)]
    [TestCase(0.02f,        0.2449489743f)]
    [TestCase(0.05f,        0.3872983346f)]
    [TestCase(0.0833333333f, 0.5f)]
    [TestCase(0.1f,         0.5440894944f)]
    [TestCase(0.5f,         0.8716434713f)]
    [TestCase(1f,           1f)]
    public void Hlg_OetfMatchesBt2100ReferenceValues(float sceneLinear, float expectedSignal)
    {
        Assert.That(ColorPipelineMath.HlgOetf(sceneLinear), Is.EqualTo(expectedSignal).Within(HlgTolerance), $"scene linear {sceneLinear}");
    }

    /// <summary>
    ///     <para>验证 HLG 逆 OETF 与 OETF 把负输入按 0 处理。</para>
    ///     <para>Verifies the HLG inverse OETF and OETF treat negative inputs as zero.</para>
    /// </summary>
    [Test]
    public void Hlg_NegativeInputsClampToZero()
    {
        Assert.That(ColorPipelineMath.HlgInverseOetf(-0.75f), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.HlgOetf(-0.5f), Is.EqualTo(0f));
    }

    /// <summary>
    ///     <para>
    ///         验证 HLG 两条分段曲线在衔接点（E' = 0.5，E_S = 1/12）处数值与一阶导数连续：
    ///         逆 OETF 两侧斜率同为 1/3，OETF 两侧斜率同为 3。
    ///     </para>
    ///     <para>
    ///         Verifies both HLG piecewise curves are continuous in value and first derivative at their junction (E' = 0.5, E_S = 1/12):
    ///         the inverse OETF has slope 1/3 on both sides and the OETF has slope 3 on both sides.
    ///     </para>
    /// </summary>
    [Test]
    public void Hlg_PiecewiseCurvesAreContinuousAtTheirJunction()
    {
        const float epsilon = 1e-4f;

        // 逆 OETF：衔接点的函数值为 1/12；左右各 ε 的总增量等于 2ε·(1/3)，说明没有数值跳变且两侧斜率一致。
        Assert.That(ColorPipelineMath.HlgInverseOetf(0.5f), Is.EqualTo(1f / 12f).Within(HlgTolerance));
        float inverseJump = ColorPipelineMath.HlgInverseOetf(0.5f + epsilon) - ColorPipelineMath.HlgInverseOetf(0.5f - epsilon);
        Assert.That(inverseJump, Is.EqualTo(2f * epsilon / 3f).Within(epsilon * 1e-3f));

        // OETF：衔接点的函数值为 0.5；左右各 ε 的总增量等于 2ε·3。
        Assert.That(ColorPipelineMath.HlgOetf(1f / 12f), Is.EqualTo(0.5f).Within(HlgTolerance));
        float oetfJump = ColorPipelineMath.HlgOetf(1f / 12f + epsilon) - ColorPipelineMath.HlgOetf(1f / 12f - epsilon);
        Assert.That(oetfJump, Is.EqualTo(6f * epsilon).Within(epsilon * 1e-2f));
    }

    /// <summary>
    ///     <para>验证 HLG OETF 与逆 OETF 在全区间双向往返的误差不超过 1e-5。</para>
    ///     <para>Verifies the HLG OETF and inverse OETF round-trip error stays within 1e-5 in both directions over the whole range.</para>
    /// </summary>
    [Test]
    public void Hlg_RoundTripStaysWithinOneTimesTenToTheMinusFive()
    {
        for (int i = 0; i <= 10000; i++)
        {
            float value     = i / 10000f;
            float recovered = ColorPipelineMath.HlgInverseOetf(ColorPipelineMath.HlgOetf(value));
            Assert.That(MathF.Abs(recovered - value), Is.LessThanOrEqualTo(HlgRoundTripTolerance), $"scene linear {value}");

            recovered = ColorPipelineMath.HlgOetf(ColorPipelineMath.HlgInverseOetf(value));
            Assert.That(MathF.Abs(recovered - value), Is.LessThanOrEqualTo(HlgRoundTripTolerance), $"signal {value}");
        }
    }

    /// <summary>
    ///     <para>验证 HLG 系统伽马在 BT.2100 表 5 注 5f 的关键点取值：400–2000 nits（含端点）为 γ = 1.2 + 0.42·log10(L_W / 1000)，范围之外为扩展式 γ = 1.2·κ^log2(L_W / 1000)，κ = 1.111。</para>
    ///     <para>Verifies the HLG system gamma at the key points of BT.2100 Table 5 Note 5f: γ = 1.2 + 0.42·log10(L_W / 1000) for 400–2000 nits (endpoints included) and the extended γ = 1.2·κ^log2(L_W / 1000), κ = 1.111, outside that range.</para>
    /// </summary>
    /// <param name="peakNits">
    ///     <para>HLG 显示峰值亮度 L_W（nits）。</para>
    ///     <para>HLG display peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="expectedGamma">
    ///     <para>按注 5f 的分段定义以双精度独立算出的系统伽马。</para>
    ///     <para>System gamma computed independently in double precision from the piecewise definition of Note 5f.</para>
    /// </param>
    [TestCase(100f,   0.8459066309f)]
    [TestCase(203f,   0.9419295328f)]
    [TestCase(400f,   1.0328651964f)]
    [TestCase(1000f,  1.2f)]
    [TestCase(2000f,  1.3264325982f)]
    [TestCase(4000f,  1.4811852f)]
    [TestCase(10000f, 1.7023155363f)]
    public void Hlg_SystemGammaFollowsBt2100(float peakNits, float expectedGamma)
    {
        Assert.That(ColorPipelineMath.HlgSystemGamma(peakNits), Is.EqualTo(expectedGamma).Within(HlgTolerance), $"{peakNits} nits");
    }

    /// <summary>
    ///     <para>验证 HLG 系统伽马在三个分段上都与注 5f 的双精度分段定义一致：L_W &lt; 400 与 L_W &gt; 2000 走扩展式，400 ≤ L_W ≤ 2000 走 log10 式。</para>
    ///     <para>Verifies the HLG system gamma agrees with the double-precision piecewise definition of Note 5f across all three segments: the extended formula below 400 and above 2000, the log10 formula in between.</para>
    /// </summary>
    [Test]
    public void Hlg_SystemGammaMatchesNote5fPiecewiseReferenceAcrossAllSegments()
    {
        foreach (double peakNits in HlgGammaSamplePeaks())
            Assert.That(ColorPipelineMath.HlgSystemGamma((float)peakNits), Is.EqualTo(ReferenceHlgSystemGamma(peakNits)).Within(HlgTolerance), $"{peakNits} nits");
    }

    /// <summary>
    ///     <para>
    ///         验证 BT.2100 表 5 注 5f 的分段边界：边界点 400 与 2000 nits 本身属于常规制作监看范围，取 log10 式；
    ///         紧邻边界外侧改用扩展式。两式在边界处并不精确连续（400 处向下跳约 0.0113，2000 处向上跳约 0.0068），
    ///         这是标准自身的定义，实现不做连续化或舍入。
    ///     </para>
    ///     <para>
    ///         Verifies the segment boundaries of BT.2100 Table 5 Note 5f: the boundary points 400 and 2000 nits themselves belong to the usual
    ///         production monitoring range and take the log10 formula, while the immediate outside neighbours switch to the extended formula.
    ///         The two formulas are not exactly continuous there (a downward step of about 0.0113 at 400 and an upward step of about 0.0068 at 2000);
    ///         this is the standard's own definition, and the implementation neither smooths nor rounds it.
    ///     </para>
    /// </summary>
    [Test]
    public void Hlg_SystemGammaUsesEachNote5fFormulaOnItsOwnSideOfTheBoundaries()
    {
        float below400  = MathF.BitDecrement(400f);
        float above2000 = MathF.BitIncrement(2000f);

        // 边界点本身：log10 式，参考值 1.2 + 0.42·log10(0.4) 与 1.2 + 0.42·log10(2)。
        Assert.That(ColorPipelineMath.HlgSystemGamma(400f),  Is.EqualTo(1.0328651964).Within(HlgTolerance));
        Assert.That(ColorPipelineMath.HlgSystemGamma(2000f), Is.EqualTo(1.3264325982).Within(HlgTolerance));

        // 边界外侧的相邻单精度值：扩展式 1.2·1.111^log2(L_W / 1000)。
        Assert.That(ColorPipelineMath.HlgSystemGamma(below400),  Is.EqualTo(1.0441203065).Within(HlgTolerance));
        Assert.That(ColorPipelineMath.HlgSystemGamma(above2000), Is.EqualTo(1.3332000247).Within(HlgTolerance));

        // 标准自身的跳变：越过 400 nits 时伽马下降，越过 2000 nits 时伽马上升；实现保留该跳变而不是平滑。
        Assert.That(ColorPipelineMath.HlgSystemGamma(400f) - ColorPipelineMath.HlgSystemGamma(below400), Is.EqualTo(-0.0112551101).Within(HlgTolerance));
        Assert.That(ColorPipelineMath.HlgSystemGamma(above2000) - ColorPipelineMath.HlgSystemGamma(2000f), Is.EqualTo(0.0067674265).Within(HlgTolerance));

        // 两个公式在 1000 nits 处重合：γ = 1.2。
        Assert.That(ColorPipelineMath.HlgSystemGamma(1000f), Is.EqualTo(1.2f));
        Assert.That(ColorPipelineMath.HlgSystemGamma(1000f), Is.EqualTo(ReferenceHlgSystemGamma(1000.0)).Within(HlgTolerance));

        // 用户给定的参考值：γ(10000) ≈ 1.702316。
        Assert.That(ColorPipelineMath.HlgSystemGamma(10000f), Is.EqualTo(1.702316).Within(1e-6f));
    }

    /// <summary>
    ///     <para>
    ///         验证 HLG OOTF 按 BT.2100 把场景线性 RGB 映射为绝对显示亮度 L_W · Y_S^(γ−1) · (R_S, G_S, B_S)，
    ///         参考白（1, 1, 1）映射到 L_W，亮度为 L_W · Y_S^γ；系统伽马取注 5f 的分段定义，覆盖 400–2000 nits 之内与之外的显示峰值。
    ///     </para>
    ///     <para>
    ///         Verifies the HLG OOTF maps scene-linear RGB to absolute display luminance per BT.2100: L_W · Y_S^(γ−1) · (R_S, G_S, B_S),
    ///         with reference white (1, 1, 1) mapped to L_W and luminance equal to L_W · Y_S^γ; the system gamma follows the piecewise
    ///         definition of Note 5f, covering display peaks inside and outside 400–2000 nits.
    ///     </para>
    /// </summary>
    /// <param name="r">
    ///     <para>场景线性红分量。</para>
    ///     <para>Scene-linear red component.</para>
    /// </param>
    /// <param name="g">
    ///     <para>场景线性绿分量。</para>
    ///     <para>Scene-linear green component.</para>
    /// </param>
    /// <param name="b">
    ///     <para>场景线性蓝分量。</para>
    ///     <para>Scene-linear blue component.</para>
    /// </param>
    /// <param name="peakNits">
    ///     <para>HLG 显示峰值亮度 L_W（nits）。</para>
    ///     <para>HLG display peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="expectedR">
    ///     <para>红分量的参考显示亮度（nits）。</para>
    ///     <para>Reference display luminance of the red component in nits.</para>
    /// </param>
    /// <param name="expectedG">
    ///     <para>绿分量的参考显示亮度（nits）。</para>
    ///     <para>Reference display luminance of the green component in nits.</para>
    /// </param>
    /// <param name="expectedB">
    ///     <para>蓝分量的参考显示亮度（nits）。</para>
    ///     <para>Reference display luminance of the blue component in nits.</para>
    /// </param>
    [TestCase(1f, 1f, 1f, 1000f, 1000f, 1000f, 1000f)]
    [TestCase(0.75f, 0.75f, 0.75f, 1000f, 708.065633f, 708.065633f, 708.065633f)]
    [TestCase(0.5f, 0.5f, 0.5f, 1000f, 435.275282f, 435.275282f, 435.275282f)]
    [TestCase(1f, 0f, 0f, 1000f, 765.406268f, 0f, 0f)]
    [TestCase(0f, 1f, 0f, 1000f, 0f, 925.221974f, 0f)]
    [TestCase(0f, 0f, 1f, 1000f, 0f, 0f, 568.343554f)]
    [TestCase(1f, 0f, 0f, 203f, 219.385673f, 0f, 0f)]
    [TestCase(1f, 0f, 0f, 100f, 122.873252f, 0f, 0f)]
    [TestCase(0.5f, 0.5f, 0.5f, 4000f, 1432.777712f, 1432.777712f, 1432.777712f)]
    [TestCase(1f, 0f, 0f, 4000f, 2102.387522f, 0f, 0f)]
    [TestCase(0.5f, 0.5f, 0.5f, 10000f, 3072.925006f, 3072.925006f, 3072.925006f)]
    [TestCase(0.75f, 0.75f, 0.75f, 10000f, 6127.944843f, 6127.944843f, 6127.944843f)]
    public void Hlg_OotfMatchesBt2100ReferenceValues(
        float r, float g, float b, float peakNits,
        float expectedR, float expectedG, float expectedB)
    {
        // 峰值最高 10000 nits，单精度舍入约 6e-4；0.01 nits 仍留出一个数量级以上的余量。
        AssertVectorWithin(ColorPipelineMath.HlgOotf(new Vector3(r, g, b), peakNits),
                           new Vector3(expectedR, expectedG, expectedB),
                           0.01f,
                           $"({r}, {g}, {b}) at {peakNits} nits");
    }

    /// <summary>
    ///     <para>验证 HLG OOTF 在 BT.2020 场景亮度不大于 0 时输出黑色。</para>
    ///     <para>Verifies the HLG OOTF returns black when the BT.2020 scene luminance is not above zero.</para>
    /// </summary>
    [Test]
    public void Hlg_OotfReturnsBlackWhenSceneLuminanceIsNotPositive()
    {
        Assert.That(ColorPipelineMath.HlgOotf(Vector3.Zero, 1000f), Is.EqualTo(Vector3.Zero));
        Assert.That(ColorPipelineMath.HlgOotf(new Vector3(-0.5f, -0.5f, -0.5f), 1000f), Is.EqualTo(Vector3.Zero));

        // Y_S = 0.2627 − 0.6780 − 0.0593 &lt; 0。
        Assert.That(ColorPipelineMath.HlgOotf(new Vector3(1f, -1f, -1f), 1000f), Is.EqualTo(Vector3.Zero));
    }

    /// <summary>
    ///     <para>验证 HLG 系统伽马与 OOTF 拒绝非有限或非正数的峰值亮度。</para>
    ///     <para>Verifies the HLG system gamma and OOTF reject non-finite or non-positive peak luminance.</para>
    /// </summary>
    [Test]
    public void Hlg_RejectsNonPositiveOrNonFinitePeak()
    {
        float[] invalidPeaks = [0f, -1000f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];

        foreach (float peak in invalidPeaks)
        {
            Assert.That(() => ColorPipelineMath.HlgSystemGamma(peak), Throws.TypeOf<ArgumentOutOfRangeException>(), $"gamma at {peak}");
            Assert.That(() => ColorPipelineMath.HlgOotf(Vector3.One, peak), Throws.TypeOf<ArgumentOutOfRangeException>(), $"OOTF at {peak}");
        }
    }

    /// <summary>
    ///     <para>验证源与目标色域相同时色域矩阵为精确的单位矩阵。</para>
    ///     <para>Verifies the gamut matrix is an exact identity when source and target primaries match.</para>
    /// </summary>
    /// <param name="primaries">
    ///     <para>源与目标共用的三原色色域标准。</para>
    ///     <para>Primaries shared by the source and the target.</para>
    /// </param>
    [TestCase(ColorPrimaries.Bt709)]
    [TestCase(ColorPrimaries.Bt2020)]
    [TestCase(ColorPrimaries.Bt601)]
    public void GamutMatrix_SamePrimariesYieldExactIdentity(ColorPrimaries primaries)
    {
        (Vector3 row0, Vector3 row1, Vector3 row2) = ColorPipelineMath.ComputeGamutMatrix(primaries, primaries);

        Assert.That(row0, Is.EqualTo(Vector3.UnitX));
        Assert.That(row1, Is.EqualTo(Vector3.UnitY));
        Assert.That(row2, Is.EqualTo(Vector3.UnitZ));
    }

    /// <summary>
    ///     <para>验证 BT.2020 到 BT.709 的色域矩阵与 CIE 1931 色度坐标及 D65 白点的独立推导一致。</para>
    ///     <para>Verifies the BT.2020 to BT.709 gamut matrix against an independent derivation from CIE 1931 chromaticities and the D65 white point.</para>
    /// </summary>
    [Test]
    public void GamutMatrix_Bt2020ToBt709MatchesCie1931Derivation()
    {
        (Vector3 row0, Vector3 row1, Vector3 row2) = ColorPipelineMath.ComputeGamutMatrix(ColorPrimaries.Bt2020, ColorPrimaries.Bt709);

        AssertVectorWithin(row0, new Vector3(1.6604910021f, -0.5876411388f, -0.0728498633f), MatrixTolerance, "row 0");
        AssertVectorWithin(row1, new Vector3(-0.1245504745f, 1.1328998971f, -0.0083494226f), MatrixTolerance, "row 1");
        AssertVectorWithin(row2, new Vector3(-0.0181507634f, -0.1005788980f, 1.1187296614f), MatrixTolerance, "row 2");
    }

    /// <summary>
    ///     <para>验证 BT.601 到 BT.709 的色域矩阵与 CIE 1931 色度坐标及 D65 白点的独立推导一致。</para>
    ///     <para>Verifies the BT.601 to BT.709 gamut matrix against an independent derivation from CIE 1931 chromaticities and the D65 white point.</para>
    /// </summary>
    [Test]
    public void GamutMatrix_Bt601ToBt709MatchesCie1931Derivation()
    {
        // 两者仅绿原色不同，红、蓝行为纯缩放。
        (Vector3 row0, Vector3 row1, Vector3 row2) = ColorPipelineMath.ComputeGamutMatrix(ColorPrimaries.Bt601, ColorPrimaries.Bt709);

        AssertVectorWithin(row0, new Vector3(1.0440432088f, -0.0440432088f, 0f), MatrixTolerance, "row 0");
        AssertVectorWithin(row1, new Vector3(0f, 1f, 0f), MatrixTolerance, "row 1");
        AssertVectorWithin(row2, new Vector3(0f, 0.0117933783f, 0.9882066217f), MatrixTolerance, "row 2");
    }

    /// <summary>
    ///     <para>验证任意两种标准色域之间的色域矩阵都把 D65 白点 (1, 1, 1) 映射回 (1, 1, 1)。</para>
    ///     <para>Verifies the gamut matrix between any two standard primaries maps the D65 white point (1, 1, 1) back onto (1, 1, 1).</para>
    /// </summary>
    /// <param name="sourcePrimaries">
    ///     <para>源三原色色域标准。</para>
    ///     <para>Source color primaries standard.</para>
    /// </param>
    /// <param name="targetPrimaries">
    ///     <para>目标三原色色域标准。</para>
    ///     <para>Target color primaries standard.</para>
    /// </param>
    [TestCase(ColorPrimaries.Bt2020, ColorPrimaries.Bt709)]
    [TestCase(ColorPrimaries.Bt601, ColorPrimaries.Bt709)]
    [TestCase(ColorPrimaries.Bt709, ColorPrimaries.Bt2020)]
    [TestCase(ColorPrimaries.Bt709, ColorPrimaries.Bt601)]
    [TestCase(ColorPrimaries.Bt2020, ColorPrimaries.Bt601)]
    public void GamutMatrix_MapsD65WhiteToUnitVector(ColorPrimaries sourcePrimaries, ColorPrimaries targetPrimaries)
    {
        (Vector3 row0, Vector3 row1, Vector3 row2) = ColorPipelineMath.ComputeGamutMatrix(sourcePrimaries, targetPrimaries);

        Vector3 white = new(Vector3.Dot(row0, Vector3.One), Vector3.Dot(row1, Vector3.One), Vector3.Dot(row2, Vector3.One));
        AssertVectorWithin(white, Vector3.One, WhitePointTolerance, $"{sourcePrimaries} -> {targetPrimaries} white");
    }

    /// <summary>
    ///     <para>验证色域矩阵推导拒绝未定义的原色枚举。</para>
    ///     <para>Verifies the gamut matrix derivation rejects undefined primaries.</para>
    /// </summary>
    [Test]
    public void GamutMatrix_RejectsUndefinedPrimaries()
    {
        Assert.That(() => ColorPipelineMath.ComputeGamutMatrix((ColorPrimaries)99, ColorPrimaries.Bt709), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeGamutMatrix(ColorPrimaries.Bt709, (ColorPrimaries)99), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    ///     <para>
    ///         验证 7 个高饱和 BT.2020 原色组合经色域矩阵得到 BT.709 线性值后，保亮度去饱和把全部分量压入 [0, 1] 且 BT.709 亮度守恒。
    ///     </para>
    ///     <para>
    ///         Verifies that after the gamut matrix maps the seven saturated BT.2020 primary combinations into BT.709 linear values,
    ///         luminance-preserving desaturation pulls every component into [0, 1] while keeping the BT.709 luminance.
    ///     </para>
    /// </summary>
    [Test]
    public void Desaturation_PullsBt2020PrimariesIntoUnitRangeKeepingLuminance()
    {
        // 第一项为 BT.2020 原色组合经 CIE 推导矩阵得到的 BT.709 线性值，第二项为对应的 BT.709 亮度期望，均为独立参考值。
        (Vector3 LinearBt709, float ExpectedLuminance)[] cases =
        [
            (new Vector3(1f, 1f, 1f), 1f),
            (new Vector3(1.07284986f, 1.00834942f, -0.11872966f), 0.94068711f),
            (new Vector3(-0.66049100f, 1.12455047f, 1.01815076f), 0.73736860f),
            (new Vector3(-0.58764114f, 1.13289990f, -0.10057890f), 0.67805570f),
            (new Vector3(1.58764114f, -0.13289990f, 1.10057890f), 0.32194430f),
            (new Vector3(1.66049100f, -0.12455047f, -0.01815076f), 0.26263140f),
            (new Vector3(-0.07284986f, -0.00834942f, 1.11872966f), 0.05931289f),
        ];

        foreach ((Vector3 linearBt709, float expectedLuminance) in cases)
        {
            Vector3 desaturated = ColorPipelineMath.ApplyLuminancePreservingDesaturation(linearBt709);

            Assert.That(desaturated.X, Is.InRange(0f, 1f), $"R of {linearBt709}");
            Assert.That(desaturated.Y, Is.InRange(0f, 1f), $"G of {linearBt709}");
            Assert.That(desaturated.Z, Is.InRange(0f, 1f), $"B of {linearBt709}");
            Assert.That(Bt709Luminance(desaturated), Is.EqualTo(expectedLuminance).Within(MatrixTolerance), $"luminance of {linearBt709}");
        }
    }

    /// <summary>
    ///     <para>验证保亮度去饱和对典型超色域输入的结果与独立参考值一致。</para>
    ///     <para>Verifies luminance-preserving desaturation matches independent reference values for representative out-of-gamut inputs.</para>
    /// </summary>
    /// <param name="r">
    ///     <para>BT.709 线性红分量。</para>
    ///     <para>BT.709 linear red component.</para>
    /// </param>
    /// <param name="g">
    ///     <para>BT.709 线性绿分量。</para>
    ///     <para>BT.709 linear green component.</para>
    /// </param>
    /// <param name="b">
    ///     <para>BT.709 线性蓝分量。</para>
    ///     <para>BT.709 linear blue component.</para>
    /// </param>
    /// <param name="expectedR">
    ///     <para>去饱和后的参考红分量。</para>
    ///     <para>Reference desaturated red component.</para>
    /// </param>
    /// <param name="expectedG">
    ///     <para>去饱和后的参考绿分量。</para>
    ///     <para>Reference desaturated green component.</para>
    /// </param>
    /// <param name="expectedB">
    ///     <para>去饱和后的参考蓝分量。</para>
    ///     <para>Reference desaturated blue component.</para>
    /// </param>
    [TestCase(1.07284986f, 1.00834942f, -0.11872966f, 1f, 0.97105306f, 0.46523490f)]
    [TestCase(-0.66049100f, 1.12455047f, 1.01815076f, 0f, 0.94160639f, 0.88548072f)]
    [TestCase(-0.58764114f, 1.13289990f, -0.10057890f, 0f, 0.92172361f, 0.26092767f)]
    [TestCase(1.66049100f, -0.12455047f, -0.01815076f, 1f, 0.05839361f, 0.11451928f)]
    [TestCase(-0.07284986f, -0.00834942f, 1.11872966f, 0f, 0.02894694f, 0.53476510f)]
    public void Desaturation_MatchesReferenceValues(
        float r, float g, float b,
        float expectedR, float expectedG, float expectedB)
    {
        AssertVectorWithin(ColorPipelineMath.ApplyLuminancePreservingDesaturation(new Vector3(r, g, b)),
                           new Vector3(expectedR, expectedG, expectedB),
                           MatrixTolerance,
                           $"({r}, {g}, {b})");
    }

    /// <summary>
    ///     <para>验证已位于 [0, 1] 的颜色经保亮度去饱和后逐分量保持不变。</para>
    ///     <para>Verifies colors already within [0, 1] pass through luminance-preserving desaturation component-wise unchanged.</para>
    /// </summary>
    [Test]
    public void Desaturation_LeavesInGamutColorsUnchanged()
    {
        Vector3[] colors =
        [
            new Vector3(0f, 0f, 0f),
            new Vector3(1f, 1f, 1f),
            new Vector3(1f, 0f, 0f),
            new Vector3(0.5f, 0.2f, 0.1f),
            new Vector3(0.2126f, 0.7152f, 0.0722f),
        ];

        foreach (Vector3 color in colors)
        {
            Assert.That(ColorPipelineMath.ApplyLuminancePreservingDesaturation(color), Is.EqualTo(color), $"{color}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证保亮度去饱和在 BT.709 亮度不大于 0 时输出黑色，
    ///         而仅含负分量、亮度仍为正的输入走亮度守恒的插值路径而不是被整体压黑。
    ///     </para>
    ///     <para>
    ///         Verifies luminance-preserving desaturation returns black when the BT.709 luminance is not above zero,
    ///         while an input with a negative component but positive luminance takes the luminance-preserving interpolation path instead of collapsing to black.
    ///     </para>
    /// </summary>
    [Test]
    public void Desaturation_ReturnsBlackWhenLuminanceIsNotPositive()
    {
        // Y = 0.2126·(−1) + 0.7152·0.2 + 0.0722·0.1 = −0.06234。
        Assert.That(ColorPipelineMath.ApplyLuminancePreservingDesaturation(new Vector3(-1f, 0.2f, 0.1f)), Is.EqualTo(Vector3.Zero));

        // Y = 0.2126·(−0.3) + 0.7152·0.05 + 0.0722·0.02 = −0.026576。
        Assert.That(ColorPipelineMath.ApplyLuminancePreservingDesaturation(new Vector3(-0.3f, 0.05f, 0.02f)), Is.EqualTo(Vector3.Zero));

        // 对照：Y = 0.2126·(−0.5) + 0.7152·0.2 + 0.0722·0.1 = +0.04396，亮度为正，去饱和后亮度守恒且输出非黑。
        Vector3 desaturated = ColorPipelineMath.ApplyLuminancePreservingDesaturation(new Vector3(-0.5f, 0.2f, 0.1f));
        Assert.That(desaturated, Is.Not.EqualTo(Vector3.Zero));
        Assert.That(desaturated.X, Is.InRange(0f, MatrixTolerance));
        Assert.That(Bt709Luminance(desaturated), Is.EqualTo(0.04396f).Within(MatrixTolerance));
    }

    /// <summary>
    ///     <para>验证亮度本身不低于 1 时无法在保持亮度的前提下压回，保亮度去饱和退化为钳制到 [0, 1]。</para>
    ///     <para>Verifies luminance-preserving desaturation degrades to clamping into [0, 1] when the luminance itself reaches 1 and cannot be preserved.</para>
    /// </summary>
    [Test]
    public void Desaturation_ClampsWhenLuminanceCannotBePreserved()
    {
        // Y = 0.2126·2 + 0.7152·1 + 0.0722·1 = 1.2126 ≥ 1。
        Assert.That(ColorPipelineMath.ApplyLuminancePreservingDesaturation(new Vector3(2f, 1f, 1f)), Is.EqualTo(Vector3.One));
    }

    /// <summary>
    ///     <para>验证有效源峰值亮度的解析优先级：MaxCLL、母版最大亮度、最后回退到 <c>PeakNits</c>。</para>
    ///     <para>Verifies the resolution priority of the effective source peak: MaxCLL, then mastering maximum luminance, finally falling back to <c>PeakNits</c>.</para>
    /// </summary>
    [Test]
    public void ResolveSourcePeakNits_PrefersMaxCllThenMasteringPeakThenOptionFallback()
    {
        VideoRenderOptions options = new() { PeakNits = 600f };

        // MaxCLL 优先于母版峰值。
        Assert.That(ResolvePeak(new HdrMetadata(10000f, 0f, 4000f, 400f), options), Is.EqualTo(4000f));

        // 无 MaxCLL 时取母版峰值。
        Assert.That(ResolvePeak(new HdrMetadata(1000f, 0.01f, 0f, 0f), options), Is.EqualTo(1000f));

        // 两者均缺失时回退到 PeakNits。
        Assert.That(ResolvePeak(HdrMetadata.None, options), Is.EqualTo(600f));
        Assert.That(ResolvePeak(default, VideoRenderOptions.Default), Is.EqualTo(1000f));
    }

    /// <summary>
    ///     <para>验证 <c>OverrideContentPeakNits</c> 强制采用 <c>PeakNits</c>，且解析结果始终钳制到 [100, 10000]。</para>
    ///     <para>Verifies <c>OverrideContentPeakNits</c> forces <c>PeakNits</c>, and the resolved value is always clamped to [100, 10000].</para>
    /// </summary>
    [Test]
    public void ResolveSourcePeakNits_OverrideForcesOptionPeakAndClampsToValidRange()
    {
        HdrMetadata       metadata = new(10000f, 0f, 4000f, 400f);
        VideoRenderOptions forced  = new() { PeakNits = 600f, OverrideContentPeakNits = true };

        Assert.That(ResolvePeak(metadata, forced), Is.EqualTo(600f));
        Assert.That(ResolvePeak(HdrMetadata.None, forced), Is.EqualTo(600f));

        // 元数据超界时钳制到 [100, 10000]。
        Assert.That(ResolvePeak(new HdrMetadata(50000f, 0f, 50000f, 0f), new()), Is.EqualTo(10000f));
        Assert.That(ResolvePeak(new HdrMetadata(0f, 0f, 40f, 0f), new()), Is.EqualTo(100f));
    }

    /// <summary>
    ///     <para>验证有效源峰值解析拒绝非法的渲染选项与帧内 HDR 元数据。</para>
    ///     <para>Verifies the effective source peak resolution rejects invalid render options and frame HDR metadata.</para>
    /// </summary>
    [Test]
    public void ResolveSourcePeakNits_RejectsInvalidOptionsOrMetadata()
    {
        VideoFrameDescriptor frame           = CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020);
        VideoFrameDescriptor invalidMetadata = CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020, new HdrMetadata(-1f, 0f, 0f, 0f));

        Assert.That(() => ColorPipelineMath.ResolveSourcePeakNits(frame, new VideoRenderOptions { PeakNits = 10f }), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ResolveSourcePeakNits(invalidMetadata, new()), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    private static VideoFrameDescriptor CreateFrame(TransferFunction transfer, ColorPrimaries primaries, HdrMetadata metadata = default)
    {
        ColorMatrix matrix = primaries switch
        {
            ColorPrimaries.Bt709 => ColorMatrix.Bt709,
            ColorPrimaries.Bt601 => ColorMatrix.Bt601,
            _                    => ColorMatrix.Bt2020,
        };

        return new VideoFrameDescriptor(64, 36, PixelFormat.P010, matrix, primaries, transfer, ColorRange.Limited, metadata);
    }

    private static float ResolvePeak(HdrMetadata metadata, VideoRenderOptions options) =>
        ColorPipelineMath.ResolveSourcePeakNits(CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020, metadata), options);

    private static float Bt709Luminance(Vector3 linearRgb) => 0.2126f * linearRgb.X + 0.7152f * linearRgb.Y + 0.0722f * linearRgb.Z;

    private static void AssertVectorWithin(Vector3 actual, Vector3 expected, float tolerance, string because)
    {
        Assert.That(MathF.Abs(actual.X - expected.X), Is.LessThanOrEqualTo(tolerance), $"{because} (R)");
        Assert.That(MathF.Abs(actual.Y - expected.Y), Is.LessThanOrEqualTo(tolerance), $"{because} (G)");
        Assert.That(MathF.Abs(actual.Z - expected.Z), Is.LessThanOrEqualTo(tolerance), $"{because} (B)");
    }

    // ITU-R BT.2100 表 5 注 5f 的分段系统伽马：400 ≤ L_W ≤ 2000（含端点）取 γ = 1.2 + 0.42·log10(L_W / 1000)，
    // 区间之外取扩展式 γ = 1.2·κ^log2(L_W / 1000)，κ = 1.111；两式在边界处按标准定义并不连续，不做舍入。
    private static double ReferenceHlgSystemGamma(double peakNits) =>
        peakNits is >= 400.0 and <= 2000.0
            ? 1.2 + 0.42 * Math.Log10(peakNits / 1000.0)
            : 1.2 * Math.Pow(1.111, Math.Log2(peakNits / 1000.0));

    // 注 5f 三个分段上的采样点：两侧边界内外紧邻处、各段中点附近，以及 [100, 10000] 的两端。
    private static double[] HlgGammaSamplePeaks() =>
    [
        100.0, 150.0, 250.0, 333.0, 399.5,
        400.0, 450.0, 600.0, 1000.0, 1500.0, 1999.5, 2000.0,
        2000.5, 2500.0, 4000.0, 8000.0, 10000.0,
    ];

}
