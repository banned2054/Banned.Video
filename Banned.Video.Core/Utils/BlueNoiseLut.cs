using System.Buffers;
using System.Numerics;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>64×64 周期蓝噪声抖动查找表：洁净室 Void-and-Cluster 秩表、零均值居中偏移表，以及与呈现着色器逐项一致的 CPU 有序抖动参考。</para>
///     <para>64x64 periodic blue-noise dither lookup: a clean-room Void-and-Cluster rank table, a zero-mean centered offset table, and a CPU ordered-dither reference that matches the presentation shader step by step.</para>
/// </summary>
/// <remarks>
///     <para>
///         秩表依据 R. A. Ulichney 1993 年公开论文的 Void-and-Cluster 方法独立构造：σ = 1.5、半径 7 的环面高斯核，
///         权重量化到 <c>2^-24</c> 的整数倍，使能量成为精确有理数、比较结果与平台和求和顺序无关；
///         初始 410 个像素由固定种子的 PCG-32（M. E. O'Neill 公开论文）确定性置入，未使用任何预烘焙数组或第三方实现。
///     </para>
///     <para>
///         The rank table is built independently from R. A. Ulichney's public 1993 Void-and-Cluster method: a toroidal Gaussian kernel with σ = 1.5 and radius 7,
///         whose weights are quantized to integer multiples of <c>2^-24</c> so that energies are exact rational numbers and comparisons do not depend on platform or summation order;
///         the initial 410 pixels are placed deterministically by a fixed-seed PCG-32 (M. E. O'Neill's public paper), without any pre-baked array or third-party implementation.
///     </para>
/// </remarks>
public static class BlueNoiseLut
{
    /// <summary>
    ///     <para>蓝噪声查找表的边长（纹素数）；行主序布局下整表共 <see cref="TexelCount" /> 个纹素。</para>
    ///     <para>Side length of the blue-noise lookup table in texels; the row-major layout holds <see cref="TexelCount" /> texels in total.</para>
    /// </summary>
    public const int Size = 64;

    /// <summary>
    ///     <para>蓝噪声查找表的纹素总数（<c>4096</c>），同时是秩的取值个数与居中偏移的量化级数。</para>
    ///     <para>Total number of texels in the blue-noise lookup table (<c>4096</c>); also the count of distinct ranks and the number of centered-offset quantization levels.</para>
    /// </summary>
    public const int TexelCount = Size * Size;

    /// <summary>
    ///     <para>获取 64×64 蓝噪声秩表的只读视图：行主序、<see cref="TexelCount" /> 个元素，取值为 <c>0..4095</c> 的精确置换。</para>
    ///     <para>Gets a read-only view of the 64x64 blue-noise rank table: row-major, <see cref="TexelCount" /> elements, holding an exact permutation of <c>0..4095</c>.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         输入值升高时，秩大的纹素先被量化到上一级码值。数据在类型初始化时以 <see cref="GenerateVoidAndCluster64x64" /> 生成一次并存为静态只读数组，
    ///         之后每次访问只返回只读视图，不产生托管分配。
    ///     </para>
    ///     <para>
    ///         As the input rises, larger-rank texels are the first to round up to the next code value. The data is generated once by
    ///         <see cref="GenerateVoidAndCluster64x64" /> during type initialization and kept as a static read-only array;
    ///         every subsequent access only returns a read-only view without allocating.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     <para>秩表的只读视图。</para>
    ///     <para>A read-only view of the rank table.</para>
    /// </returns>
    public static ReadOnlySpan<ushort> Ranks64x64 => Ranks64x64Table;

    /// <summary>
    ///     <para>获取 64×64 居中抖动偏移表的只读视图：第 <c>i</c> 个元素为 <c>(rank + 0.5) / 4096 - 0.5</c>，取值范围 <c>[-0.49987793, +0.49987793]</c>，单位为输出码值的 LSB。</para>
    ///     <para>Gets a read-only view of the 64x64 centered dither offset table: element <c>i</c> is <c>(rank + 0.5) / 4096 - 0.5</c> in the range <c>[-0.49987793, +0.49987793]</c>, expressed in LSB of the output code value.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         偏移关于 0 对称、整表有理均值恒为 0，各通道叠加同一标量因此不引入色偏。数据在类型初始化时建立一次并存为静态只读数组，
    ///         之后每次访问只返回只读视图，不产生托管分配；元素为单通道浮点纹素值，可整体上传为查找纹理。
    ///     </para>
    ///     <para>
    ///         The offsets are symmetric about 0 with an exactly zero rational table mean, so adding the same scalar to every channel introduces no color cast.
    ///         The data is built once during type initialization and kept as a static read-only array; every subsequent access only returns a read-only view without allocating.
    ///         Each element is a single-channel float texel value, so the table can be uploaded as a lookup texture as a whole.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     <para>居中抖动偏移表的只读视图。</para>
    ///     <para>A read-only view of the centered dither offset table.</para>
    /// </returns>
    public static ReadOnlySpan<float> CenteredOffsets64x64 => CenteredOffsets64x64Table;

    /// <summary>
    ///     <para>以洁净室 Void-and-Cluster 方法确定性生成 64×64 蓝噪声秩表并写入 <paramref name="destination" />。</para>
    ///     <para>Deterministically generates the 64x64 blue-noise rank table with the clean-room Void-and-Cluster method and writes it to <paramref name="destination" />.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         使用 σ = 1.5、半径 7 的环面高斯核，权重量化到 <c>2^-24</c> 的整数倍，能量比较因此是精确有理数运算；
    ///         初始 410 个像素由固定种子的 PCG-32 置入；所有平局取最小行主序索引。结果与平台、线程和调用顺序无关：
    ///         任意次调用输出逐元素相同，并与 <see cref="Ranks64x64" /> 一致。
    ///         临时缓冲全部租借自 <see cref="ArrayPool{T}" /> 并在返回前归还，除调用方提供的目标外不产生持久分配。
    ///     </para>
    ///     <para>
    ///         Uses a toroidal Gaussian kernel with σ = 1.5 and radius 7 whose weights are quantized to multiples of <c>2^-24</c>, making every energy comparison exact rational arithmetic;
    ///         the initial 410 pixels are placed by a fixed-seed PCG-32; all ties resolve to the smallest row-major index. The result is independent of platform, thread and call order:
    ///         every call yields element-wise identical output that also matches <see cref="Ranks64x64" />.
    ///         All temporary buffers are rented from <see cref="ArrayPool{T}" /> and returned before the method exits, so nothing persists except the caller-provided destination.
    ///     </para>
    /// </remarks>
    /// <param name="destination">
    ///     <para>接收秩表的目标跨度，长度必须恰好为 <see cref="TexelCount" />；写入后为 <c>0..4095</c> 的精确置换。</para>
    ///     <para>Destination span receiving the rank table; its length must be exactly <see cref="TexelCount" />, and it holds an exact permutation of <c>0..4095</c> afterwards.</para>
    /// </param>
    /// <exception cref="ArgumentException">
    ///     <para><paramref name="destination" /> 的长度不等于 <see cref="TexelCount" />。</para>
    ///     <para><paramref name="destination" /> does not have a length of <see cref="TexelCount" />.</para>
    /// </exception>
    public static void GenerateVoidAndCluster64x64(Span<ushort> destination)
    {
        if (destination.Length != TexelCount)
            throw new ArgumentException("The destination span must contain exactly 4096 elements (64 x 64).", nameof(destination));

        double[]? energyArray = null;
        double[]? kernelArray = null;
        byte[]? bitmapArray = null;
        byte[]? prototypeArray = null;
        try
        {
            energyArray = ArrayPool<double>.Shared.Rent(TexelCount);
            kernelArray = ArrayPool<double>.Shared.Rent(TexelCount);
            bitmapArray = ArrayPool<byte>.Shared.Rent(TexelCount);
            prototypeArray = ArrayPool<byte>.Shared.Rent(TexelCount);

            Span<double> energy = energyArray.AsSpan(0, TexelCount);
            Span<double> kernel = kernelArray.AsSpan(0, TexelCount);
            Span<byte> bitmap = bitmapArray.AsSpan(0, TexelCount);
            Span<byte> prototype = prototypeArray.AsSpan(0, TexelCount);

            // 池化缓冲不保证清零，使用前先清空；prototype 只在写满之后才读取。
            kernel.Clear();
            energy.Clear();
            bitmap.Clear();
            BuildKernel(kernel);
            ScatterPrototypeOnes(bitmap);
            AccumulateEnergy(energy, kernel, bitmap);

            // Phase 0：反复把最紧聚簇处的 1 移到最大空洞，直到重新置入的正是刚移除的像素，得到原型 P0。
            for (int iteration = 0; iteration < Phase0IterationLimit; iteration++)
            {
                int tightestCluster = FindExtremePixel(energy, bitmap, 1, true);
                bitmap[tightestCluster] = 0;
                ApplyEnergyDelta(energy, kernel, tightestCluster, -1.0);

                int largestVoid = FindExtremePixel(energy, bitmap, 0, false);
                bitmap[largestVoid] = 1;
                ApplyEnergyDelta(energy, kernel, largestVoid, 1.0);

                if (largestVoid == tightestCluster)
                    break;
            }

            bitmap.CopyTo(prototype);

            // Phase 1：秩 409 递减到 0，每步移除最紧聚簇的 1。
            for (int rank = PrototypeCount - 1; rank >= 0; rank--)
            {
                int tightestCluster = FindExtremePixel(energy, bitmap, 1, true);
                bitmap[tightestCluster] = 0;
                destination[tightestCluster] = (ushort)rank;
                ApplyEnergyDelta(energy, kernel, tightestCluster, -1.0);
            }

            // Phase 2 与 3：回到原型 P0，秩 410 递增到 4095，每步在 0 像素中取能量最小者置 1。
            prototype.CopyTo(bitmap);
            energy.Clear();
            AccumulateEnergy(energy, kernel, bitmap);
            for (int rank = PrototypeCount; rank < TexelCount; rank++)
            {
                int largestVoid = FindExtremePixel(energy, bitmap, 0, false);
                bitmap[largestVoid] = 1;
                destination[largestVoid] = (ushort)rank;
                ApplyEnergyDelta(energy, kernel, largestVoid, 1.0);
            }
        }
        finally
        {
            if (prototypeArray is not null) ArrayPool<byte>.Shared.Return(prototypeArray);
            if (bitmapArray is not null) ArrayPool<byte>.Shared.Return(bitmapArray);
            if (kernelArray is not null) ArrayPool<double>.Shared.Return(kernelArray);
            if (energyArray is not null) ArrayPool<double>.Shared.Return(energyArray);
        }
    }

    /// <summary>
    ///     <para>按 64 周期环面平铺查询屏幕像素 <paramref name="x" />、<paramref name="y" /> 处的居中抖动偏移。</para>
    ///     <para>Looks up the centered dither offset at screen pixel <paramref name="x" />, <paramref name="y" />, tiled with a period of 64.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         下标为 <c>(y &amp; 63) * 64 + (x &amp; 63)</c>：负坐标与超出 64 的坐标同样正确环绕，
    ///         以屏幕整数像素坐标为入参的调用因此对静态帧零时间蠕变。查询不产生托管分配。
    ///     </para>
    ///     <para>
    ///         The index is <c>(y &amp; 63) * 64 + (x &amp; 63)</c>: negative and beyond-64 coordinates wrap correctly as well,
    ///         so callers passing integer screen pixel coordinates see no temporal crawl on static frames. The lookup never allocates.
    ///     </para>
    /// </remarks>
    /// <param name="x">
    ///     <para>屏幕像素列坐标。</para>
    ///     <para>Screen pixel column.</para>
    /// </param>
    /// <param name="y">
    ///     <para>屏幕像素行坐标。</para>
    ///     <para>Screen pixel row.</para>
    /// </param>
    /// <returns>
    ///     <para>居中抖动偏移（LSB 单位），范围 <c>[-0.49987793, +0.49987793]</c>。</para>
    ///     <para>The centered dither offset in LSB units, in the range <c>[-0.49987793, +0.49987793]</c>.</para>
    /// </returns>
    public static float GetDitherOffset(int x, int y) => CenteredOffsets64x64Table[(y & 63) * Size + (x & 63)];

    /// <summary>
    ///     <para>对单个像素的 RGB 施加蓝噪声有序抖动的 CPU 参考，与呈现着色器的逐通道计算逐项一致。</para>
    ///     <para>CPU reference that applies blue-noise ordered dithering to one pixel's RGB, matching the presentation shader channel by channel.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         先把各通道钳制到 <c>[0, 1]</c>。严格位于 <c>(0, 1)</c> 内的通道叠加 <c>offset / Q</c> 后再钳制到 <c>[0, 1]</c>，
    ///         其中 <c>offset</c> 为 <see cref="GetDitherOffset(int, int)" />，<c>Q = 2^位深 - 1</c> 为最大码值；
    ///         钳制后等于 <c>0</c> 或 <c>1</c> 的通道直接输出精确字面量 <c>0f</c> 与 <c>1f</c>，纯黑与纯白端点不受任何偏移影响。
    ///         三个通道叠加同一标量，中性灰不产生彩色噪点；全程零堆分配。
    ///     </para>
    ///     <para>
    ///         Each channel is first clamped to <c>[0, 1]</c>. A channel strictly inside <c>(0, 1)</c> gets <c>offset / Q</c> added and is clamped back to <c>[0, 1]</c>,
    ///         where <c>offset</c> is <see cref="GetDitherOffset(int, int)" /> and <c>Q = 2^bits - 1</c> is the maximum code value;
    ///         a channel equal to <c>0</c> or <c>1</c> after clamping is emitted as the exact literals <c>0f</c> and <c>1f</c>, so the pure black and pure white endpoints are never perturbed.
    ///         All three channels share the same scalar offset, which keeps neutral gray free of colored noise; the call never allocates.
    ///     </para>
    /// </remarks>
    /// <param name="rgb">
    ///     <para>抖动前的 RGB 值，超界分量按端点规则处理。</para>
    ///     <para>RGB value before dithering; out-of-range components are handled by the endpoint rule.</para>
    /// </param>
    /// <param name="x">
    ///     <para>屏幕像素列坐标。</para>
    ///     <para>Screen pixel column.</para>
    /// </param>
    /// <param name="y">
    ///     <para>屏幕像素行坐标。</para>
    ///     <para>Screen pixel row.</para>
    /// </param>
    /// <param name="outputBitDepth">
    ///     <para>呈现目标的每通道位深，允许 <c>[1, 16]</c>；偏移以它的 1 LSB 为单位。默认 <c>8</c>。</para>
    ///     <para>Bits per channel of the presentation target, allowed range <c>[1, 16]</c>; the offset is expressed in units of its 1 LSB. Defaults to <c>8</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>抖动后的 RGB，各通道位于 <c>[0, 1]</c>。</para>
    ///     <para>The dithered RGB with every channel in <c>[0, 1]</c>.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="outputBitDepth" /> 不在 <c>[1, 16]</c> 内。</para>
    ///     <para><paramref name="outputBitDepth" /> is outside <c>[1, 16]</c>.</para>
    /// </exception>
    public static Vector3 ApplyOrderedDither(Vector3 rgb, int x, int y, int outputBitDepth = 8)
    {
        if (outputBitDepth is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(outputBitDepth), outputBitDepth, "The output bit depth must be in the range [1, 16].");

        // 偏移以输出码值的 1 LSB 为单位：offset / Q，Q = 2^位深 - 1。
        float offset = GetDitherOffset(x, y) / ((1 << outputBitDepth) - 1);
        return new Vector3(DitherChannel(rgb.X, offset), DitherChannel(rgb.Y, offset), DitherChannel(rgb.Z, offset));
    }

    // Void-and-Cluster 构造参数。它们共同决定秩表内容，一经确定即为契约的一部分。
    private const int PrototypeCount = 410;               // 初始少数像素数：floor(0.10 × 4096)
    private const int KernelRadius = 7;                   // 核半径：4.67σ，截断处权重 < 2e-5
    private const double KernelSigma = 1.5;
    private const double KernelQuantization = 16777216.0; // 核权重量化步长的倒数（2^24）
    private const int Phase0IterationLimit = TexelCount;

    // PCG-32 常数：multiplier 与 XSH-RR 输出置换取自 O'Neill 公开论文，increment 为公开的奇数常数，seed 为固定初始状态。
    private const ulong PcgMultiplier = 6364136223846793005UL;
    private const ulong PcgIncrement = 0xDA3E39CB94B95BDBUL;
    private const ulong PcgSeed = 0x853C49E6748FEA9BUL;

    // 环面高斯核：只填充 [-7, 7]² 的偏移，其余位置保持 0，G(0, 0) = 1。
    // 权重量化到 2^-24 的整数倍：每个像素的核和因此是同一个二进制精确有理数，能量比较不受平台 libm 或求和顺序影响。
    private static void BuildKernel(Span<double> kernel)
    {
        double denominator = 2.0 * KernelSigma * KernelSigma;
        for (int dy = -KernelRadius; dy <= KernelRadius; dy++)
        {
            int kernelRow = ((dy + Size) & 63) << 6;
            for (int dx = -KernelRadius; dx <= KernelRadius; dx++)
            {
                double weight = Math.Exp(-(dx * dx + dy * dy) / denominator);
                kernel[kernelRow + ((dx + Size) & 63)] = Math.Round(weight * KernelQuantization) / KernelQuantization;
            }
        }
    }

    // 把位于 pixelIndex 的像素加入（sign = +1）或移出（sign = -1）时，向其环面上 15×15 邻域累加高斯核能量；含自身项 G(0, 0)。
    private static void ApplyEnergyDelta(Span<double> energy, ReadOnlySpan<double> kernel, int pixelIndex, double sign)
    {
        int x = pixelIndex & 63;
        int y = pixelIndex >> 6;
        for (int dy = -KernelRadius; dy <= KernelRadius; dy++)
        {
            int kernelRow = ((dy + Size) & 63) << 6;
            int energyRow = ((y + dy) & 63) << 6;
            for (int dx = -KernelRadius; dx <= KernelRadius; dx++)
                energy[energyRow + ((x + dx) & 63)] += sign * kernel[kernelRow + ((dx + Size) & 63)];
        }
    }

    // 由位图整体重算能量图：对每个 1 像素累加其环面高斯核贡献。
    private static void AccumulateEnergy(Span<double> energy, ReadOnlySpan<double> kernel, ReadOnlySpan<byte> bitmap)
    {
        for (int index = 0; index < TexelCount; index++)
        {
            if (bitmap[index] != 0)
                ApplyEnergyDelta(energy, kernel, index, 1.0);
        }
    }

    // 在位图取值等于 target 的像素中寻找能量极值点：maximum 为 true 取最大（最紧聚簇），否则取最小（最大空洞）。
    // 只在严格更优时替换，平局因此落在最先出现的最小行主序索引上。
    private static int FindExtremePixel(ReadOnlySpan<double> energy, ReadOnlySpan<byte> bitmap, byte target, bool maximum)
    {
        int bestIndex = -1;
        double bestEnergy = 0;
        for (int index = 0; index < TexelCount; index++)
        {
            if (bitmap[index] != target)
                continue;

            double candidate = energy[index];
            if (bestIndex < 0 || (maximum ? candidate > bestEnergy : candidate < bestEnergy))
            {
                bestIndex = index;
                bestEnergy = candidate;
            }
        }

        return bestIndex;
    }

    // 用固定种子的 PCG-32 无放回随机置入初始的 1：拒绝采样保证位置互不相同，结果跨平台确定。
    private static void ScatterPrototypeOnes(Span<byte> bitmap)
    {
        ulong state = PcgSeed;
        Pcg32Next(ref state); // 丢弃首个输出

        int placed = 0;
        while (placed < PrototypeCount)
        {
            // 取 32 位输出的高 12 位映射到 [0, 4096)，各位置概率相同。
            int index = (int)(Pcg32Next(ref state) >> 20);
            if (bitmap[index] == 0)
            {
                bitmap[index] = 1;
                placed++;
            }
        }
    }

    // PCG-32（M. E. O'Neill 公开论文）：64 位 LCG 推进状态，再做 XSH-RR 32 位输出置换。
    private static uint Pcg32Next(ref ulong state)
    {
        state = unchecked(state * PcgMultiplier + PcgIncrement);
        uint xorshifted = (uint)(((state >> 18) ^ state) >> 27);
        int rotation = (int)(state >> 59);
        return (xorshifted >> rotation) | (xorshifted << ((32 - rotation) & 31));
    }

    // 单通道抖动：钳制后等于 0 或 1 的端点直接返回精确字面量，其余值叠加偏移后再钳制到 [0, 1]。
    private static float DitherChannel(float value, float offset)
    {
        float clamped = Math.Clamp(value, 0f, 1f);
        if (clamped <= 0f)
            return 0f;
        if (clamped >= 1f)
            return 1f;

        return Math.Clamp(clamped + offset, 0f, 1f);
    }

    // 秩表与居中偏移表以静态只读数组存放并经属性返回只读视图：集合表达式直接返回 Span 依赖 JIT 展开
    // RuntimeHelpers.CreateSpan，Debug 构建下不会被展开，每次访问都有堆分配；数组形式在任何构建下访问都零分配。
    // 偏移表由秩表派生，二者按声明顺序初始化。
    private static readonly ushort[] Ranks64x64Table = GenerateRanks64x64();

    private static readonly float[] CenteredOffsets64x64Table = BuildCenteredOffsets(Ranks64x64Table);

    private static ushort[] GenerateRanks64x64()
    {
        var ranks = new ushort[TexelCount];
        GenerateVoidAndCluster64x64(ranks);
        return ranks;
    }

    // 居中偏移：(rank + 0.5) / 4096 - 0.5。三步均为二进制精确运算，元素关于 0 对称。
    private static float[] BuildCenteredOffsets(ReadOnlySpan<ushort> ranks)
    {
        var offsets = new float[TexelCount];
        for (int index = 0; index < TexelCount; index++)
            offsets[index] = (ranks[index] + 0.5f) / TexelCount - 0.5f;
        return offsets;
    }
}
