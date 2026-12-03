using System.Numerics;

namespace Banned.Video.Core.Models;

/// <summary>
///     <para>CPU 侧输入视频帧的像素内存布局格式。</para>
///     <para>Pixel memory layout format of a CPU-side input video frame.</para>
/// </summary>
public enum PixelFormat
{
    /// <summary>
    ///     <para>3 平面 8-bit 4:2:0 布局（Y、U、V 独立平面，每采样 1 字节）。</para>
    ///     <para>Three-plane 8-bit 4:2:0 layout (separate Y, U, and V planes at 1 byte per sample).</para>
    /// </summary>
    Yuv420P = 0,

    /// <summary>
    ///     <para>2 平面 8-bit 4:2:0 半平面布局（Y 平面与 UV 交错平面，每采样 1 字节）。</para>
    ///     <para>Two-plane 8-bit 4:2:0 semi-planar layout (Y plane and interleaved UV plane at 1 byte per sample).</para>
    /// </summary>
    Nv12 = 1,

    /// <summary>
    ///     <para>3 平面 10-bit 小端 4:2:0 布局（有效数据位于 16-bit 容器低 10 位，范围 <c>0..1023</c>）。</para>
    ///     <para>Three-plane 10-bit little-endian 4:2:0 layout (active data in the low 10 bits of a 16-bit container, range <c>0..1023</c>).</para>
    /// </summary>
    Yuv420P10Le = 2,

    /// <summary>
    ///     <para>2 平面 10-bit 小端 4:2:0 半平面布局（有效数据位于 16-bit 容器高 10 位，UV 交错存储）。</para>
    ///     <para>Two-plane 10-bit little-endian 4:2:0 semi-planar layout (active data in the high 10 bits of a 16-bit container with interleaved UV).</para>
    /// </summary>
    P010 = 3,
}

/// <summary>
///     <para>Y'CbCr 与 R'G'B' 之间转换所采用的 ITU-R 色彩矩阵标准。</para>
///     <para>ITU-R color matrix standard used for Y'CbCr to R'G'B' conversion.</para>
/// </summary>
public enum ColorMatrix
{
    /// <summary>
    ///     <para>ITU-R BT.601 标准色彩矩阵。</para>
    ///     <para>ITU-R BT.601 standard color matrix.</para>
    /// </summary>
    Bt601 = 0,

    /// <summary>
    ///     <para>ITU-R BT.709 高清标准色彩矩阵。</para>
    ///     <para>ITU-R BT.709 high-definition standard color matrix.</para>
    /// </summary>
    Bt709 = 1,

    /// <summary>
    ///     <para>ITU-R BT.2020 超高清广色域色彩矩阵。</para>
    ///     <para>ITU-R BT.2020 ultra-high-definition wide-gamut color matrix.</para>
    /// </summary>
    Bt2020 = 2,
}

/// <summary>
///     <para>视频信号所对应的三原色色域标准。</para>
///     <para>Color primaries standard associated with a video signal.</para>
/// </summary>
public enum ColorPrimaries
{
    /// <summary>
    ///     <para>ITU-R BT.601 标清色域。</para>
    ///     <para>ITU-R BT.601 standard-definition primaries.</para>
    /// </summary>
    Bt601 = 0,

    /// <summary>
    ///     <para>ITU-R BT.709 高清色域。</para>
    ///     <para>ITU-R BT.709 high-definition primaries.</para>
    /// </summary>
    Bt709 = 1,

    /// <summary>
    ///     <para>ITU-R BT.2020 超高清广色域。</para>
    ///     <para>ITU-R BT.2020 ultra-high-definition wide primaries.</para>
    /// </summary>
    Bt2020 = 2,
}

/// <summary>
///     <para>视频信号的光电传输特性（EOTF/OETF）标准。</para>
///     <para>Electro-optical transfer function standard of a video signal.</para>
/// </summary>
public enum TransferFunction
{
    /// <summary>
    ///     <para>标准 sRGB 传输函数。</para>
    ///     <para>Standard sRGB transfer function.</para>
    /// </summary>
    Srgb = 0,

    /// <summary>
    ///     <para>ITU-R BT.1886 参考显示器传输函数。</para>
    ///     <para>ITU-R BT.1886 reference display transfer function.</para>
    /// </summary>
    Bt1886 = 1,

    /// <summary>
    ///     <para>SMPTE ST.2084 感知量化（PQ）HDR 传输函数。</para>
    ///     <para>SMPTE ST.2084 Perceptual Quantizer (PQ) HDR transfer function.</para>
    /// </summary>
    Pq = 2,

    /// <summary>
    ///     <para>ITU-R BT.2100 混合对数伽马（HLG）HDR 传输函数。</para>
    ///     <para>ITU-R BT.2100 Hybrid Log-Gamma (HLG) HDR transfer function.</para>
    /// </summary>
    Hlg = 3,
}

/// <summary>
///     <para>视频分量的量化数值范围约定。</para>
///     <para>Quantized sample value range convention for video components.</para>
/// </summary>
public enum ColorRange
{
    /// <summary>
    ///     <para>受限（TV/Studio）范围（8-bit 亮度 <c>16..235</c>，10-bit 亮度 <c>64..940</c>）。</para>
    ///     <para>Limited (TV/Studio) range (8-bit luma <c>16..235</c>, 10-bit luma <c>64..940</c>).</para>
    /// </summary>
    Limited = 0,

    /// <summary>
    ///     <para>全（PC/Full）范围（8-bit <c>0..255</c>，10-bit <c>0..1023</c>）。</para>
    ///     <para>Full (PC) range (8-bit <c>0..255</c>, 10-bit <c>0..1023</c>).</para>
    /// </summary>
    Full = 1,
}

/// <summary>
///     <para>图像分辨率缩放采用的插值核滤镜类型。</para>
///     <para>Interpolation kernel filter used for image resolution scaling.</para>
/// </summary>
public enum ScalingFilter
{
    /// <summary>
    ///     <para>双线性插值缩放。</para>
    ///     <para>Bilinear interpolation scaling.</para>
    /// </summary>
    Bilinear = 0,

    /// <summary>
    ///     <para>Catmull-Rom 立方卷积（Bicubic）缩放。</para>
    ///     <para>Catmull-Rom cubic convolution (bicubic) scaling.</para>
    /// </summary>
    CatmullRom = 1,
}

/// <summary>
///     <para>预融合范围缩放系数后的 Y'CbCr 到 R'G'B' 仿射变换参数（3×3 行向量与 3 元偏移）。</para>
///     <para>Affine Y'CbCr-to-R'G'B' transform parameters with range scaling pre-folded (3x3 row vectors and 3-component offset).</para>
/// </summary>
/// <param name="Row0">
///     <para>输出 R' 分量对应的变换矩阵第 0 行。</para>
///     <para>Row 0 of the transform matrix producing the R' component.</para>
/// </param>
/// <param name="Row1">
///     <para>输出 G' 分量对应的变换矩阵第 1 行。</para>
///     <para>Row 1 of the transform matrix producing the G' component.</para>
/// </param>
/// <param name="Row2">
///     <para>输出 B' 分量对应的变换矩阵第 2 行。</para>
///     <para>Row 2 of the transform matrix producing the B' component.</para>
/// </param>
/// <param name="Offset">
///     <para>在乘以矩阵之前从归一化 Y'CbCr 中减去的电平偏移向量。</para>
///     <para>Level offset vector subtracted from normalized Y'CbCr before matrix multiplication.</para>
/// </param>
public readonly record struct YuvToRgbTransform(
    Vector3 Row0,
    Vector3 Row1,
    Vector3 Row2,
    Vector3 Offset)
{
    /// <summary>
    ///     <para>将归一化的 Y'CbCr 采样值变换为非线性的 R'G'B' 向量。</para>
    ///     <para>Transforms a normalized Y'CbCr sample into a non-linear R'G'B' vector.</para>
    /// </summary>
    /// <param name="yuvNormalized">
    ///     <para>各分量归一化到 <c>[0, 1]</c> 的 Y'CbCr 向量。</para>
    ///     <para>Y'CbCr vector with each component normalized to <c>[0, 1]</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>变换得到的未裁切 R'G'B' 向量。</para>
    ///     <para>The transformed unclamped R'G'B' vector.</para>
    /// </returns>
    public Vector3 Transform(Vector3 yuvNormalized)
    {
        Vector3 shifted = yuvNormalized - Offset;
        return new Vector3(Vector3.Dot(Row0, shifted),
                           Vector3.Dot(Row1, shifted),
                           Vector3.Dot(Row2, shifted));
    }
}
