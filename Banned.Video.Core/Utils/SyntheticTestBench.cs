using Banned.Video.Core.Models;
using System.Buffers.Binary;
using System.Numerics;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>合成测试图案的固定调色板与 CPU 侧参考生成，供 NUnit 对照 GPU 管线语义。</para>
///     <para>Fixed palette and CPU-side reference generation for the synthetic test pattern, used by NUnit to mirror the GPU pipeline semantics.</para>
/// </summary>
/// <remarks>
///     <para>
///         参考管线依次为：四象限图案（左上红、右上绿、左下蓝、右下白）、水平翻转、线性分量乘以
///         <see cref="PassThreeScale" />。翻转后的最终屏幕从左上起按行是绿、红、白、蓝。
///         所有方法只写入调用方提供的 <see cref="Span{T}" />，不产生托管分配，也不参与 GPU 热路径。
///     </para>
///     <para>
///         The reference pipeline is: quadrant pattern (top-left red, top-right green, bottom-left blue,
///         bottom-right white), horizontal flip, then linear components multiplied by <see cref="PassThreeScale" />.
///         After the flip the final screen reads green, red, white, blue from the top-left row-major.
///         Every method writes only into the caller-provided <see cref="Span{T}" />, allocates nothing,
///         and never participates in the GPU hot path.
///     </para>
///     <para>
///         YUV 测试帧生成器（<see cref="GenerateSmpteBars" />、<see cref="GeneratePqStepChart" /> 与 <see cref="GenerateHlgTestChart" />）
///         采用同一分区布局：顶区占 75% 高度、底区占 25% 高度，各自再从左到右等分为若干竖条；行尾对齐填充字节保持不变。
///         两个 HDR 测试图要求帧尺寸足以让每个阶梯/灰阶与色块至少占 1 列、底区至少占 1 行，否则拒绝生成而不丢弃任何条带。
///     </para>
///     <para>
///         The YUV test-frame generators (<see cref="GenerateSmpteBars" />, <see cref="GeneratePqStepChart" />, and
///         <see cref="GenerateHlgTestChart" />) share one banded layout: the top region occupies 75% of the height and
///         the bottom region the remaining 25%, each split left to right into equal vertical bands; trailing row padding bytes are left untouched.
///         The two HDR test charts require a frame large enough for every step and color patch to occupy at least one column and for the bottom
///         region to occupy at least one row; smaller frames are rejected instead of dropping any band.
///     </para>
/// </remarks>
public static class SyntheticTestBench
{
    /// <summary>
    ///     <para>第三个 Pass 对线性 RGB 应用的亮度缩放系数。</para>
    ///     <para>Luminance scale applied to linear RGB by the third pass.</para>
    /// </summary>
    public const float PassThreeScale = 0.5f;

    /// <summary>
    ///     <para>SMPTE 彩条图案顶区的垂直彩条数量。</para>
    ///     <para>Number of vertical color bars in the top region of the SMPTE color bars pattern.</para>
    /// </summary>
    public const int SmpteBarCount = 7;

    /// <summary>
    ///     <para>PQ 阶梯图顶区中性灰亮度阶梯的阶数。</para>
    ///     <para>Number of neutral gray luminance steps in the top region of the PQ step chart.</para>
    /// </summary>
    public const int PqStepCount = 14;

    /// <summary>
    ///     <para>HLG 测试图顶区场景线性光灰阶的阶数。</para>
    ///     <para>Number of scene-linear gray steps in the top region of the HLG test chart.</para>
    /// </summary>
    public const int HlgStepCount = 10;

    /// <summary>
    ///     <para>PQ 阶梯图与 HLG 测试图底区共有的色块数量，从左到右依次为白、黄、青、绿、品红、红、蓝。</para>
    ///     <para>Number of color patches shared by the bottom region of the PQ step chart and the HLG test chart: white, yellow, cyan, green, magenta, red, and blue from left to right.</para>
    /// </summary>
    public const int HdrColorPatchCount = 7;

    /// <summary>
    ///     <para>PQ 阶梯图底区色块各激活通道的绝对线性亮度（nits）。</para>
    ///     <para>Absolute linear luminance in nits of each active channel in the PQ step chart color patches.</para>
    /// </summary>
    public const float PqColorPatchNits = 1000f;

    /// <summary>
    ///     <para>HLG 测试图底区彩条各激活通道的场景线性光幅度。</para>
    ///     <para>Scene-linear amplitude of each active channel in the HLG test chart color bars.</para>
    /// </summary>
    public const float HlgColorPatchAmplitude = 0.75f;

    /// <summary>
    ///     <para>获取左上象限的线性颜色（纯红）。</para>
    ///     <para>Gets the linear color of the top-left quadrant (pure red).</para>
    /// </summary>
    public static ColorRgbLinear TopLeftColor => new(1f, 0f, 0f);

    /// <summary>
    ///     <para>获取右上象限的线性颜色（纯绿）。</para>
    ///     <para>Gets the linear color of the top-right quadrant (pure green).</para>
    /// </summary>
    public static ColorRgbLinear TopRightColor => new(0f, 1f, 0f);

    /// <summary>
    ///     <para>获取左下象限的线性颜色（纯蓝）。</para>
    ///     <para>Gets the linear color of the bottom-left quadrant (pure blue).</para>
    /// </summary>
    public static ColorRgbLinear BottomLeftColor => new(0f, 0f, 1f);

    /// <summary>
    ///     <para>获取右下象限的线性颜色（纯白）。</para>
    ///     <para>Gets the linear color of the bottom-right quadrant (pure white).</para>
    /// </summary>
    public static ColorRgbLinear BottomRightColor => new(1f, 1f, 1f);

    /// <summary>
    ///     <para>获取指定象限对应的固定线性颜色。</para>
    ///     <para>Gets the fixed linear color mapped to the specified quadrant.</para>
    /// </summary>
    /// <param name="quadrant">
    ///     <para>目标象限。</para>
    ///     <para>Target quadrant.</para>
    /// </param>
    /// <returns>
    ///     <para>该象限的线性 RGB 颜色。</para>
    ///     <para>The linear RGB color of that quadrant.</para>
    /// </returns>
    public static ColorRgbLinear GetQuadrantColor(SyntheticQuadrant quadrant) => quadrant switch
    {
        SyntheticQuadrant.TopLeft     => TopLeftColor,
        SyntheticQuadrant.TopRight    => TopRightColor,
        SyntheticQuadrant.BottomLeft  => BottomLeftColor,
        SyntheticQuadrant.BottomRight => BottomRightColor,
        _                             => throw new ArgumentOutOfRangeException(nameof(quadrant), quadrant, "Undefined synthetic quadrant."),
    };

    /// <summary>
    ///     <para>按像素中心所在象限返回 Pass 1 图案颜色。</para>
    ///     <para>Returns the Pass 1 pattern color for the quadrant containing the pixel center.</para>
    /// </summary>
    /// <param name="x">
    ///     <para>像素列索引，从 0 开始。</para>
    ///     <para>Zero-based pixel column index.</para>
    /// </param>
    /// <param name="y">
    ///     <para>像素行索引，从 0 开始，原点位于屏幕左上角。</para>
    ///     <para>Zero-based pixel row index with the origin at the top-left of the screen.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图案像素高度，必须大于 0。</para>
    ///     <para>Pattern height in pixels; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>该像素在 Pass 1 中的线性颜色。</para>
    ///     <para>The linear color of that pixel in Pass 1.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         判定使用像素中心：当 <c>x &lt; width / 2</c> 时属于左半，当 <c>y &lt; height / 2</c> 时属于上半；
    ///         宽或高为奇数时多出的列或行归入右半或下半，与着色器 <c>vUv &lt; 0.5</c> 的判定一致。
    ///     </para>
    ///     <para>
    ///         Classification uses pixel centers: a pixel is on the left when <c>x &lt; width / 2</c> and on the top
    ///         when <c>y &lt; height / 2</c>; odd widths or heights leave the extra column or row on the right or bottom,
    ///         matching the shader test <c>vUv &lt; 0.5</c>.
    ///     </para>
    /// </remarks>
    public static ColorRgbLinear GetPatternColor(int x, int y, int width, int height)
    {
        ValidateSize(width, height);
        ValidatePixel(x, y, width, height);

        return GetQuadrantColor(GetQuadrant(x, y, width, height));
    }

    /// <summary>
    ///     <para>返回指定像素在 Pass 1 图案中所属的象限。</para>
    ///     <para>Returns the quadrant that contains the specified pixel in the Pass 1 pattern.</para>
    /// </summary>
    /// <param name="x">
    ///     <para>像素列索引，从 0 开始。</para>
    ///     <para>Zero-based pixel column index.</para>
    /// </param>
    /// <param name="y">
    ///     <para>像素行索引，从 0 开始，原点位于屏幕左上角。</para>
    ///     <para>Zero-based pixel row index with the origin at the top-left of the screen.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图案像素高度，必须大于 0。</para>
    ///     <para>Pattern height in pixels; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>该像素所属象限。</para>
    ///     <para>The quadrant containing the pixel.</para>
    /// </returns>
    public static SyntheticQuadrant GetQuadrant(int x, int y, int width, int height)
    {
        ValidateSize(width, height);
        ValidatePixel(x, y, width, height);

        bool isLeft = x < width / 2;
        bool isTop  = y < height / 2;

        if (isTop) return isLeft ? SyntheticQuadrant.TopLeft : SyntheticQuadrant.TopRight;

        return isLeft ? SyntheticQuadrant.BottomLeft : SyntheticQuadrant.BottomRight;
    }

    /// <summary>
    ///     <para>生成 Pass 1 的四象限图案像素。</para>
    ///     <para>Generates the Pass 1 four-quadrant pattern pixels.</para>
    /// </summary>
    /// <param name="destination">
    ///     <para>行主序输出缓冲区，长度至少为 <c>width * height</c>。</para>
    ///     <para>Row-major destination buffer whose length is at least <c>width * height</c>.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图案像素高度，必须大于 0。</para>
    ///     <para>Pattern height in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽或高不为正。</para>
    ///     <para>The width or height is not positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>目标缓冲区小于 <c>width * height</c> 个像素。</para>
    ///     <para>The destination buffer holds fewer than <c>width * height</c> pixels.</para>
    /// </exception>
    public static void CreatePatternPixels(Span<ColorRgbLinear> destination, int width, int height)
    {
        ValidateSize(width, height);
        ValidateDestination(destination, width, height);

        for (int y = 0; y < height; y++)
        {
            Span<ColorRgbLinear> row = destination.Slice(y * width, width);

            for (int x = 0; x < width; x++) row[x] = GetQuadrantColor(GetQuadrant(x, y, width, height));
        }
    }

    /// <summary>
    ///     <para>就地对一行像素执行 Pass 2 的水平翻转，列 <c>x</c> 与列 <c>width - 1 - x</c> 交换。</para>
    ///     <para>Applies the Pass 2 horizontal flip in place to one row, swapping column <c>x</c> with column <c>width - 1 - x</c>.</para>
    /// </summary>
    /// <param name="pixels">
    ///     <para>待翻转的单行像素。</para>
    ///     <para>The single row of pixels to flip.</para>
    /// </param>
    /// <param name="width">
    ///     <para>该行的像素宽度，必须大于 0。</para>
    ///     <para>Pixel width of the row; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽度不为正。</para>
    ///     <para>The width is not positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>缓冲区少于 <paramref name="width" /> 个像素。</para>
    ///     <para>The buffer holds fewer than <paramref name="width" /> pixels.</para>
    /// </exception>
    public static void ApplyHorizontalFlip(Span<ColorRgbLinear> pixels, int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        if (pixels.Length < width) throw new ArgumentException("The pixel span is shorter than the row width.", nameof(pixels));

        for (int x = 0; x < width / 2; x++)
        {
            int mirror = width - 1 - x;
            (pixels[x], pixels[mirror]) = (pixels[mirror], pixels[x]);
        }
    }

    /// <summary>
    ///     <para>就地对整幅图像执行 Pass 2 的水平翻转。</para>
    ///     <para>Applies the Pass 2 horizontal flip in place to a complete image.</para>
    /// </summary>
    /// <param name="pixels">
    ///     <para>行主序图像缓冲区，长度至少为 <c>width * height</c>。</para>
    ///     <para>Row-major image buffer whose length is at least <c>width * height</c>.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图像像素宽度，必须大于 0。</para>
    ///     <para>Image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图像像素高度，必须大于 0。</para>
    ///     <para>Image height in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽或高不为正。</para>
    ///     <para>The width or height is not positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>缓冲区小于 <c>width * height</c> 个像素。</para>
    ///     <para>The buffer holds fewer than <c>width * height</c> pixels.</para>
    /// </exception>
    public static void ApplyHorizontalFlip(Span<ColorRgbLinear> pixels, int width, int height)
    {
        ValidateSize(width, height);
        ValidateDestination(pixels, width, height);

        for (int y = 0; y < height; y++) ApplyHorizontalFlip(pixels.Slice(y * width, width), width);
    }

    /// <summary>
    ///     <para>就地把每个像素的线性 RGB 分量乘以指定系数，对应 Pass 3 的亮度缩放。</para>
    ///     <para>Multiplies every pixel's linear RGB components in place by the specified factor, corresponding to the Pass 3 luminance scale.</para>
    /// </summary>
    /// <param name="pixels">
    ///     <para>待缩放的像素缓冲区。</para>
    ///     <para>The pixel buffer to scale.</para>
    /// </param>
    /// <param name="factor">
    ///     <para>线性分量乘数。</para>
    ///     <para>Linear component multiplier.</para>
    /// </param>
    public static void ScaleLinear(Span<ColorRgbLinear> pixels, float factor)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            ColorRgbLinear color = pixels[i];
            pixels[i] = new ColorRgbLinear(color.R * factor, color.G * factor, color.B * factor);
        }
    }

    /// <summary>
    ///     <para>生成最终屏幕上一行的 CPU 参考像素，即 Pass 2 翻转与 Pass 3 缩放的组合结果。</para>
    ///     <para>Generates one row of final-screen CPU reference pixels, combining the Pass 2 flip and the Pass 3 scale.</para>
    /// </summary>
    /// <param name="width">
    ///     <para>图像像素宽度，必须大于 0。</para>
    ///     <para>Image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图像像素高度，必须大于 0。</para>
    ///     <para>Image height in pixels; must be positive.</para>
    /// </param>
    /// <param name="rowIndex">
    ///     <para>目标行索引，从 0 开始，原点位于屏幕左上角。</para>
    ///     <para>Zero-based target row index with the origin at the top-left of the screen.</para>
    /// </param>
    /// <param name="destination">
    ///     <para>行主序输出缓冲区，长度至少为 <paramref name="width" />。</para>
    ///     <para>Row-major destination buffer whose length is at least <paramref name="width" />.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>尺寸不为正或行索引越界。</para>
    ///     <para>The size is not positive or the row index is out of range.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>目标缓冲区少于 <paramref name="width" /> 个像素。</para>
    ///     <para>The destination buffer holds fewer than <paramref name="width" /> pixels.</para>
    /// </exception>
    public static void CreateReferenceRowPixels(int width, int height, int rowIndex, Span<ColorRgbLinear> destination)
    {
        ValidateSize(width, height);
        ArgumentOutOfRangeException.ThrowIfNegative(rowIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rowIndex, height);
        if (destination.Length < width) throw new ArgumentException("The destination span is shorter than the image width.", nameof(destination));

        for (int x = 0; x < width; x++)
        {
            ColorRgbLinear source = GetQuadrantColor(GetQuadrant(width - 1 - x, rowIndex, width, height));
            destination[x] = new ColorRgbLinear(
                source.R * PassThreeScale,
                source.G * PassThreeScale,
                source.B * PassThreeScale);
        }
    }

    /// <summary>
    ///     <para>生成整幅最终屏幕的 CPU 参考像素，即 Pass 2 翻转与 Pass 3 缩放的组合结果。</para>
    ///     <para>Generates the complete final-screen CPU reference pixels, combining the Pass 2 flip and the Pass 3 scale.</para>
    /// </summary>
    /// <param name="destination">
    ///     <para>行主序输出缓冲区，长度至少为 <c>width * height</c>。</para>
    ///     <para>Row-major destination buffer whose length is at least <c>width * height</c>.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图像像素宽度，必须大于 0。</para>
    ///     <para>Image width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>图像像素高度，必须大于 0。</para>
    ///     <para>Image height in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽或高不为正。</para>
    ///     <para>The width or height is not positive.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>目标缓冲区小于 <c>width * height</c> 个像素。</para>
    ///     <para>The destination buffer holds fewer than <c>width * height</c> pixels.</para>
    /// </exception>
    public static void CreateReferencePixels(Span<ColorRgbLinear> destination, int width, int height)
    {
        ValidateSize(width, height);
        ValidateDestination(destination, width, height);

        for (int y = 0; y < height; y++)
            CreateReferenceRowPixels(width, height, y, destination.Slice(y * width, width));
    }

    /// <summary>
    ///     <para>获取 SMPTE 顶区指定彩条（0..6）对应的非线性 R'G'B' 参考颜色（75% 幅度）。</para>
    ///     <para>Gets the non-linear R'G'B' reference color (75% amplitude) for the specified SMPTE top bar index (0..6).</para>
    /// </summary>
    /// <param name="barIndex">
    ///     <para>彩条索引，依次对应 75% 灰白、黄、青、绿、品红、红、蓝。</para>
    ///     <para>Bar index mapping in order to 75% gray-white, yellow, cyan, green, magenta, red, and blue.</para>
    /// </param>
    /// <returns>
    ///     <para>归一化非线性 R'G'B' 颜色向量。</para>
    ///     <para>Normalized non-linear R'G'B' color vector.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="barIndex" /> 不在 <c>[0, 6]</c> 范围内。</para>
    ///     <para><paramref name="barIndex" /> is outside the range <c>[0, 6]</c>.</para>
    /// </exception>
    public static Vector3 GetSmpteBarRgb(int barIndex) => barIndex switch
    {
        0 => new Vector3(0.75f, 0.75f, 0.75f),
        1 => new Vector3(0.75f, 0.75f, 0f),
        2 => new Vector3(0f, 0.75f, 0.75f),
        3 => new Vector3(0f, 0.75f, 0f),
        4 => new Vector3(0.75f, 0f, 0.75f),
        5 => new Vector3(0.75f, 0f, 0f),
        6 => new Vector3(0f, 0f, 0.75f),
        _ => throw new ArgumentOutOfRangeException(nameof(barIndex), barIndex, "SMPTE bar index must be in the range [0, 6]."),
    };

    /// <summary>
    ///     <para>获取 SMPTE 底区指定灰阶块（0..3）对应的非线性 R'G'B' 参考颜色。</para>
    ///     <para>Gets the non-linear R'G'B' reference color for the specified SMPTE bottom gray ramp step index (0..3).</para>
    /// </summary>
    /// <param name="stepIndex">
    ///     <para>灰阶索引：0 = 黑，1 = 25% 灰，2 = 50% 灰，3 = 纯白。</para>
    ///     <para>Ramp step index: 0 = black, 1 = 25% gray, 2 = 50% gray, 3 = pure white.</para>
    /// </param>
    /// <returns>
    ///     <para>归一化非线性 R'G'B' 灰阶颜色向量。</para>
    ///     <para>Normalized non-linear R'G'B' grayscale color vector.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="stepIndex" /> 不在 <c>[0, 3]</c> 范围内。</para>
    ///     <para><paramref name="stepIndex" /> is outside the range <c>[0, 3]</c>.</para>
    /// </exception>
    public static Vector3 GetSmpteRampRgb(int stepIndex) => stepIndex switch
    {
        0 => new Vector3(0f, 0f, 0f),
        1 => new Vector3(0.25f, 0.25f, 0.25f),
        2 => new Vector3(0.5f, 0.5f, 0.5f),
        3 => new Vector3(1f, 1f, 1f),
        _ => throw new ArgumentOutOfRangeException(nameof(stepIndex), stepIndex, "SMPTE ramp step index must be in the range [0, 3]."),
    };

    /// <summary>
    ///     <para>获取 PQ 阶梯图顶区各阶的绝对线性亮度真值（nits），从左到右排列。</para>
    ///     <para>Gets the ground-truth absolute linear luminance in nits of each top-region step of the PQ step chart, ordered left to right.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         内容为 <c>0, 1, 5, 10, 25, 50, 100, 203, 400, 600, 1000, 2000, 4000, 10000</c>，长度恒为 <see cref="PqStepCount" />；
    ///         数据在类型初始化时以静态只读数组建立一次，之后每次访问只返回只读视图，不产生托管分配。
    ///     </para>
    ///     <para>
    ///         The contents are <c>0, 1, 5, 10, 25, 50, 100, 203, 400, 600, 1000, 2000, 4000, 10000</c> with a fixed length of <see cref="PqStepCount" />;
    ///         the data is built once as a static read-only array during type initialization, and every subsequent access only returns a read-only view without allocating.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     <para>各阶亮度（nits）的只读视图。</para>
    ///     <para>A read-only view of the per-step luminance in nits.</para>
    /// </returns>
    public static ReadOnlySpan<float> PqStepLuminances => PqStepLuminanceTable;

    /// <summary>
    ///     <para>获取 PQ 阶梯图顶区指定阶（0..<see cref="PqStepCount" />-1）的绝对线性亮度真值（nits）。</para>
    ///     <para>Gets the ground-truth absolute linear luminance in nits of the specified top-region step (0..<see cref="PqStepCount" />-1) of the PQ step chart.</para>
    /// </summary>
    /// <param name="index">
    ///     <para>阶梯索引，<c>0</c> 对应最左侧的 <c>0</c> nits 阶。</para>
    ///     <para>Step index; <c>0</c> is the leftmost <c>0</c>-nit step.</para>
    /// </param>
    /// <returns>
    ///     <para>该阶的绝对线性亮度（nits）。</para>
    ///     <para>The absolute linear luminance of that step in nits.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="index" /> 不在 <c>[0, <see cref="PqStepCount" /> - 1]</c> 范围内。</para>
    ///     <para><paramref name="index" /> is outside the range <c>[0, <see cref="PqStepCount" /> - 1]</c>.</para>
    /// </exception>
    public static float GetPqStepNits(int index)
    {
        ReadOnlySpan<float> luminances = PqStepLuminances;
        if ((uint)index >= (uint)luminances.Length)
            throw new ArgumentOutOfRangeException(nameof(index), index, "PQ step index must be in the range [0, 13].");

        return luminances[index];
    }

    /// <summary>
    ///     <para>获取 HLG 测试图顶区各阶的场景线性光真值，从左到右排列。</para>
    ///     <para>Gets the ground-truth scene-linear light of each top-region step of the HLG test chart, ordered left to right.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         内容为 <c>0.0, 0.02, 0.05, 0.1, 0.2, 0.35, 0.5, 0.7, 0.85, 1.0</c>，长度恒为 <see cref="HlgStepCount" />；
    ///         数据在类型初始化时以静态只读数组建立一次，之后每次访问只返回只读视图，不产生托管分配。
    ///     </para>
    ///     <para>
    ///         The contents are <c>0.0, 0.02, 0.05, 0.1, 0.2, 0.35, 0.5, 0.7, 0.85, 1.0</c> with a fixed length of <see cref="HlgStepCount" />;
    ///         the data is built once as a static read-only array during type initialization, and every subsequent access only returns a read-only view without allocating.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     <para>各阶场景线性光的只读视图。</para>
    ///     <para>A read-only view of the per-step scene-linear light.</para>
    /// </returns>
    public static ReadOnlySpan<float> HlgStepSceneLinear => HlgStepSceneLinearTable;

    /// <summary>
    ///     <para>获取 HLG 测试图顶区指定阶（0..<see cref="HlgStepCount" />-1）的场景线性光真值。</para>
    ///     <para>Gets the ground-truth scene-linear light of the specified top-region step (0..<see cref="HlgStepCount" />-1) of the HLG test chart.</para>
    /// </summary>
    /// <param name="index">
    ///     <para>阶梯索引，<c>0</c> 对应最左侧的 <c>0.0</c> 阶。</para>
    ///     <para>Step index; <c>0</c> is the leftmost <c>0.0</c> step.</para>
    /// </param>
    /// <returns>
    ///     <para>该阶的场景线性光。</para>
    ///     <para>The scene-linear light of that step.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="index" /> 不在 <c>[0, <see cref="HlgStepCount" /> - 1]</c> 范围内。</para>
    ///     <para><paramref name="index" /> is outside the range <c>[0, <see cref="HlgStepCount" /> - 1]</c>.</para>
    /// </exception>
    public static float GetHlgStepSceneLinear(int index)
    {
        ReadOnlySpan<float> steps = HlgStepSceneLinear;
        if ((uint)index >= (uint)steps.Length)
            throw new ArgumentOutOfRangeException(nameof(index), index, "HLG step index must be in the range [0, 9].");

        return steps[index];
    }

    /// <summary>
    ///     <para>获取 PQ 阶梯图底区指定色块（0..<see cref="HdrColorPatchCount" />-1）的绝对线性 RGB 亮度（nits）。</para>
    ///     <para>Gets the absolute linear RGB luminance in nits of the specified bottom-region color patch (0..<see cref="HdrColorPatchCount" />-1) of the PQ step chart.</para>
    /// </summary>
    /// <remarks>
    ///     <para>色块只含 <c>0</c> 与 <see cref="PqColorPatchNits" /> 两种分量值，属于描述符所声明色域的原色组合。</para>
    ///     <para>Each patch uses only the component values <c>0</c> and <see cref="PqColorPatchNits" />, forming primary combinations in the primaries declared by the descriptor.</para>
    /// </remarks>
    /// <param name="index">
    ///     <para>色块索引，依次对应白、黄、青、绿、品红、红、蓝。</para>
    ///     <para>Patch index mapping in order to white, yellow, cyan, green, magenta, red, and blue.</para>
    /// </param>
    /// <returns>
    ///     <para>色块的绝对线性 RGB 亮度向量（nits）。</para>
    ///     <para>The absolute linear RGB luminance vector of the patch in nits.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="index" /> 不在 <c>[0, <see cref="HdrColorPatchCount" /> - 1]</c> 范围内。</para>
    ///     <para><paramref name="index" /> is outside the range <c>[0, <see cref="HdrColorPatchCount" /> - 1]</c>.</para>
    /// </exception>
    public static Vector3 GetPqColorPatchLinearNits(int index) => GetColorPatchMask(index) * PqColorPatchNits;

    /// <summary>
    ///     <para>获取 HLG 测试图底区指定彩条（0..<see cref="HdrColorPatchCount" />-1）的场景线性 RGB。</para>
    ///     <para>Gets the scene-linear RGB of the specified bottom-region color bar (0..<see cref="HdrColorPatchCount" />-1) of the HLG test chart.</para>
    /// </summary>
    /// <remarks>
    ///     <para>彩条只含 <c>0</c> 与 <see cref="HlgColorPatchAmplitude" /> 两种分量值，属于描述符所声明色域的原色组合。</para>
    ///     <para>Each bar uses only the component values <c>0</c> and <see cref="HlgColorPatchAmplitude" />, forming primary combinations in the primaries declared by the descriptor.</para>
    /// </remarks>
    /// <param name="index">
    ///     <para>彩条索引，依次对应白、黄、青、绿、品红、红、蓝。</para>
    ///     <para>Bar index mapping in order to white, yellow, cyan, green, magenta, red, and blue.</para>
    /// </param>
    /// <returns>
    ///     <para>彩条的场景线性 RGB 向量。</para>
    ///     <para>The scene-linear RGB vector of the color bar.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="index" /> 不在 <c>[0, <see cref="HdrColorPatchCount" /> - 1]</c> 范围内。</para>
    ///     <para><paramref name="index" /> is outside the range <c>[0, <see cref="HdrColorPatchCount" /> - 1]</c>.</para>
    /// </exception>
    public static Vector3 GetHlgColorPatchSceneLinear(int index) => GetColorPatchMask(index) * HlgColorPatchAmplitude;

    /// <summary>
    ///     <para>计算带状测试帧顶区所占的像素行数：约为高度的 75% 并向下取偶，高度为 2 时整帧都是顶区。</para>
    ///     <para>Computes the pixel row count of the top region of the banded test frames: about 75% of the height rounded down to an even number, or the whole frame when the height is 2.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         顶区高度恒为偶数，使 2x2 亮度块在垂直方向不跨越顶区与底区的边界，
    ///         <see cref="GenerateSmpteBars" />、<see cref="GeneratePqStepChart" /> 与 <see cref="GenerateHlgTestChart" /> 共用该划分。
    ///         高度不小于 4 时顶区与底区各至少占 1 行；高度为 2 时底区没有行可写。
    ///     </para>
    ///     <para>
    ///         The top region height is always even so a 2x2 luma block never straddles the top and bottom regions;
    ///         <see cref="GenerateSmpteBars" />, <see cref="GeneratePqStepChart" />, and <see cref="GenerateHlgTestChart" /> share this split.
    ///         At a height of 4 or more both regions occupy at least one row; at a height of 2 no row is left for the bottom region.
    ///     </para>
    /// </remarks>
    /// <param name="height">
    ///     <para>帧高度（像素），必须为正偶数。</para>
    ///     <para>Frame height in pixels; must be a positive even integer.</para>
    /// </param>
    /// <returns>
    ///     <para>顶区的像素行数。</para>
    ///     <para>The pixel row count of the top region.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="height" /> 不是正偶数。</para>
    ///     <para><paramref name="height" /> is not a positive even integer.</para>
    /// </exception>
    public static int GetHdrChartTopHeight(int height)
    {
        if (height <= 0 || (height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be a positive even integer.");

        return ComputeTopRegionHeight(height);
    }

    /// <summary>
    ///     <para>返回 PQ 阶梯图中列 <paramref name="x" /> 所属的亮度阶梯索引（0..<see cref="PqStepCount" />-1）。</para>
    ///     <para>Returns the luminance step index (0..<see cref="PqStepCount" />-1) of the PQ step chart that contains column <paramref name="x" />.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         划分与 <see cref="GeneratePqStepChart" /> 写入每个像素时使用的公式一致；
    ///         阶数不能整除宽度时各阶宽度相差不超过 1 像素，可用于定位截屏采样点。
    ///     </para>
    ///     <para>
    ///         The split matches the formula <see cref="GeneratePqStepChart" /> applies to every pixel;
    ///         when the step count does not divide the width, step widths differ by at most one pixel. Use it to locate screenshot sample points.
    ///     </para>
    /// </remarks>
    /// <param name="x">
    ///     <para>像素列索引，从 0 开始。</para>
    ///     <para>Zero-based pixel column index.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>该列所属的阶梯索引。</para>
    ///     <para>The step index containing that column.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽度不为正，或列索引越界。</para>
    ///     <para>The width is not positive, or the column index is out of range.</para>
    /// </exception>
    public static int GetPqStepIndex(int x, int width)
    {
        ValidateColumn(x, width);
        return GetBandIndex(x, PqStepCount, width);
    }

    /// <summary>
    ///     <para>返回 HLG 测试图中列 <paramref name="x" /> 所属的灰阶索引（0..<see cref="HlgStepCount" />-1）。</para>
    ///     <para>Returns the gray step index (0..<see cref="HlgStepCount" />-1) of the HLG test chart that contains column <paramref name="x" />.</para>
    /// </summary>
    /// <remarks>
    ///     <para>划分与 <see cref="GenerateHlgTestChart" /> 写入每个像素时使用的公式一致；可用于定位截屏采样点。</para>
    ///     <para>The split matches the formula <see cref="GenerateHlgTestChart" /> applies to every pixel. Use it to locate screenshot sample points.</para>
    /// </remarks>
    /// <param name="x">
    ///     <para>像素列索引，从 0 开始。</para>
    ///     <para>Zero-based pixel column index.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>该列所属的灰阶索引。</para>
    ///     <para>The step index containing that column.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽度不为正，或列索引越界。</para>
    ///     <para>The width is not positive, or the column index is out of range.</para>
    /// </exception>
    public static int GetHlgStepIndex(int x, int width)
    {
        ValidateColumn(x, width);
        return GetBandIndex(x, HlgStepCount, width);
    }

    /// <summary>
    ///     <para>返回 PQ 阶梯图与 HLG 测试图底区中列 <paramref name="x" /> 所属的色块索引（0..<see cref="HdrColorPatchCount" />-1）。</para>
    ///     <para>Returns the color patch index (0..<see cref="HdrColorPatchCount" />-1) of the bottom region of the PQ step chart and the HLG test chart that contains column <paramref name="x" />.</para>
    /// </summary>
    /// <remarks>
    ///     <para>色块数不能整除宽度时，跨越色块边界的 2x2 块的色度采样为相邻两块的平均值；验证颜色应采样与相邻列同属一个色块的偶数像素列。</para>
    ///     <para>When the patch count does not divide the width, the chroma sample of a 2x2 block straddling a patch boundary averages the two neighboring patches; sample an even column whose neighbor lies in the same patch to verify colors.</para>
    /// </remarks>
    /// <param name="x">
    ///     <para>像素列索引，从 0 开始。</para>
    ///     <para>Zero-based pixel column index.</para>
    /// </param>
    /// <param name="width">
    ///     <para>图案像素宽度，必须大于 0。</para>
    ///     <para>Pattern width in pixels; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>该列所属的色块索引。</para>
    ///     <para>The color patch index containing that column.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽度不为正，或列索引越界。</para>
    ///     <para>The width is not positive, or the column index is out of range.</para>
    /// </exception>
    public static int GetHdrColorPatchIndex(int x, int width)
    {
        ValidateColumn(x, width);
        return GetBandIndex(x, HdrColorPatchCount, width);
    }

    /// <summary>
    ///     <para>
    ///         创建 PQ 阶梯图的推荐帧描述符：BT.2020 色域与矩阵、PQ 传输函数、Limited 范围，
    ///         并携带母版峰值 10000 nits、MaxCLL 10000 nits 以及按帧尺寸布局解析计算的 MaxFALL。
    ///     </para>
    ///     <para>
    ///         Creates the recommended frame descriptor for the PQ step chart: BT.2020 primaries and matrix, PQ transfer function, limited range,
    ///         carrying HDR metadata with a 10000-nit mastering peak, a 10000-nit MaxCLL, and a MaxFALL derived analytically from the frame layout.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         方法只构造描述符不做校验；默认尺寸 1280×720，推荐传入 10-bit 格式（<see cref="PixelFormat.Yuv420P10Le" /> 或 <see cref="PixelFormat.P010" />）。
    ///         MaxCLL 等于峰值阶梯 <c>10000</c> nits。MaxFALL 按帧内各像素线性亮度 <c>max(R,G,B)</c> 的平均值定义，
    ///         由条带列数与顶区/底区行数直接推导，不依赖像素编码；默认 1280×720 下约为 <c>1232</c> nits。
    ///     </para>
    ///     <para>
    ///         The method only builds the descriptor without validating it; the default size is 1280×720 and a 10-bit format
    ///         (<see cref="PixelFormat.Yuv420P10Le" /> or <see cref="PixelFormat.P010" />) is recommended.
    ///         MaxCLL equals the peak step of <c>10000</c> nits. MaxFALL is defined as the frame average of the per-pixel linear
    ///         <c>max(R,G,B)</c> and is derived directly from the band column counts and the top/bottom row counts without decoding pixels;
    ///         at the default 1280×720 it is about <c>1232</c> nits.
    ///     </para>
    /// </remarks>
    /// <param name="pixelFormat">
    ///     <para>帧的像素格式。</para>
    ///     <para>Pixel format of the frame.</para>
    /// </param>
    /// <param name="width">
    ///     <para>帧宽度（像素），默认 1280。</para>
    ///     <para>Frame width in pixels, 1280 by default.</para>
    /// </param>
    /// <param name="height">
    ///     <para>帧高度（像素），默认 720。</para>
    ///     <para>Frame height in pixels, 720 by default.</para>
    /// </param>
    /// <returns>
    ///     <para>与 <see cref="GeneratePqStepChart" /> 内容自洽的帧描述符。</para>
    ///     <para>A frame descriptor consistent with the content produced by <see cref="GeneratePqStepChart" />.</para>
    /// </returns>
    public static VideoFrameDescriptor CreatePqStepChartDescriptor(PixelFormat pixelFormat, int width = 1280, int height = 720) =>
        new(width, height, pixelFormat, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited,
            new HdrMetadata(10000f, 0f, 10000f, (float)ComputePqStepChartMaxFall(width, height)));

    /// <summary>
    ///     <para>创建 HLG 测试图的推荐帧描述符：BT.2020 色域与矩阵、HLG 传输函数、Limited 范围，不携带 HDR 静态元数据。</para>
    ///     <para>Creates the recommended frame descriptor for the HLG test chart: BT.2020 primaries and matrix, HLG transfer function, limited range, and no HDR static metadata.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         方法只构造描述符不做校验；默认尺寸 1280×720，推荐传入 10-bit 格式（<see cref="PixelFormat.Yuv420P10Le" /> 或 <see cref="PixelFormat.P010" />）。
    ///     </para>
    ///     <para>
    ///         The method only builds the descriptor without validating it; the default size is 1280×720 and a 10-bit format
    ///         (<see cref="PixelFormat.Yuv420P10Le" /> or <see cref="PixelFormat.P010" />) is recommended.
    ///     </para>
    /// </remarks>
    /// <param name="pixelFormat">
    ///     <para>帧的像素格式。</para>
    ///     <para>Pixel format of the frame.</para>
    /// </param>
    /// <param name="width">
    ///     <para>帧宽度（像素），默认 1280。</para>
    ///     <para>Frame width in pixels, 1280 by default.</para>
    /// </param>
    /// <param name="height">
    ///     <para>帧高度（像素），默认 720。</para>
    ///     <para>Frame height in pixels, 720 by default.</para>
    /// </param>
    /// <returns>
    ///     <para>与 <see cref="GenerateHlgTestChart" /> 内容自洽的帧描述符。</para>
    ///     <para>A frame descriptor consistent with the content produced by <see cref="GenerateHlgTestChart" />.</para>
    /// </returns>
    public static VideoFrameDescriptor CreateHlgTestChartDescriptor(PixelFormat pixelFormat, int width = 1280, int height = 720) =>
        new(width, height, pixelFormat, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Hlg, ColorRange.Limited);

    /// <summary>
    ///     <para>在调用方提供的平面缓冲区中生成 SMPTE 彩条与底区灰阶的 YUV 测试帧（零堆分配）。</para>
    ///     <para>Generates a SMPTE color bars and bottom gray ramp YUV test frame into caller-provided plane buffers without heap allocations.</para>
    /// </summary>
    /// <param name="descriptor">
    ///     <para>目标帧尺寸、像素格式、色彩矩阵与范围描述。</para>
    ///     <para>Target frame dimensions, pixel format, color matrix, and color range descriptor.</para>
    /// </param>
    /// <param name="plane0">
    ///     <para>平面 0（亮度 Y）输出缓冲区。</para>
    ///     <para>Plane 0 (luma Y) destination buffer.</para>
    /// </param>
    /// <param name="stride0">
    ///     <para>平面 0 的行步长（字节），允许大于有效行宽；行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 0 row stride in bytes; may exceed active row bytes without modifying trailing padding bytes.</para>
    /// </param>
    /// <param name="plane1">
    ///     <para>平面 1（U 平面或交错 UV 平面）输出缓冲区。</para>
    ///     <para>Plane 1 (U plane or interleaved UV plane) destination buffer.</para>
    /// </param>
    /// <param name="stride1">
    ///     <para>平面 1 的行步长（字节），行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 1 row stride in bytes; trailing padding bytes are never modified.</para>
    /// </param>
    /// <param name="plane2">
    ///     <para>平面 2（V 平面）输出缓冲区；2 平面格式可保持默认值。</para>
    ///     <para>Plane 2 (V plane) destination buffer; may remain default for two-plane formats.</para>
    /// </param>
    /// <param name="stride2">
    ///     <para>平面 2 的行步长（字节）；2 平面格式可保持为 0。</para>
    ///     <para>Plane 2 row stride in bytes; may remain 0 for two-plane formats.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧描述符无效，或任一有效平面的行步长小于其有效行字节数。</para>
    ///     <para>The descriptor is invalid, or any active plane stride is smaller than its active row byte count.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>任一有效平面的目标缓冲区容量不足。</para>
    ///     <para>Any active plane destination buffer is too small.</para>
    /// </exception>
    public static void GenerateSmpteBars(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2 = default, int stride2 = 0)
    {
        ValidatePlaneBuffers(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);

        const int rampCount = 4;

        Span<ushort> barY  = stackalloc ushort[SmpteBarCount];
        Span<ushort> barCb = stackalloc ushort[SmpteBarCount];
        Span<ushort> barCr = stackalloc ushort[SmpteBarCount];
        Span<ushort> rampY  = stackalloc ushort[rampCount];
        Span<ushort> rampCb = stackalloc ushort[rampCount];
        Span<ushort> rampCr = stackalloc ushort[rampCount];

        for (int i = 0; i < SmpteBarCount; i++)
            (barY[i], barCb[i], barCr[i]) = EncodeNonLinearRgb(descriptor, GetSmpteBarRgb(i));

        for (int i = 0; i < rampCount; i++)
            (rampY[i], rampCb[i], rampCr[i]) = EncodeNonLinearRgb(descriptor, GetSmpteRampRgb(i));

        WriteBandedYuvFrame(descriptor, plane0, stride0, plane1, stride1, plane2, stride2,
                            barY, barCb, barCr, rampY, rampCb, rampCr);
    }

    /// <summary>
    ///     <para>
    ///         在调用方提供的平面缓冲区中生成 PQ 阶梯 YUV 测试帧（零堆分配）：
    ///         顶区为 14 阶中性灰 PQ 亮度阶梯（0–10000 nits），底区为 7 个 1000 nits 的高饱和色块。
    ///     </para>
    ///     <para>
    ///         Generates a PQ step chart YUV test frame into caller-provided plane buffers without heap allocations:
    ///         a 14-step neutral gray PQ luminance ramp (0–10000 nits) on top and seven highly saturated 1000-nit color patches at the bottom.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         顶区从左到右依次为 <see cref="PqStepLuminances" /> 列出的 14 阶亮度，经 <see cref="ColorPipelineMath.PqOetf(float)" />
    ///         编码为三通道相等的 R'G'B'；底区 7 个色块依次为白、黄、青、绿、品红、红、蓝，各激活通道为 <see cref="PqColorPatchNits" />。
    ///         非线性 R'G'B' 随后按 <paramref name="descriptor" /> 的色彩矩阵、量化范围与位深编码为 Y'CbCr。
    ///         帧内容按 PQ 编码，描述符需声明 <see cref="TransferFunction.Pq" /> 才与内容自洽，推荐直接使用
    ///         <see cref="CreatePqStepChartDescriptor" />；像素到阶梯的归属可用 <see cref="GetPqStepIndex" /> 反查。
    ///     </para>
    ///     <para>
    ///         The top region lists the 14 luminance steps of <see cref="PqStepLuminances" /> from left to right, each encoded by
    ///         <see cref="ColorPipelineMath.PqOetf(float)" /> into equal R'G'B' components; the bottom region holds white, yellow, cyan,
    ///         green, magenta, red, and blue patches whose active channels sit at <see cref="PqColorPatchNits" />.
    ///         The non-linear R'G'B' values are then encoded to Y'CbCr with the color matrix, quantized range, and bit depth of
    ///         <paramref name="descriptor" />. The content is PQ-encoded, so the descriptor must declare
    ///         <see cref="TransferFunction.Pq" /> to be consistent with it; <see cref="CreatePqStepChartDescriptor" /> is the
    ///         recommended shortcut, and <see cref="GetPqStepIndex" /> resolves the step that owns a pixel.
    ///     </para>
    ///     <para>
    ///         帧宽度必须不小于 <see cref="PqStepCount" />（14）像素，高度必须不小于 4 像素：前者保证 14 阶阶梯与底区 7 个色块每个至少占 1 列，
    ///         后者保证顶区与底区各至少占 1 行（高度为 2 时整帧都是顶区，底区色块没有行可写）。不满足时拒绝生成，不会静默丢弃任何阶梯或色块。
    ///     </para>
    ///     <para>
    ///         The frame width must be at least <see cref="PqStepCount" /> (14) pixels and the height at least 4 pixels: the former guarantees
    ///         every one of the 14 steps and the 7 bottom color patches occupies at least one column, the latter that the top and bottom regions
    ///         each occupy at least one row (at a height of 2 the whole frame is the top region and no row remains for the bottom patches).
    ///         Smaller frames are rejected; no step or color patch is ever dropped silently.
    ///     </para>
    /// </remarks>
    /// <param name="descriptor">
    ///     <para>目标帧尺寸、像素格式、色彩矩阵与范围描述。</para>
    ///     <para>Target frame dimensions, pixel format, color matrix, and color range descriptor.</para>
    /// </param>
    /// <param name="plane0">
    ///     <para>平面 0（亮度 Y）输出缓冲区。</para>
    ///     <para>Plane 0 (luma Y) destination buffer.</para>
    /// </param>
    /// <param name="stride0">
    ///     <para>平面 0 的行步长（字节），允许大于有效行宽；行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 0 row stride in bytes; may exceed active row bytes without modifying trailing padding bytes.</para>
    /// </param>
    /// <param name="plane1">
    ///     <para>平面 1（U 平面或交错 UV 平面）输出缓冲区。</para>
    ///     <para>Plane 1 (U plane or interleaved UV plane) destination buffer.</para>
    /// </param>
    /// <param name="stride1">
    ///     <para>平面 1 的行步长（字节），行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 1 row stride in bytes; trailing padding bytes are never modified.</para>
    /// </param>
    /// <param name="plane2">
    ///     <para>平面 2（V 平面）输出缓冲区；2 平面格式可保持默认值。</para>
    ///     <para>Plane 2 (V plane) destination buffer; may remain default for two-plane formats.</para>
    /// </param>
    /// <param name="stride2">
    ///     <para>平面 2 的行步长（字节）；2 平面格式可保持为 0。</para>
    ///     <para>Plane 2 row stride in bytes; may remain 0 for two-plane formats.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧描述符无效，任一有效平面的行步长小于其有效行字节数，或帧宽度小于 <see cref="PqStepCount" />、高度小于 4 而无法让每个阶梯与色块至少占 1 列、底区至少占 1 行。</para>
    ///     <para>The descriptor is invalid, any active plane stride is smaller than its active row byte count, or the frame width is below <see cref="PqStepCount" /> or the height below 4 so that every step and color patch cannot occupy at least one column and the bottom region at least one row.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>任一有效平面的目标缓冲区容量不足。</para>
    ///     <para>Any active plane destination buffer is too small.</para>
    /// </exception>
    public static void GeneratePqStepChart(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2 = default, int stride2 = 0)
    {
        ValidatePlaneBuffers(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);
        ValidateHdrChartSize(descriptor.Width, descriptor.Height, PqStepCount, "PQ step chart");

        Span<ushort> stepY   = stackalloc ushort[PqStepCount];
        Span<ushort> stepCb  = stackalloc ushort[PqStepCount];
        Span<ushort> stepCr  = stackalloc ushort[PqStepCount];
        Span<ushort> patchY  = stackalloc ushort[HdrColorPatchCount];
        Span<ushort> patchCb = stackalloc ushort[HdrColorPatchCount];
        Span<ushort> patchCr = stackalloc ushort[HdrColorPatchCount];

        ReadOnlySpan<float> luminances = PqStepLuminances;
        for (int i = 0; i < PqStepCount; i++)
        {
            float pqCode = ColorPipelineMath.PqOetf(luminances[i]);
            (stepY[i], stepCb[i], stepCr[i]) = EncodeNonLinearRgb(descriptor, new Vector3(pqCode, pqCode, pqCode));
        }

        for (int i = 0; i < HdrColorPatchCount; i++)
        {
            Vector3 nits = GetPqColorPatchLinearNits(i);
            (patchY[i], patchCb[i], patchCr[i]) = EncodeNonLinearRgb(
                descriptor, new Vector3(ColorPipelineMath.PqOetf(nits.X), ColorPipelineMath.PqOetf(nits.Y), ColorPipelineMath.PqOetf(nits.Z)));
        }

        WriteBandedYuvFrame(descriptor, plane0, stride0, plane1, stride1, plane2, stride2,
                            stepY, stepCb, stepCr, patchY, patchCb, patchCr);
    }

    /// <summary>
    ///     <para>
    ///         在调用方提供的平面缓冲区中生成 HLG 测试 YUV 测试帧（零堆分配）：
    ///         顶区为 10 阶场景线性光灰阶，底区为 7 个场景线性光幅度 0.75 的 BT.2020 彩条。
    ///     </para>
    ///     <para>
    ///         Generates an HLG test YUV test frame into caller-provided plane buffers without heap allocations:
    ///         a 10-step scene-linear gray ramp on top and seven BT.2020 color bars at 0.75 scene-linear amplitude at the bottom.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         顶区从左到右依次为 <see cref="HlgStepSceneLinear" /> 列出的 10 阶场景线性光，经 <see cref="ColorPipelineMath.HlgOetf(float)" />
    ///         编码为三通道相等的信号；底区 7 个彩条依次为白、黄、青、绿、品红、红、蓝，各激活通道为 <see cref="HlgColorPatchAmplitude" />。
    ///         HLG 信号随后按 <paramref name="descriptor" /> 的色彩矩阵、量化范围与位深编码为 Y'CbCr。
    ///         帧内容按 HLG 编码，描述符需声明 <see cref="TransferFunction.Hlg" /> 才与内容自洽，推荐直接使用
    ///         <see cref="CreateHlgTestChartDescriptor" />；像素到灰阶的归属可用 <see cref="GetHlgStepIndex" /> 反查。
    ///     </para>
    ///     <para>
    ///         The top region lists the 10 scene-linear steps of <see cref="HlgStepSceneLinear" /> from left to right, each encoded by
    ///         <see cref="ColorPipelineMath.HlgOetf(float)" /> into a three-channel-equal signal; the bottom region holds white, yellow,
    ///         cyan, green, magenta, red, and blue bars whose active channels sit at <see cref="HlgColorPatchAmplitude" />.
    ///         The HLG signals are then encoded to Y'CbCr with the color matrix, quantized range, and bit depth of
    ///         <paramref name="descriptor" />. The content is HLG-encoded, so the descriptor must declare
    ///         <see cref="TransferFunction.Hlg" /> to be consistent with it; <see cref="CreateHlgTestChartDescriptor" /> is the
    ///         recommended shortcut, and <see cref="GetHlgStepIndex" /> resolves the step that owns a pixel.
    ///     </para>
    ///     <para>
    ///         帧宽度必须不小于 <see cref="HlgStepCount" />（10）像素，高度必须不小于 4 像素：前者同时覆盖 10 阶灰阶与底区 7 个彩条（每个至少占 1 列），
    ///         后者保证顶区与底区各至少占 1 行（高度为 2 时整帧都是顶区，底区彩条没有行可写）。不满足时拒绝生成，不会静默丢弃任何灰阶或彩条。
    ///     </para>
    ///     <para>
    ///         The frame width must be at least <see cref="HlgStepCount" /> (10) pixels and the height at least 4 pixels: the former covers both
    ///         the 10 gray steps and the 7 bottom color bars (each occupying at least one column), the latter guarantees the top and bottom regions
    ///         each occupy at least one row (at a height of 2 the whole frame is the top region and no row remains for the bottom bars).
    ///         Smaller frames are rejected; no step or color bar is ever dropped silently.
    ///     </para>
    /// </remarks>
    /// <param name="descriptor">
    ///     <para>目标帧尺寸、像素格式、色彩矩阵与范围描述。</para>
    ///     <para>Target frame dimensions, pixel format, color matrix, and color range descriptor.</para>
    /// </param>
    /// <param name="plane0">
    ///     <para>平面 0（亮度 Y）输出缓冲区。</para>
    ///     <para>Plane 0 (luma Y) destination buffer.</para>
    /// </param>
    /// <param name="stride0">
    ///     <para>平面 0 的行步长（字节），允许大于有效行宽；行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 0 row stride in bytes; may exceed active row bytes without modifying trailing padding bytes.</para>
    /// </param>
    /// <param name="plane1">
    ///     <para>平面 1（U 平面或交错 UV 平面）输出缓冲区。</para>
    ///     <para>Plane 1 (U plane or interleaved UV plane) destination buffer.</para>
    /// </param>
    /// <param name="stride1">
    ///     <para>平面 1 的行步长（字节），行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 1 row stride in bytes; trailing padding bytes are never modified.</para>
    /// </param>
    /// <param name="plane2">
    ///     <para>平面 2（V 平面）输出缓冲区；2 平面格式可保持默认值。</para>
    ///     <para>Plane 2 (V plane) destination buffer; may remain default for two-plane formats.</para>
    /// </param>
    /// <param name="stride2">
    ///     <para>平面 2 的行步长（字节）；2 平面格式可保持为 0。</para>
    ///     <para>Plane 2 row stride in bytes; may remain 0 for two-plane formats.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧描述符无效，任一有效平面的行步长小于其有效行字节数，或帧宽度小于 <see cref="HlgStepCount" />、高度小于 4 而无法让每个灰阶与彩条至少占 1 列、底区至少占 1 行。</para>
    ///     <para>The descriptor is invalid, any active plane stride is smaller than its active row byte count, or the frame width is below <see cref="HlgStepCount" /> or the height below 4 so that every step and color bar cannot occupy at least one column and the bottom region at least one row.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>任一有效平面的目标缓冲区容量不足。</para>
    ///     <para>Any active plane destination buffer is too small.</para>
    /// </exception>
    public static void GenerateHlgTestChart(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2 = default, int stride2 = 0)
    {
        ValidatePlaneBuffers(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);
        ValidateHdrChartSize(descriptor.Width, descriptor.Height, HlgStepCount, "HLG test chart");

        Span<ushort> stepY   = stackalloc ushort[HlgStepCount];
        Span<ushort> stepCb  = stackalloc ushort[HlgStepCount];
        Span<ushort> stepCr  = stackalloc ushort[HlgStepCount];
        Span<ushort> patchY  = stackalloc ushort[HdrColorPatchCount];
        Span<ushort> patchCb = stackalloc ushort[HdrColorPatchCount];
        Span<ushort> patchCr = stackalloc ushort[HdrColorPatchCount];

        ReadOnlySpan<float> steps = HlgStepSceneLinear;
        for (int i = 0; i < HlgStepCount; i++)
        {
            float hlgSignal = ColorPipelineMath.HlgOetf(steps[i]);
            (stepY[i], stepCb[i], stepCr[i]) = EncodeNonLinearRgb(descriptor, new Vector3(hlgSignal, hlgSignal, hlgSignal));
        }

        for (int i = 0; i < HdrColorPatchCount; i++)
        {
            Vector3 sceneLinear = GetHlgColorPatchSceneLinear(i);
            (patchY[i], patchCb[i], patchCr[i]) = EncodeNonLinearRgb(
                descriptor, new Vector3(ColorPipelineMath.HlgOetf(sceneLinear.X), ColorPipelineMath.HlgOetf(sceneLinear.Y), ColorPipelineMath.HlgOetf(sceneLinear.Z)));
        }

        WriteBandedYuvFrame(descriptor, plane0, stride0, plane1, stride1, plane2, stride2,
                            stepY, stepCb, stepCr, patchY, patchCb, patchCr);
    }

    /// <summary>
    ///     <para>在调用方提供的平面缓冲区中生成含多角度斜线、网格与同心圆的中性灰阶 YUV 测试帧（零堆分配）。</para>
    ///     <para>Generates a neutral-chroma YUV test frame with multi-angle diagonal lines, grid lines, and concentric circles without heap allocations.</para>
    /// </summary>
    /// <param name="descriptor">
    ///     <para>目标帧尺寸、像素格式、色彩矩阵与范围描述。</para>
    ///     <para>Target frame dimensions, pixel format, color matrix, and color range descriptor.</para>
    /// </param>
    /// <param name="plane0">
    ///     <para>平面 0（亮度 Y）输出缓冲区。</para>
    ///     <para>Plane 0 (luma Y) destination buffer.</para>
    /// </param>
    /// <param name="stride0">
    ///     <para>平面 0 的行步长（字节），行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 0 row stride in bytes; trailing padding bytes are never modified.</para>
    /// </param>
    /// <param name="plane1">
    ///     <para>平面 1（U 平面或交错 UV 平面）输出缓冲区。</para>
    ///     <para>Plane 1 (U plane or interleaved UV plane) destination buffer.</para>
    /// </param>
    /// <param name="stride1">
    ///     <para>平面 1 的行步长（字节），行尾对齐填充字节不会被修改。</para>
    ///     <para>Plane 1 row stride in bytes; trailing padding bytes are never modified.</para>
    /// </param>
    /// <param name="plane2">
    ///     <para>平面 2（V 平面）输出缓冲区；2 平面格式可保持默认值。</para>
    ///     <para>Plane 2 (V plane) destination buffer; may remain default for two-plane formats.</para>
    /// </param>
    /// <param name="stride2">
    ///     <para>平面 2 的行步长（字节）；2 平面格式可保持为 0。</para>
    ///     <para>Plane 2 row stride in bytes; may remain 0 for two-plane formats.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>帧描述符无效，或任一有效平面的行步长小于其有效行字节数。</para>
    ///     <para>The descriptor is invalid, or any active plane stride is smaller than its active row byte count.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>任一有效平面的目标缓冲区容量不足。</para>
    ///     <para>Any active plane destination buffer is too small.</para>
    /// </exception>
    public static void GenerateDiagonalGrid(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2 = default, int stride2 = 0)
    {
        ValidatePlaneBuffers(descriptor, plane0, stride0, plane1, stride1, plane2, stride2);

        int  bitDepth = descriptor.BitDepth;
        bool is10Bit  = bitDepth == 10;

        (ushort bgYCode, ushort neutralCb, ushort neutralCr) =
            ColorPipelineMath.RgbToYuvCode(0.12f, 0.12f, 0.12f, descriptor.ColorMatrix, descriptor.ColorRange, bitDepth);
        (ushort gridYCode, _, _) =
            ColorPipelineMath.RgbToYuvCode(0.38f, 0.38f, 0.38f, descriptor.ColorMatrix, descriptor.ColorRange, bitDepth);
        (ushort lineYCode, _, _) =
            ColorPipelineMath.RgbToYuvCode(0.95f, 0.95f, 0.95f, descriptor.ColorMatrix, descriptor.ColorRange, bitDepth);

        ushort bgY   = is10Bit ? ColorPipelineMath.Encode10BitStorage(bgYCode, descriptor.PixelFormat) : bgYCode;
        ushort gridY = is10Bit ? ColorPipelineMath.Encode10BitStorage(gridYCode, descriptor.PixelFormat) : gridYCode;
        ushort lineY = is10Bit ? ColorPipelineMath.Encode10BitStorage(lineYCode, descriptor.PixelFormat) : lineYCode;

        (float sin15, float cos15) = MathF.SinCos(15f * MathF.PI / 180f);
        (float sin30, float cos30) = MathF.SinCos(30f * MathF.PI / 180f);
        (float sin45, float cos45) = MathF.SinCos(45f * MathF.PI / 180f);

        int   width           = descriptor.Width;
        int   height          = descriptor.Height;
        int   leftZoneEnd     = width / 3;
        int   middleZoneEnd   = width * 2 / 3;
        float centerX         = (width - 1) * 0.5f;
        float centerY         = (height - 1) * 0.5f;
        int   rowBytes0       = descriptor.GetPlaneRowBytes(0);

        const float linePeriod      = 16f;
        const float ringStep        = 20f;
        const float strokeHalfWidth = 0.55f;

        for (int y = 0; y < height; y++)
        {
            Span<byte> row      = plane0.Slice(y * stride0, rowBytes0);
            bool       isBorderY = y == 0 || y == height - 1;
            bool       isGridY   = (y & 15) == 0;
            float      dy        = y - centerY;
            float      dySquared = dy * dy;

            for (int x = 0; x < width; x++)
            {
                ushort sample;
                if (isBorderY || x == 0 || x == width - 1)
                {
                    sample = lineY;
                }
                else
                {
                    float sinA;
                    float cosA;
                    if (x < leftZoneEnd)
                    {
                        sinA = sin15;
                        cosA = cos15;
                    }
                    else if (x < middleZoneEnd)
                    {
                        sinA = sin30;
                        cosA = cos30;
                    }
                    else
                    {
                        sinA = sin45;
                        cosA = cos45;
                    }

                    float proj     = x * sinA - y * cosA;
                    float diagDist = MathF.Abs(proj - linePeriod * MathF.Round(proj / linePeriod));
                    float dx       = x - centerX;
                    float radius   = MathF.Sqrt(dx * dx + dySquared);
                    float ringDist = MathF.Abs(radius - ringStep * MathF.Round(radius / ringStep));

                    if (diagDist <= strokeHalfWidth || (radius >= 10f && ringDist <= strokeHalfWidth))
                        sample = lineY;
                    else if (isGridY || (x & 15) == 0)
                        sample = gridY;
                    else
                        sample = bgY;
                }

                if (is10Bit)
                    BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(x * 2, 2), sample);
                else
                    row[x] = (byte)sample;
            }
        }

        FillConstantChroma(descriptor, plane1, stride1, plane2, stride2, neutralCb, neutralCr);
    }

    // 14 阶亮度真值表。以静态只读数组存放并经属性返回只读视图：集合表达式直接返回 Span 依赖 JIT 展开
    // RuntimeHelpers.CreateSpan，Debug 构建下不会被展开，每次访问都有堆分配；数组形式在任何构建下访问都零分配。
    private static readonly float[] PqStepLuminanceTable =
    [
        0f, 1f, 5f, 10f, 25f, 50f, 100f, 203f, 400f, 600f, 1000f, 2000f, 4000f, 10000f,
    ];

    // 10 阶场景线性光真值表，存放方式与 PqStepLuminanceTable 相同。
    private static readonly float[] HlgStepSceneLinearTable =
    [
        0f, 0.02f, 0.05f, 0.1f, 0.2f, 0.35f, 0.5f, 0.7f, 0.85f, 1f,
    ];

    // 把"顶区 75% + 底区 25%、各自等宽竖条"的图案写入 4:2:0 平面。top*/bottom* 为各竖条的码值表：
    // Y 为可直接写入平面的 16-bit 存储值（P010 已左移 6 位），Cb/Cr 为位深范围内的有效码值；竖条数即表长。
    private static void WriteBandedYuvFrame(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2, int stride2,
        ReadOnlySpan<ushort> topY, ReadOnlySpan<ushort> topCb, ReadOnlySpan<ushort> topCr,
        ReadOnlySpan<ushort> bottomY, ReadOnlySpan<ushort> bottomCb, ReadOnlySpan<ushort> bottomCr)
    {
        int   width       = descriptor.Width;
        int   height      = descriptor.Height;
        int   topHeight   = GetHdrChartTopHeight(height);
        int   topBands    = topY.Length;
        int   bottomBands = bottomY.Length;
        bool  is10Bit     = descriptor.BitDepth == 10;
        int   rowBytes0   = descriptor.GetPlaneRowBytes(0);

        for (int y = 0; y < height; y++)
        {
            bool                 isTop   = y < topHeight;
            int                  bands   = isTop ? topBands : bottomBands;
            ReadOnlySpan<ushort> yTable  = isTop ? topY : bottomY;
            Span<byte>           row     = plane0.Slice(y * stride0, rowBytes0);

            if (is10Bit)
            {
                for (int x = 0; x < width; x++)
                    BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(x * 2, 2), yTable[GetBandIndex(x, bands, width)]);
            }
            else
            {
                for (int x = 0; x < width; x++)
                    row[x] = (byte)yTable[GetBandIndex(x, bands, width)];
            }
        }

        int chromaWidth     = descriptor.ChromaWidth;
        int chromaHeight    = descriptor.ChromaHeight;
        int topChromaHeight = topHeight / 2;
        int rowBytes1       = descriptor.GetPlaneRowBytes(1);
        int rowBytes2       = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        // 顶区高度为偶数，2x2 亮度块在垂直方向总处于同一区域，4 像素均值化简为水平相邻 2 像素的均值。
        for (int cy = 0; cy < chromaHeight; cy++)
        {
            bool                 isTop   = cy < topChromaHeight;
            int                  bands   = isTop ? topBands : bottomBands;
            ReadOnlySpan<ushort> cbTable = isTop ? topCb : bottomCb;
            ReadOnlySpan<ushort> crTable = isTop ? topCr : bottomCr;
            Span<byte>           row1    = plane1.Slice(cy * stride1, rowBytes1);
            Span<byte>           row2    = descriptor.PlaneCount == 3 ? plane2.Slice(cy * stride2, rowBytes2) : default;

            for (int cx = 0; cx < chromaWidth; cx++)
            {
                int    x0   = cx * 2;
                int    idx0 = GetBandIndex(x0, bands, width);
                int    idx1 = GetBandIndex(x0 + 1, bands, width);
                ushort cb   = idx0 == idx1 ? cbTable[idx0] : (ushort)((cbTable[idx0] + cbTable[idx1] + 1) >> 1);
                ushort cr   = idx0 == idx1 ? crTable[idx0] : (ushort)((crTable[idx0] + crTable[idx1] + 1) >> 1);

                WriteChromaSample(descriptor.PixelFormat, row1, row2, cx, cb, cr);
            }
        }
    }

    // 按描述符的色彩矩阵、量化范围与位深把单个非线性 R'G'B' 编码为 Y'CbCr；Y 返回可直接写入平面的 16-bit 存储值。
    private static (ushort YStorage, ushort Cb, ushort Cr) EncodeNonLinearRgb(VideoFrameDescriptor descriptor, Vector3 nonLinearRgb)
    {
        (ushort yCode, ushort cbCode, ushort crCode) =
            ColorPipelineMath.RgbToYuvCode(nonLinearRgb.X, nonLinearRgb.Y, nonLinearRgb.Z, descriptor.ColorMatrix, descriptor.ColorRange, descriptor.BitDepth);

        ushort yStorage = descriptor.BitDepth == 10 ? ColorPipelineMath.Encode10BitStorage(yCode, descriptor.PixelFormat) : yCode;
        return (yStorage, cbCode, crCode);
    }

    // 底区 7 个色块（白、黄、青、绿、品红、红、蓝）的 R'G'B' 0/1 掩码，顺序与 SMPTE 顶区彩条一致。
    private static Vector3 GetColorPatchMask(int index) => index switch
    {
        0 => new Vector3(1f, 1f, 1f),
        1 => new Vector3(1f, 1f, 0f),
        2 => new Vector3(0f, 1f, 1f),
        3 => new Vector3(0f, 1f, 0f),
        4 => new Vector3(1f, 0f, 1f),
        5 => new Vector3(1f, 0f, 0f),
        6 => new Vector3(0f, 0f, 1f),
        _ => throw new ArgumentOutOfRangeException(nameof(index), index, "Color patch index must be in the range [0, 6]."),
    };

    // HDR 测试图的最小尺寸契约：顶区每个阶梯/灰阶与底区每个色块至少占 1 列，底区至少占 1 行。宽度小于条带数时部分条带分不到列，
    // 高度为 2 时整帧都是顶区（见 ComputeTopRegionHeight），底区色块没有行可写；继续生成会静默丢弃这些条带，因此直接拒绝并指明最小尺寸。
    // 偶数高度下底区行数恒为偶数，"至少 1 行"即最小高度 4（顶区 2 行 + 底区 2 行）。
    private static void ValidateHdrChartSize(int width, int height, int topBandCount, string chartName)
    {
        const int minHeight    = 4;
        int       minBandCount = Math.Max(topBandCount, HdrColorPatchCount);

        if (width < minBandCount)
            throw new ArgumentOutOfRangeException("descriptor.Width", width,
                $"{chartName} requires a frame width of at least {minBandCount} pixels so that every step and color patch occupies at least one column.");

        if (height < minHeight)
            throw new ArgumentOutOfRangeException("descriptor.Height", height,
                $"{chartName} requires a frame height of at least {minHeight} pixels so that the top and bottom regions each occupy at least one row.");
    }

    // 顶区行数公式：约为高度的 75% 并向下取偶，高度为 2 时整帧都是顶区。生成器写入与 MaxFALL 的解析计算共用同一公式。
    private static int ComputeTopRegionHeight(int height) => height == 2 ? 2 : (height * 3 / 4) & ~1;

    // 按 CTA-861-G 附录 P 的 MaxFALL 定义计算 PQ 阶梯图的帧平均亮度：帧内各像素线性亮度 max(R,G,B) 的平均值（图案静止，各帧相同）。
    // 顶区每行的 max(R,G,B) 之和为各阶亮度乘其列数，底区 7 个色块的 max(R,G,B) 均为 PqColorPatchNits；只用列数与行数推导，不解码像素。
    private static double ComputePqStepChartMaxFall(int width, int height)
    {
        int topHeight = ComputeTopRegionHeight(height);

        double topRowSum = 0;
        for (int i = 0; i < PqStepCount; i++)
            topRowSum += PqStepLuminanceTable[i] * GetBandColumnCount(i, PqStepCount, width);

        double bottomRowSum = PqColorPatchNits * width;
        return (topRowSum * topHeight + bottomRowSum * (height - topHeight)) / ((double)width * height);
    }

    // 条带 index 在宽度 width 的帧中占有的像素列数，与 GetBandIndex 的归属公式互逆：列为 ceil(i·W/B)..ceil((i+1)·W/B)−1。
    private static int GetBandColumnCount(int index, int bandCount, int width) =>
        (int)(((long)(index + 1) * width + bandCount - 1) / bandCount - ((long)index * width + bandCount - 1) / bandCount);

    // 列 x 所属等宽竖条的索引；公开查询方法与生成器写入每个像素时共用同一公式。
    private static int GetBandIndex(int x, int bandCount, int width) => (int)((long)x * bandCount / width);

    private static void ValidateColumn(int x, int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        if ((uint)x >= (uint)width) throw new ArgumentOutOfRangeException(nameof(x), x, "The column index is outside the image.");
    }

    private static void ValidatePlaneBuffers(
        VideoFrameDescriptor descriptor,
        Span<byte> plane0, int stride0,
        Span<byte> plane1, int stride1,
        Span<byte> plane2, int stride2)
    {
        descriptor.Validate();

        ValidateSinglePlane(plane0, stride0, descriptor.GetPlaneRowBytes(0), descriptor.GetPlaneHeight(0), nameof(plane0), nameof(stride0));
        ValidateSinglePlane(plane1, stride1, descriptor.GetPlaneRowBytes(1), descriptor.GetPlaneHeight(1), nameof(plane1), nameof(stride1));

        if (descriptor.PlaneCount == 3)
            ValidateSinglePlane(plane2, stride2, descriptor.GetPlaneRowBytes(2), descriptor.GetPlaneHeight(2), nameof(plane2), nameof(stride2));
    }

    private static void ValidateSinglePlane(
        Span<byte> plane, int stride, int rowBytes, int planeHeight, string planeParamName, string strideParamName)
    {
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(strideParamName, stride, $"Plane stride must be at least {rowBytes} bytes.");

        long required = (long)stride * (planeHeight - 1) + rowBytes;
        if (plane.Length < required)
            throw new ArgumentException($"Plane buffer is too small; expected at least {required} bytes.", planeParamName);
    }

    private static void WriteChromaSample(
        PixelFormat format, Span<byte> row1, Span<byte> row2, int chromaX, ushort cbCode, ushort crCode)
    {
        switch (format)
        {
            case PixelFormat.Yuv420P:
                row1[chromaX] = (byte)cbCode;
                row2[chromaX] = (byte)crCode;
                break;

            case PixelFormat.Nv12:
            {
                int offset = chromaX * 2;
                row1[offset]     = (byte)cbCode;
                row1[offset + 1] = (byte)crCode;
                break;
            }

            case PixelFormat.Yuv420P10Le:
            {
                int offset = chromaX * 2;
                BinaryPrimitives.WriteUInt16LittleEndian(row1.Slice(offset, 2), cbCode);
                BinaryPrimitives.WriteUInt16LittleEndian(row2.Slice(offset, 2), crCode);
                break;
            }

            case PixelFormat.P010:
            {
                int offset = chromaX * 4;
                BinaryPrimitives.WriteUInt16LittleEndian(row1.Slice(offset, 2), ColorPipelineMath.Encode10BitStorage(cbCode, PixelFormat.P010));
                BinaryPrimitives.WriteUInt16LittleEndian(row1.Slice(offset + 2, 2), ColorPipelineMath.Encode10BitStorage(crCode, PixelFormat.P010));
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Undefined pixel format.");
        }
    }

    private static void FillConstantChroma(
        VideoFrameDescriptor descriptor,
        Span<byte> plane1, int stride1,
        Span<byte> plane2, int stride2,
        ushort cbCode, ushort crCode)
    {
        int chromaWidth  = descriptor.ChromaWidth;
        int chromaHeight = descriptor.ChromaHeight;
        int rowBytes1    = descriptor.GetPlaneRowBytes(1);
        int rowBytes2    = descriptor.PlaneCount == 3 ? descriptor.GetPlaneRowBytes(2) : 0;

        for (int cy = 0; cy < chromaHeight; cy++)
        {
            Span<byte> row1 = plane1.Slice(cy * stride1, rowBytes1);
            Span<byte> row2 = descriptor.PlaneCount == 3 ? plane2.Slice(cy * stride2, rowBytes2) : default;

            if (descriptor.PixelFormat == PixelFormat.Yuv420P)
            {
                row1.Fill((byte)cbCode);
                row2.Fill((byte)crCode);
                continue;
            }

            for (int cx = 0; cx < chromaWidth; cx++)
                WriteChromaSample(descriptor.PixelFormat, row1, row2, cx, cbCode, crCode);
        }
    }

    private static void ValidateSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
    }

    private static void ValidatePixel(int x, int y, int width, int height)
    {
        if ((uint)x >= (uint)width) throw new ArgumentOutOfRangeException(nameof(x), x, "The column index is outside the image.");
        if ((uint)y >= (uint)height) throw new ArgumentOutOfRangeException(nameof(y), y, "The row index is outside the image.");
    }

    private static void ValidateDestination(Span<ColorRgbLinear> destination, int width, int height)
    {
        long required = (long)width * height;
        if (destination.Length < required)
            throw new ArgumentException("The destination span is smaller than width * height pixels.", nameof(destination));
    }
}
