using Banned.Video.Core.Utils;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 64×64 蓝噪声抖动查找表 <see cref="BlueNoiseLut" />：秩表双射性、偏移表与实际量化图案的径向功率谱、逐通道端点保真、确定性与环面平铺、位深参数以及零分配。</para>
///     <para>Verifies the 64x64 blue-noise dither lookup <see cref="BlueNoiseLut" />: rank-table bijectivity, radial power spectra of the offset table and the actually quantized patterns, per-channel endpoint fidelity, determinism and toroidal tiling, bit-depth handling, and zero allocation.</para>
/// </summary>
[TestFixture]
public sealed class BlueNoiseLutTests
{
    private const int Size       = 64;
    private const int TexelCount = Size * Size;

    // 径向功率谱判据：低频圆盘（0 < r ≤ 8）的平均功率除以高频环带（16 ≤ r ≤ 32）的平均功率。
    private const double OffsetTableRatioLimit       = 0.10;
    private const double QuantizedPatternRatioLimit  = 0.15;
    private const double StripeControlRatioFloor     = 1.0;
    private const double WhiteNoiseControlRatioFloor = 0.5;
    private const double BlockMeanErrorLimit         = 1e-3;
    private const double ColumnMeanRangeLimit        = 0.5;

    // 谱度量自检的 double 容差：Parseval 比值与已知谱峰功率比值都应在 1e-9 内等于理论值，谱峰之外的功率占比不超过 1e-12。
    private const double SpectrumRatioTolerance  = 1e-9;
    private const double SpectrumOffPeakPowerMax = 1e-12;

    /// <summary>
    ///     <para>验证秩表是 <c>0..4095</c> 的精确置换，居中偏移表逐位等于 <c>(rank + 0.5) / 4096 - 0.5</c>、均值接近 0 且全部落在开区间 <c>(-0.5, 0.5)</c> 内。</para>
    ///     <para>Verifies the rank table is an exact permutation of <c>0..4095</c> and that the centered offset table equals <c>(rank + 0.5) / 4096 - 0.5</c> bit for bit, has a near-zero mean, and lies entirely inside the open interval <c>(-0.5, 0.5)</c>.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_RankTableIsAPermutationAndCenteredOffsetsMatchRanks()
    {
        ReadOnlySpan<ushort> ranks   = BlueNoiseLut.Ranks64x64;
        ReadOnlySpan<float>  offsets = BlueNoiseLut.CenteredOffsets64x64;

        Assert.That(BlueNoiseLut.Size, Is.EqualTo(64));
        Assert.That(BlueNoiseLut.TexelCount, Is.EqualTo(4096));
        Assert.That(ranks.Length, Is.EqualTo(TexelCount));
        Assert.That(offsets.Length, Is.EqualTo(TexelCount));

        // 双射性：0..4095 的每个整数恰好出现一次。
        int[] occurrences = new int[TexelCount];
        int   outOfRange  = 0;
        foreach (ushort rank in ranks)
        {
            if (rank >= TexelCount)
            {
                outOfRange++;
                continue;
            }

            occurrences[rank]++;
        }

        int brokenRanks     = 0;
        int firstBrokenRank = -1;
        for (int rank = 0; rank < TexelCount; rank++)
        {
            if (occurrences[rank] == 1) continue;
            if (firstBrokenRank < 0) firstBrokenRank = rank;
            brokenRanks++;
        }

        Assert.That(outOfRange, Is.Zero, "rank values must stay within 0..4095");
        Assert.That(brokenRanks, Is.Zero,
                    $"ranks whose occurrence count differs from 1: {brokenRanks}, first at rank {firstBrokenRank} with count {(firstBrokenRank < 0 ? 0 : occurrences[firstBrokenRank])}");

        // 偏移表：逐位等于 (rank + 0.5) / 4096 - 0.5；均值以 double 累加。
        int    offsetMismatches    = 0;
        int    firstOffsetMismatch = -1;
        int    outsideOpenInterval = 0;
        double sum                 = 0.0;
        float  minimum             = float.PositiveInfinity;
        float  maximum             = float.NegativeInfinity;

        for (int index = 0; index < TexelCount; index++)
        {
            float offset = offsets[index];
            if (BitConverter.SingleToInt32Bits(offset) != BitConverter.SingleToInt32Bits((ranks[index] + 0.5f) / TexelCount - 0.5f))
            {
                if (firstOffsetMismatch < 0) firstOffsetMismatch = index;
                offsetMismatches++;
            }

            sum += offset;
            if (offset <= -0.5f || offset >= 0.5f) outsideOpenInterval++;
            minimum = MathF.Min(minimum, offset);
            maximum = MathF.Max(maximum, offset);
        }

        double mean = sum / TexelCount;

        Assert.That(offsetMismatches, Is.Zero,
                    $"offset table entries differing from (rank + 0.5) / 4096 - 0.5: {offsetMismatches}, first at index {firstOffsetMismatch}");
        Assert.That(Math.Abs(mean), Is.LessThan(1e-6), $"offset table mean = {mean:R}");
        Assert.That(outsideOpenInterval, Is.Zero, $"offsets outside (-0.5, 0.5): {outsideOpenInterval}, observed range [{minimum:R}, {maximum:R}]");
    }

    /// <summary>
    ///     <para>验证测试自写的周期 64×64 二维 DFT 与径向功率谱度量：满足 Parseval 定理，已知单频图案 <c>cos(2π·k·x/64)</c> 的谱峰落在预期频点且幅度为 <c>(N/2)²</c>，并且落在低频圆盘与高频环带内的谱峰被度量正确区分。</para>
    ///     <para>Verifies the test's own periodic 64x64 2D DFT and radial power measure: Parseval's theorem holds, a known single-tone pattern <c>cos(2π·k·x/64)</c> peaks at the expected bins with amplitude <c>(N/2)²</c>, and a peak inside the low-frequency disc is told apart from one inside the high-frequency annulus.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_RadialSpectrumMeasureMatchesParsevalAndKnownTonePositions()
    {
        double expectedPeakPower = (TexelCount / 2.0) * (TexelCount / 2.0);

        foreach (int tone in new[] { 5, 20 })
        {
            double[] pattern = new double[TexelCount];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                    pattern[y * Size + x] = Math.Cos(2.0 * Math.PI * tone * x / Size);

            double[] power         = ComputePowerSpectrum64(pattern);
            double   totalPower    = 0.0;
            double   peakPower     = 0.0;
            double   offPeakPower  = 0.0;
            double   timeDomainSum = 0.0;
            for (int index = 0; index < TexelCount; index++) timeDomainSum += pattern[index] * pattern[index];

            for (int ky = 0; ky < Size; ky++)
            {
                for (int kx = 0; kx < Size; kx++)
                {
                    double binPower = power[ky * Size + kx];
                    totalPower += binPower;
                    if (ky == 0 && (kx == tone || kx == Size - tone)) peakPower += binPower;
                    else offPeakPower = Math.Max(offPeakPower, binPower);
                }
            }

            // Parseval：未归一化 DFT 满足 Σ|X|² = N · Σ|f|²。
            double parsevalPower = TexelCount * timeDomainSum;
            Assert.That(totalPower / parsevalPower, Is.EqualTo(1.0).Within(SpectrumRatioTolerance), $"tone {tone}: Parseval ratio");

            // 单频实正弦只在一对共轭频点上有能量，各占 N²/4。
            Assert.That(peakPower / expectedPeakPower, Is.EqualTo(2.0).Within(SpectrumRatioTolerance), $"tone {tone}: power at (kx = {tone}, 0) and (kx = {Size - tone}, 0)");
            Assert.That(offPeakPower / expectedPeakPower, Is.LessThan(SpectrumOffPeakPowerMax), $"tone {tone}: largest power outside the two peak bins");

            // 谱峰半径等于 tone：tone 5 落在低频圆盘内（比值远大于 1），tone 20 落在高频环带内（比值远小于 1）。
            double ratio = ComputeLowToHighRadialPowerRatio(pattern, removeDc: false);
            if (tone <= 8)
                Assert.That(ratio, Is.GreaterThan(1e6), $"tone {tone}: low/high radial power ratio = {ratio:G6}");
            else
                Assert.That(ratio, Is.LessThan(1e-6), $"tone {tone}: low/high radial power ratio = {ratio:G6}");
        }
    }

    /// <summary>
    ///     <para>验证居中偏移表的周期 64×64 二维 DFT 径向功率谱具有蓝噪声性质：低频圆盘的平均功率小于高频环带平均功率的 10%。</para>
    ///     <para>Verifies the periodic 64x64 2D DFT radial power spectrum of the centered offset table is blue noise: the mean power of the low-frequency disc is below 10% of the high-frequency annulus.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_OffsetTableSuppressesLowFrequencyPower()
    {
        ReadOnlySpan<float> offsets = BlueNoiseLut.CenteredOffsets64x64;
        double[]            pattern = new double[TexelCount];
        for (int index = 0; index < TexelCount; index++) pattern[index] = offsets[index];

        double ratio = ComputeLowToHighRadialPowerRatio(pattern, removeDc: false);
        TestContext.Out.WriteLine($"BlueNoiseLut offset table low/high radial power ratio = {ratio:G6}");

        Assert.That(ratio, Is.LessThan(OffsetTableRatioLimit), $"offset table low/high radial power ratio = {ratio:G6}");
    }

    /// <summary>
    ///     <para>验证实际量化输出的蓝噪声频谱：对 <c>c = (10 + f) / 255</c> 逐纹素施加有序抖动并就近量化到 8-bit 后，去直流的 64×64 量化图案的低频圆盘平均功率小于高频环带平均功率的 15%。</para>
    ///     <para>Verifies the spectrum of the actually quantized output: after applying the ordered dither to <c>c = (10 + f) / 255</c> texel by texel and rounding to 8-bit, the DC-free 64x64 quantized pattern has a low-frequency disc mean power below 15% of the high-frequency annulus.</para>
    /// </summary>
    /// <param name="fraction">
    ///     <para>目标码值的小数部分 f。</para>
    ///     <para>Fractional part f of the target code value.</para>
    /// </param>
    [TestCase(0.125f)]
    [TestCase(0.25f)]
    [TestCase(0.5f)]
    [TestCase(0.75f)]
    public void BlueNoiseLut_QuantizedPatternsSuppressLowFrequencyPower(float fraction)
    {
        double[] pattern = QuantizeDitheredGray(fraction);
        double   ratio   = ComputeLowToHighRadialPowerRatio(pattern, removeDc: true);
        TestContext.Out.WriteLine($"BlueNoiseLut quantized pattern f = {fraction}: low/high radial power ratio = {ratio:G6}");

        Assert.That(ratio, Is.LessThan(QuantizedPatternRatioLimit), $"f = {fraction}: quantized pattern low/high radial power ratio = {ratio:G6}");
    }

    /// <summary>
    ///     <para>验证径向功率谱度量本身有效：同一度量对低频主导的斜条纹图案给出大于 1 的低/高频功率比，对固定种子随机置换得到的白噪声掩膜给出大于 0.5 的比值，因此蓝噪声图案的低比值确实来自其频谱性质。</para>
    ///     <para>Verifies the radial power measure itself is effective: the same measure yields a low/high power ratio above 1 for a low-frequency diagonal stripe pattern and above 0.5 for a white-noise mask built from a fixed-seed random permutation, so the low ratios of the blue-noise patterns do come from their spectral property.</para>
    /// </summary>
    /// <param name="fraction">
    ///     <para>对照图案中高电平像素的占比 f。</para>
    ///     <para>Fraction f of high-level pixels in the control patterns.</para>
    /// </param>
    [TestCase(0.125f)]
    [TestCase(0.25f)]
    [TestCase(0.5f)]
    [TestCase(0.75f)]
    public void BlueNoiseLut_RadialSpectrumMeasureFlagsStripeAndWhiteNoiseControls(float fraction)
    {
        int onCount = (int)(TexelCount * fraction);

        // 低频主导图案：沿对角方向、周期 64 的斜条纹，高电平占比为 f。
        double[] stripes = new double[TexelCount];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                stripes[y * Size + x] = (x + y) % Size < Size * fraction ? 1.0 : 0.0;

        double stripeRatio = ComputeLowToHighRadialPowerRatio(stripes, removeDc: true);
        TestContext.Out.WriteLine($"BlueNoiseLut stripe control f = {fraction}: low/high radial power ratio = {stripeRatio:G6}");

        // 白噪声对照：固定种子 LCG 生成的随机置换，秩小于 4096·f 的纹素为高电平。
        double[] whiteNoise       = CreateRandomPermutationMask(fraction);
        double   whiteNoiseRatio  = ComputeLowToHighRadialPowerRatio(whiteNoise, removeDc: true);
        TestContext.Out.WriteLine($"BlueNoiseLut white-noise control f = {fraction}: low/high radial power ratio = {whiteNoiseRatio:G6}");

        Assert.That(stripes.Count(value => value > 0.5), Is.EqualTo(onCount), $"stripe control f = {fraction}: high-level pixel count");
        Assert.That(whiteNoise.Count(value => value > 0.5), Is.EqualTo(onCount), $"white-noise control f = {fraction}: high-level pixel count");
        Assert.That(stripeRatio, Is.GreaterThan(StripeControlRatioFloor), $"stripe control f = {fraction}: low/high radial power ratio = {stripeRatio:G6}");
        Assert.That(whiteNoiseRatio, Is.GreaterThan(WhiteNoiseControlRatioFloor), $"white-noise control f = {fraction}: low/high radial power ratio = {whiteNoiseRatio:G6}");
    }

    /// <summary>
    ///     <para>验证整块有界均值误差与单列有限采样方差：对 <c>(10 + f) / 255</c> 的量化输出，高电平纹素数恰为 <c>4096·f</c>，整块均值与 <c>10 + f</c> 之差小于 <c>1e-3</c>，每列的高电平像素数在 <c>[1, 63]</c> 内，64 列均值全部落在 <c>(10 + f - 0.5, 10 + f + 0.5)</c> 内且极差小于 0.5。</para>
    ///     <para>Verifies the bounded block mean error and the finite-sampling variance per column: for the quantized output of <c>(10 + f) / 255</c>, exactly <c>4096·f</c> texels are high, the block mean differs from <c>10 + f</c> by less than <c>1e-3</c>, every column holds 1 to 63 high pixels, all 64 column means lie within <c>(10 + f - 0.5, 10 + f + 0.5)</c>, and their range is below 0.5.</para>
    /// </summary>
    /// <param name="fraction">
    ///     <para>目标码值的小数部分 f。</para>
    ///     <para>Fractional part f of the target code value.</para>
    /// </param>
    [TestCase(0.125f)]
    [TestCase(0.25f)]
    [TestCase(0.5f)]
    [TestCase(0.75f)]
    public void BlueNoiseLut_QuantizedBlocksKeepBoundedMeanErrorAndColumnVariance(float fraction)
    {
        double[] pattern = QuantizeDitheredGray(fraction);
        double   target  = 10.0 + fraction;

        double   sum             = 0.0;
        int      highCount       = 0;
        int[]    highPerColumn   = new int[Size];
        double[] columnSums      = new double[Size];
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                double value = pattern[y * Size + x];
                sum += value;
                columnSums[x] += value;
                if (value > 10.0)
                {
                    highCount++;
                    highPerColumn[x]++;
                }
            }
        }

        double mean       = sum / TexelCount;
        int    minHigh    = highPerColumn.Min();
        int    maxHigh    = highPerColumn.Max();
        double minColumn  = columnSums.Min() / Size;
        double maxColumn  = columnSums.Max() / Size;
        TestContext.Out.WriteLine($"BlueNoiseLut block f = {fraction}: high count = {highCount}, mean error = {mean - target:G6}, high per column = [{minHigh}, {maxHigh}], column mean range = [{minColumn:G6}, {maxColumn:G6}] (spread {maxColumn - minColumn:G6})");

        // 秩表是置换时，恰有 4096·f 个纹素的偏移不小于 0.5 - f，量化后为高电平。
        Assert.That(highCount, Is.EqualTo((int)(TexelCount * fraction)), $"f = {fraction}: high-level texel count");
        Assert.That(Math.Abs(mean - target), Is.LessThan(BlockMeanErrorLimit), $"f = {fraction}: block mean = {mean:G6}, target = {target:G6}");
        Assert.That(minHigh, Is.GreaterThanOrEqualTo(1), $"f = {fraction}: fewest high pixels in a column = {minHigh}");
        Assert.That(maxHigh, Is.LessThanOrEqualTo(63), $"f = {fraction}: most high pixels in a column = {maxHigh}");
        Assert.That(minColumn, Is.GreaterThan(target - ColumnMeanRangeLimit), $"f = {fraction}: smallest column mean = {minColumn:G6}");
        Assert.That(maxColumn, Is.LessThan(target + ColumnMeanRangeLimit), $"f = {fraction}: largest column mean = {maxColumn:G6}");
        Assert.That(maxColumn - minColumn, Is.LessThan(ColumnMeanRangeLimit), $"f = {fraction}: column mean spread = {maxColumn - minColumn:G6}");
    }

    /// <summary>
    ///     <para>验证 Void-and-Cluster 构造的确定性：两次生成的秩表逐元素相同并等于 <see cref="BlueNoiseLut.Ranks64x64" />，目标跨度长度不是 4096 时抛出 <see cref="ArgumentException" />。</para>
    ///     <para>Verifies the Void-and-Cluster construction is deterministic: two generated rank tables are element-wise identical and equal to <see cref="BlueNoiseLut.Ranks64x64" />, and a destination whose length is not 4096 throws <see cref="ArgumentException" />.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_VoidAndClusterGenerationIsDeterministicAndRequiresExactLength()
    {
        ushort[] first  = new ushort[TexelCount];
        ushort[] second = new ushort[TexelCount];

        BlueNoiseLut.GenerateVoidAndCluster64x64(first);
        BlueNoiseLut.GenerateVoidAndCluster64x64(second);

        Assert.That(first, Is.EqualTo(second), "two generations must be element-wise identical");

        ReadOnlySpan<ushort> ranks = BlueNoiseLut.Ranks64x64;
        int                  mismatchesWithCache = 0;
        for (int index = 0; index < TexelCount; index++)
        {
            if (first[index] != ranks[index]) mismatchesWithCache++;
        }

        Assert.That(mismatchesWithCache, Is.Zero, $"generated ranks differing from Ranks64x64: {mismatchesWithCache}");

        Assert.That(() => BlueNoiseLut.GenerateVoidAndCluster64x64(new ushort[0]), Throws.TypeOf<ArgumentException>(), "empty destination");
        Assert.That(() => BlueNoiseLut.GenerateVoidAndCluster64x64(new ushort[TexelCount - 1]), Throws.TypeOf<ArgumentException>(), "destination of 4095 elements");
        Assert.That(() => BlueNoiseLut.GenerateVoidAndCluster64x64(new ushort[TexelCount + 1]), Throws.TypeOf<ArgumentException>(), "destination of 4097 elements");
    }

    /// <summary>
    ///     <para>验证 <see cref="BlueNoiseLut.GetDitherOffset(int, int)" /> 的环面平铺：对负坐标、64 的倍数附近以及极大坐标，结果逐位等于偏移表按 <c>((y &amp; 63) * 64 + (x &amp; 63))</c> 取出的元素。</para>
    ///     <para>Verifies the toroidal tiling of <see cref="BlueNoiseLut.GetDitherOffset(int, int)" />: for negative, near-multiple-of-64, and very large coordinates the result equals bit for bit the offset table element at <c>((y &amp; 63) * 64 + (x &amp; 63))</c>.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_DitherOffsetWrapsNegativeAndLargeCoordinates()
    {
        int[] coordinates = [-1, -63, -64, -65, -128, 0, 1, 63, 64, 65, 127, 128, 1000, int.MaxValue];

        ReadOnlySpan<float> offsets = BlueNoiseLut.CenteredOffsets64x64;
        int                 mismatches = 0;
        (int X, int Y)      firstMismatch = (0, 0);
        foreach (int x in coordinates)
        {
            foreach (int y in coordinates)
            {
                float actual   = BlueNoiseLut.GetDitherOffset(x, y);
                float expected = offsets[(y & 63) * Size + (x & 63)];
                if (BitConverter.SingleToInt32Bits(actual) == BitConverter.SingleToInt32Bits(expected)) continue;
                if (mismatches == 0) firstMismatch = (x, y);
                mismatches++;
            }
        }

        Assert.That(mismatches, Is.Zero, $"GetDitherOffset entries differing from the tiled table lookup: {mismatches}, first at ({firstMismatch.X}, {firstMismatch.Y})");
    }

    /// <summary>
    ///     <para>验证逐通道 <c>0.0</c> / <c>1.0</c> 端点显式保真：钳制后等于端点的通道在全部 4096 个位置按位输出精确的 <c>0f</c> 或 <c>1f</c>，中间值通道按位等于手算的 <c>clamp(c + offset / 255, 0, 1)</c>（偏移先后由秩表独立推导与 <see cref="BlueNoiseLut.GetDitherOffset(int, int)" /> 查询给出）且在整表上既有低于也有高于输入的取值。</para>
    ///     <para>Verifies the explicit per-channel <c>0.0</c> / <c>1.0</c> endpoint fidelity: a channel equal to an endpoint after clamping emits exactly <c>0f</c> or <c>1f</c> bit for bit at all 4096 positions, while a mid-range channel equals bit for bit the hand-computed <c>clamp(c + offset / 255, 0, 1)</c> (with the offset given first by an independent derivation from the rank table and then by the <see cref="BlueNoiseLut.GetDitherOffset(int, int)" /> lookup) and takes values both below and above its input across the table.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_OrderedDitherKeepsExactZeroAndOneEndpointsPerChannel()
    {
        // 通道类别：0 = 钳制后为 0，1 = 钳制后为 1，2 = 中间值。
        (Vector3 Input, int[] ChannelKinds)[] cases =
        [
            (new Vector3(0f, 0f, 0f), [0, 0, 0]),
            (new Vector3(1f, 1f, 1f), [1, 1, 1]),
            (new Vector3(0f, 0.502f, 1f), [0, 2, 1]),
            (new Vector3(-0.3f, 0.5f, 1.7f), [0, 2, 1]),
        ];

        ReadOnlySpan<ushort> ranks = BlueNoiseLut.Ranks64x64;

        foreach ((Vector3 input, int[] channelKinds) in cases)
        {
            int    endpointMismatches   = 0;
            int    middleMismatches     = 0;
            (int X, int Y) firstEndpointMismatch = (-1, -1);
            (int X, int Y) firstMiddleMismatch   = (-1, -1);
            float  middleMinimum = float.PositiveInfinity;
            float  middleMaximum = float.NegativeInfinity;

            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    Vector3 actual = BlueNoiseLut.ApplyOrderedDither(input, x, y);
                    for (int channel = 0; channel < 3; channel++)
                    {
                        float value    = Channel(actual, channel);
                        float expected = ReferenceDitherChannel(Channel(input, channel), OffsetFromRank(ranks[y * Size + x]), 8);

                        if (BitConverter.SingleToInt32Bits(value) == BitConverter.SingleToInt32Bits(expected)) continue;
                        if (channelKinds[channel] == 2)
                        {
                            if (firstMiddleMismatch.X < 0) firstMiddleMismatch = (x, y);
                            middleMismatches++;
                        }
                        else
                        {
                            if (firstEndpointMismatch.X < 0) firstEndpointMismatch = (x, y);
                            endpointMismatches++;
                        }
                    }

                    if (channelKinds[1] != 2) continue;
                    middleMinimum = MathF.Min(middleMinimum, actual.Y);
                    middleMaximum = MathF.Max(middleMaximum, actual.Y);
                }
            }

            Assert.That(endpointMismatches, Is.Zero, $"{input}: endpoint channel outputs differing from exact 0f/1f: {endpointMismatches}, first at ({firstEndpointMismatch.X}, {firstEndpointMismatch.Y})");
            Assert.That(middleMismatches, Is.Zero, $"{input}: mid-range channel outputs differing from the hand formula: {middleMismatches}, first at ({firstMiddleMismatch.X}, {firstMiddleMismatch.Y})");

            // 只有中间值通道需要检查它在整表上确实被抖动到输入值的两侧。
            if (channelKinds[1] != 2) continue;
            Assert.That(middleMinimum, Is.LessThan(input.Y), $"{input}: smallest mid-range channel output = {middleMinimum:R}");
            Assert.That(middleMaximum, Is.GreaterThan(input.Y), $"{input}: largest mid-range channel output = {middleMaximum:R}");
        }

        // 端点保真的字面契约：(0, 0.502, 1) 的中间值通道在每个位置逐位等于 clamp(0.502 + GetDitherOffset(x, y) / 255, 0, 1)，
        // 两个端点通道仍为精确的 0f 与 1f。
        Vector3 mixed             = new(0f, 0.502f, 1f);
        int     formulaMismatches = 0;
        (int X, int Y) firstFormulaMismatch = (-1, -1);
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                Vector3 actual   = BlueNoiseLut.ApplyOrderedDither(mixed, x, y);
                float   expected = ReferenceDitherChannel(0.502f, BlueNoiseLut.GetDitherOffset(x, y), 8);
                if (BitConverter.SingleToInt32Bits(actual.Y) == BitConverter.SingleToInt32Bits(expected) &&
                    BitConverter.SingleToInt32Bits(actual.X) == 0 && BitConverter.SingleToInt32Bits(actual.Z) == BitConverter.SingleToInt32Bits(1f)) continue;
                if (formulaMismatches == 0) firstFormulaMismatch = (x, y);
                formulaMismatches++;
            }
        }

        Assert.That(formulaMismatches, Is.Zero,
                    $"positions where (0, 0.502, 1) differs from (0f, clamp(0.502 + GetDitherOffset / 255, 0, 1), 1f): {formulaMismatches}, first at ({firstFormulaMismatch.X}, {firstFormulaMismatch.Y})");
    }

    /// <summary>
    ///     <para>验证中性灰零色偏：对若干 <c>c ∈ (0, 1)</c> 与全部 4096 个位置，抖动输出的 R、G、B 三通道按位相等。</para>
    ///     <para>Verifies neutral gray keeps zero color cast: for several <c>c ∈ (0, 1)</c> and all 4096 positions, the R, G, and B channels of the dithered output are bit-identical.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_OrderedDitherKeepsNeutralGrayAchromatic()
    {
        float[] levels = [0.001f, 0.125f, 0.3f, 0.5f, 0.74902f, 0.9f, 0.999f];

        int            mismatches = 0;
        (float Level, int X, int Y) firstMismatch = (0f, -1, -1);
        foreach (float level in levels)
        {
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    Vector3 actual = BlueNoiseLut.ApplyOrderedDither(new Vector3(level), x, y);
                    int     bitsX  = BitConverter.SingleToInt32Bits(actual.X);
                    if (bitsX == BitConverter.SingleToInt32Bits(actual.Y) && bitsX == BitConverter.SingleToInt32Bits(actual.Z)) continue;
                    if (mismatches == 0) firstMismatch = (level, x, y);
                    mismatches++;
                }
            }
        }

        Assert.That(mismatches, Is.Zero, $"neutral gray outputs whose channels differ: {mismatches}, first at level {firstMismatch.Level:R} ({firstMismatch.X}, {firstMismatch.Y})");
    }

    /// <summary>
    ///     <para>验证整数码值恒等：对全部 <c>k ∈ [0, 255]</c> 与全部 4096 个位置，就近舍入后的抖动输出码值等于 <c>k</c>，这是真窗口自检在抖动开启下仍成立的前提。</para>
    ///     <para>Verifies the identity on integer code values: for every <c>k ∈ [0, 255]</c> and all 4096 positions, the round-to-nearest code of the dithered output equals <c>k</c>, the prerequisite for the real-window self-test to keep holding with dithering enabled.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_OrderedDitherIsIdentityOnIntegerCodeValues()
    {
        int    mismatches = 0;
        (int Code, int X, int Y) firstMismatch = (-1, -1, -1);
        for (int code = 0; code <= 255; code++)
        {
            Vector3 input = new(code / 255f);
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    int rounded = (int)MathF.Round(BlueNoiseLut.ApplyOrderedDither(input, x, y).X * 255f);
                    if (rounded == code) continue;
                    if (mismatches == 0) firstMismatch = (code, x, y);
                    mismatches++;
                }
            }
        }

        Assert.That(mismatches, Is.Zero, $"integer code values changed by dithering: {mismatches}, first at code {firstMismatch.Code} ({firstMismatch.X}, {firstMismatch.Y})");
    }

    /// <summary>
    ///     <para>验证 <see cref="BlueNoiseLut.ApplyOrderedDither(Vector3, int, int, int)" /> 拒绝 <c>[1, 16]</c> 之外的位深，并抛出 <see cref="ArgumentOutOfRangeException" /> 且 <c>ParamName</c> 为 <c>outputBitDepth</c>。</para>
    ///     <para>Verifies <see cref="BlueNoiseLut.ApplyOrderedDither(Vector3, int, int, int)" /> rejects a bit depth outside <c>[1, 16]</c> with an <see cref="ArgumentOutOfRangeException" /> whose <c>ParamName</c> is <c>outputBitDepth</c>.</para>
    /// </summary>
    /// <param name="outputBitDepth">
    ///     <para>越界的位深。</para>
    ///     <para>The out-of-range bit depth.</para>
    /// </param>
    [TestCase(-1)]
    [TestCase(0)]
    [TestCase(17)]
    public void BlueNoiseLut_OrderedDitherRejectsBitDepthOutsideOneToSixteen(int outputBitDepth)
    {
        Assert.That(() => BlueNoiseLut.ApplyOrderedDither(new Vector3(0.5f), 3, 5, outputBitDepth),
                    Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo("outputBitDepth"),
                    $"outputBitDepth = {outputBitDepth}");
    }

    /// <summary>
    ///     <para>验证位深参数与公式一致：对位深 <c>1</c>、<c>4</c>、<c>8</c>、<c>10</c>、<c>16</c>，在一组确定性伪随机输入（含越界值）与位置上，输出逐位等于测试内手算的 <c>offset / (2^位深 - 1)</c> 公式。</para>
    ///     <para>Verifies the bit-depth parameter follows the formula: for bit depths <c>1</c>, <c>4</c>, <c>8</c>, <c>10</c>, and <c>16</c>, the output equals bit for bit the hand-computed <c>offset / (2^bits - 1)</c> formula on a deterministic pseudo-random set of inputs (including out-of-range values) and positions.</para>
    /// </summary>
    /// <param name="outputBitDepth">
    ///     <para>待测位深。</para>
    ///     <para>Bit depth under test.</para>
    /// </param>
    [TestCase(1)]
    [TestCase(4)]
    [TestCase(8)]
    [TestCase(10)]
    [TestCase(16)]
    public void BlueNoiseLut_OrderedDitherMatchesFormulaAcrossBitDepths(int outputBitDepth)
    {
        const int sampleCount = 2000;

        ReadOnlySpan<ushort> ranks = BlueNoiseLut.Ranks64x64;
        ulong                state = 0x0DDBA11CAFEF00DUL;
        int                  mismatches = 0;
        (int X, int Y)       firstMismatch = (0, 0);
        for (int sample = 0; sample < sampleCount; sample++)
        {
            // 输入分量覆盖 [-0.5, 1.5)：同时包含钳制到 0、钳制到 1 与落在 (0, 1) 内的中间值。
            Vector3 input = new(PseudoRandomComponent(ref state), PseudoRandomComponent(ref state), PseudoRandomComponent(ref state));
            int     x     = (int)((NextLcg(ref state) >> 33) % 4001UL) - 2000;
            int     y     = (int)((NextLcg(ref state) >> 33) % 4001UL) - 2000;

            Vector3 actual = BlueNoiseLut.ApplyOrderedDither(input, x, y, outputBitDepth);
            float   offset = OffsetFromRank(ranks[(y & 63) * Size + (x & 63)]);
            for (int channel = 0; channel < 3; channel++)
            {
                float expected = ReferenceDitherChannel(Channel(input, channel), offset, outputBitDepth);
                if (BitConverter.SingleToInt32Bits(Channel(actual, channel)) == BitConverter.SingleToInt32Bits(expected)) continue;
                if (mismatches == 0) firstMismatch = (x, y);
                mismatches++;
            }
        }

        Assert.That(mismatches, Is.Zero, $"bit depth {outputBitDepth}: channel outputs differing from the hand formula: {mismatches}, first at ({firstMismatch.X}, {firstMismatch.Y})");
    }

    /// <summary>
    ///     <para>验证预热后连续访问 <see cref="BlueNoiseLut.Ranks64x64" />、<see cref="BlueNoiseLut.CenteredOffsets64x64" />、<see cref="BlueNoiseLut.GetDitherOffset(int, int)" /> 与 <see cref="BlueNoiseLut.ApplyOrderedDither(Vector3, int, int, int)" /> 各 1000 次的托管堆分配为 0 字节。</para>
    ///     <para>Verifies 1000 consecutive post-warm-up accesses to <see cref="BlueNoiseLut.Ranks64x64" />, <see cref="BlueNoiseLut.CenteredOffsets64x64" />, <see cref="BlueNoiseLut.GetDitherOffset(int, int)" />, and <see cref="BlueNoiseLut.ApplyOrderedDither(Vector3, int, int, int)" /> allocate zero managed bytes.</para>
    /// </summary>
    [Test]
    public void BlueNoiseLut_LookupsAndOrderedDitherDoNotAllocateAfterWarmup()
    {
        const int warmupRounds  = 20;
        const int measureRounds = 1000;

        // 类型初始化（秩表生成）等一次性开销全部落在预热区间；预热结果必须被读取，否则预热循环会被消除。
        float warmup = 0f;
        for (int round = 0; round < warmupRounds; round++) warmup += SumBlueNoiseLookups(measureRounds);
        Assert.That(warmup, Is.GreaterThan(0f), "warm-up must actually run");

        long  before    = GC.GetAllocatedBytesForCurrentThread();
        float checksum  = SumBlueNoiseLookups(measureRounds);
        long  allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(checksum, Is.GreaterThan(0f), "measured lookups must actually run");
        Assert.That(allocated, Is.Zero, $"blue-noise lookups and ordered dither allocated {allocated} bytes on the managed heap");
    }

    // 测试自写的周期 64×64 二维 DFT（可分离两趟 1D DFT，未归一化）：返回功率谱 power[ky * 64 + kx] = |X(kx, ky)|²。
    private static double[] ComputePowerSpectrum64(ReadOnlySpan<double> pattern)
    {
        double[] cosTable = new double[TexelCount];
        double[] sinTable = new double[TexelCount];
        for (int k = 0; k < Size; k++)
        {
            for (int n = 0; n < Size; n++)
            {
                double           angle = 2.0 * Math.PI * k * n / Size;
                cosTable[k * Size + n] = Math.Cos(angle);
                sinTable[k * Size + n] = Math.Sin(angle);
            }
        }

        // 第一趟：沿 x 对每一行做 1D DFT。
        double[] rowReal = new double[TexelCount];
        double[] rowImag = new double[TexelCount];
        for (int y = 0; y < Size; y++)
        {
            for (int kx = 0; kx < Size; kx++)
            {
                double real = 0.0;
                double imag = 0.0;
                for (int x = 0; x < Size; x++)
                {
                    double value = pattern[y * Size + x];
                    real += value * cosTable[kx * Size + x];
                    imag -= value * sinTable[kx * Size + x];
                }

                rowReal[y * Size + kx] = real;
                rowImag[y * Size + kx] = imag;
            }
        }

        // 第二趟：沿 ky 对每一列做 1D DFT，并直接得到功率。
        double[] power = new double[TexelCount];
        for (int kx = 0; kx < Size; kx++)
        {
            for (int ky = 0; ky < Size; ky++)
            {
                double real = 0.0;
                double imag = 0.0;
                for (int y = 0; y < Size; y++)
                {
                    double cos  = cosTable[ky * Size + y];
                    double sin  = sinTable[ky * Size + y];
                    real += rowReal[y * Size + kx] * cos + rowImag[y * Size + kx] * sin;
                    imag += rowImag[y * Size + kx] * cos - rowReal[y * Size + kx] * sin;
                }

                power[ky * Size + kx] = real * real + imag * imag;
            }
        }

        return power;
    }

    // 径向功率谱比值：低频圆盘（0 < sqrt(kx² + ky²) ≤ 8）的平均功率除以高频环带（16 ≤ sqrt(kx² + ky²) ≤ 32）的平均功率，
    // kx、ky 取未平移的 DFT 频点序号 0..63。蓝噪声远小于 1，白噪声约为 1，低频主导图案远大于 1。
    private static double ComputeLowToHighRadialPowerRatio(ReadOnlySpan<double> pattern, bool removeDc)
    {
        double[] centered = pattern.ToArray();
        if (removeDc)
        {
            double mean = 0.0;
            foreach (double value in centered) mean += value;
            mean /= TexelCount;
            for (int index = 0; index < TexelCount; index++) centered[index] -= mean;
        }

        double[] power    = ComputePowerSpectrum64(centered);
        double   lowSum   = 0.0;
        double   highSum  = 0.0;
        int     lowCount  = 0;
        int     highCount = 0;
        for (int ky = 0; ky < Size; ky++)
        {
            for (int kx = 0; kx < Size; kx++)
            {
                double radius = Math.Sqrt(kx * kx + ky * ky);
                if (radius > 0.0 && radius <= 8.0)
                {
                    lowSum += power[ky * Size + kx];
                    lowCount++;
                }
                else if (radius >= 16.0 && radius <= 32.0)
                {
                    highSum += power[ky * Size + kx];
                    highCount++;
                }
            }
        }

        return (lowSum / lowCount) / (highSum / highCount);
    }

    // 对 c = (10 + f) / 255 的中性灰逐纹素调用被测的有序抖动并就近量化到 8-bit，得到实际的 64×64 量化图案（行主序）。
    private static double[] QuantizeDitheredGray(float fraction)
    {
        float    value   = (10f + fraction) / 255f;
        Vector3  gray    = new(value);
        double[] pattern = new double[TexelCount];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                pattern[y * Size + x] = MathF.Round(BlueNoiseLut.ApplyOrderedDither(gray, x, y).X * 255f);

        return pattern;
    }

    // 对照图案：以测试内固定种子的 LCG 做 Fisher–Yates 洗牌得到 0..4095 的随机置换，秩小于 4096·f 的纹素为高电平。
    // 洗牌只取 LCG 输出的高 31 位：模 2^64 的 LCG 低位周期很短，用低位取模会让"随机置换"带有结构而不再是白噪声。
    private static double[] CreateRandomPermutationMask(float fraction)
    {
        ushort[] permutation = new ushort[TexelCount];
        for (int index = 0; index < TexelCount; index++) permutation[index] = (ushort)index;

        ulong state = 0x8F3C1D5E7A29B4C6UL;
        for (int index = TexelCount - 1; index > 0; index--)
        {
            int swapIndex = (int)((NextLcg(ref state) >> 33) % (ulong)(index + 1));
            (permutation[index], permutation[swapIndex]) = (permutation[swapIndex], permutation[index]);
        }

        int      onCount = (int)(TexelCount * fraction);
        double[] mask    = new double[TexelCount];
        for (int index = 0; index < TexelCount; index++) mask[index] = permutation[index] < onCount ? 1.0 : 0.0;
        return mask;
    }

    // 独立参考：由秩表按 (rank + 0.5) / 4096 - 0.5 计算居中偏移，不经过被测的偏移表与查询方法。
    private static float OffsetFromRank(ushort rank) => (rank + 0.5f) / TexelCount - 0.5f;

    // 独立参考：单通道抖动公式。钳制后等于 0 或 1 的通道直接返回精确端点，其余值叠加 offset / Q 后钳制回 [0, 1]。
    private static float ReferenceDitherChannel(float value, float offset, int bitDepth)
    {
        float clamped = Math.Clamp(value, 0f, 1f);
        if (clamped <= 0f) return 0f;
        if (clamped >= 1f) return 1f;

        return Math.Clamp(clamped + offset / ((1 << bitDepth) - 1), 0f, 1f);
    }

    // 伪随机分量：由 LCG 高 16 位映射到 [-0.5, 1.5)，约四分之一钳制为 0、二分之一为中间值、四分之一钳制为 1。
    private static float PseudoRandomComponent(ref ulong state) => (NextLcg(ref state) >> 48) / 32768f - 0.5f;

    // 测试内固定种子的 64 位 LCG（Knuth MMIX 常数），只用于生成对照图案与伪随机输入，与被测代码无关。
    private static ulong NextLcg(ref ulong state) => state = unchecked(state * 6364136223846793005UL + 1442695040888963407UL);

    private static float Channel(Vector3 value, int channel) => channel switch
    {
        0 => value.X,
        1 => value.Y,
        _ => value.Z,
    };

    // 连续执行若干轮蓝噪声查询并累加结果。不内联使预热与测量执行同一份已编译代码，任何首次执行的运行时开销都落在预热区间。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float SumBlueNoiseLookups(int rounds)
    {
        float sum = 0f;
        for (int round = 0; round < rounds; round++)
        {
            ReadOnlySpan<ushort> ranks   = BlueNoiseLut.Ranks64x64;
            ReadOnlySpan<float>  offsets = BlueNoiseLut.CenteredOffsets64x64;
            sum += ranks[round & (TexelCount - 1)];
            sum += offsets[(round * 7) & (TexelCount - 1)];
            sum += BlueNoiseLut.GetDitherOffset(round, -round);
            sum += Vector3.Dot(BlueNoiseLut.ApplyOrderedDither(new Vector3(0.3f, 0.6f, 0.9f), round, round), Vector3.One);
        }

        return sum;
    }
}
