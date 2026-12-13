using Banned.Video.Core.Models;
using System.Numerics;
using Vortice.Vulkan;

namespace Banned.Video.Vulkan.Models;

/// <summary>
///     <para>当前帧槽完成上传检查后提供给渲染器的平面描述符与转换参数快照。</para>
///     <para>Snapshot of plane descriptors and conversion parameters provided to the renderer after checking frame-slot upload state.</para>
/// </summary>
/// <param name="DescriptorSet">
///     <para>绑定当前帧槽全部 YUV 平面纹理的描述符集。</para>
///     <para>Descriptor set binding all YUV plane textures for the current frame slot.</para>
/// </param>
/// <param name="Descriptor">
///     <para>当前上传帧的尺寸、像素格式与色彩空间元数据。</para>
///     <para>Dimensions, pixel format, and color-space metadata of the uploaded frame.</para>
/// </param>
/// <param name="Transform">
///     <para>预计算并融合范围缩放的 Y'CbCr 到 R'G'B' 仿射变换参数。</para>
///     <para>Precomputed Y'CbCr-to-R'G'B' affine transform parameters with range scaling folded in.</para>
/// </param>
/// <param name="UsePackedFallback">
///     <para>是否使用 <c>R8G8_UNORM</c>/<c>R8G8B8A8_UNORM</c> 字节打包回退路径采样 10-bit 平面。</para>
///     <para>Whether 10-bit planes are sampled via the <c>R8G8_UNORM</c>/<c>R8G8B8A8_UNORM</c> byte-packed fallback path.</para>
/// </param>
/// <param name="UseManualChroma">
///     <para>是否在着色器中执行手动双线性色度插值（回退路径或设备缺少 16-bit 线性过滤时启用）。</para>
///     <para>Whether chroma interpolation is performed manually in the shader (enabled on fallback paths or when 16-bit linear filtering is unavailable).</para>
/// </param>
/// <param name="SampleScale">
///     <para>着色器将纹理采样值归一化到 <c>[0, 1]</c> 有效范围所需乘以的缩放系数。</para>
///     <para>Scale factor applied in the shader to normalize texture samples into the active <c>[0, 1]</c> range.</para>
/// </param>
/// <param name="ChromaOffsetUv">
///     <para>相对于居中采样的归一化色度坐标修正。</para>
///     <para>Normalized chroma coordinate correction relative to centered sampling.</para>
/// </param>
internal readonly record struct UploadFrameBinding(
    VkDescriptorSet      DescriptorSet,
    VideoFrameDescriptor Descriptor,
    YuvToRgbTransform    Transform,
    bool                 UsePackedFallback,
    bool                 UseManualChroma,
    float                SampleScale,
    Vector2              ChromaOffsetUv);
