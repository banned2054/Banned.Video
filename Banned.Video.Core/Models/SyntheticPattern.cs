namespace Banned.Video.Core.Models;

/// <summary>
///     <para>合成测试图案中的象限标识，按屏幕坐标划分。</para>
///     <para>Quadrant identifier of the synthetic test pattern, expressed in screen coordinates.</para>
/// </summary>
public enum SyntheticQuadrant
{
    /// <summary>
    ///     <para>左上象限，对应红色。</para>
    ///     <para>Top-left quadrant, mapped to red.</para>
    /// </summary>
    TopLeft = 0,

    /// <summary>
    ///     <para>右上象限，对应绿色。</para>
    ///     <para>Top-right quadrant, mapped to green.</para>
    /// </summary>
    TopRight = 1,

    /// <summary>
    ///     <para>左下象限，对应蓝色。</para>
    ///     <para>Bottom-left quadrant, mapped to blue.</para>
    /// </summary>
    BottomLeft = 2,

    /// <summary>
    ///     <para>右下象限，对应白色。</para>
    ///     <para>Bottom-right quadrant, mapped to white.</para>
    /// </summary>
    BottomRight = 3,
}

/// <summary>
///     <para>线性光空间的三分量 RGB 颜色值，不做编码也不做量化。</para>
///     <para>Linear-light three-component RGB color value without encoding or quantization.</para>
/// </summary>
/// <remarks>
///     <para>分量允许超出 <c>[0, 1]</c>，以覆盖 HDR 线性亮度；该类型只描述数值，不携带色彩空间信息。</para>
///     <para>Components may exceed <c>[0, 1]</c> to cover HDR linear intensities; the type holds values only and carries no color space.</para>
/// </remarks>
public readonly struct ColorRgbLinear : IEquatable<ColorRgbLinear>
{
    /// <summary>
    ///     <para>使用指定的线性分量构造颜色值。</para>
    ///     <para>Constructs a color value from the specified linear components.</para>
    /// </summary>
    /// <param name="r">
    ///     <para>线性红色分量。</para>
    ///     <para>Linear red component.</para>
    /// </param>
    /// <param name="g">
    ///     <para>线性绿色分量。</para>
    ///     <para>Linear green component.</para>
    /// </param>
    /// <param name="b">
    ///     <para>线性蓝色分量。</para>
    ///     <para>Linear blue component.</para>
    /// </param>
    public ColorRgbLinear(float r, float g, float b)
    {
        R = r;
        G = g;
        B = b;
    }

    /// <summary>
    ///     <para>获取线性红色分量。</para>
    ///     <para>Gets the linear red component.</para>
    /// </summary>
    public float R { get; }

    /// <summary>
    ///     <para>获取线性绿色分量。</para>
    ///     <para>Gets the linear green component.</para>
    /// </summary>
    public float G { get; }

    /// <summary>
    ///     <para>获取线性蓝色分量。</para>
    ///     <para>Gets the linear blue component.</para>
    /// </summary>
    public float B { get; }

    /// <summary>
    ///     <para>判断另一颜色值的 R、G、B 三个分量是否与本值逐一相等，比较使用 <see cref="float" /> 的精确相等语义。</para>
    ///     <para>Determines whether the R, G and B components of another color equal this value exactly, using <see cref="float" /> exact equality.</para>
    /// </summary>
    /// <param name="other">
    ///     <para>待比较的颜色值。</para>
    ///     <para>The color value to compare with.</para>
    /// </param>
    /// <returns>
    ///     <para>三个分量全部精确相等时为 <see langword="true" />；<c>NaN</c> 分量按 <see cref="float.Equals(float)" /> 语义与自身相等。</para>
    ///     <para><see langword="true" /> when all three components are exactly equal; <c>NaN</c> components compare equal to themselves following <see cref="float.Equals(float)" /> semantics.</para>
    /// </returns>
    public bool Equals(ColorRgbLinear other) => R.Equals(other.R) && G.Equals(other.G) && B.Equals(other.B);

    /// <summary>
    ///     <para>判断另一对象是否为 <see cref="ColorRgbLinear" /> 且与本值精确相等。</para>
    ///     <para>Determines whether another object is a <see cref="ColorRgbLinear" /> that is exactly equal to this value.</para>
    /// </summary>
    /// <param name="obj">
    ///     <para>待比较的对象；类型不匹配或为 <see langword="null" /> 时返回 <see langword="false" />。</para>
    ///     <para>The object to compare with; returns <see langword="false" /> for a different type or <see langword="null" />.</para>
    /// </param>
    /// <returns>
    ///     <para>对象为分量完全相等的颜色值时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the object is a color value with all components equal.</para>
    /// </returns>
    public override bool Equals(object? obj) => obj is ColorRgbLinear other && Equals(other);

    /// <summary>
    ///     <para>获取与 <see cref="Equals(ColorRgbLinear)" /> 一致的哈希码；精确相等的两个颜色值产生相同哈希码。</para>
    ///     <para>Gets a hash code consistent with <see cref="Equals(ColorRgbLinear)" />; two exactly equal color values produce the same hash code.</para>
    /// </summary>
    /// <returns>
    ///     <para>由 R、G、B 三个分量组合而成的哈希码。</para>
    ///     <para>A hash code combined from the R, G and B components.</para>
    /// </returns>
    public override int GetHashCode() => HashCode.Combine(R, G, B);

    /// <summary>
    ///     <para>判断两个颜色值是否逐分量相等。</para>
    ///     <para>Determines whether two color values are component-wise equal.</para>
    /// </summary>
    /// <param name="left">
    ///     <para>左操作数。</para>
    ///     <para>Left operand.</para>
    /// </param>
    /// <param name="right">
    ///     <para>右操作数。</para>
    ///     <para>Right operand.</para>
    /// </param>
    /// <returns>
    ///     <para>逐分量相等时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when every component is equal.</para>
    /// </returns>
    public static bool operator ==(ColorRgbLinear left, ColorRgbLinear right) => left.Equals(right);

    /// <summary>
    ///     <para>判断两个颜色值是否存在分量差异。</para>
    ///     <para>Determines whether two color values differ in any component.</para>
    /// </summary>
    /// <param name="left">
    ///     <para>左操作数。</para>
    ///     <para>Left operand.</para>
    /// </param>
    /// <param name="right">
    ///     <para>右操作数。</para>
    ///     <para>Right operand.</para>
    /// </param>
    /// <returns>
    ///     <para>存在分量差异时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when any component differs.</para>
    /// </returns>
    public static bool operator !=(ColorRgbLinear left, ColorRgbLinear right) => !left.Equals(right);
}
