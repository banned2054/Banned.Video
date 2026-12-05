using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>
///         验证 Deband CPU 参考（<see cref="ColorPipelineMath" /> 的 Deband 分区与 <see cref="DebandParameters" />）：
///         PCG-RXS-M-XS-32 空间哈希的确定性与均匀性、源像素坐标空间的旋转正交采样几何、保边权重的端点与平滑段、
///         单 Pass 多半径累积以原始中心为基准的语义、双线性夹取采样、内部区域的阶梯平滑与线性无偏、边缘夹取安全、
///         细线与临界阶跃的保真边界、阶段跳过与参数校验，以及零分配。期望值一律来自测试内独立编写的参考实现或公开数学规范。
///     </para>
///     <para>
///         Verifies the Deband CPU reference (the Deband partition of <see cref="ColorPipelineMath" /> and <see cref="DebandParameters" />):
///         determinism and uniformity of the PCG-RXS-M-XS-32 spatial hash, the rotated orthogonal sampling geometry in source pixel space,
///         the endpoints and smooth band of the edge-preserving weight, the original-center semantics of single-pass multi-radius accumulation,
///         bilinear clamp-to-edge sampling, interior staircase smoothing and linear unbiasedness, edge clamping safety, the preservation
///         boundary of fine lines and near-critical steps, stage skipping with parameter validation, and zero allocation. Expected values always
///         come from reference implementations written independently inside this test class or from the published mathematical specification.
///     </para>
/// </summary>
[TestFixture]
public sealed class DebandTests
{
    private const float  GeometryTolerance        = 1e-4f;
    private const float  RadiusSlack              = 1e-6f;
    private const float  WeightTolerance          = 1e-6f;
    private const float  MetricTolerance          = 2e-5f;
    private const float  MeanTolerance            = 1e-7f;
    private const float  AccumulateTolerance      = 1e-7f;
    private const float  ResolveTolerance         = 1e-6f;
    private const float  FloatNoiseTolerance      = 1e-7f;
    private const float  LinearBiasLimit          = 1e-4f;
    private const float  DefaultThreshold         = 0.016f;
    private const float  LowThreshold             = 0.003f;
    private const float  DefaultRange             = 16f;
    private const int    DefaultIterations        = 2;
    private const int    FullWidth                = 1280;
    private const int    FullHeight               = 720;
    private const int    FullMargin               = 32;
    private const double UniformMeanLow           = 0.498;
    private const double UniformMeanHigh          = 0.502;
    private const double UniformBucketSpread      = 0.05;
    private const double StaircaseRmseRatioLimit  = 0.6;
    private const double StaircaseJumpRatioLimit  = 0.5;
    private const double StaircaseJumpFloor       = 0.5;
    private const double StaircaseStep            = 2.0 / 255.0;
    private const float  LineBackgroundValue      = 12f / 255f;
    private const float  CriticalStepContrast     = 0.032f;
    private const int    HighContrastLineX        = 200;
    private const int    MidContrastLineX         = 500;
    private const int    WeakLineX                = 800;
    private const int    CriticalStepX            = 1000;

    // 竖线两侧参与"线旁背景抬升"检查的列偏移：左右各 4 列。
    private static readonly int[] LineNeighborOffsets = [-4, -3, -2, -1, 1, 2, 3, 4];

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.PcgHash(uint)" /> 对五个固定输入返回黄金值，且测试内的 ulong 独立参考与黄金值逐位一致。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.PcgHash(uint)" /> returns the golden values for five fixed inputs and that the test's independent ulong reference matches them bit for bit.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>固定输入。</para>
    ///     <para>The fixed input.</para>
    /// </param>
    /// <param name="expected">
    ///     <para>该输入的黄金哈希值。</para>
    ///     <para>The golden hash of that input.</para>
    /// </param>
    [TestCase(0u, 0x07BB2FE2u)]
    [TestCase(1u, 0xA8BEEA3Cu)]
    [TestCase(123456789u, 0xFEA791CAu)]
    [TestCase(1664525u, 0xF1B8EF24u)]
    [TestCase(0x9E3779B9u, 0x9031965Fu)]
    public void PcgHash_MatchesGoldenValues(uint value, uint expected)
    {
        Assert.That(ColorPipelineMath.PcgHash(value), Is.EqualTo(expected), $"PcgHash({value})");
        Assert.That(ReferencePcgHash(value), Is.EqualTo(expected), $"independent ulong reference for PcgHash({value})");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.PcgHash(uint)" /> 在 <c>v = 0..199999</c> 与若干边界值上与测试内的 ulong 独立参考逐位一致。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.PcgHash(uint)" /> agrees bit for bit with the test's independent ulong reference on <c>v = 0..199999</c> and several boundary values.</para>
    /// </summary>
    [Test]
    public void PcgHash_MatchesUlongReferenceOnConsecutiveRangeAndBoundaryValues()
    {
        uint[] boundaries = [uint.MaxValue, 0x80000000u, 0x80000001u, 0x7FFFFFFFu, 0x01000000u, 0x00FFFFFFu, 0xDEADBEEFu, 0x7ED55D16u];

        int  compared      = 0;
        int  mismatches    = 0;
        uint firstMismatch = 0;
        void Check(uint value)
        {
            compared++;
            if (ColorPipelineMath.PcgHash(value) == ReferencePcgHash(value)) return;
            if (mismatches == 0) firstMismatch = value;
            mismatches++;
        }

        for (uint value = 0; value < 200000u; value++) Check(value);
        foreach (uint value in boundaries) Check(value);

        Assert.That(compared, Is.EqualTo(200000 + boundaries.Length), "compared sample count");
        Assert.That(mismatches, Is.Zero, $"PcgHash values differing from the ulong reference: {mismatches}, first at value {firstMismatch}");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.ComputeDebandIterationHash(int, int, int, uint)" /> 对五组固定输入返回黄金值，且测试内的 ulong 独立参考与黄金值逐位一致。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.ComputeDebandIterationHash(int, int, int, uint)" /> returns the golden values for five fixed inputs and that the test's independent ulong reference matches them bit for bit.</para>
    /// </summary>
    /// <param name="x">
    ///     <para>像素列索引。</para>
    ///     <para>Pixel column index.</para>
    /// </param>
    /// <param name="y">
    ///     <para>像素行索引。</para>
    ///     <para>Pixel row index.</para>
    /// </param>
    /// <param name="iteration">
    ///     <para>0 基轮次索引。</para>
    ///     <para>Zero-based iteration index.</para>
    /// </param>
    /// <param name="seed">
    ///     <para>空间哈希种子。</para>
    ///     <para>Spatial hash seed.</para>
    /// </param>
    /// <param name="expected">
    ///     <para>该输入的黄金哈希值。</para>
    ///     <para>The golden hash of that input.</para>
    /// </param>
    [TestCase(1919, 1079, 1, 0u, 0x66CF2EC3u)]
    [TestCase(0, 0, 0, 0u, 0x7FDDB461u)]
    [TestCase(640, 360, 0, 0u, 0xFB73928Bu)]
    [TestCase(640, 360, 1, 0u, 0xA5626FA3u)]
    [TestCase(1279, 719, 3, 0u, 0xC57E197Au)]
    public void ComputeDebandIterationHash_MatchesGoldenValues(int x, int y, int iteration, uint seed, uint expected)
    {
        Assert.That(ColorPipelineMath.ComputeDebandIterationHash(x, y, iteration, seed), Is.EqualTo(expected), $"iteration hash of ({x}, {y}, {iteration}, {seed})");
        Assert.That(ReferenceIterationHash(x, y, iteration, seed), Is.EqualTo(expected), $"independent ulong reference for the iteration hash of ({x}, {y}, {iteration}, {seed})");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.ComputeDebandIterationHash(int, int, int, uint)" /> 在覆盖 0、1、1279、1919、3839、<see cref="int.MaxValue" /> 的坐标、轮次 0..3 与三种种子下与 ulong 独立参考逐位一致。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.ComputeDebandIterationHash(int, int, int, uint)" /> agrees bit for bit with the ulong reference over coordinates covering 0, 1, 1279, 1919, 3839, and <see cref="int.MaxValue" />, iterations 0..3, and three seeds.</para>
    /// </summary>
    [Test]
    public void ComputeDebandIterationHash_MatchesUlongReferenceAcrossCoordinatesIterationsAndSeeds()
    {
        int[]  coordinates = [0, 1, 1279, 1919, 3839, int.MaxValue];
        uint[] seeds       = [0u, 1u, 0xDEADBEEFu];

        int                                      compared      = 0;
        int                                      mismatches    = 0;
        (int X, int Y, int Iteration, uint Seed) firstMismatch = (0, 0, 0, 0u);
        foreach (int x in coordinates)
        {
            foreach (int y in coordinates)
            {
                for (int iteration = 0; iteration < 4; iteration++)
                {
                    foreach (uint seed in seeds)
                    {
                        compared++;
                        if (ColorPipelineMath.ComputeDebandIterationHash(x, y, iteration, seed) == ReferenceIterationHash(x, y, iteration, seed)) continue;
                        if (mismatches == 0) firstMismatch = (x, y, iteration, seed);
                        mismatches++;
                    }
                }
            }
        }

        Assert.That(compared, Is.EqualTo(coordinates.Length * coordinates.Length * 4 * seeds.Length), "compared sample count");
        Assert.That(mismatches, Is.Zero, $"iteration hashes differing from the ulong reference: {mismatches}, first at ({firstMismatch.X}, {firstMismatch.Y}, {firstMismatch.Iteration}, {firstMismatch.Seed})");
    }

    /// <summary>
    ///     <para>验证 PCG 哈希低 24 位的均匀性：<c>v = 0..999999</c> 上 <c>uR</c>（取自 <c>PcgHash(v)</c>）与 <c>uTheta</c>（取自 <c>PcgHash(v ^ 0x9E3779B9)</c>）的均值落在 <c>(0.498, 0.502)</c>，且 16 个等宽直方图桶的计数偏离期望不超过 5%。</para>
    ///     <para>Verifies the uniformity of the low 24 bits of the PCG hash: over <c>v = 0..999999</c> the means of <c>uR</c> (from <c>PcgHash(v)</c>) and <c>uTheta</c> (from <c>PcgHash(v ^ 0x9E3779B9)</c>) lie inside <c>(0.498, 0.502)</c>, and the counts of the 16 equal-width histogram buckets deviate from the expectation by at most 5%.</para>
    /// </summary>
    [Test]
    public void PcgHash_Low24BitsAreUniformAcrossOneMillionSamples()
    {
        const int    sampleCount   = 1000000;
        const int    bucketCount   = 16;
        const double expectedCount = sampleCount / (double)bucketCount;

        double sumRadius     = 0.0;
        double sumAngle      = 0.0;
        int[]  radiusBuckets = new int[bucketCount];
        int[]  angleBuckets  = new int[bucketCount];

        // 随机数的取法与 ApplyDeband 一致：uR 取自 h0 的低 24 位，uTheta 取自 PcgHash(h0 ^ 0x9E3779B9) 的低 24 位。
        for (uint value = 0; value < sampleCount; value++)
        {
            uint h0         = ColorPipelineMath.PcgHash(value);
            uint h1         = ColorPipelineMath.PcgHash(h0 ^ 0x9E3779B9u);
            uint radiusBits = h0 & 0x00FFFFFFu;
            uint angleBits  = h1 & 0x00FFFFFFu;

            sumRadius += radiusBits / 16777216.0;
            sumAngle  += angleBits / 16777216.0;
            radiusBuckets[radiusBits >> 20]++;
            angleBuckets[angleBits >> 20]++;
        }

        double meanRadius = sumRadius / sampleCount;
        double meanAngle  = sumAngle / sampleCount;
        TestContext.Out.WriteLine($"Deband PCG uniformity over v = 0..{sampleCount - 1}: mean uR = {meanRadius:G6}, mean uTheta = {meanAngle:G6}");

        Assert.That(meanRadius, Is.InRange(UniformMeanLow, UniformMeanHigh), $"mean uR = {meanRadius:G6}");
        Assert.That(meanAngle, Is.InRange(UniformMeanLow, UniformMeanHigh), $"mean uTheta = {meanAngle:G6}");
        AssertBucketCounts(radiusBuckets, expectedCount, "uR");
        AssertBucketCounts(angleBuckets, expectedCount, "uTheta");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.ComputeDebandSampleOffsets(float, float, float, out Vector2, out Vector2)" /> 的像素空间几何：两个偏移正交、等长、模长位于 <c>[1, maxRadius]</c>，并逐分量等于 double 独立几何 <c>d1 = (r cosθ, r sinθ)</c>、<c>d2 = (−r sinθ, r cosθ)</c>；<c>uR = 0</c> 时模长为 1，<c>uR = 0.25</c> 时模长为 <c>maxRadius / 2</c>。</para>
    ///     <para>Verifies the pixel-space geometry of <see cref="ColorPipelineMath.ComputeDebandSampleOffsets(float, float, float, out Vector2, out Vector2)" />: the two offsets are orthogonal, of equal length, with magnitudes inside <c>[1, maxRadius]</c>, and equal component by component to the independent double geometry <c>d1 = (r cosθ, r sinθ)</c>, <c>d2 = (−r sinθ, r cosθ)</c>; the magnitude is 1 for <c>uR = 0</c> and <c>maxRadius / 2</c> for <c>uR = 0.25</c>.</para>
    /// </summary>
    [Test]
    public void ComputeDebandSampleOffsets_IsRotatedOrthogonalEqualLengthAndRadiusBoundedInPixelSpace()
    {
        float[] radialInputs = [0f, 0.001f, 0.25f, 0.5f, 0.9999999f];
        float[] angleInputs  = [0f, 0.125f, 0.5f, 0.9999999f];
        float[] maxRadii     = [16f, 32f, 64f];

        OffsetGeometryTracker tracker = new();
        foreach (float uR in radialInputs)
        {
            foreach (float uTheta in angleInputs)
            {
                foreach (float maxRadius in maxRadii) tracker.Track(uR, uTheta, maxRadius);
            }
        }

        // 再补 1000 组由测试内 LCG 生成的 (uR, uTheta, maxRadius)。
        ulong state = 0x51ED270B2F3C4A79UL;
        for (int sample = 0; sample < 1000; sample++)
        {
            float uR        = (NextLcg(ref state) >> 40) / 16777216f;
            float uTheta    = (NextLcg(ref state) >> 40) / 16777216f;
            float maxRadius = 1 + NextLcg(ref state) % 64;
            tracker.Track(uR, uTheta, maxRadius);
        }

        Assert.That(tracker.Cases, Is.EqualTo(radialInputs.Length * angleInputs.Length * maxRadii.Length + 1000), "compared sample count");
        Assert.That(tracker.MaxDotProduct, Is.LessThan(GeometryTolerance), $"largest |d1·d2| = {tracker.MaxDotProduct:G6} at {tracker.WorstDot}");
        Assert.That(tracker.MaxLengthDifference, Is.LessThan(GeometryTolerance), $"largest ||d1| − |d2|| = {tracker.MaxLengthDifference:G6} at {tracker.WorstLength}");
        Assert.That(tracker.MaxComponentDeviation, Is.LessThan(GeometryTolerance), $"largest component deviation from the double geometry = {tracker.MaxComponentDeviation:G6} at {tracker.WorstComponent}");
        Assert.That(tracker.MaxRadiusOvershoot, Is.LessThanOrEqualTo(RadiusSlack), $"largest |d| − maxRadius = {tracker.MaxRadiusOvershoot:G6} at {tracker.WorstOvershoot}");
        Assert.That(tracker.MaxRadiusUndershoot, Is.LessThanOrEqualTo(RadiusSlack), $"largest 1 − |d| = {tracker.MaxRadiusUndershoot:G6} at {tracker.WorstUndershoot}");
        Assert.That(tracker.MaxUnitRadiusDeviation, Is.LessThanOrEqualTo(GeometryTolerance), $"uR = 0: largest ||d| − 1| = {tracker.MaxUnitRadiusDeviation:G6}");
        Assert.That(tracker.MaxHalfRadiusDeviation, Is.LessThanOrEqualTo(GeometryTolerance), $"uR = 0.25: largest ||d| − maxRadius / 2| = {tracker.MaxHalfRadiusDeviation:G6}");
    }

    /// <summary>
    ///     <para>验证保边权重的端点精确性：以二进制精确的阈值 2^-5 与中心 0.5 构造输入，差异度量 <c>M</c> 不超过 0.5 时权重按位为 <c>1f</c>、不小于 1 时按位为 <c>0f</c>，端点处的 <c>M</c> 也精确等于 0.5 与 1。</para>
    ///     <para>Verifies the weight is exact at its endpoints: with the binary-exact threshold 2^-5 and center 0.5, inputs whose metric <c>M</c> does not exceed 0.5 yield a bitwise <c>1f</c> weight and inputs with <c>M</c> of at least 1 yield a bitwise <c>0f</c> weight, while <c>M</c> itself equals exactly 0.5 and 1 at the two endpoints.</para>
    /// </summary>
    [Test]
    public void EvaluateDebandIteration_WeightIsExactlyOneUpToHalfAndExactlyZeroFromOne()
    {
        const float threshold = 0.03125f;
        Vector3     center    = new(0.5f);

        // 样本全部为 2^-5 以内的二进制精确值，均值、偏差与比值在 float 中都没有舍入。
        (Vector3 S0, Vector3 S1, Vector3 S2, Vector3 S3, float ExpectedMetric, float ExpectedWeight, string Description)[] cases =
        [
            (center, center, center, center, 0f, 1f, "identical samples"),
            (new Vector3(0.515625f), new Vector3(0.484375f), center, center, 0.25f, 1f, "symmetric pair deviating by T/2"),
            (new Vector3(0.53125f), new Vector3(0.46875f), center, center, 0.5f, 1f, "symmetric pair deviating by exactly T (M = 0.5)"),
            (new Vector3(0.515625f), new Vector3(0.515625f), new Vector3(0.515625f), new Vector3(0.515625f), 0.5f, 1f, "all samples shifted by T/2 (M = 0.5)"),
            (center, center, new Vector3(0.484375f), new Vector3(0.484375f), 0.5f, 1f, "oriented line deviating by T/2 in the midpoint metric (M = 0.5)"),
            (new Vector3(0.5625f), new Vector3(0.4375f), center, center, 1f, 0f, "symmetric pair deviating by 2T (M = 1)"),
            (new Vector3(0.53125f), new Vector3(0.53125f), new Vector3(0.53125f), new Vector3(0.53125f), 1f, 0f, "all samples shifted by T (M = 1)"),
            (center, center, new Vector3(0.46875f), new Vector3(0.46875f), 1f, 0f, "oriented line deviating by T in the midpoint metric (M = 1)"),
            (new Vector3(0.625f), new Vector3(0.375f), center, center, 2f, 0f, "symmetric pair deviating by 4T (M = 2)"),
            (new Vector3(0.625f), new Vector3(0.625f), new Vector3(0.625f), new Vector3(0.625f), 4f, 0f, "all samples shifted by 4T (M = 4)"),
        ];

        foreach ((Vector3 s0, Vector3 s1, Vector3 s2, Vector3 s3, float expectedMetric, float expectedWeight, string description) in cases)
        {
            DebandIterationEvaluation evaluation = ColorPipelineMath.EvaluateDebandIteration(center, s0, s1, s2, s3, threshold);

            Assert.That(evaluation.M, Is.EqualTo(expectedMetric), $"{description}: metric M");
            Assert.That(BitConverter.SingleToInt32Bits(evaluation.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(expectedWeight)), $"{description}: weight must be the exact literal {expectedWeight:R}");
        }
    }

    /// <summary>
    ///     <para>验证平滑段的权重公式：对 <c>M ∈ {0.5, 0.5625, …, 1}</c> 的九档取值，分别用对称点对、整体偏移与定向线三种构造达到该 <c>M</c>，权重与 double 参考的 <c>1 − SmoothStep(0.5, 1, M)</c> 之差小于 <c>1e-6</c>；对 2000 组任意输入，以被测报告的 <c>M</c> 复算的权重同样吻合，且 <c>M</c> 与样本均值本身都与由输入直接算出的 double 参考一致。</para>
    ///     <para>Verifies the weight formula on the smooth band: for the nine metric levels <c>M ∈ {0.5, 0.5625, …, 1}</c>, each reached through a symmetric pair, a uniform shift, and an oriented line, the weight differs from the double reference <c>1 − SmoothStep(0.5, 1, M)</c> by less than <c>1e-6</c>; on 2000 arbitrary inputs the weight likewise matches the reference recomputed from the reported <c>M</c>, and both <c>M</c> and the sample mean agree with double references computed directly from the inputs.</para>
    /// </summary>
    [Test]
    public void EvaluateDebandIteration_MidBandWeightMatchesDoubleSmoothStepReference()
    {
        const float threshold = 0.03125f;
        Vector3     center    = new(0.5f);

        double maxExactWeightDeviation = 0.0;
        for (int level = 0; level <= 8; level++)
        {
            float metric = 0.5f + level / 16f;

            // 三种构造各自只让一种度量达到 T·M 或 2T·M，另两种度量更小，M 因此恰等于目标值。
            Vector3 pairLow   = new(0.5f - 2f * threshold * metric);
            Vector3 pairHigh  = new(0.5f + 2f * threshold * metric);
            Vector3 shifted   = new(0.5f + threshold * metric);
            Vector3 lineLevel = new(0.5f - threshold * metric);
            (Vector3, Vector3, Vector3, Vector3)[] constructions = [(pairHigh, pairLow, center, center), (shifted, shifted, shifted, shifted), (center, center, lineLevel, lineLevel)];

            foreach ((Vector3 s0, Vector3 s1, Vector3 s2, Vector3 s3) in constructions)
            {
                DebandIterationEvaluation evaluation = ColorPipelineMath.EvaluateDebandIteration(center, s0, s1, s2, s3, threshold);
                Assert.That(evaluation.M, Is.EqualTo(metric), $"M = {metric:R}: metric");

                maxExactWeightDeviation = Math.Max(maxExactWeightDeviation, Math.Abs(evaluation.Weight - ReferenceWeight(metric)));
            }
        }

        Assert.That(maxExactWeightDeviation, Is.LessThan(WeightTolerance), $"largest |weight − SmoothStep reference| on the exact band = {maxExactWeightDeviation:G6}");

        // 任意输入：期望值取自独立 double 参考，不以被测实现的输出回填。
        ulong  state              = 0x94D049BB133111EBUL;
        double maxWeightDeviation = 0.0;
        double maxMetricDeviation = 0.0;
        float  maxMeanDeviation   = 0f;
        int    worstWeightSample  = 0;
        int    worstMetricSample  = 0;
        int    worstMeanSample    = 0;
        for (int sample = 0; sample < 2000; sample++)
        {
            Vector3 noisyCenter  = new(0.1f + 0.8f * NextUnitFloat(ref state), 0.1f + 0.8f * NextUnitFloat(ref state), 0.1f + 0.8f * NextUnitFloat(ref state));
            Vector3 s0           = NoisySample(noisyCenter, ref state);
            Vector3 s1           = NoisySample(noisyCenter, ref state);
            Vector3 s2           = NoisySample(noisyCenter, ref state);
            Vector3 s3           = NoisySample(noisyCenter, ref state);

            DebandIterationEvaluation evaluation = ColorPipelineMath.EvaluateDebandIteration(noisyCenter, s0, s1, s2, s3, DefaultThreshold);
            (double referenceMetric, _)          = ReferenceMetric(noisyCenter, s0, s1, s2, s3, DefaultThreshold);

            double weightDeviation = Math.Abs(evaluation.Weight - ReferenceWeight(evaluation.M));
            double metricDeviation = Math.Abs(evaluation.M - referenceMetric) / Math.Max(1.0, referenceMetric);
            float  meanDeviation   = MaxComponentDifference(evaluation.Mean, (s0 + s1 + s2 + s3) / 4f);
            if (weightDeviation > maxWeightDeviation) worstWeightSample = sample;
            if (metricDeviation > maxMetricDeviation) worstMetricSample = sample;
            if (meanDeviation > maxMeanDeviation) worstMeanSample = sample;
            maxWeightDeviation = Math.Max(maxWeightDeviation, weightDeviation);
            maxMetricDeviation = Math.Max(maxMetricDeviation, metricDeviation);
            maxMeanDeviation   = Math.Max(maxMeanDeviation, meanDeviation);
        }

        Assert.That(maxWeightDeviation, Is.LessThan(WeightTolerance), $"largest |weight − SmoothStep(reported M)| = {maxWeightDeviation:G6} at sample {worstWeightSample}");
        Assert.That(maxMetricDeviation, Is.LessThanOrEqualTo(MetricTolerance), $"largest relative |M − double reference| = {maxMetricDeviation:G6} at sample {worstMetricSample}");
        Assert.That(maxMeanDeviation, Is.LessThanOrEqualTo(MeanTolerance), $"largest |mean − (s0 + s1 + s2 + s3) / 4| = {maxMeanDeviation:G6} at sample {worstMeanSample}");
    }

    /// <summary>
    ///     <para>验证差异度量取 RGB 三通道的最大值：仅一个通道的一个样本偏离 <c>2T</c> 时 <c>M</c> 恰为 1、权重按位为 <c>0f</c>；三个通道各自只让一种度量达到 <c>T</c> 的输入同样被完全拒收，而各通道只达到一半的输入权重为 <c>1f</c>（度量不会被跨通道累加）。</para>
    ///     <para>Verifies the difference metric takes the largest of the RGB channels: a single sample of a single channel deviating by <c>2T</c> gives exactly <c>M = 1</c> and a bitwise <c>0f</c> weight; an input whose three channels each push a different metric to <c>T</c> is likewise rejected outright, while the same input at half the deviations keeps a <c>1f</c> weight (the metric is never summed across channels).</para>
    /// </summary>
    [Test]
    public void EvaluateDebandIteration_MetricTakesTheLargestDeviationAcrossChannels()
    {
        const float threshold = 0.03125f;
        Vector3     center    = new(0.5f);

        for (int channel = 0; channel < 3; channel++)
        {
            Vector3[] samples = [center, center, center, center];
            samples[channel] = WithComponent(center, channel, 0.5625f);

            DebandIterationEvaluation evaluation = ColorPipelineMath.EvaluateDebandIteration(center, samples[0], samples[1], samples[2], samples[3], threshold);
            Assert.That(evaluation.M, Is.EqualTo(1f), $"only channel {channel} deviates by 2T: metric M");
            Assert.That(BitConverter.SingleToInt32Bits(evaluation.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(0f)), $"only channel {channel} deviates by 2T: weight");
        }

        // R 通道整体偏移 T（均值偏差）、G 通道对称对偏离 T（对称中点偏差）、B 通道单点偏离 2T（最大单点偏差）。
        DebandIterationEvaluation rejected = ColorPipelineMath.EvaluateDebandIteration(center,
                                                                                     new Vector3(0.53125f, 0.46875f, 0.5625f), new Vector3(0.53125f, 0.46875f, 0.4375f),
                                                                                     new Vector3(0.53125f, 0.5f, 0.5f), new Vector3(0.53125f, 0.5f, 0.5f), threshold);
        Assert.That(rejected.M, Is.EqualTo(1f), "each channel reaches exactly T through a different metric: metric M");
        Assert.That(BitConverter.SingleToInt32Bits(rejected.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(0f)), "each channel reaches exactly T through a different metric: weight");

        // 同一形状减半：三个通道都只到各自度量的一半，M = 0.5，权重保持精确的 1。
        DebandIterationEvaluation accepted = ColorPipelineMath.EvaluateDebandIteration(center,
                                                                                     new Vector3(0.515625f, 0.484375f, 0.53125f), new Vector3(0.515625f, 0.484375f, 0.46875f),
                                                                                     new Vector3(0.515625f, 0.5f, 0.5f), new Vector3(0.515625f, 0.5f, 0.5f), threshold);
        Assert.That(accepted.M, Is.EqualTo(0.5f), "each channel reaches half of its metric: metric M");
        Assert.That(BitConverter.SingleToInt32Bits(accepted.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(1f)), "each channel reaches half of its metric: weight");
    }

    /// <summary>
    ///     <para>验证两轮全部通过（权重为 1）时，解析结果等于两轮均值的平均（手算，容差 <c>1e-7</c>）。</para>
    ///     <para>Verifies that with both iterations accepted (weight 1) the resolved result equals the mean of the two iteration means (hand-computed, within <c>1e-7</c>).</para>
    /// </summary>
    [Test]
    public void DebandAccumulation_TwoAcceptedIterationsResolveToTheMeanOfTheirMeans()
    {
        Vector3 center = new(0.5f);
        Vector3 mean0  = new(0.5078125f, 0.4921875f, 0.5f);
        Vector3 mean1  = new(0.5078125f, 0.4921875f, 0.50390625f);

        // 样本全部为 1/128 的整数倍，均值与偏差在 float 中精确：第 0 轮四个样本全为 mean0；第 1 轮两个对称对各自偏离 1/128，均值为 mean1。
        Vector3[] samples =
        [
            mean0, mean0, mean0, mean0,
            new Vector3(0.5f, 0.5f, 0.5078125f), new Vector3(0.515625f, 0.484375f, 0.5f),
            new Vector3(0.5f, 0.5f, 0.5078125f), new Vector3(0.515625f, 0.484375f, 0.5f),
        ];

        DebandIterationEvaluation evaluation0 = ColorPipelineMath.EvaluateDebandIteration(center, samples[0], samples[1], samples[2], samples[3], DefaultThreshold);
        DebandIterationEvaluation evaluation1 = ColorPipelineMath.EvaluateDebandIteration(center, samples[4], samples[5], samples[6], samples[7], DefaultThreshold);
        Assert.That(BitConverter.SingleToInt32Bits(evaluation0.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(1f)), "iteration 0 must be fully accepted");
        Assert.That(BitConverter.SingleToInt32Bits(evaluation1.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(1f)), "iteration 1 must be fully accepted");

        Vector3 expected = (mean0 + mean1) / 2f;
        Vector3 actual   = RunAccumulation(center, samples, DefaultIterations, DefaultThreshold);

        AssertVector3Within(actual, expected, AccumulateTolerance, "resolved result vs the mean of the two iteration means");
        Assert.That(CountBitwiseChannelMismatches(actual, expected), Is.Zero, $"resolved result must be bit-identical to ({mean0} + {mean1}) / 2, got {actual}");
    }

    /// <summary>
    ///     <para>验证被拒收的轮次既不贡献权重也不污染颜色：一轮通过、一轮拒收（不论先后）时结果等于通过轮的均值（容差 <c>1e-6</c>），两轮通过加两轮拒收时结果等于两个通过轮均值的平均。</para>
    ///     <para>Verifies a rejected iteration contributes neither weight nor color: with one accepted and one rejected iteration (in either order) the result equals the accepted iteration's mean (within <c>1e-6</c>), and with two accepted plus two rejected iterations it equals the mean of the two accepted means.</para>
    /// </summary>
    [Test]
    public void DebandAccumulation_RejectedIterationContributesNeitherWeightNorColor()
    {
        Vector3   center    = new(0.5f);
        Vector3   accepted0 = new(0.5078125f, 0.5f, 0.4921875f);
        Vector3   accepted1 = new(0.5f, 0.49609375f, 0.5f);
        Vector3   rejected0 = new(0.875f, 0.125f, 0.9375f);
        Vector3   rejected1 = new(0.125f, 0.9375f, 0.0625f);

        // accepted0 的四个样本全为 accepted0；accepted1 的四个样本中只有 G 通道一个样本低 1/64，均值因此是 (0.5, 0.5 − 1/256, 0.5)。
        Vector3[] accepted0Samples = [accepted0, accepted0, accepted0, accepted0];
        Vector3[] accepted1Samples = [new Vector3(0.5f, 0.484375f, 0.5f), center, center, center];
        Vector3[] rejected0Samples = [rejected0, rejected0, rejected0, rejected0];
        Vector3[] rejected1Samples = [rejected1, rejected1, rejected1, rejected1];
        Vector3[] mixed =
        [
            .. rejected0Samples, .. accepted0Samples, .. rejected1Samples, .. accepted1Samples,
        ];

        AssertVector3Within(RunAccumulation(center, [.. rejected0Samples, .. accepted0Samples], 2, DefaultThreshold), accepted0, ResolveTolerance, "rejected then accepted");
        AssertVector3Within(RunAccumulation(center, [.. accepted0Samples, .. rejected1Samples], 2, DefaultThreshold), accepted0, ResolveTolerance, "accepted then rejected");
        AssertVector3Within(RunAccumulation(center, mixed, 4, DefaultThreshold), (accepted0 + accepted1) / 2f, ResolveTolerance, "two accepted iterations among rejected ones");
    }

    /// <summary>
    ///     <para>验证全部轮次被拒收时，解析结果按位等于原始中心像素。</para>
    ///     <para>Verifies the resolved result is bit-identical to the original center pixel when every iteration is rejected.</para>
    /// </summary>
    [Test]
    public void DebandAccumulation_AllIterationsRejectedReturnTheCenterBitwise()
    {
        Vector3 center = new(0.1875f, 0.5f, 0.8125f);
        Vector3[] samples =
        [
            new(0.9375f, 0.0625f, 0.5f), new(0.0625f, 0.9375f, 0.125f), new(0.1875f, 0.9375f, 0.8125f), new(0.25f, 0.25f, 0.25f),
            new(0.75f, 0.25f, 0.25f), new(0.25f, 0.75f, 0.75f), new(0.1875f, 0.0625f, 0.8125f), new(0.9375f, 0.5f, 0.375f),
        ];

        DebandIterationEvaluation evaluation0 = ColorPipelineMath.EvaluateDebandIteration(center, samples[0], samples[1], samples[2], samples[3], DefaultThreshold);
        DebandIterationEvaluation evaluation1 = ColorPipelineMath.EvaluateDebandIteration(center, samples[4], samples[5], samples[6], samples[7], DefaultThreshold);
        Assert.That(BitConverter.SingleToInt32Bits(evaluation0.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(0f)), "iteration 0 must be rejected");
        Assert.That(BitConverter.SingleToInt32Bits(evaluation1.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(0f)), "iteration 1 must be rejected");

        Vector3 actual = RunAccumulation(center, samples, DefaultIterations, DefaultThreshold);

        Assert.That(CountBitwiseChannelMismatches(actual, center), Is.Zero, $"all iterations rejected must return the center {center} bit for bit, got {actual}");
    }

    /// <summary>
    ///     <para>验证每一轮的权重都以原始 <c>srcCenter</c> 为基准：通过轮取四种不同的均值时，被拒收轮相对原始中心的评估结果（<c>M</c>、权重、均值）按位不变，最终结果只等于通过轮的均值；同一组被拒收样本若改为相对"被前一轮结果替代的基准"（<c>c + T/2</c>）评估则会得到权重 1，说明本用例对基准像素的选取具有判别力。阈值取二进制精确的 2^-5。</para>
    ///     <para>Verifies every iteration is weighted against the original <c>srcCenter</c>: while the accepted iteration takes four different means, the rejected iteration's evaluation against the original center (<c>M</c>, weight, mean) stays bit-identical and the final result equals only the accepted mean; evaluating the same rejected samples against a reference displaced by a previous iteration's result (<c>c + T/2</c>) would instead give a weight of 1, so this case discriminates the choice of the reference pixel. The threshold is the binary-exact 2^-5.</para>
    /// </summary>
    [Test]
    public void DebandAccumulation_EveryIterationIsWeightedAgainstTheOriginalCenter()
    {
        const float threshold       = 0.03125f;
        Vector3     center          = new(0.5f);
        Vector3[]   rejectedSamples = [new(0.53125f), new(0.53125f), new(0.53125f), new(0.53125f)];
        Vector3[] acceptedMeans =
        [
            center,
            new Vector3(0.5078125f, 0.4921875f, 0.5f),
            new Vector3(0.4921875f, 0.5f, 0.5078125f),
            new Vector3(0.5f, 0.50390625f, 0.4921875f),
        ];

        DebandIterationEvaluation baseline = ColorPipelineMath.EvaluateDebandIteration(center, rejectedSamples[0], rejectedSamples[1], rejectedSamples[2], rejectedSamples[3], threshold);
        Assert.That(baseline.M, Is.EqualTo(1f), "the rejected iteration reaches M = 1 against the original center");
        Assert.That(BitConverter.SingleToInt32Bits(baseline.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(0f)), "the rejected iteration must be rejected against the original center");

        foreach (Vector3 acceptedMean in acceptedMeans)
        {
            Vector3[] acceptedSamples = [acceptedMean, acceptedMean, acceptedMean, acceptedMean];
            DebandIterationEvaluation rejected = ColorPipelineMath.EvaluateDebandIteration(center, rejectedSamples[0], rejectedSamples[1], rejectedSamples[2], rejectedSamples[3], threshold);

            Assert.That(rejected, Is.EqualTo(baseline), $"accepted mean {acceptedMean}: the rejected iteration's evaluation must not depend on the other iteration");
            AssertVector3Within(RunAccumulation(center, [.. acceptedSamples, .. rejectedSamples], DefaultIterations, threshold), acceptedMean, ResolveTolerance, $"accepted mean {acceptedMean}: resolved result");
        }

        // 对照：若基准不是原始中心而是被位移了 T/2 的值（模拟"以前一轮结果为基准"），同一组样本的偏差只剩 T/2，权重为 1 而不再是 0。
        DebandIterationEvaluation againstDisplacedCenter = ColorPipelineMath.EvaluateDebandIteration(new Vector3(0.515625f), rejectedSamples[0], rejectedSamples[1], rejectedSamples[2], rejectedSamples[3], threshold);
        Assert.That(BitConverter.SingleToInt32Bits(againstDisplacedCenter.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(1f)), "the same samples evaluated against a center displaced by T/2 would be fully accepted, so the case discriminates the reference pixel");
    }

    /// <summary>
    ///     <para>验证部分权重遵循加权均值公式：权重为 0.5 与 0.84375 的两轮（精确二进制输入）分别单独解析与共同解析的结果，都与 double 参考的 <c>c·(1 − wMax) + (Σwᵢ·meanᵢ / Σwᵢ)·wMax</c> 一致（容差 <c>1e-6</c>）。</para>
    ///     <para>Verifies partial weights follow the weighted-mean formula: two iterations with weights 0.5 and 0.84375 (exact binary inputs), resolved alone and together, all agree with the double reference <c>c·(1 − wMax) + (Σwᵢ·meanᵢ / Σwᵢ)·wMax</c> (within <c>1e-6</c>).</para>
    /// </summary>
    [Test]
    public void DebandAccumulation_PartialWeightsFollowTheWeightedMeanFormula()
    {
        const float threshold = 0.03125f;
        Vector3     center    = new(0.5f);

        Vector3[] halfWeightSamples     = [new Vector3(0.546875f), new Vector3(0.453125f), new Vector3(0.515625f), new Vector3(0.515625f)];
        Vector3[] largeWeightSamples    = [new Vector3(0.5390625f), new Vector3(0.4609375f), new Vector3(0.4921875f), new Vector3(0.4921875f)];

        DebandIterationEvaluation half  = ColorPipelineMath.EvaluateDebandIteration(center, halfWeightSamples[0], halfWeightSamples[1], halfWeightSamples[2], halfWeightSamples[3], threshold);
        DebandIterationEvaluation large = ColorPipelineMath.EvaluateDebandIteration(center, largeWeightSamples[0], largeWeightSamples[1], largeWeightSamples[2], largeWeightSamples[3], threshold);
        Assert.That(half.M, Is.EqualTo(0.75f), "iteration A metric");
        Assert.That(BitConverter.SingleToInt32Bits(half.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(0.5f)), "iteration A weight");
        Assert.That(large.M, Is.EqualTo(0.625f), "iteration C metric");
        Assert.That(BitConverter.SingleToInt32Bits(large.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(0.84375f)), "iteration C weight");

        AssertVector3Within(RunAccumulation(center, halfWeightSamples, 1, threshold), ResolveReference(center, (half.Weight, half.Mean)), ResolveTolerance, "only the half-weight iteration");
        AssertVector3Within(RunAccumulation(center, largeWeightSamples, 1, threshold), ResolveReference(center, (large.Weight, large.Mean)), ResolveTolerance, "only the 0.84375-weight iteration");
        AssertVector3Within(RunAccumulation(center, [.. halfWeightSamples, .. largeWeightSamples], 2, threshold), ResolveReference(center, (half.Weight, half.Mean), (large.Weight, large.Mean)), ResolveTolerance, "both partial-weight iterations");
        AssertVector3Within(RunAccumulation(center, [.. largeWeightSamples, .. halfWeightSamples], 2, threshold), ResolveReference(center, (half.Weight, half.Mean), (large.Weight, large.Mean)), ResolveTolerance, "both partial-weight iterations in the opposite order");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.SampleBilinearClampToEdge(ReadOnlySpan{Vector3}, int, int, float, float)" /> 在纹素中心按位返回该纹素的值，在四个纹素的公共中点返回四点的平均。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.SampleBilinearClampToEdge(ReadOnlySpan{Vector3}, int, int, float, float)" /> returns the texel's own value bit for bit at a texel center and the four-texel mean at the midpoint shared by four texels.</para>
    /// </summary>
    [Test]
    public void SampleBilinearClampToEdge_ReturnsTexelAtCenterAndFourTexelMeanAtMidpoints()
    {
        const int width  = 5;
        const int height = 4;
        Vector3[] image = CreateBilinearTestImage(width, height);

        int   centerMismatches   = 0;
        float maxMidpointError   = 0f;
        int   midpointCount      = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (CountBitwiseChannelMismatches(ColorPipelineMath.SampleBilinearClampToEdge(image, width, height, x + 0.5f, y + 0.5f), image[y * width + x]) > 0)
                    centerMismatches++;

                if (x == width - 1 || y == height - 1) continue;

                // 纹素值都是 1/128 的整数倍，四点平均在 float 中精确。
                Vector3 expected = (image[y * width + x] + image[y * width + x + 1] + image[(y + 1) * width + x] + image[(y + 1) * width + x + 1]) * 0.25f;
                maxMidpointError = MathF.Max(maxMidpointError, MaxComponentDifference(ColorPipelineMath.SampleBilinearClampToEdge(image, width, height, x + 1f, y + 1f), expected));
                midpointCount++;
            }
        }

        Assert.That(centerMismatches, Is.Zero, $"texel-center samples differing bitwise from their texel value: {centerMismatches} of {width * height}");
        Assert.That(midpointCount, Is.EqualTo((width - 1) * (height - 1)), "four-texel midpoints compared");
        Assert.That(maxMidpointError, Is.LessThanOrEqualTo(FloatNoiseTolerance), $"largest four-texel midpoint error = {maxMidpointError:G6}");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.SampleBilinearClampToEdge(ReadOnlySpan{Vector3}, int, int, float, float)" /> 把画幅外的采样坐标钳取到边缘纹素：远在四角之外、紧贴边界外侧以及"最后一个纹素中心到边界之间"的位置都返回对应的边缘纹素值。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.SampleBilinearClampToEdge(ReadOnlySpan{Vector3}, int, int, float, float)" /> clamps coordinates outside the image to the edge texels: positions far beyond a corner, just outside an edge, and between the last texel center and the edge all return the corresponding edge texel value.</para>
    /// </summary>
    [Test]
    public void SampleBilinearClampToEdge_ClampsCoordinatesOutsideTheImageToEdgeTexels()
    {
        const int width  = 5;
        const int height = 4;
        Vector3[] image = CreateBilinearTestImage(width, height);

        (float Px, float Py, int ExpectedX, int ExpectedY, string Description)[] cases =
        [
            (-3.25f, -0.75f, 0, 0, "far outside the top-left corner"),
            (0.5f, -5f, 0, 0, "above the first row at the first column center"),
            (-0.5f, -0.5f, 0, 0, "exactly one texel outside the top-left corner"),
            (0.3f, 1.5f, 0, 1, "left of the left edge between the first two rows"),
            (width - 0.5f, 0.5f, width - 1, 0, "center of the top-right texel"),
            (width - 0.25f, 2.5f, width - 1, 2, "between the last texel center and the right edge"),
            (width + 2.5f, height + 100f, width - 1, height - 1, "far outside the bottom-right corner"),
            (2.5f, height + 0.75f, 2, height - 1, "below the bottom edge"),
        ];

        foreach ((float px, float py, int expectedX, int expectedY, string description) in cases)
            AssertVector3Within(ColorPipelineMath.SampleBilinearClampToEdge(image, width, height, px, py), image[expectedY * width + expectedX], FloatNoiseTolerance, description);
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.SampleBilinearClampToEdge(ReadOnlySpan{Vector3}, int, int, float, float)" /> 对非正的宽或高抛出 <see cref="ArgumentOutOfRangeException" />，且 <c>ParamName</c> 指向出错的那一维。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.SampleBilinearClampToEdge(ReadOnlySpan{Vector3}, int, int, float, float)" /> throws an <see cref="ArgumentOutOfRangeException" /> for a non-positive width or height whose <c>ParamName</c> names the offending dimension.</para>
    /// </summary>
    /// <param name="width">
    ///     <para>待测图像宽度。</para>
    ///     <para>Image width under test.</para>
    /// </param>
    /// <param name="height">
    ///     <para>待测图像高度。</para>
    ///     <para>Image height under test.</para>
    /// </param>
    /// <param name="expectedParamName">
    ///     <para>预期异常的 <see cref="ArgumentOutOfRangeException.ParamName" />。</para>
    ///     <para>Expected <see cref="ArgumentOutOfRangeException.ParamName" /> of the exception.</para>
    /// </param>
    [TestCase(0, 4, "width")]
    [TestCase(-1, 4, "width")]
    [TestCase(4, 0, "height")]
    [TestCase(4, -1, "height")]
    public void SampleBilinearClampToEdge_RejectsNonPositiveSizes(int width, int height, string expectedParamName)
    {
        Vector3[] image = new Vector3[16];

        Assert.That(() => ColorPipelineMath.SampleBilinearClampToEdge(image, width, height, 0.5f, 0.5f),
                    Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo(expectedParamName),
                    $"width = {width}, height = {height}");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.SampleBilinearClampToEdge(ReadOnlySpan{Vector3}, int, int, float, float)" /> 在 2000 个覆盖画幅内部与四侧夹取区的随机位置上与独立 double 参考（先钳位置到边缘纹素中心、再做双线性插值）一致，误差不超过 <c>1e-6</c>。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.SampleBilinearClampToEdge(ReadOnlySpan{Vector3}, int, int, float, float)" /> agrees within <c>1e-6</c> with an independent double reference (clamp the position to the edge texel centers, then interpolate) at 2000 random positions covering the image interior and the clamped zone on all four sides.</para>
    /// </summary>
    [Test]
    public void SampleBilinearClampToEdge_MatchesIndependentDoubleReferenceOnRandomInputs()
    {
        const int width  = 13;
        const int height = 9;

        ulong     state = 0x2545F4914F6CDD1DUL;
        Vector3[] image = new Vector3[width * height];
        for (int index = 0; index < image.Length; index++)
            image[index] = new Vector3(NextUnitFloat(ref state), NextUnitFloat(ref state), NextUnitFloat(ref state));

        float maxDeviation = 0f;
        (float Px, float Py) worstPosition = (0f, 0f);
        for (int sample = 0; sample < 2000; sample++)
        {
            // 采样位置覆盖画幅内部、边缘纹素附近以及四侧之外的夹取区。
            float px        = -4f + (width + 8f) * NextUnitFloat(ref state);
            float py        = -4f + (height + 8f) * NextUnitFloat(ref state);
            float deviation = MaxComponentDifference(ColorPipelineMath.SampleBilinearClampToEdge(image, width, height, px, py), ReferenceBilinear(image, width, height, px, py));
            if (deviation > maxDeviation) worstPosition = (px, py);
            maxDeviation = MathF.Max(maxDeviation, deviation);
        }

        Assert.That(maxDeviation, Is.LessThanOrEqualTo(ResolveTolerance), $"largest deviation from the double bilinear reference = {maxDeviation:G6} at ({worstPosition.Px:R}, {worstPosition.Py:R})");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.ApplyDeband(ReadOnlySpan{Vector3}, int, int, Span{Vector3}, in DebandParameters, uint)" /> 在 1280×720 的 2-LSB 对称阶梯上平滑内部区域（距边不小于 <c>range × iterations = 32</c> 像素）：相对中心对齐理想斜坡的 RMSE 降为关闭时的 60% 以下，逐列行平均轮廓的最大列间跃变降为关闭时的 50% 以下，且关闭时的跃变大于半个阶跃（证明输入确实是硬阶梯）。参数为 2 轮、阈值 0.016、半径 16、种子 0。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.ApplyDeband(ReadOnlySpan{Vector3}, int, int, Span{Vector3}, in DebandParameters, uint)" /> smooths the interior (at least <c>range × iterations = 32</c> pixels from every edge) of a 1280x720 2-LSB symmetric staircase: the RMSE against the center-aligned ideal ramp drops below 60% of the value with the stage off, the largest column-to-column jump of the row-mean profile drops below 50% of it, and the jump with the stage off exceeds half a step (proving the input really is a hard staircase). Parameters: 2 iterations, threshold 0.016, range 16, seed 0.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_SmoothsInteriorStaircaseTowardTheIdealRamp()
    {
        Vector3[] source      = CreateGrayColumnImage(FullWidth, FullHeight, StaircaseColumnValue);
        Vector3[] destination = new Vector3[FullWidth * FullHeight];

        // 输入自检：测试内独立算出的阶梯与公开真值函数逐列逐位一致。
        int truthMismatches = 0;
        for (int x = 0; x < FullWidth; x++)
        {
            float publicTruth = SyntheticTestBench.GetDarkBandedStepValue(SyntheticTestBench.GetDarkBandedBarIndex(x, FullWidth), TransferFunction.Srgb);
            if (BitConverter.SingleToInt32Bits(publicTruth) != BitConverter.SingleToInt32Bits(StaircaseColumnValue(x))) truthMismatches++;
        }

        Assert.That(truthMismatches, Is.Zero, $"staircase columns differing from GetDarkBandedStepValue(GetDarkBandedBarIndex(x), Srgb): {truthMismatches}");

        ColorPipelineMath.ApplyDeband(source, FullWidth, FullHeight, destination, new DebandParameters(true, DefaultIterations, DefaultThreshold, DefaultRange), 0u);

        double offRmse = ComputeInteriorRmse(source);
        double onRmse  = ComputeInteriorRmse(destination);
        double offJump = ComputeInteriorProfileMaxJump(source);
        double onJump  = ComputeInteriorProfileMaxJump(destination);
        TestContext.Out.WriteLine($"Deband staircase 1280x720 (iterations {DefaultIterations}, T {DefaultThreshold:R}, range {DefaultRange:R}, seed 0): interior RMSE OFF = {offRmse:G6}, ON = {onRmse:G6} (ratio {onRmse / offRmse:G6}); row-mean profile max jump OFF = {offJump:G6}, ON = {onJump:G6} (ratio {onJump / offJump:G6})");

        Assert.That(onRmse, Is.LessThan(offRmse * StaircaseRmseRatioLimit), $"interior RMSE vs the ideal ramp: ON = {onRmse:G6}, OFF = {offRmse:G6}, ratio = {onRmse / offRmse:G6} (limit {StaircaseRmseRatioLimit})");
        Assert.That(offJump, Is.GreaterThan(StaircaseStep * StaircaseJumpFloor), $"OFF row-mean profile max jump = {offJump:G6}; the input must be a hard staircase with a jump near {StaircaseStep:G6}");
        Assert.That(onJump, Is.LessThan(offJump * StaircaseJumpRatioLimit), $"row-mean profile max column jump: ON = {onJump:G6}, OFF = {offJump:G6} (limit OFF x {StaircaseJumpRatioLimit})");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.ApplyDeband(ReadOnlySpan{Vector3}, int, int, Span{Vector3}, in DebandParameters, uint)" /> 对线性信号无偏：纯水平线性梯度 <c>v = x / (W − 1)</c> 的内部区域（距边不小于 32 像素）输出相对输入的最大绝对偏差小于 <c>1e-4</c>。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.ApplyDeband(ReadOnlySpan{Vector3}, int, int, Span{Vector3}, in DebandParameters, uint)" /> is unbiased on a linear signal: for the pure horizontal linear gradient <c>v = x / (W − 1)</c>, the largest absolute deviation between output and input over the interior (at least 32 pixels from every edge) is below <c>1e-4</c>.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_IsUnbiasedOnInteriorLinearGradient()
    {
        // 梯度 v(x) = x / (W − 1) 关于列号严格线性：以像素中心为原点的对称 4 点样本之均值恒等于中心像素自身的取值。
        Vector3[] source      = CreateGrayColumnImage(FullWidth, FullHeight, x => x / (float)(FullWidth - 1));
        Vector3[] destination = new Vector3[FullWidth * FullHeight];

        ColorPipelineMath.ApplyDeband(source, FullWidth, FullHeight, destination, new DebandParameters(true, DefaultIterations, DefaultThreshold, DefaultRange), 0u);

        float maxDeviation = 0f;
        (int X, int Y) worstPixel = (0, 0);
        for (int y = FullMargin; y < FullHeight - FullMargin; y++)
        {
            for (int x = FullMargin; x < FullWidth - FullMargin; x++)
            {
                float deviation = MaxComponentDifference(destination[y * FullWidth + x], source[y * FullWidth + x]);
                if (deviation > maxDeviation) worstPixel = (x, y);
                maxDeviation = MathF.Max(maxDeviation, deviation);
            }
        }

        TestContext.Out.WriteLine($"Deband interior linear gradient 1280x720: max |output − input| = {maxDeviation:G6} at ({worstPixel.X}, {worstPixel.Y})");
        Assert.That(maxDeviation, Is.LessThan(LinearBiasLimit), $"interior linear gradient: largest |output − input| = {maxDeviation:G6} at ({worstPixel.X}, {worstPixel.Y}) (limit {LinearBiasLimit:R})");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.ApplyDeband(ReadOnlySpan{Vector3}, int, int, Span{Vector3}, in DebandParameters, uint)" /> 的边缘夹取安全：对最外圈像素以及距任一边小于 32 像素的整圈，输出全部有限且落在源图像值域 <c>[srcMin, srcMax]</c> 内；不对边缘断言零偏置。</para>
    ///     <para>Verifies the edge clamping safety of <see cref="ColorPipelineMath.ApplyDeband(ReadOnlySpan{Vector3}, int, int, Span{Vector3}, in DebandParameters, uint)" />: for the outermost pixels and the whole ring within 32 pixels of any edge, every output is finite and lies inside the source value range <c>[srcMin, srcMax]</c>; no zero-bias claim is made for the edges.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_EdgeRingStaysFiniteAndInsideTheSourceRange()
    {
        // 源：水平线性梯度，最外圈像素与第 5 列的 1 px 竖线改为纯白，在夹取区内制造贴边的高对比特征。
        Vector3[] source = new Vector3[FullWidth * FullHeight];
        for (int y = 0; y < FullHeight; y++)
        {
            for (int x = 0; x < FullWidth; x++)
            {
                bool isBright = x == 0 || y == 0 || x == FullWidth - 1 || y == FullHeight - 1 || x == 5;
                source[y * FullWidth + x] = new Vector3(isBright ? 1f : (x + 0.5f) / FullWidth);
            }
        }

        float srcMin = float.PositiveInfinity;
        float srcMax = float.NegativeInfinity;
        foreach (Vector3 value in source)
        {
            srcMin = MathF.Min(srcMin, MinComponent(value));
            srcMax = MathF.Max(srcMax, MaxComponent(value));
        }

        Vector3[] destination = new Vector3[FullWidth * FullHeight];
        ColorPipelineMath.ApplyDeband(source, FullWidth, FullHeight, destination, new DebandParameters(true, DefaultIterations, DefaultThreshold, DefaultRange), 0u);

        int   ringPixels     = 0;
        int   nonFinite      = 0;
        float minOutput      = float.PositiveInfinity;
        float maxOutput      = float.NegativeInfinity;
        (int X, int Y) minPixel = (0, 0);
        (int X, int Y) maxPixel = (0, 0);
        int   outerNonFinite = 0;
        for (int y = 0; y < FullHeight; y++)
        {
            for (int x = 0; x < FullWidth; x++)
            {
                if (x >= FullMargin && x < FullWidth - FullMargin && y >= FullMargin && y < FullHeight - FullMargin) continue;

                Vector3 output = destination[y * FullWidth + x];
                ringPixels++;
                if (!IsFinite(output))
                {
                    nonFinite++;
                    if (x == 0 || y == 0 || x == FullWidth - 1 || y == FullHeight - 1) outerNonFinite++;
                    continue;
                }

                float low  = MinComponent(output);
                float high = MaxComponent(output);
                if (low < minOutput) minPixel = (x, y);
                if (high > maxOutput) maxPixel = (x, y);
                minOutput = MathF.Min(minOutput, low);
                maxOutput = MathF.Max(maxOutput, high);
            }
        }

        TestContext.Out.WriteLine($"Deband edge ring (< {FullMargin} px from an edge): {ringPixels} pixels, source range [{srcMin:R}, {srcMax:R}], output range [{minOutput:R}, {maxOutput:R}]");
        Assert.That(ringPixels, Is.EqualTo(FullWidth * FullHeight - (FullWidth - 2 * FullMargin) * (FullHeight - 2 * FullMargin)), "edge-ring pixel count");
        Assert.That(srcMax - srcMin, Is.GreaterThan(0.5f), $"the source must carry a high-contrast edge: range [{srcMin:R}, {srcMax:R}]");
        Assert.That(nonFinite, Is.Zero, $"edge-ring outputs that are NaN or infinite: {nonFinite} (outermost ring: {outerNonFinite})");
        Assert.That(minOutput, Is.GreaterThanOrEqualTo(srcMin - ResolveTolerance), $"smallest edge-ring output = {minOutput:R} at ({minPixel.X}, {minPixel.Y}), srcMin = {srcMin:R}");
        Assert.That(maxOutput, Is.LessThanOrEqualTo(srcMax + ResolveTolerance), $"largest edge-ring output = {maxOutput:R} at ({maxPixel.X}, {maxPixel.Y}), srcMax = {srcMax:R}");
    }

    /// <summary>
    ///     <para>直接调用 <see cref="ColorPipelineMath.EvaluateDebandIteration" /> 验证精确保留：孤立高对比点、孤立中对比点、定向 1 px 高对比线与中对比线、抗锯齿阶跃中点（含样本已部分混色的变体）的实际采样输入都使 <c>M ≥ 1</c>，权重按位为 <c>0f</c>，经累积与 <see cref="ColorPipelineMath.ResolveDeband" /> 后输出按位等于 <c>srcCenter</c>。</para>
    ///     <para>Verifies exact preservation by calling <see cref="ColorPipelineMath.EvaluateDebandIteration" /> directly: the actual sample inputs of an isolated high-contrast point, an isolated mid-contrast point, oriented 1 px high- and mid-contrast lines, and an anti-aliased step midpoint (plus a variant with partially blended samples) all give <c>M ≥ 1</c>, a bitwise <c>0f</c> weight, and an output bit-identical to <c>srcCenter</c> after accumulation and <see cref="ColorPipelineMath.ResolveDeband" />.</para>
    /// </summary>
    [Test]
    public void EvaluateDebandIteration_RejectsIsolatedPointOrientedLineAndStepMidpointExactly()
    {
        Vector3 background = new(12f / 255f);
        Vector3 high       = new(220f / 255f);
        Vector3 mid        = new(48f / 255f);

        (string Description, Vector3 Center, Vector3 S0, Vector3 S1, Vector3 S2, Vector3 S3)[] cases =
        [
            ("isolated high-contrast point", high, background, background, background, background),
            ("isolated mid-contrast point", mid, background, background, background, background),
            ("oriented 1 px high-contrast line", high, background, background, high, high),
            ("oriented 1 px mid-contrast line", mid, background, background, mid, mid),
            ("anti-aliased step midpoint", new Vector3(0.25f), new Vector3(0.1875f), new Vector3(0.3125f), new Vector3(0.1875f), new Vector3(0.3125f)),
            ("anti-aliased step midpoint with blended samples", new Vector3(0.25f), new Vector3(0.203125f), new Vector3(0.296875f), new Vector3(0.203125f), new Vector3(0.296875f)),
        ];

        foreach ((string description, Vector3 center, Vector3 s0, Vector3 s1, Vector3 s2, Vector3 s3) in cases)
        {
            DebandIterationEvaluation evaluation = ColorPipelineMath.EvaluateDebandIteration(center, s0, s1, s2, s3, DefaultThreshold);
            Assert.That(evaluation.M, Is.GreaterThanOrEqualTo(1f), $"{description}: metric M");

            Vector3 accumColor  = Vector3.Zero;
            float   accumWeight = 0f;
            float   maxWeight   = 0f;
            ColorPipelineMath.AccumulateDebandIteration(ref accumColor, ref accumWeight, ref maxWeight, in evaluation);

            Assert.That(BitConverter.SingleToInt32Bits(evaluation.Weight), Is.EqualTo(BitConverter.SingleToInt32Bits(0f)), $"{description}: weight");
            Assert.That(accumWeight, Is.Zero, $"{description}: accumulated weight");
            Assert.That(CountBitwiseChannelMismatches(ColorPipelineMath.ResolveDeband(center, accumColor, accumWeight, maxWeight), center), Is.Zero,
                        $"{description}: resolved output must equal srcCenter bit for bit");
        }
    }

    /// <summary>
    ///     <para>验证 2D 细线保真：1280×720 暗底（12/255）上位于内部区域的 1 px 竖线（220/255 与 48/255）在 Deband 后线上每个像素按位等于源值；用独立重建的采样位置驱动被测双线性采样、再以 double 参考度量评估，线上像素的每一轮 <c>M ≥ 1</c>；线旁背景像素相对原值的抬升不超过阈值 0.016 且不为负。</para>
    ///     <para>Verifies 2D fine-line preservation: after Deband, every on-line pixel of 1 px vertical lines (220/255 and 48/255) in the interior of a 1280x720 dark background (12/255) is bit-identical to the source; driving the bilinear sampler with independently rebuilt sample positions and scoring them with the double reference metric gives <c>M ≥ 1</c> for every iteration of the on-line pixels; the lift of the background pixels beside the lines never exceeds the 0.016 threshold and is never negative.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_PreservesHighAndMidContrastOnePixelLinesBitwise()
    {
        Vector3[] source      = CreateGrayColumnImage(FullWidth, FullHeight, LineChartColumnValue);
        Vector3[] destination = new Vector3[FullWidth * FullHeight];

        ColorPipelineMath.ApplyDeband(source, FullWidth, FullHeight, destination, new DebandParameters(true, DefaultIterations, DefaultThreshold, DefaultRange), 0u);

        (string Description, int LineX)[] lines = [("high-contrast 220/255", HighContrastLineX), ("mid-contrast 48/255", MidContrastLineX)];
        foreach ((string description, int lineX) in lines)
        {
            int    lineMismatches = 0;
            int    firstMismatchY = -1;
            float   maxLift       = float.NegativeInfinity;
            float   minLift       = float.PositiveInfinity;
            int     maxLiftOffset = 0;
            int     maxLiftY      = 0;
            double  minMetric     = double.PositiveInfinity;
            int     minMetricY    = -1;

            for (int y = FullMargin; y < FullHeight - FullMargin; y++)
            {
                int lineIndex = y * FullWidth + lineX;
                if (CountBitwiseChannelMismatches(destination[lineIndex], source[lineIndex]) > 0)
                {
                    if (firstMismatchY < 0) firstMismatchY = y;
                    lineMismatches++;
                }

                foreach (int offset in LineNeighborOffsets)
                {
                    float lift = destination[lineIndex + offset].X - LineBackgroundValue;
                    if (lift > maxLift)
                    {
                        maxLift       = lift;
                        maxLiftOffset = offset;
                        maxLiftY      = y;
                    }
                    minLift = MathF.Min(minLift, lift);
                }

                (double iterationMin, _) = EvaluateLinePixelIterationsIndependently(source, lineX, y, DefaultThreshold);
                if (iterationMin < minMetric)
                {
                    minMetric  = iterationMin;
                    minMetricY = y;
                }
            }

            TestContext.Out.WriteLine($"Deband {description} line at x = {lineX}: on-line bitwise mismatches = {lineMismatches}, smallest independently evaluated per-iteration M = {minMetric:G6} (y = {minMetricY}), beside-line lift in [{minLift:G6}, {maxLift:G6}] (largest at x = {lineX + maxLiftOffset}, y = {maxLiftY})");
            Assert.That(lineMismatches, Is.Zero, $"{description} line at x = {lineX}: on-line pixels whose output differs from the source: {lineMismatches}, first at y = {firstMismatchY}");
            Assert.That(minMetric, Is.GreaterThanOrEqualTo(1.0), $"{description} line: smallest per-iteration metric M of the independently sampled on-line pixels = {minMetric:G6} at y = {minMetricY}");
            Assert.That(minLift, Is.GreaterThanOrEqualTo(-FloatNoiseTolerance), $"{description} line: smallest beside-line background change = {minLift:G6}, it must not drop below the background");
            Assert.That(maxLift, Is.LessThanOrEqualTo(DefaultThreshold), $"{description} line: largest beside-line background lift = {maxLift:G6} at x = {lineX + maxLiftOffset}, y = {maxLiftY} (threshold bound {DefaultThreshold:R})");
        }
    }

    /// <summary>
    ///     <para>验证极弱 1 px 竖线（14/255 on 12/255，ΔC = 2/255）的预期行为：阈值 0.016 时线上超过一半的像素被平滑（输出相对源值有变化），独立采样评估的每一轮 <c>M &lt; 0.5</c>（全部被完全接受）；阈值 0.003 时线上像素按位保留，每一轮 <c>M ≥ 1</c>。</para>
    ///     <para>Verifies the expected behavior on a very weak 1 px vertical line (14/255 on 12/255, ΔC = 2/255): with the 0.016 threshold more than half of the on-line pixels are smoothed (the output differs from the source) and every independently evaluated iteration has <c>M &lt; 0.5</c> (fully accepted); with the 0.003 threshold the on-line pixels are kept bit for bit and every iteration has <c>M ≥ 1</c>.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_SmoothsVeryWeakLineAtDefaultThresholdAndKeepsItAtLowThreshold()
    {
        Vector3[]        source           = CreateGrayColumnImage(FullWidth, FullHeight, LineChartColumnValue);
        Vector3[]        destination      = new Vector3[FullWidth * FullHeight];
        DebandParameters defaultPass      = new(true, DefaultIterations, DefaultThreshold, DefaultRange);
        DebandParameters lowThresholdPass = new(true, DefaultIterations, LowThreshold, DefaultRange);

        // 默认阈值：对比度 2/255 远小于阈值，四个邻居基本都落在背景上，线与 2-LSB 色带不可区分而被平滑。
        ColorPipelineMath.ApplyDeband(source, FullWidth, FullHeight, destination, defaultPass, 0u);

        int    onLineCount  = 0;
        int    changedCount = 0;
        float  maxChange    = 0f;
        double maxMetric    = double.NegativeInfinity;
        int    maxMetricY   = -1;
        for (int y = FullMargin; y < FullHeight - FullMargin; y++)
        {
            int lineIndex = y * FullWidth + WeakLineX;
            onLineCount++;

            float change = MathF.Abs(destination[lineIndex].X - source[lineIndex].X);
            if (change > 0f) changedCount++;
            maxChange = MathF.Max(maxChange, change);

            (_, double iterationMax) = EvaluateLinePixelIterationsIndependently(source, WeakLineX, y, DefaultThreshold);
            if (iterationMax > maxMetric)
            {
                maxMetric  = iterationMax;
                maxMetricY = y;
            }
        }

        TestContext.Out.WriteLine($"Deband weak line at x = {WeakLineX}, threshold {DefaultThreshold:R}: changed on-line pixels = {changedCount} of {onLineCount}, largest change = {maxChange:G6}, largest independently evaluated per-iteration M = {maxMetric:G6} (y = {maxMetricY})");
        Assert.That(changedCount, Is.GreaterThan(onLineCount * 0.5), $"threshold {DefaultThreshold:R}: on-line pixels changed by debanding = {changedCount} of {onLineCount}, largest change {maxChange:G6}");
        Assert.That(maxMetric, Is.LessThan(0.5), $"threshold {DefaultThreshold:R}: largest per-iteration metric M of the weak line = {maxMetric:G6} at y = {maxMetricY}; every iteration must be fully accepted");

        // 低阈值：同样的采样差值约为阈值的两倍，每一轮都被拒收，线逐位保留。
        ColorPipelineMath.ApplyDeband(source, FullWidth, FullHeight, destination, lowThresholdPass, 0u);

        int    mismatches     = 0;
        int    firstMismatchY = -1;
        double minMetric      = double.PositiveInfinity;
        int    minMetricY     = -1;
        for (int y = FullMargin; y < FullHeight - FullMargin; y++)
        {
            int lineIndex = y * FullWidth + WeakLineX;
            if (CountBitwiseChannelMismatches(destination[lineIndex], source[lineIndex]) > 0)
            {
                if (firstMismatchY < 0) firstMismatchY = y;
                mismatches++;
            }

            (double iterationMin, _) = EvaluateLinePixelIterationsIndependently(source, WeakLineX, y, LowThreshold);
            if (iterationMin < minMetric)
            {
                minMetric  = iterationMin;
                minMetricY = y;
            }
        }

        TestContext.Out.WriteLine($"Deband weak line at x = {WeakLineX}, threshold {LowThreshold:R}: on-line bitwise mismatches = {mismatches}, smallest independently evaluated per-iteration M = {minMetric:G6} (y = {minMetricY})");
        Assert.That(mismatches, Is.Zero, $"threshold {LowThreshold:R}: on-line pixels whose output differs from the source = {mismatches}, first at y = {firstMismatchY}");
        Assert.That(minMetric, Is.GreaterThanOrEqualTo(1.0), $"threshold {LowThreshold:R}: smallest per-iteration metric M of the weak line = {minMetric:G6} at y = {minMetricY}; every iteration must be rejected");
    }

    /// <summary>
    ///     <para>验证贴近 <c>ΔC = 2T</c> 的临界阶跃（12/255 → 12/255 + 0.032）：阈值 0.016 时阶跃两侧 40 列带内的内部像素输出全部落在两个源电平之间（无过冲），不要求零混合。</para>
    ///     <para>Verifies a step near <c>ΔC = 2T</c> (12/255 to 12/255 + 0.032): with the 0.016 threshold every interior pixel within a 40-column band around the step stays between the two source levels (no overshoot); zero blending is not required.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_NearCriticalStepDoesNotOvershoot()
    {
        const int bandHalfWidth = 40;

        Vector3[] source      = CreateGrayColumnImage(FullWidth, FullHeight, LineChartColumnValue);
        Vector3[] destination = new Vector3[FullWidth * FullHeight];

        ColorPipelineMath.ApplyDeband(source, FullWidth, FullHeight, destination, new DebandParameters(true, DefaultIterations, DefaultThreshold, DefaultRange), 0u);

        float lowLevel     = MathF.Min(LineBackgroundValue, LineBackgroundValue + CriticalStepContrast);
        float highLevel    = MathF.Max(LineBackgroundValue, LineBackgroundValue + CriticalStepContrast);
        int   bandPixels   = 0;
        int   changedCount = 0;
        float minOutput    = float.PositiveInfinity;
        float maxOutput    = float.NegativeInfinity;
        (int X, int Y) minPixel = (0, 0);
        (int X, int Y) maxPixel = (0, 0);
        for (int y = FullMargin; y < FullHeight - FullMargin; y++)
        {
            for (int x = CriticalStepX - bandHalfWidth; x <= CriticalStepX + bandHalfWidth; x++)
            {
                Vector3 output = destination[y * FullWidth + x];
                bandPixels++;
                if (CountBitwiseChannelMismatches(output, source[y * FullWidth + x]) > 0) changedCount++;

                float low  = MinComponent(output);
                float high = MaxComponent(output);
                if (low < minOutput) minPixel = (x, y);
                if (high > maxOutput) maxPixel = (x, y);
                minOutput = MathF.Min(minOutput, low);
                maxOutput = MathF.Max(maxOutput, high);
            }
        }

        TestContext.Out.WriteLine($"Deband near-critical step at x = {CriticalStepX} (contrast {CriticalStepContrast:R} = 2T): band pixels = {bandPixels}, changed = {changedCount}, output range [{minOutput:G6}, {maxOutput:G6}], source levels [{lowLevel:G6}, {highLevel:G6}]");
        Assert.That(bandPixels, Is.EqualTo((2 * bandHalfWidth + 1) * (FullHeight - 2 * FullMargin)), "step band pixel count");
        Assert.That(minOutput, Is.GreaterThanOrEqualTo(lowLevel - ResolveTolerance), $"smallest output near the step = {minOutput:G6} at ({minPixel.X}, {minPixel.Y}), low source level = {lowLevel:G6}");
        Assert.That(maxOutput, Is.LessThanOrEqualTo(highLevel + ResolveTolerance), $"largest output near the step = {maxOutput:G6} at ({maxPixel.X}, {maxPixel.Y}), high source level = {highLevel:G6}");
    }

    /// <summary>
    ///     <para>验证 <see cref="DebandParameters.NeedsPass" /> 为 <see langword="false" /> 时 <see cref="ColorPipelineMath.ApplyDeband" /> 逐位复制源图像，且不触碰 <c>width × height</c> 之外的目标元素。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.ApplyDeband" /> copies the source bit for bit when <see cref="DebandParameters.NeedsPass" /> is <see langword="false" /> and leaves destination elements beyond <c>width × height</c> untouched.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_SkippedStageCopiesSourceBitwiseAndLeavesExtraElementsUntouched()
    {
        const int width  = 4;
        const int height = 3;

        Vector3[] source = new Vector3[width * height];
        for (int index = 0; index < source.Length; index++)
            source[index] = new Vector3(index / 16f + 0.125f, 1f - index / 32f, index / 48f);

        Vector3   sentinel    = new(-7f, -8f, -9f);
        Vector3[] destination = new Vector3[width * height + 5];
        Array.Fill(destination, sentinel);

        ColorPipelineMath.ApplyDeband(source, width, height, destination, new DebandParameters(false, 1, DefaultThreshold, DefaultRange), 0u);

        int copyMismatches     = 0;
        int trailingMismatches = 0;
        for (int index = 0; index < destination.Length; index++)
        {
            if (index < source.Length) copyMismatches += CountBitwiseChannelMismatches(destination[index], source[index]);
            else trailingMismatches += CountBitwiseChannelMismatches(destination[index], sentinel);
        }

        Assert.That(copyMismatches, Is.Zero, $"skipped stage: channels differing from the source = {copyMismatches}");
        Assert.That(trailingMismatches, Is.Zero, $"skipped stage: channels beyond width * height that were overwritten = {trailingMismatches}");
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.ApplyDeband" /> 的参数校验：非正的宽或高抛出 <see cref="ArgumentOutOfRangeException" />（<c>ParamName</c> 为 <c>width</c> 或 <c>height</c>），源或目标缓冲区不足 <c>width × height</c> 时抛出 <see cref="ArgumentException" />；校验先于阶段是否执行，阶段跳过时同样生效。</para>
    ///     <para>Verifies the argument validation of <see cref="ColorPipelineMath.ApplyDeband" />: a non-positive width or height throws an <see cref="ArgumentOutOfRangeException" /> (with <c>ParamName</c> <c>width</c> or <c>height</c>), and a source or destination buffer shorter than <c>width × height</c> throws an <see cref="ArgumentException" />; validation runs before the stage decision and therefore also applies when the stage is skipped.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_RejectsNonPositiveSizesAndUndersizedBuffers()
    {
        const int width  = 4;
        const int height = 3;

        Vector3[]        source      = new Vector3[width * height];
        Vector3[]        destination = new Vector3[width * height];
        DebandParameters enabled     = new(true, DefaultIterations, DefaultThreshold, DefaultRange);
        DebandParameters skipped     = new(false, 1, DefaultThreshold, DefaultRange);

        foreach (DebandParameters parameters in new[] { enabled, skipped })
        {
            string stage = parameters.NeedsPass ? "enabled stage" : "skipped stage";

            Assert.That(() => ColorPipelineMath.ApplyDeband(source, 0, height, destination, parameters),
                        Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("width"), $"{stage}: width = 0");
            Assert.That(() => ColorPipelineMath.ApplyDeband(source, -1, height, destination, parameters),
                        Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("width"), $"{stage}: width = -1");
            Assert.That(() => ColorPipelineMath.ApplyDeband(source, width, 0, destination, parameters),
                        Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("height"), $"{stage}: height = 0");
            Assert.That(() => ColorPipelineMath.ApplyDeband(source, width, -1, destination, parameters),
                        Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("height"), $"{stage}: height = -1");
            Assert.That(() => ColorPipelineMath.ApplyDeband(source.AsSpan(0, source.Length - 1), width, height, destination, parameters),
                        Throws.TypeOf<ArgumentException>().With.Property(nameof(ArgumentException.ParamName)).EqualTo("source"), $"{stage}: source one element short");
            Assert.That(() => ColorPipelineMath.ApplyDeband(source, width, height, destination.AsSpan(0, destination.Length - 1), parameters),
                        Throws.TypeOf<ArgumentException>().With.Property(nameof(ArgumentException.ParamName)).EqualTo("destination"), $"{stage}: destination one element short");
        }
    }

    /// <summary>
    ///     <para>验证 <see cref="ColorPipelineMath.ApplyDeband" />（含逐轮评估与双线性采样）与 <see cref="ColorPipelineMath.ComputeDebandParameters(VideoRenderOptions)" /> 在预热后连续 200 轮的托管堆分配为 0 字节。</para>
    ///     <para>Verifies <see cref="ColorPipelineMath.ApplyDeband" /> (including the per-iteration evaluation and bilinear sampling) and <see cref="ColorPipelineMath.ComputeDebandParameters(VideoRenderOptions)" /> allocate zero managed bytes over 200 consecutive post-warm-up rounds.</para>
    /// </summary>
    [Test]
    public void ApplyDeband_AndComputeDebandParametersDoNotAllocateAfterWarmup()
    {
        const int width         = 48;
        const int height        = 32;
        const int warmupRounds  = 20;
        const int measureRounds = 200;

        Vector3[]        source      = CreateGrayColumnImage(width, height, x => x / (float)width);
        Vector3[]        destination = new Vector3[width * height];
        VideoRenderOptions enabled   = new() { DebandEnabled = true, DebandIterations = 4, DebandRange = 32f };
        VideoRenderOptions disabled  = new() { DebandThreshold = 0.03f };

        // 预热结果必须被读取，否则预热循环会被消除；预热与测量经由同一个不内联的方法执行同一份已编译代码。
        float warmup = 0f;
        for (int round = 0; round < warmupRounds; round++) warmup += RunDebandRounds(source, destination, width, height, 5, in enabled, in disabled);
        Assert.That(warmup, Is.GreaterThan(0f), "warm-up must actually run");

        long  before    = GC.GetAllocatedBytesForCurrentThread();
        float checksum  = RunDebandRounds(source, destination, width, height, measureRounds, in enabled, in disabled);
        long  allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(checksum, Is.GreaterThan(0f), "measured rounds must actually run");
        Assert.That(allocated, Is.Zero, $"ApplyDeband and ComputeDebandParameters allocated {allocated} bytes on the managed heap over {measureRounds} rounds");
    }

    // 独立参考：PCG-RXS-M-XS-32，全程以 ulong 运算后显式截断为 uint，与被测实现的 unchecked uint 写法在类型层面彼此独立。
    private static uint ReferencePcgHash(uint value)
    {
        ulong state   = (ulong)value * 747796405ul + 2891336453ul;
        uint  state32 = (uint)(state & 0xFFFFFFFFul);
        uint  shift   = (uint)((state32 >> 28) + 4u);
        uint  mixed   = (uint)((((ulong)(state32 >> (int)shift) ^ state32) * 277803737ul) & 0xFFFFFFFFul);
        return (mixed >> 22) ^ mixed;
    }

    // 独立参考：h0 = PcgHash(x + PcgHash(y + PcgHash(i·1664525 + seed)))，加法与乘法均模 2^32。
    private static uint ReferenceIterationHash(int x, int y, int iteration, uint seed)
    {
        ulong inner  = ((ulong)(uint)iteration * 1664525ul + seed) & 0xFFFFFFFFul;
        ulong middle = ((ulong)(uint)y + ReferencePcgHash((uint)inner)) & 0xFFFFFFFFul;
        ulong outer  = (ulong)(uint)x + ReferencePcgHash((uint)middle);
        return ReferencePcgHash((uint)(outer & 0xFFFFFFFFul));
    }

    // 16 个等宽直方图桶的计数都必须落在期望值的 ±5% 内；断言时报告偏离最大的桶。
    private static void AssertBucketCounts(int[] buckets, double expectedCount, string label)
    {
        int    worstBucket    = 0;
        int    smallestCount  = int.MaxValue;
        int    largestCount   = int.MinValue;
        double worstDeviation = 0.0;
        for (int bucket = 0; bucket < buckets.Length; bucket++)
        {
            smallestCount = Math.Min(smallestCount, buckets[bucket]);
            largestCount  = Math.Max(largestCount, buckets[bucket]);
            double deviation = Math.Abs(buckets[bucket] - expectedCount) / expectedCount;
            if (deviation <= worstDeviation) continue;
            worstDeviation = deviation;
            worstBucket    = bucket;
        }

        TestContext.Out.WriteLine($"Deband PCG histogram of {label}: bucket counts span [{smallestCount}, {largestCount}] against {expectedCount} expected; worst bucket {worstBucket} deviates by {worstDeviation:P2}");
        Assert.That(worstDeviation, Is.LessThanOrEqualTo(UniformBucketSpread),
                    $"{label}: bucket {worstBucket} holds {buckets[worstBucket]} of {expectedCount} expected samples, a deviation of {worstDeviation:P2}");
    }

    // 独立参考（double）：保边权重 1 − SmoothStep(0.5, 1, M)。
    private static double ReferenceWeight(double metric)
    {
        double smooth = Math.Clamp((metric - 0.5) / 0.5, 0.0, 1.0);
        return 1.0 - smooth * smooth * (3.0 - 2.0 * smooth);
    }

    // 独立参考（double）：T = max(threshold, 1e-6)；逐通道 Δavg、Δmid、Δmax 取 RGB 最大后分别除以 T、T、2T，M 为三者最大值，权重由 M 的 SmoothStep 给出。
    private static (double Metric, double Weight) ReferenceMetric(
        Vector3 center, Vector3 s0, Vector3 s1, Vector3 s2, Vector3 s3, double threshold)
    {
        double effectiveThreshold = Math.Max(threshold, 1e-6);
        double metric             = 0.0;
        for (int channel = 0; channel < 3; channel++)
        {
            double c    = Component(center, channel);
            double a0   = Component(s0, channel);
            double a1   = Component(s1, channel);
            double a2   = Component(s2, channel);
            double a3   = Component(s3, channel);
            double mean = (a0 + a1 + a2 + a3) / 4.0;

            double deltaAverage = Math.Abs(c - mean);
            double deltaMid     = Math.Max(Math.Abs((a0 + a1) / 2.0 - c), Math.Abs((a2 + a3) / 2.0 - c));
            double deltaMax     = Math.Max(Math.Max(Math.Abs(c - a0), Math.Abs(c - a1)), Math.Max(Math.Abs(c - a2), Math.Abs(c - a3)));
            metric = Math.Max(metric, Math.Max(deltaAverage / effectiveThreshold, Math.Max(deltaMid / effectiveThreshold, deltaMax / (2.0 * effectiveThreshold))));
        }

        return (metric, ReferenceWeight(metric));
    }

    // 按单 Pass 多半径的契约依次执行各轮的评估、累积与解析：每轮都以原始中心 center 计算权重。samples 为每轮 4 个样本，按轮次连续排列。
    private static Vector3 RunAccumulation(in Vector3 center, ReadOnlySpan<Vector3> samples, int iterationCount, float threshold)
    {
        Vector3 accumColor  = Vector3.Zero;
        float   accumWeight = 0f;
        float   maxWeight   = 0f;
        for (int iteration = 0; iteration < iterationCount; iteration++)
        {
            int                        offset    = iteration * 4;
            DebandIterationEvaluation evaluation = ColorPipelineMath.EvaluateDebandIteration(
                center, samples[offset], samples[offset + 1], samples[offset + 2], samples[offset + 3], threshold);
            ColorPipelineMath.AccumulateDebandIteration(ref accumColor, ref accumWeight, ref maxWeight, in evaluation);
        }

        return ColorPipelineMath.ResolveDeband(center, accumColor, accumWeight, maxWeight);
    }

    // 独立参考（double）：result = c·(1 − wMax) + (Σ wᵢ·meanᵢ / Σ wᵢ)·wMax；Σ wᵢ 不大于 1e-6 时原样返回中心。
    private static Vector3 ResolveReference(Vector3 center, params (float Weight, Vector3 Mean)[] iterations)
    {
        double[] weightedSum = new double[3];
        double   weightSum   = 0.0;
        double   maxWeight   = 0.0;
        foreach ((float weight, Vector3 mean) in iterations)
        {
            for (int channel = 0; channel < 3; channel++) weightedSum[channel] += weight * Component(mean, channel);
            weightSum += weight;
            maxWeight = Math.Max(maxWeight, weight);
        }

        if (weightSum <= 1e-6) return center;

        return new Vector3(
            (float)(center.X * (1.0 - maxWeight) + weightedSum[0] / weightSum * maxWeight),
            (float)(center.Y * (1.0 - maxWeight) + weightedSum[1] / weightSum * maxWeight),
            (float)(center.Z * (1.0 - maxWeight) + weightedSum[2] / weightSum * maxWeight));
    }

    // 逐例调用被测的偏移计算并以 double 独立几何评估，只记录各指标的最差值与对应输入，供循环结束后统一断言。
    private sealed class OffsetGeometryTracker
    {
        public int    Cases;
        public double MaxDotProduct;
        public double MaxLengthDifference;
        public double MaxComponentDeviation;
        public double MaxRadiusOvershoot;
        public double MaxRadiusUndershoot;
        public double MaxUnitRadiusDeviation;
        public double MaxHalfRadiusDeviation;
        public string WorstDot        = string.Empty;
        public string WorstLength     = string.Empty;
        public string WorstComponent  = string.Empty;
        public string WorstOvershoot  = string.Empty;
        public string WorstUndershoot = string.Empty;

        public void Track(float uR, float uTheta, float maxRadius)
        {
            Cases++;
            string input = $"(uR = {uR:R}, uTheta = {uTheta:R}, maxRadius = {maxRadius:R})";

            ColorPipelineMath.ComputeDebandSampleOffsets(uR, uTheta, maxRadius, out Vector2 delta1Px, out Vector2 delta2Px);
            double dot     = delta1Px.X * delta2Px.X + delta1Px.Y * delta2Px.Y;
            double length1 = Math.Sqrt(delta1Px.X * delta1Px.X + delta1Px.Y * delta1Px.Y);
            double length2 = Math.Sqrt(delta2Px.X * delta2Px.X + delta2Px.Y * delta2Px.Y);

            if (Math.Abs(dot) > MaxDotProduct)
            {
                MaxDotProduct = Math.Abs(dot);
                WorstDot      = input;
            }
            if (Math.Abs(length1 - length2) > MaxLengthDifference)
            {
                MaxLengthDifference = Math.Abs(length1 - length2);
                WorstLength         = input;
            }
            if (length1 - maxRadius > MaxRadiusOvershoot)
            {
                MaxRadiusOvershoot = length1 - maxRadius;
                WorstOvershoot     = input;
            }
            if (1 - length1 > MaxRadiusUndershoot)
            {
                MaxRadiusUndershoot = 1 - length1;
                WorstUndershoot     = input;
            }
            if (uR == 0f) MaxUnitRadiusDeviation = Math.Max(MaxUnitRadiusDeviation, Math.Abs(length1 - 1));
            if (uR == 0.25f) MaxHalfRadiusDeviation = Math.Max(MaxHalfRadiusDeviation, Math.Abs(length1 - maxRadius / 2));

            // 独立几何（double）：r = max(1, sqrt(uR)·R)，θ = uTheta·π/2，d1 = (r cosθ, r sinθ)，d2 = (−r sinθ, r cosθ)。
            double radius    = Math.Max(1.0, Math.Sqrt(uR) * maxRadius);
            double theta     = uTheta * (Math.PI / 2.0);
            double cosLength = radius * Math.Cos(theta);
            double sinLength = radius * Math.Sin(theta);
            double deviation = Math.Max(Math.Max(Math.Abs(delta1Px.X - cosLength), Math.Abs(delta1Px.Y - sinLength)),
                                        Math.Max(Math.Abs(delta2Px.X + sinLength), Math.Abs(delta2Px.Y - cosLength)));
            if (deviation > MaxComponentDeviation)
            {
                MaxComponentDeviation = deviation;
                WorstComponent        = input;
            }
        }
    }

    // 双线性测试图：每个纹素三个通道互不相同，且都是 1/128 的整数倍（四点中点插值在 float 中精确）。
    private static Vector3[] CreateBilinearTestImage(int width, int height)
    {
        Vector3[] image = new Vector3[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                image[y * width + x] = new Vector3((16 + 4 * x + y) / 128f, (96 - 4 * x + 2 * y) / 128f, (32 + x + 8 * y) / 128f);
        }

        return image;
    }

    // 独立参考（double）：先把采样位置钳到边缘纹素中心 [0.5, size − 0.5]，再在不越界的四个纹素之间做双线性插值；
    // 与被测实现的"钳纹素索引"写法不同，但数学上等价于 CLAMP_TO_EDGE。
    private static Vector3 ReferenceBilinear(ReadOnlySpan<Vector3> image, int width, int height, double px, double py)
    {
        double clampedX = Math.Clamp(px, 0.5, width - 0.5);
        double clampedY = Math.Clamp(py, 0.5, height - 0.5);
        int    x0       = (int)Math.Floor(clampedX - 0.5);
        int    y0       = (int)Math.Floor(clampedY - 0.5);
        int    x1       = Math.Min(x0 + 1, width - 1);
        int    y1       = Math.Min(y0 + 1, height - 1);
        double tx       = clampedX - 0.5 - x0;
        double ty       = clampedY - 0.5 - y0;

        double[] result = new double[3];
        for (int channel = 0; channel < 3; channel++)
        {
            double c00 = Component(image[y0 * width + x0], channel);
            double c10 = Component(image[y0 * width + x1], channel);
            double c01 = Component(image[y1 * width + x0], channel);
            double c11 = Component(image[y1 * width + x1], channel);
            result[channel] = (1.0 - ty) * ((1.0 - tx) * c00 + tx * c10) + ty * ((1.0 - tx) * c01 + tx * c11);
        }

        return new Vector3((float)result[0], (float)result[1], (float)result[2]);
    }

    // 每列同值的灰度图：列 x 的三通道均为 columnValue(x)。
    private static Vector3[] CreateGrayColumnImage(int width, int height, Func<int, float> columnValue)
    {
        Vector3[] image = new Vector3[width * height];
        for (int x = 0; x < width; x++)
        {
            Vector3 value = new(columnValue(x));
            for (int y = 0; y < height; y++) image[y * width + x] = value;
        }

        return image;
    }

    // 中区对称阶梯的独立算式：bar = x·64/W，值 = (2/255)·min(bar, 63 − bar)。
    private static float StaircaseColumnValue(int x)
    {
        int bar = x * 64 / FullWidth;
        return 2f / 255f * Math.Min(bar, 63 - bar);
    }

    // 细线与临界阶跃测试图的列值：暗底 12/255，三条 1 px 竖线（220/255、48/255、14/255），x ≥ 1000 处抬升 0.032（= 2T）形成临界阶跃。
    private static float LineChartColumnValue(int x) => x switch
    {
        HighContrastLineX => 220f / 255f,
        MidContrastLineX  => 48f / 255f,
        WeakLineX         => 14f / 255f,
        >= CriticalStepX  => LineBackgroundValue + CriticalStepContrast,
        _                 => LineBackgroundValue,
    };

    // 内部区域（距边不小于 FullMargin）每个像素的 X 通道相对中心对齐理想斜坡的 RMSE。
    private static double ComputeInteriorRmse(ReadOnlySpan<Vector3> image)
    {
        double sumSquared = 0.0;
        long   count      = 0;
        for (int y = FullMargin; y < FullHeight - FullMargin; y++)
        {
            for (int x = FullMargin; x < FullWidth - FullMargin; x++)
            {
                double error = image[y * FullWidth + x].X - SyntheticTestBench.GetDarkBandedIdealValue(x, FullWidth, TransferFunction.Srgb);
                sumSquared += error * error;
                count++;
            }
        }

        return Math.Sqrt(sumSquared / count);
    }

    // 内部区域逐列对行求平均得到水平轮廓，返回相邻列之间的最大跃变。
    private static double ComputeInteriorProfileMaxJump(ReadOnlySpan<Vector3> image)
    {
        double[] profile = new double[FullWidth];
        int      rows    = FullHeight - 2 * FullMargin;
        for (int y = FullMargin; y < FullHeight - FullMargin; y++)
        {
            for (int x = 0; x < FullWidth; x++) profile[x] += image[y * FullWidth + x].X;
        }

        double maxJump = 0.0;
        for (int x = FullMargin; x < FullWidth - FullMargin - 1; x++) maxJump = Math.Max(maxJump, Math.Abs(profile[x + 1] - profile[x]) / rows);
        return maxJump;
    }

    // 独立重建某像素某一轮的 4 个采样位置（像素坐标）：参考哈希给出 uR 与 uTheta，参考几何（double）给出旋转正交偏移，原点为像素中心 (x + 0.5, y + 0.5)。
    private static (Vector2 Plus1, Vector2 Minus1, Vector2 Plus2, Vector2 Minus2) ReferenceSamplePositions(int x, int y, int iteration, uint seed)
    {
        uint  h0     = ReferenceIterationHash(x, y, iteration, seed);
        float uR     = (h0 & 0x00FFFFFFu) / 16777216f;
        float uTheta = (ReferencePcgHash(h0 ^ 0x9E3779B9u) & 0x00FFFFFFu) / 16777216f;

        double radius    = Math.Max(1.0, Math.Sqrt(uR) * DefaultRange * (iteration + 1));
        double theta     = uTheta * (Math.PI / 2.0);
        double cosLength = radius * Math.Cos(theta);
        double sinLength = radius * Math.Sin(theta);
        double px        = x + 0.5;
        double py        = y + 0.5;

        return (new Vector2((float)(px + cosLength), (float)(py + sinLength)),
                new Vector2((float)(px - cosLength), (float)(py - sinLength)),
                new Vector2((float)(px - sinLength), (float)(py + cosLength)),
                new Vector2((float)(px + sinLength), (float)(py - cosLength)));
    }

    // 用独立重建的采样位置驱动被测的双线性采样，再以 double 参考度量评估该像素的全部轮次，返回 (最小 M, 最大 M)。
    private static (double MinMetric, double MaxMetric) EvaluateLinePixelIterationsIndependently(ReadOnlySpan<Vector3> source, int x, int y, float threshold)
    {
        Vector3 center    = source[y * FullWidth + x];
        double  minMetric = double.PositiveInfinity;
        double  maxMetric = double.NegativeInfinity;
        for (int iteration = 0; iteration < DefaultIterations; iteration++)
        {
            (Vector2 plus1, Vector2 minus1, Vector2 plus2, Vector2 minus2) = ReferenceSamplePositions(x, y, iteration, 0u);
            Vector3 s0 = ColorPipelineMath.SampleBilinearClampToEdge(source, FullWidth, FullHeight, plus1.X, plus1.Y);
            Vector3 s1 = ColorPipelineMath.SampleBilinearClampToEdge(source, FullWidth, FullHeight, minus1.X, minus1.Y);
            Vector3 s2 = ColorPipelineMath.SampleBilinearClampToEdge(source, FullWidth, FullHeight, plus2.X, plus2.Y);
            Vector3 s3 = ColorPipelineMath.SampleBilinearClampToEdge(source, FullWidth, FullHeight, minus2.X, minus2.Y);

            (double metric, _) = ReferenceMetric(center, s0, s1, s2, s3, threshold);
            minMetric = Math.Min(minMetric, metric);
            maxMetric = Math.Max(maxMetric, metric);
        }

        return (minMetric, maxMetric);
    }

    // 连续执行若干轮 Deband 与参数解析并累加结果。不内联使预热与测量执行同一份已编译代码，
    // 任何首次执行的运行时开销都落在预热区间；每轮换一个种子，使各轮的采样位置互不相同。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float RunDebandRounds(
        ReadOnlySpan<Vector3> source, Span<Vector3> destination, int width, int height, int rounds,
        in VideoRenderOptions enabled, in VideoRenderOptions disabled)
    {
        float sum = 0f;
        for (int round = 0; round < rounds; round++)
        {
            DebandParameters parameters = ColorPipelineMath.ComputeDebandParameters(enabled);
            ColorPipelineMath.ApplyDeband(source, width, height, destination, parameters, (uint)round);
            sum += destination[round % destination.Length].X;
            sum += ColorPipelineMath.ComputeDebandParameters(disabled).Range;
            sum += ColorPipelineMath.ComputeDebandParameters(default).Threshold;
        }

        return sum;
    }

    // 中心附近的带噪样本：各通道在中心值上叠加 ±0.04 以内的均匀扰动。
    private static Vector3 NoisySample(Vector3 center, ref ulong state) => new(
        center.X + (NextUnitFloat(ref state) - 0.5f) * 0.08f,
        center.Y + (NextUnitFloat(ref state) - 0.5f) * 0.08f,
        center.Z + (NextUnitFloat(ref state) - 0.5f) * 0.08f);

    private static float Component(Vector3 value, int channel) => channel switch
    {
        0 => value.X,
        1 => value.Y,
        _ => value.Z,
    };

    // 把 value 的第 channel 个通道替换为 component，其余通道保持不变。
    private static Vector3 WithComponent(Vector3 value, int channel, float component) => channel switch
    {
        0 => new Vector3(component, value.Y, value.Z),
        1 => new Vector3(value.X, component, value.Z),
        _ => new Vector3(value.X, value.Y, component),
    };

    private static float MinComponent(Vector3 value) => MathF.Min(value.X, MathF.Min(value.Y, value.Z));

    private static float MaxComponent(Vector3 value) => MathF.Max(value.X, MathF.Max(value.Y, value.Z));

    private static bool IsFinite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    // 两个向量逐通道绝对差的最大值。
    private static float MaxComponentDifference(Vector3 left, Vector3 right) =>
        MathF.Max(MathF.Abs(left.X - right.X), MathF.Max(MathF.Abs(left.Y - right.Y), MathF.Abs(left.Z - right.Z)));

    // 逐通道按位比较，返回不一致的通道数；相邻 ulp 以及 +0 与 −0 都算不一致。
    private static int CountBitwiseChannelMismatches(Vector3 actual, Vector3 expected) =>
        (BitConverter.SingleToInt32Bits(actual.X) != BitConverter.SingleToInt32Bits(expected.X) ? 1 : 0) +
        (BitConverter.SingleToInt32Bits(actual.Y) != BitConverter.SingleToInt32Bits(expected.Y) ? 1 : 0) +
        (BitConverter.SingleToInt32Bits(actual.Z) != BitConverter.SingleToInt32Bits(expected.Z) ? 1 : 0);

    // 逐通道断言绝对差不超过 tolerance，R、G、B 各占一条断言，失败时能直接看出是哪一个通道。
    private static void AssertVector3Within(Vector3 actual, Vector3 expected, float tolerance, string because)
    {
        Assert.That(MathF.Abs(actual.X - expected.X), Is.LessThanOrEqualTo(tolerance), $"{because} R");
        Assert.That(MathF.Abs(actual.Y - expected.Y), Is.LessThanOrEqualTo(tolerance), $"{because} G");
        Assert.That(MathF.Abs(actual.Z - expected.Z), Is.LessThanOrEqualTo(tolerance), $"{because} B");
    }

    // 测试内固定种子的 64 位 LCG（Knuth MMIX 常数），只用于生成任意输入与对照图案，与被测代码无关。
    private static ulong NextLcg(ref ulong state) => state = unchecked(state * 6364136223846793005UL + 1442695040888963407UL);

    // LCG 的高 24 位映射到 [0, 1)，在 float 中无舍入误差。
    private static float NextUnitFloat(ref ulong state) => (NextLcg(ref state) >> 40) / 16777216f;
}
