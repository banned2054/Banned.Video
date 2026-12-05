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

    // 设计文档要求的 sRGB / BT.1886 关键点与往返误差上限。
    private const float SdrOetfTolerance = 1e-5f;

    // 端到端参考值的比较容差：nits 域与 sRGB 码值域。
    private const float ReferenceNitsTolerance = 1e-4f;
    private const float ReferenceSdrTolerance  = 1e-5f;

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
    ///     <para>验证 BT.2390 膝点满足标准原式 KS = 1.5 · maxLum − 0.5，不作钳制。</para>
    ///     <para>Verifies the BT.2390 knee start follows the standard formula KS = 1.5 · maxLum − 0.5 without clamping.</para>
    /// </summary>
    /// <param name="normalizedTargetMax">
    ///     <para>归一化到源 PQ 区间后的目标最大亮度 maxLum。</para>
    ///     <para>Target maximum luminance maxLum normalized to the source PQ interval.</para>
    /// </param>
    /// <param name="expectedKneeStart">
    ///     <para>按公式以双精度独立算出的膝点 KS。</para>
    ///     <para>Knee start KS computed independently in double precision from the formula.</para>
    /// </param>
    [TestCase(0.5806885745f, 0.3710328618f)]
    [TestCase(0.7723700270f, 0.6585550406f)]
    [TestCase(0.5629222717f, 0.3443834076f)]
    [TestCase(0.8339705473f, 0.7509558209f)]
    [TestCase(1f, 1f)]
    [TestCase(0.3333333333f, 0f)]
    [TestCase(0.2f, -0.2f)]
    [TestCase(0.2558442955f, -0.1162335568f)]
    [TestCase(0f, -0.5f)]
    public void Bt2390_KneeStartFollowsOneAndAHalfMaxMinusHalf(float normalizedTargetMax, float expectedKneeStart)
    {
        Assert.That(ColorPipelineMath.Bt2390KneeStart(normalizedTargetMax),
                    Is.EqualTo(expectedKneeStart).Within(PqKeyPointTolerance),
                    $"maxLum {normalizedTargetMax}");
    }

    /// <summary>
    ///     <para>验证由亮度域推导的归一化目标上限与膝点：PQ 203 nits 占 PQ 10000 nits 的比例恰为 0.5806885745。</para>
    ///     <para>Verifies the normalized target maximum and knee derived from the luminance domain: PQ 203 nits spans 0.5806885745 of PQ 10000 nits.</para>
    /// </summary>
    [Test]
    public void Bt2390_NormalizedTargetMaxDerivesFromPqCodeRatio()
    {
        // 源黑电平为 0 时归一化区间从 PqOetf(0) 起算，而不是从码值 0 起算。
        float sourcePqBlack     = ColorPipelineMath.PqOetf(0f);
        float normalizedTargetMax = (ColorPipelineMath.PqOetf(203f) - sourcePqBlack) / (ColorPipelineMath.PqOetf(10000f) - sourcePqBlack);

        Assert.That(normalizedTargetMax, Is.EqualTo(0.5806885745f).Within(PqKeyPointTolerance));
        Assert.That(ColorPipelineMath.Bt2390KneeStart(normalizedTargetMax), Is.EqualTo(0.3710328618f).Within(PqKeyPointTolerance));
    }

    /// <summary>
    ///     <para>验证 BT.2390 滚降在膝点以下（含膝点）原样输出输入值。</para>
    ///     <para>Verifies the BT.2390 roll-off returns its input unchanged at or below the knee.</para>
    /// </summary>
    /// <param name="kneeStart">
    ///     <para>归一化 PQ 域的膝点 KS。</para>
    ///     <para>Knee start KS in the normalized PQ domain.</para>
    /// </param>
    /// <param name="normalizedTargetMax">
    ///     <para>归一化到源 PQ 区间的目标最大亮度 maxLum。</para>
    ///     <para>Target maximum luminance maxLum normalized to the source PQ interval.</para>
    /// </param>
    [TestCase(0.3710328618f, 0.5806885745f)]
    [TestCase(0.8347560034f, 0.8898373356f)]
    public void Bt2390_RollOffPassesInputThroughUnchangedBelowKnee(float kneeStart, float normalizedTargetMax)
    {
        float[] probes = [0f, kneeStart * 0.001f, kneeStart * 0.25f, kneeStart * 0.5f, kneeStart * 0.75f, kneeStart * 0.999f, kneeStart];

        foreach (float e1 in probes)
        {
            Assert.That(ColorPipelineMath.ApplyBt2390RollOff(e1, kneeStart, normalizedTargetMax), Is.EqualTo(e1), $"E1 {e1}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 BT.2390 滚降在膝点处 C0 数值连续且 C1 一阶导数连续：膝点上方一步的增量与斜率 1 相符，
    ///         且差分步长缩小后中心差分斜率更接近 1，说明偏差来自差分截断而非真实的导数跳变。
    ///     </para>
    ///     <para>
    ///         Verifies the BT.2390 roll-off is C0 continuous in value and C1 continuous in first derivative at the knee:
    ///         one step above the knee the increment matches a slope of 1, and a smaller difference step brings the central-difference slope
    ///         closer to 1, showing the deviation is truncation error rather than a real derivative jump.
    ///     </para>
    /// </summary>
    /// <param name="kneeStart">
    ///     <para>归一化 PQ 域的膝点 KS。</para>
    ///     <para>Knee start KS in the normalized PQ domain.</para>
    /// </param>
    /// <param name="normalizedTargetMax">
    ///     <para>归一化到源 PQ 区间的目标最大亮度 maxLum。</para>
    ///     <para>Target maximum luminance maxLum normalized to the source PQ interval.</para>
    /// </param>
    [TestCase(0.3710328618f, 0.5806885745f)]
    [TestCase(0.6585550406f, 0.7723700270f)]
    [TestCase(0.8347560034f, 0.8898373356f)]
    [TestCase(0.7509558209f, 0.8339705473f)]
    public void Bt2390_RollOffIsContinuousAtKneeInValueAndSlope(float kneeStart, float normalizedTargetMax)
    {
        const float epsilon = 1e-3f;

        // C0：膝点处取值恰为 KS，膝点下方一步仍为恒等映射，上方一步的增量为 ε（偏差为二阶小量，不超过 ε 的 0.6%）。
        Assert.That(ColorPipelineMath.ApplyBt2390RollOff(kneeStart, kneeStart, normalizedTargetMax), Is.EqualTo(kneeStart));
        Assert.That(ColorPipelineMath.ApplyBt2390RollOff(kneeStart - epsilon, kneeStart, normalizedTargetMax), Is.EqualTo(kneeStart - epsilon));
        float above = ColorPipelineMath.ApplyBt2390RollOff(kneeStart + epsilon, kneeStart, normalizedTargetMax);
        Assert.That(above - kneeStart, Is.EqualTo(epsilon).Within(epsilon * 0.05f));

        // C1：中心差分斜率在膝点处为 1；步长缩小 10 倍后更接近 1。硬裁切在此处斜率为 0，线性压缩约为 maxLum 或更小。
        float coarseSlope = RollOffSlopeAt(kneeStart, kneeStart, normalizedTargetMax, epsilon * 10f);
        float fineSlope   = RollOffSlopeAt(kneeStart, kneeStart, normalizedTargetMax, epsilon);
        Assert.That(fineSlope, Is.EqualTo(1f).Within(1e-2f));
        Assert.That(MathF.Abs(fineSlope - 1f), Is.LessThan(MathF.Abs(coarseSlope - 1f)));
    }

    /// <summary>
    ///     <para>
    ///         验证 BT.2390 滚降段与积分形式的独立参考一致：膝点未钳制时滚降段导数恒为 (1 − T)²，
    ///         积分得闭式 KS + (1 − KS)·(T³/3 − T² + T)，与实现的 Hermite 基函数形式无关。
    ///     </para>
    ///     <para>
    ///         Verifies the BT.2390 roll-off against an independent integrated reference: with the knee not clamped, the roll-off derivative
    ///         is exactly (1 − T)², whose integral is the closed form KS + (1 − KS)·(T³/3 − T² + T), independent of the implemented Hermite-basis form.
    ///     </para>
    /// </summary>
    /// <param name="kneeStart">
    ///     <para>归一化 PQ 域的膝点 KS。</para>
    ///     <para>Knee start KS in the normalized PQ domain.</para>
    /// </param>
    /// <param name="normalizedTargetMax">
    ///     <para>归一化到源 PQ 区间的目标最大亮度 maxLum。</para>
    ///     <para>Target maximum luminance maxLum normalized to the source PQ interval.</para>
    /// </param>
    [TestCase(0.3710328618f, 0.5806885745f)]
    [TestCase(0.6585550406f, 0.7723700270f)]
    [TestCase(0.3443834076f, 0.5629222717f)]
    [TestCase(0.8347560034f, 0.8898373356f)]
    [TestCase(0.7509558209f, 0.8339705473f)]
    public void Bt2390_RollOffMatchesIntegratedSlopeReference(float kneeStart, float normalizedTargetMax)
    {
        // 期望值以双精度计算，避免测试自身的单精度累计误差挤占容差。
        double ks = kneeStart;
        for (int i = 0; i <= 200; i++)
        {
            double t        = i / 200.0;
            double e1       = ks + t * (1.0 - ks);
            double expected = ks + (1.0 - ks) * (t * t * t / 3.0 - t * t + t);

            Assert.That(ColorPipelineMath.ApplyBt2390RollOff((float)e1, kneeStart, normalizedTargetMax),
                        Is.EqualTo(expected).Within(PqKeyPointTolerance),
                        $"E1 {e1}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 BT.2390 滚降段严格单调递增且末端精确落在 maxLum：E1 不小于 1 时恒为 maxLum，
    ///         膝点到 0.95 逐点严格递增（更接近 1 处导数按 (1 − T)² 趋于 0，单精度下会平台化，故不要求严格递增）。
    ///     </para>
    ///     <para>
    ///         Verifies the BT.2390 roll-off is strictly increasing and lands exactly on maxLum: inputs at or above 1 give exactly maxLum,
    ///         and values from the knee to 0.95 increase strictly (closer to 1 the derivative approaches zero as (1 − T)² and flattens in single precision,
    ///         so strict growth is not required there).
    ///     </para>
    /// </summary>
    /// <param name="kneeStart">
    ///     <para>归一化 PQ 域的膝点 KS。</para>
    ///     <para>Knee start KS in the normalized PQ domain.</para>
    /// </param>
    /// <param name="normalizedTargetMax">
    ///     <para>归一化到源 PQ 区间的目标最大亮度 maxLum。</para>
    ///     <para>Target maximum luminance maxLum normalized to the source PQ interval.</para>
    /// </param>
    [TestCase(0.3710328618f, 0.5806885745f)]
    [TestCase(0.6585550406f, 0.7723700270f)]
    [TestCase(0.2621170929f, 0.5080780619f)]
    [TestCase(0.8347560034f, 0.8898373356f)]
    [TestCase(-0.1162335568f, 0.2558442955f)]
    [TestCase(-0.2f, 0.2f)]
    public void Bt2390_RollOffIsStrictlyIncreasingAndLandsOnTargetMax(float kneeStart, float normalizedTargetMax)
    {
        Assert.That(ColorPipelineMath.ApplyBt2390RollOff(1f, kneeStart, normalizedTargetMax), Is.EqualTo(normalizedTargetMax));
        Assert.That(ColorPipelineMath.ApplyBt2390RollOff(1.5f, kneeStart, normalizedTargetMax), Is.EqualTo(normalizedTargetMax));
        Assert.That(ColorPipelineMath.ApplyBt2390RollOff(-0.25f, kneeStart, normalizedTargetMax), Is.EqualTo(-0.25f));

        // 膝点以下到 0.95：最小步进增量（L_W = 10000 → L_max = 203 时约 6e-6）仍远大于单精度分辨率。
        float previous = float.NegativeInfinity;
        for (int k = 0; k <= 950; k++)
        {
            float e1 = k / 1000f;
            if (e1 < kneeStart) continue;

            float current = ColorPipelineMath.ApplyBt2390RollOff(e1, kneeStart, normalizedTargetMax);

            Assert.That(current, Is.GreaterThan(previous), $"E1 {e1}");
            Assert.That(current, Is.LessThanOrEqualTo(normalizedTargetMax), $"E1 {e1}");
            previous = current;
        }
    }

    /// <summary>
    ///     <para>
    ///         验证膝点为负（maxLum &lt; 1/3）时 BT.2390 滚降仍与标准的双精度参考逐值一致且不超过 maxLum。
    ///         标准膝点 KS = 1.5·maxLum − 0.5 不钳制时，Hermite 段恒等于 maxLum + 0.5·(1 − maxLum)·(T − 1)³，
    ///         其导数 1.5·(1 − maxLum)·(T − 1)² 恒非负，所以 E1 ∈ [0, 1] 全部落在滚降段内也不会过冲或回落。
    ///     </para>
    ///     <para>
    ///         Verifies the BT.2390 roll-off with a negative knee (maxLum &lt; 1/3) still matches the double-precision standard reference value by value
    ///         and never exceeds maxLum. With the unclamped standard knee KS = 1.5·maxLum − 0.5 the Hermite segment equals
    ///         maxLum + 0.5·(1 − maxLum)·(T − 1)³, whose derivative 1.5·(1 − maxLum)·(T − 1)² is never negative,
    ///         so the whole E1 ∈ [0, 1] lying in the roll-off segment neither overshoots nor falls back.
    ///     </para>
    /// </summary>
    /// <param name="kneeStart">
    ///     <para>归一化 PQ 域的负膝点 KS。</para>
    ///     <para>Negative knee start KS in the normalized PQ domain.</para>
    /// </param>
    /// <param name="normalizedTargetMax">
    ///     <para>归一化到源 PQ 区间的目标最大亮度 maxLum。</para>
    ///     <para>Target maximum luminance maxLum normalized to the source PQ interval.</para>
    /// </param>
    [TestCase(-0.1162335568f, 0.2558442955f)]
    [TestCase(-0.2f, 0.2f)]
    [TestCase(-0.5f, 0f)]
    public void Bt2390_RollOffWithNegativeKneeMatchesStandardCubicReference(float kneeStart, float normalizedTargetMax)
    {
        Assert.That(ColorPipelineMath.Bt2390KneeStart(normalizedTargetMax), Is.EqualTo(kneeStart).Within(PqKeyPointTolerance));

        for (int k = 0; k <= 2000; k++)
        {
            double e1       = k / 2000.0;
            double t        = (e1 - kneeStart) / (1.0 - kneeStart);
            double expected = normalizedTargetMax + 0.5 * (1.0 - normalizedTargetMax) * Math.Pow(t - 1.0, 3.0);
            float  actual   = ColorPipelineMath.ApplyBt2390RollOff((float)e1, kneeStart, normalizedTargetMax);

            Assert.That(actual, Is.EqualTo(expected).Within(PqKeyPointTolerance), $"E1 {e1}");
            Assert.That(actual, Is.LessThanOrEqualTo(normalizedTargetMax), $"E1 {e1}");
        }

        // 膝点处与恒等段数值连续。
        Assert.That(ColorPipelineMath.ApplyBt2390RollOff(kneeStart, kneeStart, normalizedTargetMax), Is.EqualTo(kneeStart));
    }

    /// <summary>
    ///     <para>验证源峰值不高于目标峰值时，BT.2390 色调映射对任意亮度精确直通且负输入归零。</para>
    ///     <para>Verifies BT.2390 tone mapping passes every luminance through exactly when the source peak does not exceed the target peak, with negative inputs clamped to zero.</para>
    /// </summary>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值亮度 L_W（nits）。</para>
    ///     <para>Source peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值亮度 L_max（nits）。</para>
    ///     <para>Target peak luminance L_max in nits.</para>
    /// </param>
    [TestCase(203f, 203f)]
    [TestCase(100f, 203f)]
    [TestCase(203f, 1000f)]
    [TestCase(50f, 50f)]
    [TestCase(100f, 400f)]
    public void Bt2390_ToneMapPassesThroughWhenSourcePeakDoesNotExceedTarget(float sourcePeakNits, float targetPeakNits)
    {
        float[] probes = [0f, 0.001f, 1f, 10f, 100f, 203f, 1000f, 4000f];

        foreach (float nits in probes)
        {
            Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits), Is.EqualTo(nits), $"{nits} nits");
        }

        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(-5f, sourcePeakNits, targetPeakNits), Is.EqualTo(0f));
    }

    /// <summary>
    ///     <para>
    ///         验证 BT.2390 色调映射在膝点以下保持精确 1:1（相对误差不超过 1e-6）；
    ///         各配置的膝点亮度由双精度参考预先算出，只对确实位于膝点以下的输入做 1:1 断言。
    ///     </para>
    ///     <para>
    ///         Verifies BT.2390 tone mapping keeps shadows strictly 1:1 below the knee (relative error within 1e-6);
    ///         the knee luminance of each configuration is precomputed from the double-precision reference,
    ///         and the 1:1 assertion applies only to inputs that really sit below the knee.
    ///     </para>
    /// </summary>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值亮度 L_W（nits）。</para>
    ///     <para>Source peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值亮度 L_max（nits）。</para>
    ///     <para>Target peak luminance L_max in nits.</para>
    /// </param>
    /// <param name="kneeNits">
    ///     <para>参考实现算出的膝点亮度（nits）。</para>
    ///     <para>Knee luminance in nits computed by the reference.</para>
    /// </param>
    [TestCase(400f,   203f, 143.49f)]
    [TestCase(600f,   203f, 115.81f)]
    [TestCase(1000f,  203f, 87.83f)]
    [TestCase(10000f, 203f, 23.48f)]
    [TestCase(10000f, 100f, 6.09f)]
    public void Bt2390_ToneMapKeepsShadowsOneToOneBelowKnee(float sourcePeakNits, float targetPeakNits, float kneeNits)
    {
        float[] probes = [0.001f, 0.01f, 0.1f, 1f, 5f, 10f, 50f, 100f, kneeNits];

        foreach (float nits in probes)
        {
            // 高于膝点的输入已进入滚降段，不属于本断言的范围。
            if (nits > kneeNits) continue;

            float mapped = ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits);
            Assert.That(MathF.Abs(mapped - nits), Is.LessThanOrEqualTo(nits * 1e-6f), $"{nits} nits with peak {sourcePeakNits}");
        }

        // 黑电平为 0 时 0 nits 精确映射为 0 nits。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(0f, sourcePeakNits, targetPeakNits), Is.EqualTo(0f));
    }

    /// <summary>
    ///     <para>验证 BT.2390 色调映射在整条曲线上与双精度独立参考值一致（误差不超过 1e-4 nits）。</para>
    ///     <para>Verifies BT.2390 tone mapping agrees with double-precision reference values along the whole curve (error within 1e-4 nits).</para>
    /// </summary>
    /// <param name="nits">
    ///     <para>输入的绝对线性亮度（nits）。</para>
    ///     <para>Input absolute linear luminance in nits.</para>
    /// </param>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值亮度 L_W（nits）。</para>
    ///     <para>Source peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值亮度 L_max（nits）。</para>
    ///     <para>Target peak luminance L_max in nits.</para>
    /// </param>
    /// <param name="expectedNits">
    ///     <para>参考实现算出的映射亮度（nits）。</para>
    ///     <para>Mapped luminance in nits computed by the reference.</para>
    /// </param>
    [TestCase(10f,    10000f, 203f, 10f)]
    [TestCase(100f,   10000f, 203f, 75.681688f)]
    [TestCase(203f,   10000f, 203f, 110.977894f)]
    [TestCase(400f,   10000f, 203f, 144.349373f)]
    [TestCase(600f,   10000f, 203f, 161.759457f)]
    [TestCase(1000f,  10000f, 203f, 179.399917f)]
    [TestCase(2000f,  10000f, 203f, 194.752868f)]
    [TestCase(4000f,  10000f, 203f, 201.491945f)]
    [TestCase(10000f, 10000f, 203f, 203f)]
    [TestCase(50f,    1000f, 203f, 50f)]
    [TestCase(100f,   1000f, 203f, 99.361091f)]
    [TestCase(203f,   1000f, 203f, 159.041865f)]
    [TestCase(400f,   1000f, 203f, 193.609060f)]
    [TestCase(600f,   1000f, 203f, 201.324165f)]
    [TestCase(1000f,  1000f, 203f, 203f)]
    [TestCase(1000f,  4000f, 203f, 193.696264f)]
    public void Bt2390_ToneMapMatchesReferenceValues(float nits, float sourcePeakNits, float targetPeakNits, float expectedNits)
    {
        float mapped = ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits);

        Assert.That(mapped, Is.EqualTo(expectedNits).Within(ReferenceNitsTolerance), $"{nits} nits, {sourcePeakNits} -> {targetPeakNits}");
    }

    /// <summary>
    ///     <para>验证 PQ 阶梯图的 14 阶亮度经 BT.2390（10000 → 203 nits）后严格递增，且仅 10000 nits 阶到达目标峰值。</para>
    ///     <para>Verifies the 14 PQ step-chart luminances stay strictly increasing through BT.2390 (10000 -> 203 nits) and only the 10000-nit step reaches the target peak.</para>
    /// </summary>
    [Test]
    public void Bt2390_ToneMapKeepsPqStepChartStrictlyIncreasingUpToTargetPeak()
    {
        ReadOnlySpan<float> luminances = SyntheticTestBench.PqStepLuminances;
        float               previous   = -1f;

        for (int i = 0; i < luminances.Length; i++)
        {
            float mapped = ColorPipelineMath.ApplyBt2390ToneMap(luminances[i], 10000f, 203f);

            Assert.That(mapped, Is.GreaterThan(previous), $"{luminances[i]} nits");
            previous = mapped;
        }

        // 4000 nits 阶仍低于目标峰值，说明高光保留层次而非硬切；10000 nits 阶恰好到达目标峰值。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(4000f, 10000f, 203f), Is.EqualTo(201.491945f).Within(ReferenceNitsTolerance));
        Assert.That(previous, Is.EqualTo(203f).Within(ReferenceNitsTolerance));
    }

    /// <summary>
    ///     <para>
    ///         验证 BT.2390 色调映射在源峰值附近不递减且不超过目标峰值。
    ///         归一化 PQ 值以单精度输入，源峰值末段约 2% 会因舍入形成平台，因此只要求非递减。
    ///     </para>
    ///     <para>
    ///         Verifies BT.2390 tone mapping is non-decreasing near the source peak and never exceeds the target peak.
    ///         The normalized PQ value is fed in single precision, so roughly the last 2% below the source peak flattens by rounding; only monotonic non-decrease is required.
    ///     </para>
    /// </summary>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值亮度 L_W（nits）。</para>
    ///     <para>Source peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值亮度 L_max（nits）。</para>
    ///     <para>Target peak luminance L_max in nits.</para>
    /// </param>
    [TestCase(10000f, 203f)]
    [TestCase(1000f, 203f)]
    [TestCase(4000f, 100f)]
    public void Bt2390_ToneMapHighlightRampIsNonDecreasingAndCappedAtTargetPeak(float sourcePeakNits, float targetPeakNits)
    {
        float previous = 0f;
        for (int k = 0; k <= 1000; k++)
        {
            // 0.5·L_W 到 1.02·L_W，覆盖源峰值附近的单精度舍入平台区。
            float nits   = sourcePeakNits * (0.5f + k * 0.52f / 1000f);
            float mapped = ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits);

            Assert.That(mapped, Is.GreaterThanOrEqualTo(previous), $"{nits} nits");
            Assert.That(mapped, Is.LessThanOrEqualTo(targetPeakNits), $"{nits} nits");
            previous = mapped;
        }

        // 超过源峰值的输入落在目标峰值。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(sourcePeakNits * 2f, sourcePeakNits, targetPeakNits),
                    Is.EqualTo(targetPeakNits).Within(ReferenceNitsTolerance));
    }

    /// <summary>
    ///     <para>
    ///         验证 BT.2390 的黑电平映射：目标黑电平大于 0 时按 <c>minLum·(1 − E2)^4</c> 抬升黑位，抬升量随输出接近满量程而衰减；
    ///         源黑电平大于 0 时作为归一化区间的起点，源黑保持原值，低于源黑的输入落在 0 nits。
    ///     </para>
    ///     <para>
    ///         Verifies the BT.2390 black-level mapping: a positive target black level lifts the black point by <c>minLum·(1 − E2)^4</c>,
    ///         with the lift decaying toward the top of the range; a positive source black level becomes the start of the normalized interval,
    ///         so the source black keeps its value and inputs below it land on 0 nits.
    ///     </para>
    /// </summary>
    [Test]
    public void Bt2390_ToneMapLiftsBlackLevelsOnlyWhenRequested()
    {
        const float sourcePeakNits = 1000f;
        const float targetPeakNits = 203f;

        // 双黑电平为 0：0 nits 精确映射为 0 nits。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(0f, sourcePeakNits, targetPeakNits), Is.EqualTo(0f));

        // 目标黑电平 0.1 nits：黑输入抬升到 0.1 nits；白输入的抬升量按四次方衰减，参考值为 203.325296 nits。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(0f, sourcePeakNits, targetPeakNits, 0f, 0.1f),
                    Is.EqualTo(0.1f).Within(ReferenceNitsTolerance));
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(sourcePeakNits, sourcePeakNits, targetPeakNits, 0f, 0.1f),
                    Is.EqualTo(203.325296f).Within(ReferenceNitsTolerance));

        // 源黑电平 0.1 nits：目标黑为 0 时不做抬升，源黑保持 0.1 nits；低于源黑的输入落在 0 nits。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(0.1f, sourcePeakNits, targetPeakNits, 0.1f, 0f),
                    Is.EqualTo(0.1f).Within(ReferenceNitsTolerance));
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(0f, sourcePeakNits, targetPeakNits, 0.1f, 0f),
                    Is.EqualTo(0f).Within(ReferenceNitsTolerance));
    }

    /// <summary>
    ///     <para>
    ///         验证高压缩比回归样例（源峰 10000 nits、源黑 5 nits → 目标峰 50 nits、目标黑 0）：膝点 KS = 1.5·maxLum − 0.5 ≈ −0.116 为负，
    ///         整条曲线平滑升到目标峰值；[0, 10000] nits 上 4097 点单调不减、最大输出为 50 nits、没有任何点超过 50 nits，源黑位附近连续。
    ///     </para>
    ///     <para>
    ///         Verifies the high-compression regression sample (source peak 10000 nits, source black 5 nits to target peak 50 nits, target black 0):
    ///         the knee KS = 1.5·maxLum − 0.5 ≈ −0.116 is negative and the whole curve rises smoothly to the target peak;
    ///         over 4097 points on [0, 10000] nits the output is non-decreasing, peaks at 50 nits, never exceeds 50 nits, and stays continuous around the source black.
    ///     </para>
    /// </summary>
    [Test]
    public void Bt2390_ToneMapHighCompressionRollsOffSmoothlyWithoutOvershoot()
    {
        const float sourcePeakNits = 10000f;
        const float targetPeakNits = 50f;
        const float sourceMinNits  = 5f;

        // 关键点的期望值取自 BT.2390 的双精度独立参考（标准膝点不钳制），不是被测实现的输出。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(0f, sourcePeakNits, targetPeakNits, sourceMinNits), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(5f, sourcePeakNits, targetPeakNits, sourceMinNits),
                    Is.EqualTo(4.409538146).Within(ReferenceNitsTolerance));
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(203f, sourcePeakNits, targetPeakNits, sourceMinNits),
                    Is.EqualTo(34.428147181).Within(ReferenceNitsTolerance));
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(400f, sourcePeakNits, targetPeakNits, sourceMinNits),
                    Is.EqualTo(40.504279047).Within(ReferenceNitsTolerance));
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(1000f, sourcePeakNits, targetPeakNits, sourceMinNits),
                    Is.EqualTo(46.327111278).Within(ReferenceNitsTolerance));
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(10000f, sourcePeakNits, targetPeakNits, sourceMinNits), Is.EqualTo(50f));

        // 膝点为负时整条曲线都在滚降段内：输入约 1090.6 nits 处的标准曲线值为 46.72 nits，仍低于目标峰值，不出现高过目标峰值的过冲。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(1090.6f, sourcePeakNits, targetPeakNits, sourceMinNits),
                    Is.EqualTo(46.718810101).Within(ReferenceNitsTolerance));

        const int steps = 4096;
        float maxOutput = 0f;
        float previous  = float.NegativeInfinity;
        for (int i = 0; i <= steps; i++)
        {
            // 0 到 10000 nits 等距 4097 点，含两端。
            float  nits   = 10000f * i / steps;
            float  mapped = ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits, sourceMinNits);
            double expected = ReferenceBt2390(nits, sourcePeakNits, targetPeakNits, sourceMinNits);

            Assert.That(mapped, Is.EqualTo(expected).Within(NitsTolerance(expected)), $"{nits} nits");
            Assert.That(mapped, Is.GreaterThanOrEqualTo(previous), $"{nits} nits");
            Assert.That(mapped, Is.LessThanOrEqualTo(targetPeakNits), $"{nits} nits");

            // 8000 nits 以下相邻输出差远大于单精度分辨率，应严格递增；8000 nits 以上相邻差（约 3e-6 nits）小于 float 末位，
            // 舍入后会出现平点，这是 float 分辨率而不是裁切造成的平台。
            if (i > 0 && nits <= 8000f) Assert.That(mapped, Is.GreaterThan(previous), $"{nits} nits");

            maxOutput = MathF.Max(maxOutput, mapped);
            previous  = mapped;
        }

        Assert.That(maxOutput, Is.EqualTo(targetPeakNits).Within(targetPeakNits * 1e-3f));

        // 源黑位附近：4.9 到 5.1 nits、步长 1e-4 nits，相邻输出差不超过步长（曲线在 PQ 域 1-Lipschitz），没有跳变。
        previous = ColorPipelineMath.ApplyBt2390ToneMap(4.9f, sourcePeakNits, targetPeakNits, sourceMinNits);
        for (int i = 1; i <= 2000; i++)
        {
            float nits   = 4.9f + i * 1e-4f;
            float mapped = ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits, sourceMinNits);

            Assert.That(mapped, Is.EqualTo(ReferenceBt2390(nits, sourcePeakNits, targetPeakNits, sourceMinNits)).Within(ReferenceNitsTolerance), $"{nits} nits");
            Assert.That(mapped - previous, Is.InRange(0f, 1.1e-4f), $"{nits} nits");
            previous = mapped;
        }
    }

    /// <summary>
    ///     <para>
    ///         验证常用区间（未钳制的膝点 KS ≥ 0，即 maxLum ≥ 1/3）的函数值与未钳制膝点的双精度标准参考逐点一致：
    ///         滚降段写成与 Hermite 基函数等价的三次式 maxLum + 0.5·(1 − maxLum)·(T − 1)³，形式上独立于被测实现。
    ///     </para>
    ///     <para>
    ///         Verifies the function values in the common region (unclamped knee KS ≥ 0, i.e. maxLum ≥ 1/3) agree point by point with the
    ///         double-precision standard reference using the unclamped knee: the roll-off is written as the cubic equivalent of the Hermite basis,
    ///         maxLum + 0.5·(1 − maxLum)·(T − 1)³, a form independent of the implementation under test.
    ///     </para>
    /// </summary>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值亮度 L_W（nits）。</para>
    ///     <para>Source peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值亮度 L_max（nits）。</para>
    ///     <para>Target peak luminance L_max in nits.</para>
    /// </param>
    [TestCase(10000f, 203f)]
    [TestCase(1000f, 203f)]
    [TestCase(4000f, 100f)]
    [TestCase(10000f, 100f)]
    [TestCase(600f, 203f)]
    [TestCase(400f, 203f)]
    [TestCase(1000f, 400f)]
    [TestCase(10000f, 300f)]
    public void Bt2390_ToneMapCommonRegionMatchesUnclampedStandardReference(float sourcePeakNits, float targetPeakNits)
    {
        for (int i = 0; i <= 2000; i++)
        {
            // 0 到 2 倍源峰值，覆盖源黑位以下的 1:1 段、滚降段与超过源峰值后的目标峰值平台。
            float  nits     = sourcePeakNits * 2f * i / 2000f;
            float  mapped   = ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits);
            double expected = ReferenceBt2390(nits, sourcePeakNits, targetPeakNits);

            Assert.That(mapped, Is.EqualTo(expected).Within(NitsTolerance(expected)), $"{nits} nits, {sourcePeakNits} -> {targetPeakNits}");
        }
    }

    /// <summary>
    ///     <para>
    ///         对公开函数的允许域（0 ≤ 源黑 &lt; 源峰、0 ≤ 目标黑 &lt; 目标峰、源峰 &gt; 目标峰、目标峰 ≥ 源黑）做粗网格扫描，
    ///         每组参数在源黑位以下、源黑位到源峰值、超过源峰值的采样点上断言同一组不变量：
    ///         输出单调不减；输出在 PQ 码值域对输入 1-Lipschitz（连续）；minLum ≤ 0 时输出不超过目标峰值且最大输出等于目标峰值；
    ///         minLum &gt; 0 时输出不超过标准黑位抬升式给出的上界。
    ///     </para>
    ///     <para>
    ///         Sweeps a coarse grid over the admissible domain of the public function (0 ≤ source black &lt; source peak, 0 ≤ target black &lt; target peak,
    ///         source peak &gt; target peak, target peak ≥ source black) and asserts the same invariants for every combination on samples below the source black,
    ///         between the source black and the source peak, and beyond the source peak: the output is non-decreasing; it is 1-Lipschitz in PQ code (continuous);
    ///         with minLum ≤ 0 it never exceeds the target peak and its maximum equals the target peak; with minLum &gt; 0 it never exceeds the upper bound
    ///         given by the standard black-level lift.
    ///     </para>
    /// </summary>
    [Test]
    public void Bt2390_ToneMapDomainSweepStaysMonotonicContinuousAndCapped()
    {
        float[] sourcePeaks = [100f, 203f, 400f, 1000f, 4000f, 10000f];
        float[] targetPeaks = [50f, 100f, 203f, 400f, 1000f];
        float[] sourceBlacks = [0f, 0.1f, 1f, 5f, 50f];
        float[] targetBlacks = [0f, 0.1f, 1f, 10f];

        foreach (float sourcePeakNits in sourcePeaks)
        {
            foreach (float targetPeakNits in targetPeaks)
            {
                foreach (float sourceMinNits in sourceBlacks)
                {
                    foreach (float targetMinNits in targetBlacks)
                    {
                        if (!IsAdmissibleBt2390Setup(sourcePeakNits, targetPeakNits, sourceMinNits, targetMinNits)) continue;

                        AssertBt2390Invariants(sourcePeakNits, targetPeakNits, sourceMinNits, targetMinNits);
                    }
                }
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         验证目标黑位高于源黑位时的黑位抬升：源黑位及以下的输入全部落在目标黑位上（标准式对滚降结果先钳到 [0, 1] 再抬升），
    ///         而不是被 (1 − E2)^4 的偶次幂反向抬高；minLum &gt; 1/4 时以 minLum 为下限的暗端平台同样落在目标黑位，之后单调上升。
    ///     </para>
    ///     <para>
    ///         Verifies the black-level lift when the target black exceeds the source black: inputs at or below the source black all land on the target black
    ///         (the rolled-off value is clamped to [0, 1] before the standard lift) instead of being raised by the even power (1 − E2)^4;
    ///         with minLum &gt; 1/4 the shadow plateau floored at minLum likewise sits on the target black and the curve then rises monotonically.
    ///     </para>
    /// </summary>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值亮度 L_W（nits）。</para>
    ///     <para>Source peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值亮度 L_max（nits）。</para>
    ///     <para>Target peak luminance L_max in nits.</para>
    /// </param>
    /// <param name="sourceMinNits">
    ///     <para>源黑电平 L_B（nits）。</para>
    ///     <para>Source black level L_B in nits.</para>
    /// </param>
    /// <param name="targetMinNits">
    ///     <para>目标黑电平 L_min（nits）。</para>
    ///     <para>Target black level L_min in nits.</para>
    /// </param>
    [TestCase(10000f, 203f, 5f, 50f)]
    [TestCase(1000f, 203f, 5f, 20f)]
    [TestCase(10000f, 50f, 5f, 10f)]
    public void Bt2390_ToneMapLiftFloorsInputsBelowSourceBlackAtTargetBlack(
        float sourcePeakNits, float targetPeakNits, float sourceMinNits, float targetMinNits)
    {
        // 不先把滚降结果钳到 [0, 1] 时，(1 − E2)^4 会把低于源黑位的负输入反向抬到远高于目标黑位，输入升到源黑位反而下降；钳制后这些输入恒为目标黑位。
        float[] belowSourceBlack = [0f, sourceMinNits * 0.25f, sourceMinNits * 0.5f, sourceMinNits * 0.75f, sourceMinNits];
        foreach (float nits in belowSourceBlack)
        {
            Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits, sourceMinNits, targetMinNits),
                        Is.EqualTo(targetMinNits).Within(ReferenceNitsTolerance),
                        $"{nits} nits, {sourcePeakNits} -> {targetPeakNits} nits, black {sourceMinNits} -> {targetMinNits}");
        }

        AssertBt2390Invariants(sourcePeakNits, targetPeakNits, sourceMinNits, targetMinNits);
    }

    /// <summary>
    ///     <para>
    ///         验证 minLum ≤ 1/4 时黑位抬升与标准式 E3 = E2 + minLum·(1 − E2)^4 逐值一致（下限不起作用）；
    ///         minLum &gt; 1/4 属于标准式自身非单调的退化区间，此时只保证单调与不低于目标黑位。
    ///     </para>
    ///     <para>
    ///         Verifies the black-level lift equals the standard formula E3 = E2 + minLum·(1 − E2)^4 value by value when minLum ≤ 1/4 (the floor is inactive);
    ///         minLum &gt; 1/4 is the degenerate interval where the standard formula itself is non-monotonic, where only monotonicity and the target-black floor are guaranteed.
    ///     </para>
    /// </summary>
    /// <param name="sourcePeakNits">
    ///     <para>源峰值亮度 L_W（nits）。</para>
    ///     <para>Source peak luminance L_W in nits.</para>
    /// </param>
    /// <param name="targetPeakNits">
    ///     <para>目标峰值亮度 L_max（nits）。</para>
    ///     <para>Target peak luminance L_max in nits.</para>
    /// </param>
    /// <param name="targetMinNits">
    ///     <para>目标黑电平 L_min（nits），与配置搭配使 minLum ≤ 1/4。</para>
    ///     <para>Target black level L_min in nits, chosen with the configuration so that minLum ≤ 1/4.</para>
    /// </param>
    [TestCase(1000f, 203f, 0.1f)]
    [TestCase(1000f, 203f, 1f)]
    [TestCase(10000f, 203f, 5f)]
    [TestCase(10000f, 100f, 5f)]
    public void Bt2390_ToneMapBlackLevelLiftMatchesStandardFormulaUpToQuarter(float sourcePeakNits, float targetPeakNits, float targetMinNits)
    {
        double sourcePqMin = ReferencePqOetf(0.0);
        double span   = ReferencePqOetf(sourcePeakNits) - sourcePqMin;
        double maxLum = (ReferencePqOetf(targetPeakNits) - sourcePqMin) / span;
        double minLum = (ReferencePqOetf(targetMinNits) - sourcePqMin) / span;
        Assert.That(minLum, Is.LessThanOrEqualTo(0.25));

        for (int i = 0; i <= 1000; i++)
        {
            float nits = sourcePeakNits * 1.5f * i / 1000f;
            double e2 = ReferenceBt2390NormalizedE2(nits, sourcePeakNits, targetPeakNits);

            // 标准式：黑输入抬到目标黑位，抬升量随输出接近满量程按四次方衰减。
            double expected = ReferencePqEotf((e2 + minLum * Math.Pow(1.0 - e2, 4.0)) * span + sourcePqMin);

            Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits, 0f, targetMinNits),
                        Is.EqualTo(expected).Within(NitsTolerance(expected)),
                        $"{nits} nits, {sourcePeakNits} -> {targetPeakNits} nits, target black {targetMinNits}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 BT.2390 色调映射的参数校验：源/目标峰值亮度必须为有限正数，源/目标黑电平必须为有限非负值（0 合法），
    ///         源亮度本身不参与校验，负值按 0 处理。
    ///     </para>
    ///     <para>
    ///         Verifies the argument validation of BT.2390 tone mapping: the source and target peak luminance must be finite and positive,
    ///         the source and target black levels must be finite and non-negative (0 is valid), and the source luminance itself is not validated,
    ///         with negatives treated as zero.
    ///     </para>
    /// </summary>
    [Test]
    public void Bt2390_ToneMapRejectsInvalidLuminanceArguments()
    {
        const float valid = 1000f;

        float[] invalidPeaks = [0f, -1f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        foreach (float invalid in invalidPeaks)
        {
            Assert.That(() => ColorPipelineMath.ApplyBt2390ToneMap(100f, invalid, 203f), Throws.TypeOf<ArgumentOutOfRangeException>(), $"source peak {invalid}");
            Assert.That(() => ColorPipelineMath.ApplyBt2390ToneMap(100f, valid, invalid), Throws.TypeOf<ArgumentOutOfRangeException>(), $"target peak {invalid}");
        }

        float[] invalidBlackLevels = [-1f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        foreach (float invalid in invalidBlackLevels)
        {
            Assert.That(() => ColorPipelineMath.ApplyBt2390ToneMap(100f, valid, 203f, invalid), Throws.TypeOf<ArgumentOutOfRangeException>(), $"source black {invalid}");
            Assert.That(() => ColorPipelineMath.ApplyBt2390ToneMap(100f, valid, 203f, 0f, invalid), Throws.TypeOf<ArgumentOutOfRangeException>(), $"target black {invalid}");
        }

        // 黑电平 0 是合法的默认值。
        Assert.That(() => ColorPipelineMath.ApplyBt2390ToneMap(100f, valid, 203f, 0f, 0f), Throws.Nothing);

        // 源亮度本身允许为负与超界，按 0 处理或钳制，不参与校验。
        Assert.That(ColorPipelineMath.ApplyBt2390ToneMap(-100f, valid, 203f), Is.EqualTo(0f));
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
    ///     <para>验证 sRGB EOTF/OETF 的关键点取值与 IEC 61966-2-1 一致，线性段与幂段各自采样。</para>
    ///     <para>Verifies sRGB EOTF/OETF key points against IEC 61966-2-1, sampling the linear segment and the power segment separately.</para>
    /// </summary>
    [Test]
    public void Srgb_KeyPointsMatchIec61966()
    {
        Assert.That(ColorPipelineMath.SrgbEotf(0f), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.SrgbEotf(1f), Is.EqualTo(1f));
        Assert.That(ColorPipelineMath.SrgbOetf(0f), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.SrgbOetf(1f), Is.EqualTo(1f));

        // 线性段（E' ≤ 0.04045，L ≤ 0.0031308）。
        Assert.That(ColorPipelineMath.SrgbEotf(0.01f), Is.EqualTo(0.0007739938f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbEotf(0.02f), Is.EqualTo(0.0015479876f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbOetf(0.01f), Is.EqualTo(0.0998528227f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbOetf(0.02f), Is.EqualTo(0.1517037193f).Within(SdrOetfTolerance));

        // 幂段。
        Assert.That(ColorPipelineMath.SrgbEotf(0.25f), Is.EqualTo(0.0508760882f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbEotf(0.5f), Is.EqualTo(0.2140411405f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbEotf(0.75f), Is.EqualTo(0.5225215540f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbOetf(0.25f), Is.EqualTo(0.5370987305f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbOetf(0.5f), Is.EqualTo(0.7353569831f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbOetf(0.75f), Is.EqualTo(0.8808250211f).Within(SdrOetfTolerance));

        // 分段衔接点：两段在 0.04045 / 0.0031308 处的取值差约 3e-5，单精度字面值的舍入方向决定实际走哪一段，故用 1e-4 容差。
        Assert.That(ColorPipelineMath.SrgbEotf(0.04045f), Is.EqualTo(0.0031308049f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.SrgbOetf(0.0031308f), Is.EqualTo(0.04045f).Within(1e-4f));
    }

    /// <summary>
    ///     <para>验证 BT.1886（参考黑电平 0）EOTF/OETF 的关键点取值与纯 2.4 幂律一致。</para>
    ///     <para>Verifies the key points of the BT.1886 (reference black 0) EOTF/OETF against the pure 2.4 power law.</para>
    /// </summary>
    [Test]
    public void Bt1886_KeyPointsMatchPurePowerLaw()
    {
        Assert.That(ColorPipelineMath.Bt1886Eotf(0f), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.Bt1886Eotf(1f), Is.EqualTo(1f));
        Assert.That(ColorPipelineMath.Bt1886Oetf(0f), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.Bt1886Oetf(1f), Is.EqualTo(1f));

        Assert.That(ColorPipelineMath.Bt1886Eotf(0.1f), Is.EqualTo(0.0039810717f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.Bt1886Eotf(0.25f), Is.EqualTo(0.0358968236f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.Bt1886Eotf(0.5f), Is.EqualTo(0.1894645708f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.Bt1886Eotf(0.75f), Is.EqualTo(0.5013569413f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.Bt1886Oetf(0.1f), Is.EqualTo(0.3831186850f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.Bt1886Oetf(0.25f), Is.EqualTo(0.5612310242f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.Bt1886Oetf(0.5f), Is.EqualTo(0.7491535384f).Within(SdrOetfTolerance));
        Assert.That(ColorPipelineMath.Bt1886Oetf(0.75f), Is.EqualTo(0.8870379347f).Within(SdrOetfTolerance));

        // 负输入按 0 处理。
        Assert.That(ColorPipelineMath.Bt1886Eotf(-0.5f), Is.EqualTo(0f));
        Assert.That(ColorPipelineMath.Bt1886Oetf(-0.5f), Is.EqualTo(0f));
    }

    /// <summary>
    ///     <para>验证 sRGB 与 BT.1886 的 EOTF/OETF 在全区间双向往返的误差不超过 1e-5。</para>
    ///     <para>Verifies the sRGB and BT.1886 EOTF/OETF round-trip error stays within 1e-5 in both directions over the whole range.</para>
    /// </summary>
    /// <param name="transfer">
    ///     <para>待测的 SDR 传输函数。</para>
    ///     <para>SDR transfer function under test.</para>
    /// </param>
    [TestCase(TransferFunction.Srgb)]
    [TestCase(TransferFunction.Bt1886)]
    public void SdrTransfer_RoundTripStaysWithinOneTimesTenToTheMinusFive(TransferFunction transfer)
    {
        for (int i = 0; i <= 1000; i++)
        {
            float value     = i / 1000f;
            float recovered = SdrOetf(SdrEotf(value, transfer), transfer);
            Assert.That(MathF.Abs(recovered - value), Is.LessThanOrEqualTo(SdrOetfTolerance), $"{transfer} code {value}");

            recovered = SdrEotf(SdrOetf(value, transfer), transfer);
            Assert.That(MathF.Abs(recovered - value), Is.LessThanOrEqualTo(SdrOetfTolerance), $"{transfer} linear {value}");
        }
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

    /// <summary>
    ///     <para>验证仅当传输函数或色域与目标不同时才需要执行色调映射阶段。</para>
    ///     <para>Verifies the tone mapping stage is needed only when the transfer function or the primaries differ from the target.</para>
    /// </summary>
    /// <param name="sourceTransfer">
    ///     <para>帧的传输函数。</para>
    ///     <para>Transfer function of the frame.</para>
    /// </param>
    /// <param name="sourcePrimaries">
    ///     <para>帧的三原色色域。</para>
    ///     <para>Primaries of the frame.</para>
    /// </param>
    /// <param name="targetTransfer">
    ///     <para>目标输出传输函数。</para>
    ///     <para>Target output transfer function.</para>
    /// </param>
    /// <param name="expectedNeedsPass">
    ///     <para>预期是否需要执行该阶段。</para>
    ///     <para>Whether the stage is expected to run.</para>
    /// </param>
    [TestCase(TransferFunction.Srgb, ColorPrimaries.Bt709, TransferFunction.Srgb, false)]
    [TestCase(TransferFunction.Bt1886, ColorPrimaries.Bt709, TransferFunction.Bt1886, false)]
    [TestCase(TransferFunction.Bt1886, ColorPrimaries.Bt709, TransferFunction.Srgb, true)]
    [TestCase(TransferFunction.Srgb, ColorPrimaries.Bt709, TransferFunction.Bt1886, true)]
    [TestCase(TransferFunction.Srgb, ColorPrimaries.Bt2020, TransferFunction.Srgb, true)]
    [TestCase(TransferFunction.Srgb, ColorPrimaries.Bt601, TransferFunction.Bt1886, true)]
    [TestCase(TransferFunction.Pq, ColorPrimaries.Bt2020, TransferFunction.Srgb, true)]
    [TestCase(TransferFunction.Hlg, ColorPrimaries.Bt709, TransferFunction.Srgb, true)]
    public void ComputeHdrToneMapParameters_RunsPassOnlyWhenTransferOrPrimariesDiffer(
        TransferFunction sourceTransfer, ColorPrimaries sourcePrimaries, TransferFunction targetTransfer, bool expectedNeedsPass)
    {
        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(
            CreateFrame(sourceTransfer, sourcePrimaries),
            new VideoRenderOptions { TargetTransfer = targetTransfer });

        Assert.That(parameters.NeedsPass, Is.EqualTo(expectedNeedsPass));
        Assert.That(parameters.SourceTransfer, Is.EqualTo(sourceTransfer));
        Assert.That(parameters.TargetTransfer, Is.EqualTo(targetTransfer));
    }

    /// <summary>
    ///     <para>验证 PQ 阶梯图的推荐描述符解析出全范围设置：源峰 10000 nits、目标峰 203 nits、BT.2020 到 BT.709 的色域矩阵。</para>
    ///     <para>Verifies the recommended PQ step-chart descriptor resolves to the full-range setup: a 10000-nit source peak, a 203-nit target peak, and the BT.2020 to BT.709 gamut matrix.</para>
    /// </summary>
    [Test]
    public void ComputeHdrToneMapParameters_PqStepChartDescriptorResolvesFullRangeSetup()
    {
        VideoFrameDescriptor frame = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010);

        Assert.That(() => frame.Validate(), Throws.Nothing);

        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(frame, VideoRenderOptions.Default);

        Assert.That(parameters.NeedsPass, Is.True);
        Assert.That(parameters.SourceTransfer, Is.EqualTo(TransferFunction.Pq));
        Assert.That(parameters.TargetTransfer, Is.EqualTo(TransferFunction.Srgb));
        Assert.That(parameters.SourcePeakNits, Is.EqualTo(10000f));
        Assert.That(parameters.TargetPeakNits, Is.EqualTo(203f));
        Assert.That(parameters.SourceMinNits, Is.Zero);
        Assert.That(parameters.TargetMinNits, Is.Zero);
        Assert.That(parameters.HlgSystemGamma, Is.EqualTo(1f));

        // HLG 参考显示峰值不读取 MaxCLL，这里取母版最大亮度 10000 nits；对 PQ 源只是占位，不参与计算。
        Assert.That(parameters.HlgReferencePeakNits, Is.EqualTo(10000f));
        Assert.That(parameters.ToneMappingEnabled, Is.True);
        AssertVectorWithin(parameters.GamutRow0, new Vector3(1.6604910021f, -0.5876411388f, -0.0728498633f), MatrixTolerance, "gamut row 0");
        AssertVectorWithin(parameters.GamutRow1, new Vector3(-0.1245504745f, 1.1328998971f, -0.0083494226f), MatrixTolerance, "gamut row 1");
        AssertVectorWithin(parameters.GamutRow2, new Vector3(-0.0181507634f, -0.1005788980f, 1.1187296614f), MatrixTolerance, "gamut row 2");
    }

    /// <summary>
    ///     <para>
    ///         验证 HLG 源的系统伽马不随 MaxCLL 变化：MaxCLL 只决定 BT.2390 滚降的内容峰值，
    ///         OOTF 的参考显示峰值取母版最大亮度，系统伽马只由参考显示峰值计算。
    ///     </para>
    ///     <para>
    ///         Verifies the HLG system gamma does not vary with MaxCLL: MaxCLL only sets the content peak of the BT.2390 roll-off,
    ///         the OOTF reference display peak comes from the mastering maximum luminance, and the system gamma is derived from that reference peak alone.
    ///     </para>
    /// </summary>
    /// <param name="maxContentLightLevel">
    ///     <para>帧内 MaxCLL（nits）。</para>
    ///     <para>Frame MaxCLL in nits.</para>
    /// </param>
    [TestCase(1000f)]
    [TestCase(400f)]
    [TestCase(4000f)]
    public void ComputeHdrToneMapParameters_HlgGammaIgnoresMaxCllAndFollowsMasteringPeak(float maxContentLightLevel)
    {
        // 母版最大亮度固定为 1000 nits，按 BT.2100 表 5 注 5f 有 γ(1000) = 1.2。
        VideoFrameDescriptor frame      = CreateFrame(TransferFunction.Hlg, ColorPrimaries.Bt2020, new HdrMetadata(1000f, 0f, maxContentLightLevel, 0f));
        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(frame, VideoRenderOptions.Default);

        Assert.That(parameters.SourcePeakNits, Is.EqualTo(maxContentLightLevel));
        Assert.That(parameters.HlgReferencePeakNits, Is.EqualTo(1000f));
        Assert.That(parameters.HlgSystemGamma, Is.EqualTo(ReferenceHlgSystemGamma(1000.0)).Within(HlgTolerance));
    }

    /// <summary>
    ///     <para>
    ///         验证 HLG OOTF 参考显示峰值的解析规则与数值走向（覆盖开关有 / 无 × 母版最大亮度有 / 无）：
    ///         覆盖开关开启时取 <c>PeakNits</c>，否则取大于 0 的母版最大亮度，均缺失时回退 <c>PeakNits</c>，最终钳制到 [100, 10000]；
    ///         该解析不读取 MaxCLL，而内容峰值仍按 MaxCLL → 母版最大亮度 → <c>PeakNits</c> 解析。
    ///     </para>
    ///     <para>
    ///         Verifies the resolution rule and numeric outcome of the HLG OOTF reference display peak for the four branches (override on / off × mastering peak present / absent):
    ///         <c>PeakNits</c> when the override switch is on, otherwise the positive mastering maximum luminance, falling back to <c>PeakNits</c>, clamped to [100, 10000];
    ///         MaxCLL is never read for it, while the content peak still resolves by MaxCLL, then mastering maximum luminance, then <c>PeakNits</c>.
    ///     </para>
    /// </summary>
    /// <param name="overrideContentPeakNits">
    ///     <para>是否强制使用 <c>PeakNits</c>。</para>
    ///     <para>Whether <c>PeakNits</c> is forced.</para>
    /// </param>
    /// <param name="masteringMax">
    ///     <para>母版最大亮度（nits），<c>0</c> 表示未提供。</para>
    ///     <para>Mastering maximum luminance in nits; <c>0</c> when absent.</para>
    /// </param>
    /// <param name="maxContentLightLevel">
    ///     <para>MaxCLL（nits），<c>0</c> 表示未提供。</para>
    ///     <para>MaxCLL in nits; <c>0</c> when absent.</para>
    /// </param>
    /// <param name="optionPeak">
    ///     <para>渲染选项的 <c>PeakNits</c>。</para>
    ///     <para>Render option <c>PeakNits</c>.</para>
    /// </param>
    /// <param name="expectedReferencePeak">
    ///     <para>按解析规则独立推出的参考显示峰值（nits）。</para>
    ///     <para>Reference display peak in nits derived independently from the resolution rule.</para>
    /// </param>
    /// <param name="expectedContentPeak">
    ///     <para>按解析规则独立推出的内容峰值（nits）。</para>
    ///     <para>Content peak in nits derived independently from the resolution rule.</para>
    /// </param>
    [TestCase(false, 0f,     4000f,  600f,  600f,  4000f)]
    [TestCase(false, 1000f,  4000f,  600f,  1000f, 4000f)]
    [TestCase(false, 4000f,  0f,     600f,  4000f, 4000f)]
    [TestCase(false, 50000f, 0f,     600f,  10000f, 10000f)]
    [TestCase(false, 0f,     0f,     600f,  600f,  600f)]
    [TestCase(true,  0f,     4000f,  600f,  600f,  600f)]
    [TestCase(true,  1000f,  4000f,  600f,  600f,  600f)]
    public void ComputeHdrToneMapParameters_HlgReferencePeakFollowsOverrideThenMasteringPeakThenOptionPeak(
        bool overrideContentPeak, float masteringMax, float maxContentLightLevel, float optionPeak,
        float expectedReferencePeak, float expectedContentPeak)
    {
        VideoFrameDescriptor frame      = CreateFrame(TransferFunction.Hlg, ColorPrimaries.Bt2020, new HdrMetadata(masteringMax, 0f, maxContentLightLevel, 0f));
        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(
            frame,
            new VideoRenderOptions { PeakNits = optionPeak, OverrideContentPeakNits = overrideContentPeak });

        Assert.That(parameters.SourcePeakNits, Is.EqualTo(expectedContentPeak), "content peak");
        Assert.That(parameters.HlgReferencePeakNits, Is.EqualTo(expectedReferencePeak), "HLG reference display peak");
        Assert.That(parameters.HlgSystemGamma, Is.EqualTo(ReferenceHlgSystemGamma(expectedReferencePeak)).Within(HlgTolerance), "HLG system gamma");
    }

    /// <summary>
    ///     <para>验证固定 MaxCLL、只改母版最大亮度时，HLG 参考显示峰值与系统伽马随母版最大亮度（或其缺失时的 <c>PeakNits</c>）变化，而内容峰值保持不变。</para>
    ///     <para>Verifies that with MaxCLL fixed and only the mastering maximum luminance varying, the HLG reference display peak and system gamma follow the mastering peak (or <c>PeakNits</c> when it is absent) while the content peak stays unchanged.</para>
    /// </summary>
    /// <param name="masteringMax">
    ///     <para>母版最大亮度（nits），<c>0</c> 表示未提供。</para>
    ///     <para>Mastering maximum luminance in nits; <c>0</c> when absent.</para>
    /// </param>
    /// <param name="expectedReferencePeak">
    ///     <para>按解析规则独立推出的参考显示峰值（nits）。</para>
    ///     <para>Reference display peak in nits derived independently from the resolution rule.</para>
    /// </param>
    [TestCase(0f, 600f)]
    [TestCase(400f, 400f)]
    [TestCase(1000f, 1000f)]
    [TestCase(4000f, 4000f)]
    [TestCase(10000f, 10000f)]
    public void ComputeHdrToneMapParameters_HlgReferencePeakIsPinnedByMasteringPeakOrOptionPeak(float masteringMax, float expectedReferencePeak)
    {
        VideoFrameDescriptor frame      = CreateFrame(TransferFunction.Hlg, ColorPrimaries.Bt2020, new HdrMetadata(masteringMax, 0f, 4000f, 0f));
        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(frame, new VideoRenderOptions { PeakNits = 600f });

        Assert.That(parameters.SourcePeakNits, Is.EqualTo(4000f), "content peak comes from the fixed MaxCLL");
        Assert.That(parameters.HlgReferencePeakNits, Is.EqualTo(expectedReferencePeak), "HLG reference display peak");
        Assert.That(parameters.HlgSystemGamma, Is.EqualTo(ReferenceHlgSystemGamma(expectedReferencePeak)).Within(HlgTolerance), "HLG system gamma");
    }

    /// <summary>
    ///     <para>
    ///         验证固定渲染选项与输入像素、只改变帧内 MaxCLL 时，色调映射前的 HLG 解码亮度逐值一致：
    ///         关闭 BT.2390 后整条输出逐位相同，证明解码不受 MaxCLL 影响；开启 BT.2390 后高光输出随内容峰值变化，证明该断言具有区分力。
    ///     </para>
    ///     <para>
    ///         Verifies that with fixed render options and input pixels, changing only the frame MaxCLL leaves the HLG decoded luminance identical value by value:
    ///         with BT.2390 disabled the whole output is bit-identical, proving the decode is independent of MaxCLL;
    ///         with BT.2390 enabled the highlight output changes with the content peak, proving the assertion can tell the difference.
    ///     </para>
    /// </summary>
    [Test]
    public void ComputeHdrToneMapParameters_HlgDecodedLuminanceIsIndependentOfMaxCll()
    {
        const float masteringMax = 1000f;
        float[] maxContentLightLevels = [400f, 1000f, 4000f, 10000f];

        // 固定的输入像素：HLG 测试图的 10 阶灰阶与 7 条彩条。
        Vector3[] pixels = new Vector3[SyntheticTestBench.HlgStepCount + SyntheticTestBench.HdrColorPatchCount];
        for (int i = 0; i < SyntheticTestBench.HlgStepCount; i++)
            pixels[i] = new Vector3(ColorPipelineMath.HlgOetf(SyntheticTestBench.GetHlgStepSceneLinear(i)));
        for (int i = 0; i < SyntheticTestBench.HdrColorPatchCount; i++)
        {
            Vector3 scene = SyntheticTestBench.GetHlgColorPatchSceneLinear(i);
            pixels[SyntheticTestBench.HlgStepCount + i] = new Vector3(ColorPipelineMath.HlgOetf(scene.X), ColorPipelineMath.HlgOetf(scene.Y), ColorPipelineMath.HlgOetf(scene.Z));
        }

        HdrToneMapParameters[] toneMapped = new HdrToneMapParameters[maxContentLightLevels.Length];
        HdrToneMapParameters[] clipped    = new HdrToneMapParameters[maxContentLightLevels.Length];
        for (int i = 0; i < maxContentLightLevels.Length; i++)
        {
            VideoFrameDescriptor frame = CreateFrame(TransferFunction.Hlg, ColorPrimaries.Bt2020, new HdrMetadata(masteringMax, 0f, maxContentLightLevels[i], 0f));
            toneMapped[i] = ColorPipelineMath.ComputeHdrToneMapParameters(frame, new VideoRenderOptions { ToneMappingEnabled = true });
            clipped[i]    = ColorPipelineMath.ComputeHdrToneMapParameters(frame, new VideoRenderOptions { ToneMappingEnabled = false });

            // 只有内容峰值随 MaxCLL 变化，参考显示峰值与系统伽马保持不变。
            Assert.That(toneMapped[i].SourcePeakNits, Is.EqualTo(maxContentLightLevels[i]));
            Assert.That(toneMapped[i].HlgReferencePeakNits, Is.EqualTo(masteringMax));
            Assert.That(toneMapped[i].HlgSystemGamma, Is.EqualTo(ReferenceHlgSystemGamma(masteringMax)).Within(HlgTolerance));
        }

        foreach (Vector3 pixel in pixels)
        {
            Vector3 reference = ColorPipelineMath.TransformHdrToSdr(pixel, in clipped[0]);
            for (int i = 1; i < maxContentLightLevels.Length; i++)
            {
                Assert.That(ColorPipelineMath.TransformHdrToSdr(pixel, in clipped[i]), Is.EqualTo(reference), $"{pixel} with MaxCLL {maxContentLightLevels[i]}");
            }
        }

        // 对照：开启 BT.2390 后，满量程白（解码为 1000 nits）在内容峰值 400 与 10000 nits 下的输出不同。
        Vector3 fullWhite = pixels[SyntheticTestBench.HlgStepCount - 1];
        Assert.That(ColorPipelineMath.TransformHdrToSdr(fullWhite, in toneMapped[0]), Is.Not.EqualTo(ColorPipelineMath.TransformHdrToSdr(fullWhite, in toneMapped[^1])));
    }

    /// <summary>
    ///     <para>
    ///         验证 <c>default(VideoRenderOptions)</c> 的全零字段在使用期一律取推荐默认值：PQ / HLG 源启用 BT.2390 滚降并解析为 1000 → 203 nits、sRGB 目标，
    ///         不出现除零或 NaN；BT.709 + sRGB 源与目标一致，不需要执行该阶段。
    ///     </para>
    ///     <para>
    ///         Verifies that the zero fields of <c>default(VideoRenderOptions)</c> resolve to the recommended defaults at use time:
    ///         PQ / HLG sources get the BT.2390 roll-off at 1000 to 203 nits with an sRGB target and no division by zero or NaN,
    ///         while a BT.709 + sRGB source matches the target and needs no pass.
    ///     </para>
    /// </summary>
    [Test]
    public void ComputeHdrToneMapParameters_DefaultOptionsResolveToRecommendedSetup()
    {
        VideoRenderOptions options = default;

        // BT.709 + sRGB 源：源与目标的色域及传输函数一致，直通。
        HdrToneMapParameters sdr = ColorPipelineMath.ComputeHdrToneMapParameters(CreateFrame(TransferFunction.Srgb, ColorPrimaries.Bt709), options);
        Assert.That(sdr.NeedsPass, Is.False);
        Assert.That(sdr.TargetTransfer, Is.EqualTo(TransferFunction.Srgb));
        Assert.That(sdr.TargetPeakNits, Is.EqualTo(203f));
        Assert.That(sdr.SourcePeakNits, Is.EqualTo(203f));
        AssertAllFieldsFinite(sdr);

        // 无元数据的 PQ 源：内容峰值回退 1000 nits，目标峰值回退 203 nits，并按推荐默认启用 BT.2390。
        HdrToneMapParameters pq = ColorPipelineMath.ComputeHdrToneMapParameters(CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020), options);
        Assert.That(pq.NeedsPass, Is.True);
        Assert.That(pq.ToneMappingEnabled, Is.True);
        Assert.That(pq.TargetTransfer, Is.EqualTo(TransferFunction.Srgb));
        Assert.That(pq.SourcePeakNits, Is.EqualTo(1000f));
        Assert.That(pq.TargetPeakNits, Is.EqualTo(203f));
        AssertAllFieldsFinite(pq);

        // 参考管线在 default 选项下走滚降：1000 → 203 nits 时 100 nits 由 BT.2390 压到约 179.4 nits，明显区别于裁切路径的 100 / 203。
        double mapped = ReferenceBt2390(100.0, 1000.0, 203.0);
        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(new Vector3(ColorPipelineMath.PqOetf(100f)), in pq),
                            (float)ReferenceSrgbOetf(mapped / 203.0), ReferenceSdrTolerance, "100 nits with default options");
        Assert.That(ColorPipelineMath.TransformHdrToSdr(new Vector3(ColorPipelineMath.PqOetf(1000f)), in pq), Is.EqualTo(Vector3.One));

        // 无元数据的 HLG 源：参考显示峰值同样回退 1000 nits，γ(1000) = 1.2。
        HdrToneMapParameters hlg = ColorPipelineMath.ComputeHdrToneMapParameters(CreateFrame(TransferFunction.Hlg, ColorPrimaries.Bt2020), options);
        Assert.That(hlg.ToneMappingEnabled, Is.True);
        Assert.That(hlg.SourcePeakNits, Is.EqualTo(1000f));
        Assert.That(hlg.TargetPeakNits, Is.EqualTo(203f));
        Assert.That(hlg.HlgReferencePeakNits, Is.EqualTo(1000f));
        Assert.That(hlg.HlgSystemGamma, Is.EqualTo(1.2f));
        AssertAllFieldsFinite(hlg);

        // 帧内元数据仍按优先级解析；公开的内容峰值解析对 default 选项同样回退 1000 nits。
        VideoFrameDescriptor withMetadata = CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020, new HdrMetadata(4000f, 0f, 0f, 0f));
        Assert.That(ColorPipelineMath.ComputeHdrToneMapParameters(withMetadata, options).SourcePeakNits, Is.EqualTo(4000f));
        Assert.That(ColorPipelineMath.ResolveSourcePeakNits(withMetadata, options), Is.EqualTo(4000f));
        Assert.That(ColorPipelineMath.ResolveSourcePeakNits(CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020), options), Is.EqualTo(1000f));
    }

    /// <summary>
    ///     <para>
    ///         验证 <c>default(VideoRenderOptions)</c> 就色调映射参数解析而言与推荐默认值等价，缩放滤镜保持 <c>Bilinear</c>：
    ///         对 HDR 与 SDR、BT.709 与 BT.2020、带与不带元数据的帧，解析出的全部参数逐位相同。
    ///     </para>
    ///     <para>
    ///         Verifies that <c>default(VideoRenderOptions)</c> is equivalent to the recommended defaults as far as tone mapping parameter resolution goes,
    ///         keeping the Bilinear scaling filter: for HDR and SDR, BT.709 and BT.2020, frames with and without metadata, every resolved parameter is bit-identical.
    ///     </para>
    /// </summary>
    [Test]
    public void ComputeHdrToneMapParameters_DefaultOptionsEqualRecommendedOptionsExceptScalingFilter()
    {
        VideoRenderOptions recommended = new() { ScalingFilter = ScalingFilter.Bilinear };

        // 推荐默认值只差缩放滤镜：换回 Catmull-Rom 后就是 VideoRenderOptions.Default。
        Assert.That(default(VideoRenderOptions).ScalingFilter, Is.EqualTo(ScalingFilter.Bilinear));
        Assert.That(recommended with { ScalingFilter = ScalingFilter.CatmullRom }, Is.EqualTo(VideoRenderOptions.Default));

        (TransferFunction Transfer, ColorPrimaries Primaries, HdrMetadata Metadata)[] frames =
        [
            (TransferFunction.Pq,     ColorPrimaries.Bt2020, default),
            (TransferFunction.Pq,     ColorPrimaries.Bt2020, new HdrMetadata(1000f, 0f, 4000f, 0f)),
            (TransferFunction.Hlg,    ColorPrimaries.Bt2020, new HdrMetadata(1000f, 0f, 4000f, 0f)),
            (TransferFunction.Pq,     ColorPrimaries.Bt709,  default),
            (TransferFunction.Srgb,   ColorPrimaries.Bt709,  default),
            (TransferFunction.Bt1886, ColorPrimaries.Bt709,  default),
            (TransferFunction.Srgb,   ColorPrimaries.Bt2020, default),
        ];

        foreach ((TransferFunction transfer, ColorPrimaries primaries, HdrMetadata metadata) in frames)
        {
            VideoFrameDescriptor frame = CreateFrame(transfer, primaries, metadata);
            Assert.That(ColorPipelineMath.ComputeHdrToneMapParameters(frame, default),
                        Is.EqualTo(ColorPipelineMath.ComputeHdrToneMapParameters(frame, recommended)),
                        $"{transfer} {primaries} with default options");
        }
    }

    /// <summary>
    ///     <para>验证色调映射参数计算拒绝非法的帧描述符或渲染选项。</para>
    ///     <para>Verifies the tone mapping parameter computation rejects invalid frame descriptors or render options.</para>
    /// </summary>
    [Test]
    public void ComputeHdrToneMapParameters_RejectsInvalidFrameOrOptions()
    {
        // 母版最小亮度不小于最大亮度，元数据非法。
        VideoFrameDescriptor valid           = CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020);
        VideoFrameDescriptor invalidMetadata = CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020, new HdrMetadata(1000f, 1000f, 0f, 0f));
        VideoFrameDescriptor oddWidth        = new(15, 8, PixelFormat.P010, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited);
        VideoRenderOptions   invalidPeak     = new() { PeakNits = 10f };
        VideoRenderOptions   invalidTarget   = new() { TargetTransfer = TransferFunction.Pq };

        Assert.That(() => ColorPipelineMath.ComputeHdrToneMapParameters(valid, invalidPeak), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeHdrToneMapParameters(valid, invalidTarget), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeHdrToneMapParameters(invalidMetadata, new()), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ComputeHdrToneMapParameters(oddWidth, new()), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    ///     <para>验证 maxRGB 色调映射在三通道最大值不大于 1e-6（含全部分量非正）时输出黑色。</para>
    ///     <para>Verifies maxRGB tone mapping returns black when no channel exceeds 1e-6, including all-non-positive inputs.</para>
    /// </summary>
    [Test]
    public void ApplyHdrToneMap_ReturnsBlackWhenNoChannelExceedsBlackThreshold()
    {
        HdrToneMapParameters parameters = CreateIdentityParameters(1000f, 203f);

        Assert.That(ColorPipelineMath.ApplyHdrToneMap(Vector3.Zero, in parameters), Is.EqualTo(Vector3.Zero));
        Assert.That(ColorPipelineMath.ApplyHdrToneMap(new Vector3(-1000f, -1f, -0.5f), in parameters), Is.EqualTo(Vector3.Zero));
        Assert.That(ColorPipelineMath.ApplyHdrToneMap(new Vector3(1e-7f, 1e-7f, 1e-7f), in parameters), Is.EqualTo(Vector3.Zero));
    }

    /// <summary>
    ///     <para>
    ///         验证 maxRGB 色调映射按映射后的峰值与输入峰值的比例同比例缩放三个通道并除以目标峰值，
    ///         负分量按 0 处理，输出最大分量不超过 1。
    ///     </para>
    ///     <para>
    ///         Verifies maxRGB tone mapping scales all three channels by the ratio of the mapped peak to the input peak and divides by the target peak,
    ///         treats negative components as zero, and keeps the largest output component at or below 1.
    ///     </para>
    /// </summary>
    [Test]
    public void ApplyHdrToneMap_ScalesAllChannelsByMappedPeakRatio()
    {
        // 源峰 1000 nits：maxRGB = 1000 nits 恰为源峰值，映射到 203 nits 后三通道同比例缩放。
        HdrToneMapParameters parameters = CreateIdentityParameters(1000f, 203f);
        AssertVectorWithin(ColorPipelineMath.ApplyHdrToneMap(new Vector3(1000f, 500f, 250f), in parameters),
                           new Vector3(1f, 0.5f, 0.25f),
                           MatrixTolerance,
                           "peak 1000");
        AssertVectorWithin(ColorPipelineMath.ApplyHdrToneMap(new Vector3(1000f, -500f, 250f), in parameters),
                           new Vector3(1f, 0f, 0.25f),
                           MatrixTolerance,
                           "negative component");

        // 源峰 4000 nits：1000 nits 的映射亮度参考值为 193.696264 nits，三通道仍按 1000 : 500 : 250 的比例。
        HdrToneMapParameters wide = CreateIdentityParameters(4000f, 203f);
        AssertVectorWithin(ColorPipelineMath.ApplyHdrToneMap(new Vector3(1000f, 500f, 250f), in wide),
                           new Vector3(0.95416879f, 0.47708440f, 0.23854220f),
                           MatrixTolerance,
                           "peak 4000");

        // 关闭色调映射后直接按目标峰值归一化并裁切。
        HdrToneMapParameters clipped = CreateIdentityParameters(1000f, 203f, toneMappingEnabled: false);
        Assert.That(ColorPipelineMath.ApplyHdrToneMap(new Vector3(1000f, 500f, 250f), in clipped), Is.EqualTo(Vector3.One));
    }

    /// <summary>
    ///     <para>
    ///         验证"同色域 / 跨色域 × 开 / 关滚降"四象限的真值表：源与目标原色相同时不做任何色域类去饱和
    ///         （关闭滚降即按目标峰值归一化后逐通道硬裁切，开启滚降按 maxRGB 等比缩放）；
    ///         跨色域时负分量的保亮度去饱和与超 1 分量的压缩保持不变。源峰 10000 → 目标峰 203 nits。
    ///     </para>
    ///     <para>
    ///         Verifies the truth table of the four quadrants "same primaries / across primaries × roll-off on / off":
    ///         with identical source and target primaries no gamut-style desaturation is applied (with roll-off off each channel is hard-clipped
    ///         after normalization by the target peak; with roll-off on channels scale proportionally to maxRGB); across primaries the
    ///         luminance-preserving desaturation of negative components and the compression of components above 1 are unchanged. Source peak 10000 to target peak 203 nits.
    ///     </para>
    /// </summary>
    /// <param name="r">
    ///     <para>源色域的绝对线性红分量（nits）。</para>
    ///     <para>Absolute linear red component in nits in the source primaries.</para>
    /// </param>
    /// <param name="g">
    ///     <para>源色域的绝对线性绿分量（nits）。</para>
    ///     <para>Absolute linear green component in nits in the source primaries.</para>
    /// </param>
    /// <param name="b">
    ///     <para>源色域的绝对线性蓝分量（nits）。</para>
    ///     <para>Absolute linear blue component in nits in the source primaries.</para>
    /// </param>
    /// <param name="crossGamut">
    ///     <para>是否为跨色域（源为 BT.2020）；为 <see langword="false" /> 时源为 BT.709，与目标原色相同。</para>
    ///     <para>Whether the gamut is crossed (BT.2020 source); <see langword="false" /> means a BT.709 source sharing the target primaries.</para>
    /// </param>
    /// <param name="toneMappingEnabled">
    ///     <para>是否开启 BT.2390 滚降。</para>
    ///     <para>Whether the BT.2390 roll-off is enabled.</para>
    /// </param>
    /// <param name="expectedR">
    ///     <para>按标准公式以双精度独立推导的 BT.709 归一化线性红分量。</para>
    ///     <para>Normalized BT.709 linear red component derived independently in double precision from the standard formulas.</para>
    /// </param>
    /// <param name="expectedG">
    ///     <para>按标准公式以双精度独立推导的 BT.709 归一化线性绿分量。</para>
    ///     <para>Normalized BT.709 linear green component derived independently in double precision from the standard formulas.</para>
    /// </param>
    /// <param name="expectedB">
    ///     <para>按标准公式以双精度独立推导的 BT.709 归一化线性蓝分量。</para>
    ///     <para>Normalized BT.709 linear blue component derived independently in double precision from the standard formulas.</para>
    /// </param>
    [TestCase(400f, 0f, 0f, false, false, 1f, 0f, 0f)]
    [TestCase(400f, 0f, 0f, false, true, 0.71108066f, 0f, 0f)]
    [TestCase(5f, 2.5f, 1.25f, false, false, 0.02463054f, 0.01231527f, 0.00615764f)]
    [TestCase(5f, 2.5f, 1.25f, false, true, 0.02463054f, 0.01231527f, 0.00615764f)]
    [TestCase(1000f, 1000f, 1000f, false, false, 1f, 1f, 1f)]
    [TestCase(1000f, 1000f, 1000f, false, true, 0.88374343f, 0.88374343f, 0.88374343f)]
    [TestCase(1000f, 0f, 0f, true, false, 1f, 0f, 0.35552983f)]
    [TestCase(1000f, 0f, 0f, true, true, 1f, 0.01940400f, 0.07785369f)]
    [TestCase(5f, 2.5f, 1.25f, true, false, 0.03321325f, 0.01083281f, 0.00520301f)]
    [TestCase(5f, 2.5f, 1.25f, true, true, 0.03321325f, 0.01083281f, 0.00520301f)]
    [TestCase(1000f, 1000f, 1000f, true, false, 1f, 1f, 1f)]
    [TestCase(1000f, 1000f, 1000f, true, true, 0.88374343f, 0.88374343f, 0.88374343f)]
    public void ApplyHdrToneMap_MatchesGamutByRollOffQuadrantTruthTable(
        float r, float g, float b, bool crossGamut, bool toneMappingEnabled,
        float expectedR, float expectedG, float expectedB)
    {
        ColorPrimaries primaries = crossGamut ? ColorPrimaries.Bt2020 : ColorPrimaries.Bt709;
        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(
            CreateFrame(TransferFunction.Pq, primaries),
            new VideoRenderOptions { PeakNits = 10000f, TargetNits = 203f, ToneMappingEnabled = toneMappingEnabled });

        string quadrant = $"{(crossGamut ? "BT.2020" : "BT.709")} source, roll-off {(toneMappingEnabled ? "on" : "off")}, ({r}, {g}, {b}) nits";
        AssertVectorWithin(ColorPipelineMath.ApplyHdrToneMap(new Vector3(r, g, b), in parameters),
                           new Vector3(expectedR, expectedG, expectedB),
                           MatrixTolerance,
                           quadrant);
    }

    /// <summary>
    ///     <para>
    ///         验证同色域关闭滚降的裁切路径：BT.709 原色 PQ 源的纯红 400 nits 经目标峰值 203 nits 归一化后逐通道硬裁切，
    ///         sRGB 8-bit 输出恰为 (255, 0, 0)，不再被保亮度去饱和冲淡成 (255, 140, 140)。
    ///     </para>
    ///     <para>
    ///         Verifies the same-primaries clipped path with roll-off disabled: pure red at 400 nits from a BT.709-primaries PQ source is normalized
    ///         by the 203-nit target peak and hard-clipped per channel, yielding exactly the sRGB 8-bit output (255, 0, 0) instead of being washed out
    ///         to (255, 140, 140) by luminance-preserving desaturation.
    ///     </para>
    /// </summary>
    [Test]
    public void TransformHdrToSdr_SamePrimariesClippedPathHardClipsEachChannel()
    {
        VideoFrameDescriptor frame = CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt709);
        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(
            frame,
            new VideoRenderOptions { TargetNits = 203f, TargetTransfer = TransferFunction.Srgb, ToneMappingEnabled = false });

        Vector3 pureRed400Nits = new(ColorPipelineMath.PqOetf(400f), 0f, 0f);
        Vector3 sdr            = ColorPipelineMath.TransformHdrToSdr(pureRed400Nits, in parameters);

        // 线性 (400 / 203, 0, 0) 裁切为 (1, 0, 0)，sRGB OETF 保持 (1, 0, 0)；项目的 8-bit 量化规则为 round(码值 × 255)。
        Assert.That(sdr, Is.EqualTo(new Vector3(1f, 0f, 0f)));
        Assert.That(To8BitCode(sdr.X), Is.EqualTo(255));
        Assert.That(To8BitCode(sdr.Y), Is.EqualTo(0));
        Assert.That(To8BitCode(sdr.Z), Is.EqualTo(0));
    }

    /// <summary>
    ///     <para>验证 PQ 灰阶经端到端参考管线（PQ EOTF → BT.2390 → 目标峰值归一化 → sRGB OETF）后与独立参考值一致。</para>
    ///     <para>Verifies PQ gray levels through the end-to-end reference pipeline (PQ EOTF, BT.2390, target-peak normalization, sRGB OETF) match independent reference values.</para>
    /// </summary>
    /// <param name="nits">
    ///     <para>输入的绝对线性亮度（nits）。</para>
    ///     <para>Input absolute linear luminance in nits.</para>
    /// </param>
    /// <param name="sourcePeakNits">
    ///     <para>有效源峰值亮度（nits）。</para>
    ///     <para>Effective source peak luminance in nits.</para>
    /// </param>
    /// <param name="expectedSrgb">
    ///     <para>参考管线输出的 sRGB 码值。</para>
    ///     <para>Output sRGB code value of the reference pipeline.</para>
    /// </param>
    [TestCase(10f,    10000f, 0.24592789f)]
    [TestCase(100f,   10000f, 0.64437260f)]
    [TestCase(203f,   10000f, 0.76530932f)]
    [TestCase(400f,   10000f, 0.86027581f)]
    [TestCase(1000f,  10000f, 0.94704765f)]
    [TestCase(2000f,  10000f, 0.98192510f)]
    [TestCase(4000f,  10000f, 0.99672730f)]
    [TestCase(10000f, 10000f, 1f)]
    [TestCase(50f,    1000f, 0.53343696f)]
    [TestCase(100f,   1000f, 0.72837419f)]
    [TestCase(203f,   1000f, 0.89799850f)]
    [TestCase(400f,   1000f, 0.97938324f)]
    [TestCase(1000f,  1000f, 1f)]
    public void TransformHdrToSdr_PqGrayMatchesReferenceValues(float nits, float sourcePeakNits, float expectedSrgb)
    {
        // 以 MaxCLL 携带源峰值；三通道相等的灰阶不受色域矩阵影响。
        VideoFrameDescriptor frame = SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010) with
        {
            HdrMetadata = new HdrMetadata(0f, 0f, sourcePeakNits, 0f),
        };

        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(frame, VideoRenderOptions.Default);
        float                 pqCode     = ColorPipelineMath.PqOetf(nits);

        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(new Vector3(pqCode), in parameters),
                            expectedSrgb,
                            ReferenceSdrTolerance,
                            $"{nits} nits with peak {sourcePeakNits}");
    }

    /// <summary>
    ///     <para>
    ///         验证 PQ 阶梯图在常用设置（Peak = 10000 → Target = 203 nits，sRGB，BT.2390 开启）下的 8-bit 采样值保持既定验收值：
    ///         0 nits → 0、100 → 164、203 → 195、1000 → 241、10000 → 255。期望码值由独立双精度参考按 round(sRGB_OETF(BT.2390(L) / 203) × 255) 得出。
    ///     </para>
    ///     <para>
    ///         Verifies the 8-bit samples of the PQ step chart under the common setup (Peak = 10000 to Target = 203 nits, sRGB, BT.2390 enabled) keep
    ///         the established acceptance values: 0 nits to 0, 100 to 164, 203 to 195, 1000 to 241, 10000 to 255.
    ///         Expected codes come from the independent double-precision reference as round(sRGB_OETF(BT.2390(L) / 203) × 255).
    ///     </para>
    /// </summary>
    /// <param name="nits">
    ///     <para>输入的绝对线性亮度（nits）。</para>
    ///     <para>Input absolute linear luminance in nits.</para>
    /// </param>
    /// <param name="expectedCode">
    ///     <para>既定验收的 8-bit 码值。</para>
    ///     <para>Established acceptance 8-bit code.</para>
    /// </param>
    [TestCase(0f, 0)]
    [TestCase(100f, 164)]
    [TestCase(203f, 195)]
    [TestCase(1000f, 241)]
    [TestCase(10000f, 255)]
    public void TransformHdrToSdr_PqStepChartEightBitSamplesStayPinned(float nits, int expectedCode)
    {
        HdrToneMapParameters parameters = CreatePqStepChartParameters();
        Vector3              sdr        = ColorPipelineMath.TransformHdrToSdr(new Vector3(ColorPipelineMath.PqOetf(nits)), in parameters);

        // 独立参考先复现既定验收码值，再与被测实现比较，避免用实现输出反过来当期望。
        double mapped       = ReferenceBt2390(nits, 10000.0, 203.0);
        double expectedSrgb = ReferenceSrgbOetf(mapped / 203.0);
        Assert.That(To8BitCode((float)expectedSrgb), Is.EqualTo(expectedCode), "independent reference");

        AssertNeutralWithin(sdr, (float)expectedSrgb, ReferenceSdrTolerance, $"{nits} nits");
        Assert.That(To8BitCode(sdr.X), Is.EqualTo(expectedCode), $"{nits} nits (R)");
        Assert.That(To8BitCode(sdr.Y), Is.EqualTo(expectedCode), $"{nits} nits (G)");
        Assert.That(To8BitCode(sdr.Z), Is.EqualTo(expectedCode), $"{nits} nits (B)");
    }

    /// <summary>
    ///     <para>
    ///         验证 PQ 阶梯图 14 阶经端到端管线后严格递增、全部落在 [0, 1]：0 nits 阶纯黑，
    ///         4000 nits 阶仍低于纯白（高光保留层次而非硬切），10000 nits 阶到达纯白。
    ///     </para>
    ///     <para>
    ///         Verifies the 14 PQ step-chart levels stay strictly increasing and within [0, 1] through the end-to-end pipeline:
    ///         the 0-nit step is pure black, the 4000-nit step stays below pure white (highlights keep gradation instead of hard clipping),
    ///         and the 10000-nit step reaches pure white.
    ///     </para>
    /// </summary>
    [Test]
    public void TransformHdrToSdr_PqStepChartIsStrictlyIncreasingAndStaysInUnitRange()
    {
        HdrToneMapParameters parameters = CreatePqStepChartParameters();
        ReadOnlySpan<float>  luminances = SyntheticTestBench.PqStepLuminances;
        Vector3              previous   = new(-1f);

        for (int i = 0; i < luminances.Length; i++)
        {
            Vector3 sdr = ColorPipelineMath.TransformHdrToSdr(new Vector3(ColorPipelineMath.PqOetf(luminances[i])), in parameters);

            // 三通道各自严格递增并落在 [0, 1]，且保持中性（极差不超过容差）。
            Assert.That(sdr.X, Is.GreaterThan(previous.X), $"{luminances[i]} nits (R)");
            Assert.That(sdr.Y, Is.GreaterThan(previous.Y), $"{luminances[i]} nits (G)");
            Assert.That(sdr.Z, Is.GreaterThan(previous.Z), $"{luminances[i]} nits (B)");
            Assert.That(sdr.X, Is.InRange(0f, 1f), $"{luminances[i]} nits (R)");
            Assert.That(sdr.Y, Is.InRange(0f, 1f), $"{luminances[i]} nits (G)");
            Assert.That(sdr.Z, Is.InRange(0f, 1f), $"{luminances[i]} nits (B)");
            Assert.That(ChannelSpread(sdr), Is.LessThanOrEqualTo(MatrixTolerance), $"{luminances[i]} nits");
            previous = sdr;
        }

        // 4000 nits 阶仍低于纯白（sRGB 参考值 0.99672730），说明高光保留层次而非硬切；10000 nits 阶恰为纯白。
        Vector3 below   = ColorPipelineMath.TransformHdrToSdr(new Vector3(ColorPipelineMath.PqOetf(4000f)), in parameters);
        Vector3 nominal = ColorPipelineMath.TransformHdrToSdr(new Vector3(ColorPipelineMath.PqOetf(10000f)), in parameters);

        Assert.That(ColorPipelineMath.TransformHdrToSdr(Vector3.Zero, in parameters), Is.EqualTo(Vector3.Zero));
        Assert.That(below.X, Is.LessThan(1f), "4000 nits (R)");
        Assert.That(below.Y, Is.LessThan(1f), "4000 nits (G)");
        Assert.That(below.Z, Is.LessThan(1f), "4000 nits (B)");
        AssertNeutralWithin(below, 0.99672730f, ReferenceSdrTolerance, "4000 nits");
        AssertNeutralWithin(nominal, 1f, ReferenceSdrTolerance, "10000 nits");
    }

    /// <summary>
    ///     <para>
    ///         验证关闭 BT.2390 只影响已进入滚降段的高光：膝点以下两路结果相同，
    ///         滚降段内开启时保留层次、关闭时硬切到 1。
    ///     </para>
    ///     <para>
    ///         Verifies disabling BT.2390 only affects highlights already inside the roll-off: below the knee both paths agree,
    ///         while inside the roll-off the enabled path keeps gradation and the disabled path hard-clips to 1.
    ///     </para>
    /// </summary>
    [Test]
    public void TransformHdrToSdr_DisablingToneMappingOnlyHardClipsRolledOffHighlights()
    {
        HdrToneMapParameters toneMapped = CreatePqStepChartParameters();
        HdrToneMapParameters clipped    = CreatePqStepChartParameters(new VideoRenderOptions { ToneMappingEnabled = false });

        // 膝点（23.49 nits）以下两路一致：10 nits 均为 sRGB(10 / 203)。
        Vector3 dark         = new(ColorPipelineMath.PqOetf(10f));
        float   expectedDark = (float)ReferenceSrgbOetf(10.0 / 203.0);
        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(dark, in toneMapped), expectedDark, MatrixTolerance, "tone mapped 10 nits");
        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(dark, in clipped), expectedDark, MatrixTolerance, "clipped 10 nits");

        // 400 / 1000 / 4000 nits：关闭时三个通道全部硬切到 1，开启时三通道各自仍低于 1 并等于独立参考值。
        (float Nits, float ExpectedSrgb)[] rolledOff = [(400f, 0.86027581f), (1000f, 0.94704765f), (4000f, 0.99672730f)];
        foreach ((float nits, float expectedSrgb) in rolledOff)
        {
            Vector3 pq            = new(ColorPipelineMath.PqOetf(nits));
            Vector3 toneMappedSdr = ColorPipelineMath.TransformHdrToSdr(pq, in toneMapped);

            Assert.That(ColorPipelineMath.TransformHdrToSdr(pq, in clipped), Is.EqualTo(Vector3.One), $"{nits} nits clipped");
            AssertNeutralWithin(toneMappedSdr, expectedSrgb, ReferenceSdrTolerance, $"{nits} nits tone mapped");
            Assert.That(toneMappedSdr.X, Is.LessThan(1f), $"{nits} nits tone mapped (R)");
            Assert.That(toneMappedSdr.Y, Is.LessThan(1f), $"{nits} nits tone mapped (G)");
            Assert.That(toneMappedSdr.Z, Is.LessThan(1f), $"{nits} nits tone mapped (B)");
        }
    }

    /// <summary>
    ///     <para>验证中性灰经 BT.2020 到 BT.709 色域映射后仍是中性灰：R、G、B 各自等于独立参考值，且三分量极差不超过容差（无色偏）。</para>
    ///     <para>Verifies neutral gray stays neutral across the BT.2020 to BT.709 gamut mapping: R, G, and B each equal the independent reference value and the channel spread stays within tolerance (no color shift).</para>
    /// </summary>
    /// <param name="nits">
    ///     <para>输入的绝对线性亮度（nits）。</para>
    ///     <para>Input absolute linear luminance in nits.</para>
    /// </param>
    /// <param name="expectedSrgb">
    ///     <para>按 BT.2390 与 sRGB 以双精度独立算出的中性灰码值（10000 → 203 nits）。</para>
    ///     <para>Neutral gray code value computed independently in double precision from BT.2390 and sRGB (10000 to 203 nits).</para>
    /// </param>
    [TestCase(0f,     0f)]
    [TestCase(1f,     0.06029110f)]
    [TestCase(5f,     0.17044120f)]
    [TestCase(10f,    0.24592789f)]
    [TestCase(25f,    0.38572980f)]
    [TestCase(50f,    0.51473235f)]
    [TestCase(100f,   0.64437260f)]
    [TestCase(203f,   0.76530932f)]
    [TestCase(400f,   0.86027581f)]
    [TestCase(600f,   0.90475005f)]
    [TestCase(1000f,  0.94704765f)]
    [TestCase(2000f,  0.98192510f)]
    [TestCase(4000f,  0.99672730f)]
    [TestCase(10000f, 1f)]
    public void TransformHdrToSdr_KeepsNeutralGrayNeutralAcrossBt2020ToBt709Mapping(float nits, float expectedSrgb)
    {
        HdrToneMapParameters parameters = CreatePqStepChartParameters();

        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(new Vector3(ColorPipelineMath.PqOetf(nits)), in parameters),
                            expectedSrgb,
                            ReferenceSdrTolerance,
                            $"{nits} nits");
    }

    /// <summary>
    ///     <para>
    ///         验证 1000 nits 下的 7 个高饱和 BT.2020 色块经端到端管线（10000 → 203 nits）后与独立参考值一致，
    ///         全部分量落在 [0, 1]，直接裁切负通道造成的色相偏移已被保亮度去饱和消除。
    ///     </para>
    ///     <para>
    ///         Verifies the seven saturated BT.2020 patches at 1000 nits match independent reference values through the end-to-end pipeline
    ///         (10000 -> 203 nits) with every component within [0, 1]; the hue shift a naive negative-channel clip would cause is removed by
    ///         luminance-preserving desaturation.
    ///     </para>
    /// </summary>
    /// <param name="patchIndex">
    ///     <para>色块索引，依次为白、黄、青、绿、品红、红、蓝。</para>
    ///     <para>Patch index: white, yellow, cyan, green, magenta, red, and blue in order.</para>
    /// </param>
    /// <param name="expectedR">
    ///     <para>参考 sRGB 红分量。</para>
    ///     <para>Reference sRGB red component.</para>
    /// </param>
    /// <param name="expectedG">
    ///     <para>参考 sRGB 绿分量。</para>
    ///     <para>Reference sRGB green component.</para>
    /// </param>
    /// <param name="expectedB">
    ///     <para>参考 sRGB 蓝分量。</para>
    ///     <para>Reference sRGB blue component.</para>
    /// </param>
    [TestCase(0, 0.94704765f, 0.94704765f, 0.94704765f)]
    [TestCase(1, 0.97088170f, 0.94736759f, 0f)]
    [TestCase(2, 0f, 0.92223863f, 0.89753221f)]
    [TestCase(3, 0f, 0.91358708f, 0.51749509f)]
    [TestCase(4, 1f, 0.18066865f, 0.86752344f)]
    [TestCase(5, 1f, 0.14911448f, 0.30915432f)]
    [TestCase(6, 0f, 0.17402849f, 0.71701010f)]
    public void TransformHdrToSdr_Bt2020ColorPatchesMatchReferenceValues(int patchIndex, float expectedR, float expectedG, float expectedB)
    {
        HdrToneMapParameters parameters = CreatePqStepChartParameters();
        Vector3              nits      = SyntheticTestBench.GetPqColorPatchLinearNits(patchIndex);
        Vector3              pq        = new(ColorPipelineMath.PqOetf(nits.X), ColorPipelineMath.PqOetf(nits.Y), ColorPipelineMath.PqOetf(nits.Z));

        AssertVectorWithin(ColorPipelineMath.TransformHdrToSdr(pq, in parameters),
                           new Vector3(expectedR, expectedG, expectedB),
                           ReferenceSdrTolerance,
                           $"BT.2020 patch {patchIndex}");
    }

    /// <summary>
    ///     <para>验证 HLG 灰阶经端到端参考管线（逆 OETF → OOTF → BT.2390 → 目标峰值归一化 → sRGB OETF，L_W = 1000 nits）后与独立参考值一致。</para>
    ///     <para>Verifies HLG gray levels through the end-to-end reference pipeline (inverse OETF, OOTF, BT.2390, target-peak normalization, sRGB OETF with L_W = 1000 nits) match independent reference values.</para>
    /// </summary>
    /// <param name="sceneLinear">
    ///     <para>场景线性光 E_S。</para>
    ///     <para>Scene-linear light E_S.</para>
    /// </param>
    /// <param name="expectedSrgb">
    ///     <para>参考管线输出的 sRGB 码值。</para>
    ///     <para>Output sRGB code value of the reference pipeline.</para>
    /// </param>
    [TestCase(0f,    0f)]
    [TestCase(0.02f, 0.23494176f)]
    [TestCase(0.05f, 0.40343818f)]
    [TestCase(0.1f,  0.59332949f)]
    [TestCase(0.2f,  0.82769040f)]
    [TestCase(0.35f, 0.94779796f)]
    [TestCase(0.5f,  0.98450386f)]
    [TestCase(0.7f,  0.99785513f)]
    [TestCase(0.85f, 0.99979611f)]
    [TestCase(1f,    1f)]
    public void TransformHdrToSdr_HlgGrayRampMatchesReferenceValues(float sceneLinear, float expectedSrgb)
    {
        // HLG 测试图不携带 HDR 元数据，内容峰值与 OOTF 参考显示峰值都回退到 PeakNits 的默认值 1000 nits，系统伽马为 1.2。
        HdrToneMapParameters parameters = CreateHlgTestChartParameters();
        float                 signal    = ColorPipelineMath.HlgOetf(sceneLinear);

        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(new Vector3(signal), in parameters),
                            expectedSrgb,
                            ReferenceSdrTolerance,
                            $"scene linear {sceneLinear}");
    }

    /// <summary>
    ///     <para>验证 HLG 测试图的 10 阶灰阶经端到端管线后三通道各自严格递增且落在 [0, 1] 并保持中性：0.0 阶纯黑、1.0 阶到达纯白。</para>
    ///     <para>Verifies the 10 HLG test-chart gray steps stay strictly increasing in each of R, G, and B, within [0, 1], and neutral through the end-to-end pipeline, with the 0.0 step pure black and the 1.0 step pure white.</para>
    /// </summary>
    [Test]
    public void TransformHdrToSdr_HlgTestChartIsStrictlyIncreasingAndStaysInUnitRange()
    {
        HdrToneMapParameters parameters = CreateHlgTestChartParameters();
        ReadOnlySpan<float>  steps      = SyntheticTestBench.HlgStepSceneLinear;
        Vector3              previous   = new(-1f);
        Vector3              last       = default;

        for (int i = 0; i < steps.Length; i++)
        {
            Vector3 sdr = ColorPipelineMath.TransformHdrToSdr(new Vector3(ColorPipelineMath.HlgOetf(steps[i])), in parameters);

            Assert.That(sdr.X, Is.GreaterThan(previous.X), $"scene linear {steps[i]} (R)");
            Assert.That(sdr.Y, Is.GreaterThan(previous.Y), $"scene linear {steps[i]} (G)");
            Assert.That(sdr.Z, Is.GreaterThan(previous.Z), $"scene linear {steps[i]} (B)");
            Assert.That(sdr.X, Is.InRange(0f, 1f), $"scene linear {steps[i]} (R)");
            Assert.That(sdr.Y, Is.InRange(0f, 1f), $"scene linear {steps[i]} (G)");
            Assert.That(sdr.Z, Is.InRange(0f, 1f), $"scene linear {steps[i]} (B)");
            Assert.That(ChannelSpread(sdr), Is.LessThanOrEqualTo(MatrixTolerance), $"scene linear {steps[i]}");
            previous = sdr;
            last     = sdr;
        }

        Assert.That(ColorPipelineMath.TransformHdrToSdr(Vector3.Zero, in parameters), Is.EqualTo(Vector3.Zero));
        AssertNeutralWithin(last, 1f, ReferenceSdrTolerance, "scene linear 1.0");
    }

    /// <summary>
    ///     <para>
    ///         验证场景线性光幅度 0.75 的 7 个 BT.2020 彩条经端到端 HLG 管线（L_W = 1000 → 203 nits）后与独立参考值一致。
    ///     </para>
    ///     <para>
    ///         Verifies the seven BT.2020 color bars at 0.75 scene-linear amplitude match independent reference values through the end-to-end HLG pipeline (L_W = 1000 -> 203 nits).
    ///     </para>
    /// </summary>
    /// <param name="barIndex">
    ///     <para>彩条索引，依次为白、黄、青、绿、品红、红、蓝。</para>
    ///     <para>Bar index: white, yellow, cyan, green, magenta, red, and blue in order.</para>
    /// </param>
    /// <param name="expectedR">
    ///     <para>参考 sRGB 红分量。</para>
    ///     <para>Reference sRGB red component.</para>
    /// </param>
    /// <param name="expectedG">
    ///     <para>参考 sRGB 绿分量。</para>
    ///     <para>Reference sRGB green component.</para>
    /// </param>
    /// <param name="expectedB">
    ///     <para>参考 sRGB 蓝分量。</para>
    ///     <para>Reference sRGB blue component.</para>
    /// </param>
    [TestCase(0, 0.99887229f, 0.99887229f, 0.99887229f)]
    [TestCase(1, 1f, 0.98658209f, 0.69514759f)]
    [TestCase(2, 0f, 0.97209132f, 0.94612454f)]
    [TestCase(3, 0f, 0.96277052f, 0.54656556f)]
    [TestCase(4, 1f, 0.29996717f, 0.87436875f)]
    [TestCase(5, 1f, 0.25680765f, 0.36564891f)]
    [TestCase(6, 0f, 0.18151007f, 0.74222904f)]
    public void TransformHdrToSdr_HlgColorBarsMatchReferenceValues(int barIndex, float expectedR, float expectedG, float expectedB)
    {
        HdrToneMapParameters parameters = CreateHlgTestChartParameters();
        Vector3              scene     = SyntheticTestBench.GetHlgColorPatchSceneLinear(barIndex);
        Vector3              signal    = new(ColorPipelineMath.HlgOetf(scene.X), ColorPipelineMath.HlgOetf(scene.Y), ColorPipelineMath.HlgOetf(scene.Z));

        AssertVectorWithin(ColorPipelineMath.TransformHdrToSdr(signal, in parameters),
                           new Vector3(expectedR, expectedG, expectedB),
                           ReferenceSdrTolerance,
                           $"HLG bar {barIndex}");
    }

    /// <summary>
    ///     <para>
    ///         验证目标传输函数为 BT.1886 时按纯 2.4 幂律编码：与 sRGB 输出对应同一线性光，
    ///         且纯幂曲线在 (0, 1) 内的线性光上恒不低于 sRGB 分段曲线。
    ///     </para>
    ///     <para>
    ///         Verifies a BT.1886 target encodes with the pure 2.4 power law: it shares the linear light with the sRGB output,
    ///         and the pure power curve never drops below the sRGB piecewise curve for linear light within (0, 1).
    ///     </para>
    /// </summary>
    [Test]
    public void TransformHdrToSdr_TargetBt1886EncodesWithPurePowerAndNeverDropsBelowSrgb()
    {
        HdrToneMapParameters toSrgb   = CreatePqStepChartParameters();
        HdrToneMapParameters toBt1886 = CreatePqStepChartParameters(new VideoRenderOptions { TargetTransfer = TransferFunction.Bt1886 });

        Assert.That(toBt1886.TargetTransfer, Is.EqualTo(TransferFunction.Bt1886));

        ReadOnlySpan<float> luminances = SyntheticTestBench.PqStepLuminances;
        for (int i = 0; i < luminances.Length; i++)
        {
            Vector3 pq     = new(ColorPipelineMath.PqOetf(luminances[i]));
            Vector3 srgb   = ColorPipelineMath.TransformHdrToSdr(pq, in toSrgb);
            Vector3 bt1886 = ColorPipelineMath.TransformHdrToSdr(pq, in toBt1886);

            // 两种编码下都是中性灰；每个通道上 BT.1886 码值不低于 sRGB，且恰为对应线性光的 1/2.4 次幂。
            Assert.That(ChannelSpread(srgb), Is.LessThanOrEqualTo(MatrixTolerance), $"{luminances[i]} nits sRGB");
            Assert.That(ChannelSpread(bt1886), Is.LessThanOrEqualTo(MatrixTolerance), $"{luminances[i]} nits BT.1886");
            for (int channel = 0; channel < 3; channel++)
            {
                float sdrCode     = srgb[channel];
                float bt1886Code  = bt1886[channel];
                double linearLight = ReferenceSrgbEotf(sdrCode);

                Assert.That(bt1886Code, Is.GreaterThanOrEqualTo(sdrCode), $"{luminances[i]} nits channel {channel}");
                Assert.That(bt1886Code, Is.EqualTo(Math.Pow(linearLight, 1.0 / 2.4)).Within(SdrOetfTolerance), $"{luminances[i]} nits channel {channel}");
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 SDR 源的参考白与目标峰值一一对应：同色域下仅做传输函数变换，整条灰阶不经过滚降，且 <c>PeakNits</c> 对 SDR 源无影响。
    ///     </para>
    ///     <para>
    ///         Verifies reference white of an SDR source maps one-to-one onto the target peak: within the same primaries only the transfer function changes,
    ///         the whole gray ramp skips roll-off, and <c>PeakNits</c> has no effect on SDR sources.
    ///     </para>
    /// </summary>
    [Test]
    public void TransformHdrToSdr_SdrSourceMapsReferenceWhiteToTargetPeakWithoutRollOff()
    {
        VideoFrameDescriptor frame = CreateFrame(TransferFunction.Bt1886, ColorPrimaries.Bt709);

        // PeakNits 对 SDR 源无影响，这里故意取 10000 以确认源峰值仍取目标峰值。
        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(frame, new VideoRenderOptions { PeakNits = 10000f });

        Assert.That(parameters.SourcePeakNits, Is.EqualTo(203f));
        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(Vector3.One, in parameters), 1f, MatrixTolerance, "white");
        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(Vector3.Zero, in parameters), 0f, MatrixTolerance, "black");

        // 50% BT.1886 码值的线性光为 0.5^2.4 = 0.1894645708，对应 sRGB 码值 0.4725。
        AssertNeutralWithin(ColorPipelineMath.TransformHdrToSdr(new Vector3(0.5f), in parameters),
                            (float)ReferenceSrgbOetf(Math.Pow(0.5, 2.4)),
                            ReferenceSdrTolerance,
                            "mid gray");
    }

    /// <summary>
    ///     <para>验证端到端参考管线拒绝未定义的源或目标传输函数。</para>
    ///     <para>Verifies the end-to-end reference pipeline rejects undefined source or target transfer functions.</para>
    /// </summary>
    [Test]
    public void TransformHdrToSdr_RejectsUndefinedTransferFunctions()
    {
        Vector3 gray = new(0.75f);

        // 以合法参数为基准，只把源或目标传输函数换成未定义值或 HDR 传输函数。
        HdrToneMapParameters undefinedSource = CreatePqStepChartParameters() with { SourceTransfer = (TransferFunction)99 };
        HdrToneMapParameters pqTarget        = CreatePqStepChartParameters() with { TargetTransfer = TransferFunction.Pq };
        HdrToneMapParameters hlgTarget       = CreatePqStepChartParameters() with { TargetTransfer = TransferFunction.Hlg };
        HdrToneMapParameters undefinedTarget = CreatePqStepChartParameters() with { TargetTransfer = (TransferFunction)99 };

        Assert.That(() => ColorPipelineMath.TransformHdrToSdr(gray, undefinedSource), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.TransformHdrToSdr(gray, pqTarget), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.TransformHdrToSdr(gray, hlgTarget), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.TransformHdrToSdr(gray, undefinedTarget), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    private static HdrToneMapParameters CreatePqStepChartParameters(VideoRenderOptions? options = null) =>
        ColorPipelineMath.ComputeHdrToneMapParameters(SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010), options ?? VideoRenderOptions.Default);

    private static HdrToneMapParameters CreateHlgTestChartParameters(VideoRenderOptions? options = null) =>
        ColorPipelineMath.ComputeHdrToneMapParameters(SyntheticTestBench.CreateHlgTestChartDescriptor(PixelFormat.P010), options ?? VideoRenderOptions.Default);

    private static HdrToneMapParameters CreateIdentityParameters(float sourcePeakNits, float targetPeakNits, bool toneMappingEnabled = true) =>
        new(true, TransferFunction.Pq, TransferFunction.Srgb, sourcePeakNits, targetPeakNits, 0f, 0f, 1f, toneMappingEnabled,
            Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);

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

    private static float RollOffSlopeAt(float e1, float kneeStart, float normalizedTargetMax, float epsilon)
    {
        float above = ColorPipelineMath.ApplyBt2390RollOff(e1 + epsilon, kneeStart, normalizedTargetMax);
        float below = ColorPipelineMath.ApplyBt2390RollOff(e1 - epsilon, kneeStart, normalizedTargetMax);
        return (above - below) / (2f * epsilon);
    }

    private static float SdrEotf(float value, TransferFunction transfer) => transfer switch
    {
        TransferFunction.Srgb   => ColorPipelineMath.SrgbEotf(value),
        TransferFunction.Bt1886 => ColorPipelineMath.Bt1886Eotf(value),
        _                       => throw new ArgumentOutOfRangeException(nameof(transfer), transfer, "Only sRGB and BT.1886 are SDR transfer functions."),
    };

    private static float SdrOetf(float value, TransferFunction transfer) => transfer switch
    {
        TransferFunction.Srgb   => ColorPipelineMath.SrgbOetf(value),
        TransferFunction.Bt1886 => ColorPipelineMath.Bt1886Oetf(value),
        _                       => throw new ArgumentOutOfRangeException(nameof(transfer), transfer, "Only sRGB and BT.1886 are SDR transfer functions."),
    };

    private static float Bt709Luminance(Vector3 linearRgb) => 0.2126f * linearRgb.X + 0.7152f * linearRgb.Y + 0.0722f * linearRgb.Z;

    private static void AssertVectorWithin(Vector3 actual, Vector3 expected, float tolerance, string because)
    {
        Assert.That(MathF.Abs(actual.X - expected.X), Is.LessThanOrEqualTo(tolerance), $"{because} (R)");
        Assert.That(MathF.Abs(actual.Y - expected.Y), Is.LessThanOrEqualTo(tolerance), $"{because} (G)");
        Assert.That(MathF.Abs(actual.Z - expected.Z), Is.LessThanOrEqualTo(tolerance), $"{because} (B)");
    }

    // 中性灰断言：三个通道各自落在期望值附近，且通道间极差不超过同一容差，避免只比较亮度或均值而漏掉色偏。
    private static void AssertNeutralWithin(Vector3 actual, float expected, float tolerance, string because)
    {
        AssertVectorWithin(actual, new Vector3(expected), tolerance, because);
        Assert.That(ChannelSpread(actual), Is.LessThanOrEqualTo(tolerance), $"{because} (channel spread)");
    }

    private static float ChannelSpread(Vector3 rgb) =>
        MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z)) - MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));

    // 与 Sandbox 自检一致的 8-bit 量化：归一化线性值乘 255 后四舍五入到最近整数。
    private static int To8BitCode(float normalized) => (int)MathF.Round(normalized * 255f);

    private static void AssertAllFieldsFinite(HdrToneMapParameters parameters)
    {
        Assert.That(float.IsFinite(parameters.SourcePeakNits),      Is.True, "source peak");
        Assert.That(float.IsFinite(parameters.TargetPeakNits),      Is.True, "target peak");
        Assert.That(float.IsFinite(parameters.SourceMinNits),       Is.True, "source black");
        Assert.That(float.IsFinite(parameters.TargetMinNits),       Is.True, "target black");
        Assert.That(float.IsFinite(parameters.HlgSystemGamma),      Is.True, "HLG system gamma");
        Assert.That(float.IsFinite(parameters.HlgReferencePeakNits), Is.True, "HLG reference display peak");
        Assert.That(float.IsFinite(parameters.GamutRow0.X) && float.IsFinite(parameters.GamutRow0.Y) && float.IsFinite(parameters.GamutRow0.Z), Is.True, "gamut row 0");
        Assert.That(float.IsFinite(parameters.GamutRow1.X) && float.IsFinite(parameters.GamutRow1.Y) && float.IsFinite(parameters.GamutRow1.Z), Is.True, "gamut row 1");
        Assert.That(float.IsFinite(parameters.GamutRow2.X) && float.IsFinite(parameters.GamutRow2.Y) && float.IsFinite(parameters.GamutRow2.Z), Is.True, "gamut row 2");
    }

    // SMPTE ST.2084 逆 EOTF：Y = (L / 10000)^m1，PQ = ((c1 + c2·Y) / (1 + c3·Y))^m2；负亮度按 0 处理。
    private static double ReferencePqOetf(double nits)
    {
        const double m1 = 2610.0 / 16384.0;
        const double m2 = 2523.0 / 4096.0 * 128.0;
        const double c1 = 3424.0 / 4096.0;
        const double c2 = 2413.0 / 4096.0 * 32.0;
        const double c3 = 2392.0 / 4096.0 * 32.0;

        double y = Math.Pow(Math.Max(nits, 0.0) / 10000.0, m1);
        return Math.Pow((c1 + c2 * y) / (1.0 + c3 * y), m2);
    }

    // SMPTE ST.2084 EOTF：P = PQ^(1/m2)，L = 10000·(max(P − c1, 0) / (c2 − c3·P))^(1/m1)。
    private static double ReferencePqEotf(double pqCode)
    {
        const double m1 = 2610.0 / 16384.0;
        const double m2 = 2523.0 / 4096.0 * 128.0;
        const double c1 = 3424.0 / 4096.0;
        const double c2 = 2413.0 / 4096.0 * 32.0;
        const double c3 = 2392.0 / 4096.0 * 32.0;

        double p = Math.Pow(pqCode, 1.0 / m2);
        return 10000.0 * Math.Pow(Math.Max(p - c1, 0.0) / Math.Max(c2 - c3 * p, double.Epsilon), 1.0 / m1);
    }

    // IEC 61966-2-1 sRGB EOTF / OETF，分段定义，阈值分别为 0.04045 与 0.0031308。
    private static double ReferenceSrgbEotf(double code) => code <= 0.04045 ? code / 12.92 : Math.Pow((code + 0.055) / 1.055, 2.4);

    private static double ReferenceSrgbOetf(double linear) => linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;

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

    // 双精度参考的允许误差：按相对误差计，近黑处以绝对下限兜底（被测实现以单精度返回）。
    private static double NitsTolerance(double expected) => Math.Max(Math.Abs(expected) * 2e-6, 1e-9);

    // ITU-R BT.2390 PQ 域 EETF 在双黑电平为 0 时的归一化输出 E2：E1 不高于膝点时 1:1 透传，膝点与 1 之间为滚降段，不低于 1 时为目标峰值 maxLum。
    // 膝点 KS = 1.5·maxLum − 0.5 取标准原式不钳制；滚降段写成与三次 Hermite 样条等价的三次式 maxLum + 0.5·(1 − maxLum)·(T − 1)³，形式上独立于被测实现。
    // 归一化一律减去源黑位的 PQ 值：OETF 公式在 0 nits 处给出 c1^m2 ≈ 7.3e-7 而非 0，减去后 E1 在源黑位处精确为 0。
    private static double ReferenceBt2390NormalizedE2(double nits, double sourcePeakNits, double targetPeakNits)
    {
        double sourcePqMin = ReferencePqOetf(0.0);
        double sourcePq    = ReferencePqOetf(sourcePeakNits);
        double maxLum      = (ReferencePqOetf(targetPeakNits) - sourcePqMin) / (sourcePq - sourcePqMin);
        double e1          = (ReferencePqOetf(Math.Max(nits, 0.0)) - sourcePqMin) / (sourcePq - sourcePqMin);
        double kneeStart   = 1.5 * maxLum - 0.5;

        if (e1 <= kneeStart) return e1;
        if (e1 >= 1.0) return maxLum;

        double t = (e1 - kneeStart) / (1.0 - kneeStart);
        return maxLum + 0.5 * (1.0 - maxLum) * Math.Pow(t - 1.0, 3.0);
    }

    // ITU-R BT.2390 PQ 域 EETF 的双精度参考：把源范围 [L_B, L_W] 归一化到 [0, 1] 后滚降，再变回绝对亮度。
    // 目标黑高于源黑时按标准抬升 E3 = E2 + minLum·(1 − E2)^4：先把 E2 钳到 [0, 1]，minLum > 1/4 的退化区间以 minLum 为下限保持单调。
    private static double ReferenceBt2390(double nits, double sourcePeakNits, double targetPeakNits, double sourceMinNits = 0.0, double targetMinNits = 0.0)
    {
        if (sourcePeakNits <= targetPeakNits) return Math.Max(nits, 0.0);

        double sourcePqMin = ReferencePqOetf(sourceMinNits);
        double span        = ReferencePqOetf(sourcePeakNits) - sourcePqMin;
        double maxLum      = (ReferencePqOetf(targetPeakNits) - sourcePqMin) / span;
        double minLum      = (ReferencePqOetf(targetMinNits) - sourcePqMin) / span;
        double e1          = (ReferencePqOetf(Math.Max(nits, 0.0)) - sourcePqMin) / span;
        double kneeStart   = 1.5 * maxLum - 0.5;

        double e2;
        if (e1 <= kneeStart)
        {
            e2 = e1;
        }
        else if (e1 >= 1.0)
        {
            e2 = maxLum;
        }
        else
        {
            double t = (e1 - kneeStart) / (1.0 - kneeStart);
            e2 = maxLum + 0.5 * (1.0 - maxLum) * Math.Pow(t - 1.0, 3.0);
        }

        double e3 = e2;
        if (minLum > 0.0)
        {
            double capped = Math.Clamp(e2, 0.0, 1.0);
            e3 = Math.Max(capped + minLum * Math.Pow(1.0 - capped, 4.0), minLum);
        }

        return ReferencePqEotf(e3 * span + sourcePqMin);
    }

    // EETF 的允许域：源峰高于目标峰，源黑与目标黑非负且分别低于各自的峰值，目标峰不低于源黑。
    private static bool IsAdmissibleBt2390Setup(float sourcePeakNits, float targetPeakNits, float sourceMinNits, float targetMinNits) =>
        sourcePeakNits > targetPeakNits && sourceMinNits >= 0f && sourceMinNits < sourcePeakNits &&
        targetMinNits >= 0f && targetMinNits < targetPeakNits && targetPeakNits >= sourceMinNits;

    // 对一组允许域内的参数在整条输入范围上断言不变量：输出单调不减、在 PQ 码值域对输入 1-Lipschitz（连续）、不超过上界且最大输出等于上界。
    // minLum ≤ 0 时上界恰为目标峰值；minLum > 0 时标准黑位抬升使高光略高于目标峰值，上界为 EOTF(PQ(L_max) + minLum·(1 − maxLum)^4)。
    private static void AssertBt2390Invariants(float sourcePeakNits, float targetPeakNits, float sourceMinNits, float targetMinNits)
    {
        double sourcePqMin = ReferencePqOetf(sourceMinNits);
        double span        = ReferencePqOetf(sourcePeakNits) - sourcePqMin;
        double maxLum      = (ReferencePqOetf(targetPeakNits) - sourcePqMin) / span;
        double minLum      = (ReferencePqOetf(targetMinNits) - sourcePqMin) / span;
        double upperBound  = minLum > 0.0
            ? ReferencePqEotf((maxLum + minLum * Math.Pow(1.0 - maxLum, 4.0)) * span + sourcePqMin)
            : targetPeakNits;

        string label = $"{sourcePeakNits} -> {targetPeakNits} nits, black {sourceMinNits} -> {targetMinNits} nits";

        // 采样：0 到源黑位的 5 点、源黑位到源峰值跨 7 个数量级的对数均匀 301 点、超过源峰值的 1.5 倍源峰值。
        float previousNits     = float.NegativeInfinity;
        float previousOutput   = float.NegativeInfinity;
        float previousOutputPq = float.NegativeInfinity;
        float maxOutput        = 0f;
        bool  hasPrevious      = false;
        for (int i = 0; i <= 306; i++)
        {
            float nits = i switch
            {
                <= 4    => sourceMinNits * i / 4f,
                <= 305  => sourceMinNits + (sourcePeakNits - sourceMinNits) * MathF.Pow(10, -7f + 7f * (i - 5) / 300f),
                _       => sourcePeakNits * 1.5f,
            };

            // 源黑位为 0 时前几个采样重合，只保留一个。
            if (nits <= previousNits) continue;

            float output = ColorPipelineMath.ApplyBt2390ToneMap(nits, sourcePeakNits, targetPeakNits, sourceMinNits, targetMinNits);

            Assert.That(float.IsFinite(output), Is.True, $"{label}: {nits} nits");
            Assert.That(output, Is.GreaterThanOrEqualTo(previousOutput), $"{label}: {nits} nits monotonic");
            Assert.That(output, Is.LessThanOrEqualTo(upperBound + NitsTolerance(upperBound)), $"{label}: {nits} nits upper bound");

            // 连续性：输出在 PQ 码值域对输入 1-Lipschitz，相邻采样的输出码值增量不超过输入码值增量。
            float outputPq = ColorPipelineMath.PqOetf(output);
            if (hasPrevious)
            {
                Assert.That(outputPq - previousOutputPq,
                            Is.LessThanOrEqualTo(ColorPipelineMath.PqOetf(nits) - ColorPipelineMath.PqOetf(previousNits) + 1e-6),
                            $"{label}: continuity near {nits} nits");
            }

            previousNits     = nits;
            previousOutput   = output;
            previousOutputPq = outputPq;
            maxOutput        = MathF.Max(maxOutput, output);
            hasPrevious      = true;
        }

        Assert.That(maxOutput, Is.EqualTo(upperBound).Within(NitsTolerance(upperBound)), $"{label}: maximum output");
    }
}
