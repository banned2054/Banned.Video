using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Core.Utils;
using NUnit.Framework.Constraints;
using System.Numerics;
using System.Reflection;

namespace Banned.Video.Tests;

/// <summary>
///     <para>核心契约单元测试，验证 <c>Banned.Video.Core</c> 公开接口与跨平台原生表面句柄语义。</para>
///     <para>Core contract unit tests verifying <c>Banned.Video.Core</c> public interfaces and cross-platform native surface handle semantics.</para>
/// </summary>
[TestFixture]
public sealed class CoreContractTests
{
    /// <summary>
    ///     <para>验证 <see cref="IVideoRenderEngine" /> 为公开接口。</para>
    ///     <para>Verifies that <see cref="IVideoRenderEngine" /> is a public interface.</para>
    /// </summary>
    [Test]
    public void IVideoRenderEngine_IsPublicInterface()
    {
        Type type = typeof(IVideoRenderEngine);

        Assert.That(type.IsInterface, Is.True);
        Assert.That(type.IsPublic, Is.True);
    }

    /// <summary>
    ///     <para>验证默认的 <see cref="NativeSurfaceHandle" /> 处于无效状态。</para>
    ///     <para>Verifies that a default <see cref="NativeSurfaceHandle" /> is invalid.</para>
    /// </summary>
    [Test]
    public void NativeSurfaceHandle_DefaultIsInvalid()
    {
        NativeSurfaceHandle handle = default;

        Assert.That(handle.Kind, Is.EqualTo(NativeSurfaceKind.None));
        Assert.That(handle.IsValid, Is.False);
    }

    /// <summary>
    ///     <para>验证 Win32 表面句柄要求非零的窗口句柄。</para>
    ///     <para>Verifies that a Win32 surface handle requires a non-zero window handle.</para>
    /// </summary>
    [Test]
    public void NativeSurfaceHandle_Win32RequiresNonZeroHwnd()
    {
        NativeSurfaceHandle valid   = NativeSurfaceHandle.FromWin32((nint)0x1234, (nint)0x5678);
        NativeSurfaceHandle invalid = NativeSurfaceHandle.FromWin32(nint.Zero, (nint)0x5678);

        Assert.That(valid.Kind, Is.EqualTo(NativeSurfaceKind.Win32));
        Assert.That(valid.IsValid, Is.True);
        Assert.That(invalid.IsValid, Is.False);
    }

    /// <summary>
    ///     <para>验证 Xlib 与 Wayland 表面句柄均要求主次句柄同时非零。</para>
    ///     <para>Verifies that both Xlib and Wayland surface handles require non-zero primary and secondary handles.</para>
    /// </summary>
    [Test]
    public void NativeSurfaceHandle_XlibAndWaylandRequireBothHandles()
    {
        Assert.That(NativeSurfaceHandle.FromXlib((nint)1, (nint)2).IsValid, Is.True);
        Assert.That(NativeSurfaceHandle.FromXlib((nint)1, nint.Zero).IsValid, Is.False);
        Assert.That(NativeSurfaceHandle.FromWayland((nint)1, (nint)2).IsValid, Is.True);
        Assert.That(NativeSurfaceHandle.FromWayland(nint.Zero, (nint)2).IsValid, Is.False);
    }

    /// <summary>
    ///     <para>验证 Android 与 MetalLayer 表面句柄要求非零的主句柄。</para>
    ///     <para>Verifies that Android and MetalLayer surface handles require a non-zero primary handle.</para>
    /// </summary>
    [Test]
    public void NativeSurfaceHandle_AndroidAndMetalLayerRequirePrimaryHandle()
    {
        Assert.That(NativeSurfaceHandle.FromAndroid((nint)0x100).IsValid, Is.True);
        Assert.That(NativeSurfaceHandle.FromAndroid(nint.Zero).IsValid, Is.False);
        Assert.That(NativeSurfaceHandle.FromMetalLayer((nint)0x200).IsValid, Is.True);
        Assert.That(NativeSurfaceHandle.FromMetalLayer(nint.Zero).IsValid, Is.False);
    }

    /// <summary>
    ///     <para>验证 4 种像素格式对应的 <see cref="VideoFrameDescriptor" /> 平面数量、位深、行字节数与紧凑大小计算。</para>
    ///     <para>Verifies plane count, bit depth, row byte count, and compact size calculations of <see cref="VideoFrameDescriptor" /> for all 4 pixel formats.</para>
    /// </summary>
    [Test]
    public void VideoFrameDescriptor_ComputesPlaneLayoutsForAllFormats()
    {
        const int width  = 16;
        const int height = 8;

        // Yuv420P: 3 平面 8-bit（16x8 + 8x4 + 8x4 = 192 B）
        VideoFrameDescriptor yuv420P = CreateDescriptor(width, height, PixelFormat.Yuv420P);
        Assert.That(() => yuv420P.Validate(), Throws.Nothing);
        Assert.That(yuv420P.PlaneCount, Is.EqualTo(3));
        Assert.That(yuv420P.BitDepth, Is.EqualTo(8));
        Assert.That(yuv420P.BytesPerSample, Is.EqualTo(1));
        Assert.That(yuv420P.GetPlaneRowBytes(0), Is.EqualTo(16));
        Assert.That(yuv420P.GetPlaneRowBytes(1), Is.EqualTo(8));
        Assert.That(yuv420P.GetPlaneRowBytes(2), Is.EqualTo(8));
        Assert.That(yuv420P.GetCompactPlaneSize(0), Is.EqualTo(128));
        Assert.That(yuv420P.GetCompactPlaneSize(1), Is.EqualTo(32));
        Assert.That(yuv420P.GetCompactPlaneSize(2), Is.EqualTo(32));
        Assert.That(yuv420P.GetCompactTotalBytes(), Is.EqualTo(192));

        // Nv12: 2 平面 8-bit（16x8 + 16x4 = 192 B）
        VideoFrameDescriptor nv12 = CreateDescriptor(width, height, PixelFormat.Nv12);
        Assert.That(() => nv12.Validate(), Throws.Nothing);
        Assert.That(nv12.PlaneCount, Is.EqualTo(2));
        Assert.That(nv12.BitDepth, Is.EqualTo(8));
        Assert.That(nv12.BytesPerSample, Is.EqualTo(1));
        Assert.That(nv12.GetPlaneRowBytes(0), Is.EqualTo(16));
        Assert.That(nv12.GetPlaneRowBytes(1), Is.EqualTo(16));
        Assert.That(nv12.GetCompactPlaneSize(0), Is.EqualTo(128));
        Assert.That(nv12.GetCompactPlaneSize(1), Is.EqualTo(64));
        Assert.That(nv12.GetCompactTotalBytes(), Is.EqualTo(192));

        // Yuv420P10Le: 3 平面 10-bit（32x8 + 16x4 + 16x4 = 384 B）
        VideoFrameDescriptor yuv420P10 = CreateDescriptor(width, height, PixelFormat.Yuv420P10Le);
        Assert.That(() => yuv420P10.Validate(), Throws.Nothing);
        Assert.That(yuv420P10.PlaneCount, Is.EqualTo(3));
        Assert.That(yuv420P10.BitDepth, Is.EqualTo(10));
        Assert.That(yuv420P10.BytesPerSample, Is.EqualTo(2));
        Assert.That(yuv420P10.GetPlaneRowBytes(0), Is.EqualTo(32));
        Assert.That(yuv420P10.GetPlaneRowBytes(1), Is.EqualTo(16));
        Assert.That(yuv420P10.GetPlaneRowBytes(2), Is.EqualTo(16));
        Assert.That(yuv420P10.GetCompactPlaneSize(0), Is.EqualTo(256));
        Assert.That(yuv420P10.GetCompactPlaneSize(1), Is.EqualTo(64));
        Assert.That(yuv420P10.GetCompactPlaneSize(2), Is.EqualTo(64));
        Assert.That(yuv420P10.GetCompactTotalBytes(), Is.EqualTo(384));

        // P010: 2 平面 10-bit（32x8 + 32x4 = 384 B）
        VideoFrameDescriptor p010 = CreateDescriptor(width, height, PixelFormat.P010);
        Assert.That(() => p010.Validate(), Throws.Nothing);
        Assert.That(p010.PlaneCount, Is.EqualTo(2));
        Assert.That(p010.BitDepth, Is.EqualTo(10));
        Assert.That(p010.BytesPerSample, Is.EqualTo(2));
        Assert.That(p010.GetPlaneRowBytes(0), Is.EqualTo(32));
        Assert.That(p010.GetPlaneRowBytes(1), Is.EqualTo(32));
        Assert.That(p010.GetCompactPlaneSize(0), Is.EqualTo(256));
        Assert.That(p010.GetCompactPlaneSize(1), Is.EqualTo(128));
        Assert.That(p010.GetCompactTotalBytes(), Is.EqualTo(384));
    }

    /// <summary>
    ///     <para>验证 <see cref="VideoFrameDescriptor" /> 对奇数宽高、非正尺寸、未定义枚举与越界平面索引抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Verifies <see cref="VideoFrameDescriptor" /> throws <see cref="ArgumentOutOfRangeException" /> for odd/non-positive dimensions, undefined enums, and out-of-range plane indices.</para>
    /// </summary>
    [Test]
    public void VideoFrameDescriptor_RejectsInvalidDimensionsEnumsAndPlaneIndices()
    {
        Assert.That(() => CreateDescriptor(15, 8, PixelFormat.Yuv420P).Validate(), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => CreateDescriptor(16, 7, PixelFormat.Nv12).Validate(), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => CreateDescriptor(0, 8, PixelFormat.Yuv420P).Validate(), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => CreateDescriptor(16, -2, PixelFormat.P010).Validate(), Throws.TypeOf<ArgumentOutOfRangeException>());

        Assert.That(() => CreateDescriptor(16, 8, (PixelFormat)99).Validate(), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => new VideoFrameDescriptor(16, 8, PixelFormat.Yuv420P, (ColorMatrix)99, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited).Validate(),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => new VideoFrameDescriptor(16, 8, PixelFormat.Yuv420P, ColorMatrix.Bt709, (ColorPrimaries)99, TransferFunction.Bt1886, ColorRange.Limited).Validate(),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => new VideoFrameDescriptor(16, 8, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, (TransferFunction)99, ColorRange.Limited).Validate(),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => new VideoFrameDescriptor(16, 8, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, (ColorRange)99).Validate(),
                    Throws.TypeOf<ArgumentOutOfRangeException>());

        VideoFrameDescriptor nv12 = CreateDescriptor(16, 8, PixelFormat.Nv12);
        Assert.That(() => nv12.GetPlaneRowBytes(2), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => nv12.GetPlaneRowBytes(-1), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    ///     <para>验证 <see cref="VideoFrameDescriptor" /> 的 GetPlaneWidth / GetPlaneHeight / GetPlaneRowBytes / GetCompactPlaneSize / GetCompactTotalBytes 在未先调用 <see cref="VideoFrameDescriptor.Validate" /> 时，对任意平面索引（含亮度与色度平面）的奇数宽高同样抛出精确类型的 <see cref="ArgumentOutOfRangeException" />，且 <see cref="ArgumentOutOfRangeException.ParamName" /> 与 <c>Validate</c> 一致。</para>
    ///     <para>Verifies GetPlaneWidth / GetPlaneHeight / GetPlaneRowBytes / GetCompactPlaneSize / GetCompactTotalBytes of <see cref="VideoFrameDescriptor" /> reject odd dimensions with an exact-type <see cref="ArgumentOutOfRangeException" /> for any plane index (luma and chroma) even without a prior <see cref="VideoFrameDescriptor.Validate" /> call, and that <see cref="ArgumentOutOfRangeException.ParamName" /> matches <c>Validate</c>.</para>
    /// </summary>
    /// <param name="width">
    ///     <para>测试帧宽度（正数，奇数时应被拒绝）。</para>
    ///     <para>Test frame width (positive; rejected when odd).</para>
    /// </param>
    /// <param name="height">
    ///     <para>测试帧高度（正数，奇数时应被拒绝）。</para>
    ///     <para>Test frame height (positive; rejected when odd).</para>
    /// </param>
    /// <param name="expectedParamName">
    ///     <para>预期异常的 <see cref="ArgumentOutOfRangeException.ParamName" />，与 <c>Validate</c> 的报告顺序一致（宽优先于高）。</para>
    ///     <para>Expected <see cref="ArgumentOutOfRangeException.ParamName" />, matching the <c>Validate</c> reporting order (width before height).</para>
    /// </param>
    [TestCase(15, 8, "Width")]
    [TestCase(16, 7, "Height")]
    [TestCase(15, 7, "Width")]
    public void VideoFrameDescriptor_PlaneGeometryRejectsOddDimensionsWithoutPriorValidate(int width, int height, string expectedParamName)
    {
        foreach (VideoFrameDescriptor descriptor in CreateAllFormatDescriptors(width, height))
        {
            // 遍历亮度与全部色度平面索引；每个断言独占一行，失败时堆栈行号即指向未拒绝奇数宽高的方法。
            for (int planeIndex = 0; planeIndex < descriptor.PlaneCount; planeIndex++)
            {
                Assert.That(() => descriptor.GetPlaneWidth(planeIndex), ThrowsEvenDimensionViolation(expectedParamName));
                Assert.That(() => descriptor.GetPlaneHeight(planeIndex), ThrowsEvenDimensionViolation(expectedParamName));
                Assert.That(() => descriptor.GetPlaneRowBytes(planeIndex), ThrowsEvenDimensionViolation(expectedParamName));
                Assert.That(() => descriptor.GetCompactPlaneSize(planeIndex), ThrowsEvenDimensionViolation(expectedParamName));
            }

            Assert.That(() => descriptor.GetCompactTotalBytes(), ThrowsEvenDimensionViolation(expectedParamName));

            // 基准：同样的奇数宽高经 Validate 拒绝时的异常形状必须与上面各方法一致（宽高均为奇数时先报宽）。
            Assert.That(() => descriptor.Validate(), ThrowsEvenDimensionViolation(expectedParamName));
        }
    }

    /// <summary>
    ///     <para>验证偶数宽高（含色度宽高为奇数的 6x10）下各像素格式的 <see cref="VideoFrameDescriptor.GetPlaneWidth(int)" />、<see cref="VideoFrameDescriptor.GetPlaneHeight(int)" /> 与 <see cref="VideoFrameDescriptor.GetCompactTotalBytes" /> 仍返回精确值。</para>
    ///     <para>Verifies <see cref="VideoFrameDescriptor.GetPlaneWidth(int)" />, <see cref="VideoFrameDescriptor.GetPlaneHeight(int)" />, and <see cref="VideoFrameDescriptor.GetCompactTotalBytes" /> still return exact values for even dimensions (including 6x10 whose chroma dimensions are odd) across all pixel formats.</para>
    /// </summary>
    /// <param name="format">
    ///     <para>测试像素格式。</para>
    ///     <para>Pixel format under test.</para>
    /// </param>
    /// <param name="width">
    ///     <para>测试帧宽度（正偶数）。</para>
    ///     <para>Test frame width (positive even integer).</para>
    /// </param>
    /// <param name="height">
    ///     <para>测试帧高度（正偶数）。</para>
    ///     <para>Test frame height (positive even integer).</para>
    /// </param>
    /// <param name="expectedTotalBytes">
    ///     <para>该尺寸与格式下整帧紧凑布局的总字节数。</para>
    ///     <para>Total compact byte count of the whole frame at this size and format.</para>
    /// </param>
    [TestCase(PixelFormat.Yuv420P, 16, 8, 192)]
    [TestCase(PixelFormat.Nv12, 16, 8, 192)]
    [TestCase(PixelFormat.Yuv420P10Le, 16, 8, 384)]
    [TestCase(PixelFormat.P010, 16, 8, 384)]
    [TestCase(PixelFormat.Yuv420P, 6, 10, 90)]
    [TestCase(PixelFormat.Nv12, 6, 10, 90)]
    [TestCase(PixelFormat.Yuv420P10Le, 6, 10, 180)]
    [TestCase(PixelFormat.P010, 6, 10, 180)]
    public void VideoFrameDescriptor_PlaneGeometryStaysExactForEvenSizes(PixelFormat format, int width, int height, int expectedTotalBytes)
    {
        VideoFrameDescriptor descriptor = CreateDescriptor(width, height, format);

        Assert.That(descriptor.GetPlaneWidth(0), Is.EqualTo(width));
        Assert.That(descriptor.GetPlaneHeight(0), Is.EqualTo(height));

        // 色度宽高为源宽高的一半；源宽高为偶数即合法，色度宽高允许为奇数（6x10 -> 3x5）。
        for (int planeIndex = 1; planeIndex < descriptor.PlaneCount; planeIndex++)
        {
            Assert.That(descriptor.GetPlaneWidth(planeIndex), Is.EqualTo(width / 2));
            Assert.That(descriptor.GetPlaneHeight(planeIndex), Is.EqualTo(height / 2));
        }

        Assert.That(descriptor.GetCompactTotalBytes(), Is.EqualTo(expectedTotalBytes));
    }

    /// <summary>
    ///     <para>验证 <see cref="VideoFrameData.Validate" /> 接受合法紧凑/非紧凑步长及 2 平面空 <c>Plane2</c>，并拒绝非法步长或不足缓冲。</para>
    ///     <para>Verifies <see cref="VideoFrameData.Validate" /> accepts valid compact/padded strides and default <c>Plane2</c> for 2-plane formats, while rejecting undersized strides or buffers.</para>
    /// </summary>
    [Test]
    public void VideoFrameData_ValidateChecksStrideBufferLengthAndTwoPlaneDefault()
    {
        VideoFrameDescriptor yuv420P = CreateDescriptor(16, 8, PixelFormat.Yuv420P);
        byte[] p0Compact = new byte[128];
        byte[] p1Compact = new byte[32];
        byte[] p2Compact = new byte[32];

        Assert.That(() =>
        {
            VideoFrameData frame = new(yuv420P,
                                       new VideoFramePlane(p0Compact, 16),
                                       new VideoFramePlane(p1Compact, 8),
                                       new VideoFramePlane(p2Compact, 8));
            frame.Validate();
        }, Throws.Nothing);

        // 非紧凑步长且末行无多余 padding：最小允许长度 = stride * (height - 1) + rowBytes。
        const int paddedStride0 = 24;
        const int paddedStride1 = 12;
        byte[] p0Padded = new byte[paddedStride0 * 7 + 16];
        byte[] p1Padded = new byte[paddedStride1 * 3 + 8];
        byte[] p2Padded = new byte[paddedStride1 * 3 + 8];

        Assert.That(() =>
        {
            VideoFrameData frame = new(yuv420P,
                                       new VideoFramePlane(p0Padded, paddedStride0),
                                       new VideoFramePlane(p1Padded, paddedStride1),
                                       new VideoFramePlane(p2Padded, paddedStride1));
            frame.Validate();
        }, Throws.Nothing);

        // 2 平面格式（Nv12 与 P010）允许 Plane2 为 default。
        VideoFrameDescriptor nv12 = CreateDescriptor(16, 8, PixelFormat.Nv12);
        byte[] nv12Uv = new byte[64];
        Assert.That(() =>
        {
            VideoFrameData frame = new(nv12,
                                       new VideoFramePlane(p0Compact, 16),
                                       new VideoFramePlane(nv12Uv, 16));
            frame.Validate();
        }, Throws.Nothing);

        VideoFrameDescriptor p010 = CreateDescriptor(16, 8, PixelFormat.P010);
        byte[] p010Y  = new byte[256];
        byte[] p010Uv = new byte[128];
        Assert.That(() =>
        {
            VideoFrameData frame = new(p010,
                                       new VideoFramePlane(p010Y, 32),
                                       new VideoFramePlane(p010Uv, 32));
            frame.Validate();
        }, Throws.Nothing);

        // Stride 小于 rowBytes 抛出 ArgumentOutOfRangeException。
        Assert.That(() =>
        {
            VideoFrameData frame = new(yuv420P,
                                       new VideoFramePlane(p0Compact, 15),
                                       new VideoFramePlane(p1Compact, 8),
                                       new VideoFramePlane(p2Compact, 8));
            frame.Validate();
        }, Throws.TypeOf<ArgumentOutOfRangeException>());

        // 缓冲长度少于 stride * (height - 1) + rowBytes 抛出 ArgumentException。
        Assert.That(() =>
        {
            VideoFrameData frame = new(yuv420P,
                                       new VideoFramePlane(p0Padded.AsSpan(0, p0Padded.Length - 1), paddedStride0),
                                       new VideoFramePlane(p1Padded, paddedStride1),
                                       new VideoFramePlane(p2Padded, paddedStride1));
            frame.Validate();
        }, Throws.TypeOf<ArgumentException>());

        // 3 平面格式缺失 Plane2 抛出 ArgumentOutOfRangeException（Stride = 0 < rowBytes）。
        Assert.That(() =>
        {
            VideoFrameData frame = new(yuv420P,
                                       new VideoFramePlane(p0Compact, 16),
                                       new VideoFramePlane(p1Compact, 8));
            frame.Validate();
        }, Throws.TypeOf<ArgumentOutOfRangeException>());

        // GetPlane 越界抛出 ArgumentOutOfRangeException。
        Assert.That(() =>
        {
            VideoFrameData frame = new(nv12,
                                       new VideoFramePlane(p0Compact, 16),
                                       new VideoFramePlane(nv12Uv, 16));
            _ = frame.GetPlane(3);
        }, Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    ///     <para>验证经构造函数或 <see cref="VideoRenderOptions.Default" /> 得到的 <see cref="VideoRenderOptions" /> 默认使用 <see cref="ScalingFilter.CatmullRom" /> 并支持自定义初始化；全零实例 <c>default</c> 的语义另见 <see cref="VideoRenderOptions_DefaultInstancePassesValidationAndKeepsBilinear" />。</para>
    ///     <para>Verifies a <see cref="VideoRenderOptions" /> obtained through a constructor or <see cref="VideoRenderOptions.Default" /> defaults to <see cref="ScalingFilter.CatmullRom" /> and supports custom initialization; the semantics of the all-zero <c>default</c> instance are covered by <see cref="VideoRenderOptions_DefaultInstancePassesValidationAndKeepsBilinear" />.</para>
    /// </summary>
    [Test]
    public void VideoRenderOptions_DefaultsToCatmullRom()
    {
        VideoRenderOptions constructed = new();
        VideoRenderOptions preset      = VideoRenderOptions.Default;
        VideoRenderOptions bilinear    = new(ScalingFilter.Bilinear);

        Assert.That(constructed.ScalingFilter, Is.EqualTo(ScalingFilter.CatmullRom));
        Assert.That(preset.ScalingFilter, Is.EqualTo(ScalingFilter.CatmullRom));
        Assert.That(bilinear.ScalingFilter, Is.EqualTo(ScalingFilter.Bilinear));
    }

    /// <summary>
    ///     <para>
    ///         验证全零实例 <c>default(VideoRenderOptions)</c> 通过校验并保持引入 HDR 选项之前的含义：
    ///         缩放滤镜为枚举值 0 对应的 <see cref="ScalingFilter.Bilinear" />，目标传输函数为 sRGB，峰值亮度与色调映射开关为未设置的零值。
    ///     </para>
    ///     <para>
    ///         Verifies the all-zero <c>default(VideoRenderOptions)</c> instance passes validation and keeps the meaning it had before the HDR options existed:
    ///         the scaling filter is <see cref="ScalingFilter.Bilinear" /> (the enumeration value 0), the target transfer is sRGB, and the peak luminances
    ///         and the tone mapping switch hold their unset zero values.
    ///     </para>
    /// </summary>
    [Test]
    public void VideoRenderOptions_DefaultInstancePassesValidationAndKeepsBilinear()
    {
        VideoRenderOptions unset = default;

        // 缩放路径由枚举值 0 决定：default 不执行属性初始化器，全部字段为 0。
        Assert.That((int)ScalingFilter.Bilinear, Is.Zero);
        Assert.That(unset.ScalingFilter, Is.EqualTo(ScalingFilter.Bilinear));
        Assert.That(unset.TargetTransfer, Is.EqualTo(TransferFunction.Srgb));
        Assert.That(unset.PeakNits, Is.Zero);
        Assert.That(unset.TargetNits, Is.Zero);
        Assert.That(unset.ToneMappingEnabled, Is.False);
        Assert.That(unset.OverrideContentPeakNits, Is.False);

        Assert.That(() => unset.Validate(), Throws.Nothing);
        Assert.That(() => (unset with { }).Validate(), Throws.Nothing);
    }

    /// <summary>
    ///     <para>
    ///         验证校验豁免只针对整体等于 <c>default</c> 的实例：在 <c>default</c> 上只改动一个字段（含 NaN 与正负无穷大），
    ///         或在经构造函数得到的实例上把峰值显式置 0，都不再等于 <c>default</c>，仍按文档区间被拒绝。
    ///     </para>
    ///     <para>
    ///         Verifies the validation exemption applies only to an instance equal to <c>default</c> as a whole: changing a single field on
    ///         <c>default</c> (including NaN and both infinities), or explicitly zeroing a peak on a constructed instance, no longer equals
    ///         <c>default</c> and is still rejected against the documented ranges.
    ///     </para>
    /// </summary>
    [Test]
    public void VideoRenderOptions_PartiallyChangedDefaultInstancesAreStillValidatedStrictly()
    {
        (string Description, VideoRenderOptions Options, string ExpectedParamName)[] cases =
        [
            ("constructed with PeakNits = 0", new VideoRenderOptions { PeakNits = 0f }, nameof(VideoRenderOptions.PeakNits)),
            ("constructed with TargetNits = 0", new VideoRenderOptions { TargetNits = 0f }, nameof(VideoRenderOptions.TargetNits)),
            ("default with ToneMappingEnabled = true", default(VideoRenderOptions) with { ToneMappingEnabled = true }, nameof(VideoRenderOptions.PeakNits)),
            ("default with OverrideContentPeakNits = true", default(VideoRenderOptions) with { OverrideContentPeakNits = true }, nameof(VideoRenderOptions.PeakNits)),
            ("default with ScalingFilter = CatmullRom", default(VideoRenderOptions) with { ScalingFilter = ScalingFilter.CatmullRom }, nameof(VideoRenderOptions.PeakNits)),
            ("default with TargetTransfer = Bt1886", default(VideoRenderOptions) with { TargetTransfer = TransferFunction.Bt1886 }, nameof(VideoRenderOptions.PeakNits)),
            ("default with PeakNits = NaN", default(VideoRenderOptions) with { PeakNits = float.NaN }, nameof(VideoRenderOptions.PeakNits)),
            ("default with PeakNits = +Infinity", default(VideoRenderOptions) with { PeakNits = float.PositiveInfinity }, nameof(VideoRenderOptions.PeakNits)),
            ("default with PeakNits = -Infinity", default(VideoRenderOptions) with { PeakNits = float.NegativeInfinity }, nameof(VideoRenderOptions.PeakNits)),
            ("default with TargetNits = NaN", default(VideoRenderOptions) with { TargetNits = float.NaN }, nameof(VideoRenderOptions.PeakNits)),
            ("default with TargetNits = +Infinity", default(VideoRenderOptions) with { TargetNits = float.PositiveInfinity }, nameof(VideoRenderOptions.PeakNits)),
            ("default with TargetNits = -Infinity", default(VideoRenderOptions) with { TargetNits = float.NegativeInfinity }, nameof(VideoRenderOptions.PeakNits)),
        ];

        foreach ((string description, VideoRenderOptions options, string expectedParamName) in cases)
            Assert.That(() => options.Validate(), ThrowsArgumentOutOfRange(expectedParamName), description);

        // 对照：把 default 的零峰值换成合法值后，其余字段保持不变即可通过，说明被拒绝的原因只是越界的峰值而不是 Bilinear 或关闭的色调映射开关。
        Assert.That(() => (default(VideoRenderOptions) with { PeakNits = 1000f, TargetNits = 203f }).Validate(), Throws.Nothing);
    }

    /// <summary>
    ///     <para>
    ///         验证 <c>default(VideoRenderOptions)</c> 配合 BT.709 + sRGB 帧时保持 SDR 直通：
    ///         源与目标的色域及传输函数一致，色调映射阶段不需要执行（<see cref="HdrToneMapParameters.NeedsPass" /> 为 <see langword="false" />）。
    ///     </para>
    ///     <para>
    ///         Verifies <c>default(VideoRenderOptions)</c> keeps SDR pass-through for a BT.709 + sRGB frame:
    ///         source and target share the same primaries and transfer function, so the tone mapping stage does not need to run
    ///         (<see cref="HdrToneMapParameters.NeedsPass" /> is <see langword="false" />).
    ///     </para>
    /// </summary>
    [Test]
    public void VideoRenderOptions_DefaultInstancePassesBt709SrgbFramesStraightThrough()
    {
        VideoFrameDescriptor sdr = new(16, 8, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Limited);

        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(sdr, default);

        Assert.That(parameters.NeedsPass, Is.False);
        Assert.That(parameters.SourceTransfer, Is.EqualTo(TransferFunction.Srgb));
        Assert.That(parameters.TargetTransfer, Is.EqualTo(TransferFunction.Srgb));
    }

    /// <summary>
    ///     <para>
    ///         验证 <c>default(VideoRenderOptions)</c> 配合不带 HDR 元数据的 PQ 帧时，未设置的零峰值在使用期解析为推荐值：
    ///         源峰值 1000 nits、目标峰值 203 nits（ITU-R BT.2408 参考白），且全部数值参数有限。
    ///     </para>
    ///     <para>
    ///         Verifies that, for a PQ frame without HDR metadata, the unset zero peaks of <c>default(VideoRenderOptions)</c> resolve to the recommended
    ///         values at use time: a 1000-nit source peak and a 203-nit target peak (the ITU-R BT.2408 reference white), with every numeric parameter finite.
    ///     </para>
    /// </summary>
    [Test]
    public void VideoRenderOptions_DefaultInstanceResolvesToRecommendedPeaksForHdrFrames()
    {
        VideoFrameDescriptor pqWithoutMetadata = new(16, 8, PixelFormat.P010, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited);

        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(pqWithoutMetadata, default);

        Assert.That(parameters.SourcePeakNits, Is.EqualTo(1000f));
        Assert.That(parameters.TargetPeakNits, Is.EqualTo(203f));
        Assert.That(float.IsFinite(parameters.SourceMinNits) && float.IsFinite(parameters.TargetMinNits) && float.IsFinite(parameters.HlgSystemGamma), Is.True);
        Assert.That(IsFinite(parameters.GamutRow0) && IsFinite(parameters.GamutRow1) && IsFinite(parameters.GamutRow2), Is.True);
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="VideoFrameDescriptor" /> 的七参数构造函数与七字段 <c>Deconstruct</c> 保持原有契约：
    ///         位置实参与命名实参两种写法均可编译，解构按原顺序输出七个基础字段且不含 HDR 元数据。
    ///     </para>
    ///     <para>
    ///         Verifies the seven-parameter constructor and the seven-field <c>Deconstruct</c> of <see cref="VideoFrameDescriptor" /> keep the original contract:
    ///         both positional and named arguments compile, and the deconstruction yields the seven base fields in the original order without HDR metadata.
    ///     </para>
    /// </summary>
    [Test]
    public void VideoFrameDescriptor_SevenParameterConstructorAndDeconstructKeepOriginalContract()
    {
        VideoFrameDescriptor positional = new(16, 8, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited);
        VideoFrameDescriptor named      = new(Width: 16, Height: 8, PixelFormat: PixelFormat.Yuv420P, ColorMatrix: ColorMatrix.Bt709,
                                              ColorPrimaries: ColorPrimaries.Bt709, TransferFunction: TransferFunction.Bt1886, ColorRange: ColorRange.Limited);

        (int width, int height, PixelFormat pixelFormat, ColorMatrix matrix, ColorPrimaries primaries, TransferFunction transfer, ColorRange range) = positional;

        Assert.That(named, Is.EqualTo(positional));
        Assert.That((width, height, pixelFormat, matrix, primaries, transfer, range),
                    Is.EqualTo((16, 8, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited)));
        Assert.That(positional.HdrMetadata, Is.EqualTo(HdrMetadata.None));
    }

    /// <summary>
    ///     <para>
    ///         验证 HDR 元数据经八参数构造函数（位置与命名实参）或 <c>with</c> 表达式设置后结果相同，参与描述符的相等性比较，
    ///         且七字段 <c>Deconstruct</c> 对携带 HDR 元数据的实例仍只输出七个基础字段。
    ///     </para>
    ///     <para>
    ///         Verifies HDR metadata set through the eight-parameter constructor (positional or named) or a <c>with</c> expression yields equal descriptors,
    ///         takes part in descriptor equality, and that the seven-field <c>Deconstruct</c> still yields only the seven base fields for a descriptor carrying HDR metadata.
    ///     </para>
    /// </summary>
    [Test]
    public void VideoFrameDescriptor_EightParameterConstructorAndWithExpressionCarryHdrMetadata()
    {
        HdrMetadata hdr = new(10000f, 0f, 10000f, 1232f);

        VideoFrameDescriptor withoutHdr = new(16, 8, PixelFormat.P010, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited);
        VideoFrameDescriptor positional  = new(16, 8, PixelFormat.P010, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited, hdr);
        VideoFrameDescriptor named       = new(Width: 16, Height: 8, PixelFormat: PixelFormat.P010, ColorMatrix: ColorMatrix.Bt2020,
                                               ColorPrimaries: ColorPrimaries.Bt2020, TransferFunction: TransferFunction.Pq, ColorRange: ColorRange.Limited, HdrMetadata: hdr);
        VideoFrameDescriptor viaWith     = withoutHdr with { HdrMetadata = hdr };

        Assert.That(positional.HdrMetadata, Is.EqualTo(hdr));
        Assert.That(named, Is.EqualTo(positional));
        Assert.That(viaWith, Is.EqualTo(positional));
        Assert.That(positional, Is.Not.EqualTo(withoutHdr));
        Assert.That(positional with { HdrMetadata = HdrMetadata.None }, Is.EqualTo(withoutHdr));

        (int width, int height, PixelFormat pixelFormat, ColorMatrix matrix, ColorPrimaries primaries, TransferFunction transfer, ColorRange range) = positional;
        Assert.That((width, height, pixelFormat, matrix, primaries, transfer, range),
                    Is.EqualTo((16, 8, PixelFormat.P010, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited)));
    }

    /// <summary>
    ///     <para>验证 <see cref="HdrMetadata.None" /> 等于默认实例，且 <see cref="HdrMetadata" /> 具备按字段比较的值语义。</para>
    ///     <para>Verifies <see cref="HdrMetadata.None" /> equals the default instance and that <see cref="HdrMetadata" /> has value semantics comparing field by field.</para>
    /// </summary>
    [Test]
    public void HdrMetadata_NoneIsDefaultInstanceAndComparesByValue()
    {
        HdrMetadata metadata = new(1000f, 0.01f, 1000f, 400f);

        Assert.That(HdrMetadata.None, Is.EqualTo(default(HdrMetadata)));
        Assert.That(HdrMetadata.None, Is.EqualTo(new HdrMetadata(0f, 0f, 0f, 0f)));
        Assert.That(metadata, Is.EqualTo(new HdrMetadata(1000f, 0.01f, 1000f, 400f)));
        Assert.That(metadata, Is.Not.EqualTo(metadata with { MaxFrameAverageLightLevel = 0f }));
        Assert.That(metadata, Is.Not.EqualTo(HdrMetadata.None));
    }

    /// <summary>
    ///     <para>验证 <see cref="HdrMetadata.Validate" /> 接受有限非负的字段组合，包括只提供部分字段与母版最大亮度为 0 的情形。</para>
    ///     <para>Verifies <see cref="HdrMetadata.Validate" /> accepts finite non-negative field combinations, including partially provided fields and a zero mastering maximum.</para>
    /// </summary>
    [Test]
    public void HdrMetadata_ValidateAcceptsFiniteNonNegativeFields()
    {
        HdrMetadata[] valid =
        [
            HdrMetadata.None,
            new HdrMetadata(1000f, 0.01f, 1000f, 400f),
            new HdrMetadata(10000f, 0f, 10000f, 400f),
            new HdrMetadata(0f, 0f, 4000f, 0f),
            new HdrMetadata(0f, 5f, 0f, 0f),
            new HdrMetadata(0.0001f, 0.00001f, 0.5f, 0.2f),
        ];

        foreach (HdrMetadata metadata in valid)
        {
            Assert.That(() => metadata.Validate(), Throws.Nothing, $"{metadata}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="HdrMetadata.Validate" /> 拒绝任意字段为 NaN、无穷大或负数的元数据，
    ///         且 <see cref="ArgumentOutOfRangeException.ParamName" /> 指向出错的字段。
    ///     </para>
    ///     <para>
    ///         Verifies <see cref="HdrMetadata.Validate" /> rejects metadata whose any field is NaN, infinite, or negative,
    ///         and that <see cref="ArgumentOutOfRangeException.ParamName" /> names the offending field.
    ///     </para>
    /// </summary>
    /// <param name="fieldIndex">
    ///     <para>被写入非法值的字段位置：0 = 母版最大亮度，1 = 母版最小亮度，2 = MaxCLL，3 = MaxFALL。</para>
    ///     <para>Position of the field given the invalid value: 0 = mastering maximum, 1 = mastering minimum, 2 = MaxCLL, 3 = MaxFALL.</para>
    /// </param>
    /// <param name="expectedParamName">
    ///     <para>预期异常的 <see cref="ArgumentOutOfRangeException.ParamName" />。</para>
    ///     <para>Expected <see cref="ArgumentOutOfRangeException.ParamName" />.</para>
    /// </param>
    [TestCase(0, nameof(HdrMetadata.MasteringDisplayMaxLuminance))]
    [TestCase(1, nameof(HdrMetadata.MasteringDisplayMinLuminance))]
    [TestCase(2, nameof(HdrMetadata.MaxContentLightLevel))]
    [TestCase(3, nameof(HdrMetadata.MaxFrameAverageLightLevel))]
    public void HdrMetadata_ValidateRejectsNonFiniteOrNegativeFieldValues(int fieldIndex, string expectedParamName)
    {
        float[] invalidValues = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0.001f];

        foreach (float value in invalidValues)
        {
            HdrMetadata metadata = fieldIndex switch
            {
                0 => new HdrMetadata(value, 0f, 1000f, 400f),
                1 => new HdrMetadata(1000f, value, 1000f, 400f),
                2 => new HdrMetadata(1000f, 0.01f, value, 400f),
                _ => new HdrMetadata(1000f, 0.01f, 1000f, value),
            };

            Assert.That(() => metadata.Validate(), ThrowsArgumentOutOfRange(expectedParamName), $"{expectedParamName} = {value}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="HdrMetadata.Validate" /> 仅在母版最大亮度大于 0 时要求最小亮度严格小于最大亮度；
    ///         最大亮度未提供（为 0）时最小亮度不受该约束。
    ///     </para>
    ///     <para>
    ///         Verifies <see cref="HdrMetadata.Validate" /> requires the mastering minimum to stay strictly below the maximum only when the
    ///         mastering maximum is above 0; when the maximum is absent (0), the minimum is not subject to that constraint.
    ///     </para>
    /// </summary>
    /// <param name="minNits">
    ///     <para>母版最小亮度（nits）。</para>
    ///     <para>Mastering minimum luminance in nits.</para>
    /// </param>
    /// <param name="maxNits">
    ///     <para>母版最大亮度（nits），<c>0</c> 表示未提供。</para>
    ///     <para>Mastering maximum luminance in nits; <c>0</c> means absent.</para>
    /// </param>
    /// <param name="shouldThrow">
    ///     <para>预期是否抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Whether an <see cref="ArgumentOutOfRangeException" /> is expected.</para>
    /// </param>
    [TestCase(1000f, 1000f, true)]
    [TestCase(1500f, 1000f, true)]
    [TestCase(0.0001f, 1000f, false)]
    [TestCase(5f, 0f, false)]
    [TestCase(0f, 0f, false)]
    public void HdrMetadata_ValidateRequiresMinBelowMaxOnlyWhenMaxIsProvided(float minNits, float maxNits, bool shouldThrow)
    {
        HdrMetadata metadata = new(maxNits, minNits, 1000f, 400f);

        if (shouldThrow)
        {
            Assert.That(() => metadata.Validate(),
                        ThrowsArgumentOutOfRange(nameof(HdrMetadata.MasteringDisplayMinLuminance)),
                        $"{metadata}");
        }
        else
        {
            Assert.That(() => metadata.Validate(), Throws.Nothing, $"{metadata}");
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="VideoFrameDescriptor" /> 的可选 <see cref="HdrMetadata" /> 参数默认为 <see cref="HdrMetadata.None" />，
    ///         可经 <c>with</c> 表达式替换，且 <see cref="VideoFrameDescriptor.Validate" /> 会执行 HDR 元数据校验。
    ///     </para>
    ///     <para>
    ///         Verifies the optional <see cref="HdrMetadata" /> parameter of <see cref="VideoFrameDescriptor" /> defaults to
    ///         <see cref="HdrMetadata.None" />, can be replaced through a <c>with</c> expression, and that
    ///         <see cref="VideoFrameDescriptor.Validate" /> runs the HDR metadata validation.
    ///     </para>
    /// </summary>
    [Test]
    public void VideoFrameDescriptor_DefaultsToNoHdrMetadataAndValidatesIt()
    {
        // 省略可选参数时 HDR 元数据为 None，描述符保持原有的校验行为。
        VideoFrameDescriptor sdr = new(16, 8, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited);
        Assert.That(sdr.HdrMetadata, Is.EqualTo(HdrMetadata.None));
        Assert.That(() => sdr.Validate(), Throws.Nothing);

        // 合法 HDR 元数据随描述符原样保存并通过校验。
        HdrMetadata         hdr = new(10000f, 0f, 10000f, 400f);
        VideoFrameDescriptor pq = sdr with { ColorMatrix = ColorMatrix.Bt2020, ColorPrimaries = ColorPrimaries.Bt2020, TransferFunction = TransferFunction.Pq, HdrMetadata = hdr };
        Assert.That(pq.HdrMetadata, Is.EqualTo(hdr));
        Assert.That(() => pq.Validate(), Throws.Nothing);

        // 非法 HDR 元数据使描述符校验失败，异常指向出错的字段。
        VideoFrameDescriptor invalid = sdr with { HdrMetadata = new HdrMetadata(1000f, 1000f, 0f, 0f) };
        Assert.That(() => invalid.Validate(), ThrowsArgumentOutOfRange(nameof(HdrMetadata.MasteringDisplayMinLuminance)));
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="VideoRenderOptions" /> 的 HDR 默认值：<c>PeakNits</c> 1000、<c>TargetNits</c> 203（BT.2408 参考白）、
    ///         目标传输函数 sRGB、启用 BT.2390、不覆盖内容峰值，且默认实例通过校验。
    ///     </para>
    ///     <para>
    ///         Verifies the HDR defaults of <see cref="VideoRenderOptions" />: <c>PeakNits</c> 1000, <c>TargetNits</c> 203 (the BT.2408 reference white),
    ///         an sRGB target transfer, BT.2390 enabled, content peak not overridden, and a default instance that passes validation.
    ///     </para>
    /// </summary>
    [Test]
    public void VideoRenderOptions_HdrDefaultsMatchRecommendedValues()
    {
        VideoRenderOptions[] defaults = [new VideoRenderOptions(), VideoRenderOptions.Default, new VideoRenderOptions(ScalingFilter.Bilinear)];

        foreach (VideoRenderOptions options in defaults)
        {
            Assert.That(options.PeakNits, Is.EqualTo(1000f));
            Assert.That(options.TargetNits, Is.EqualTo(203f));
            Assert.That(options.TargetTransfer, Is.EqualTo(TransferFunction.Srgb));
            Assert.That(options.ToneMappingEnabled, Is.True);
            Assert.That(options.OverrideContentPeakNits, Is.False);
            Assert.That(() => options.Validate(), Throws.Nothing);
        }
    }

    /// <summary>
    ///     <para>验证 <see cref="VideoRenderOptions.Validate" /> 只接受 sRGB 或 BT.1886 作为目标传输函数。</para>
    ///     <para>Verifies <see cref="VideoRenderOptions.Validate" /> accepts only sRGB or BT.1886 as the target transfer function.</para>
    /// </summary>
    /// <param name="targetTransfer">
    ///     <para>待测的目标传输函数。</para>
    ///     <para>Target transfer function under test.</para>
    /// </param>
    /// <param name="shouldThrow">
    ///     <para>预期是否抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Whether an <see cref="ArgumentOutOfRangeException" /> is expected.</para>
    /// </param>
    [TestCase(TransferFunction.Srgb, false)]
    [TestCase(TransferFunction.Bt1886, false)]
    [TestCase(TransferFunction.Pq, true)]
    [TestCase(TransferFunction.Hlg, true)]
    [TestCase((TransferFunction)99, true)]
    public void VideoRenderOptions_AllowsOnlySdrTargetTransferFunctions(TransferFunction targetTransfer, bool shouldThrow)
    {
        VideoRenderOptions options = new() { TargetTransfer = targetTransfer };

        Assert.That(() => options.Validate(),
                    shouldThrow ? ThrowsArgumentOutOfRange(nameof(VideoRenderOptions.TargetTransfer)) : Throws.Nothing,
                    $"{targetTransfer}");
    }

    /// <summary>
    ///     <para>验证 <see cref="VideoRenderOptions.Validate" /> 拒绝未定义的缩放滤镜枚举值。</para>
    ///     <para>Verifies <see cref="VideoRenderOptions.Validate" /> rejects an undefined scaling filter enum value.</para>
    /// </summary>
    [Test]
    public void VideoRenderOptions_RejectsUndefinedScalingFilter()
    {
        VideoRenderOptions options = new() { ScalingFilter = (ScalingFilter)99 };

        Assert.That(() => options.Validate(), ThrowsArgumentOutOfRange(nameof(VideoRenderOptions.ScalingFilter)));
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="VideoRenderOptions.PeakNits" /> 必须为有限值且位于 <c>[100, 10000]</c>（含端点），
    ///         违反时抛出 <see cref="ArgumentOutOfRangeException" /> 并指向 <c>PeakNits</c>。
    ///     </para>
    ///     <para>
    ///         Verifies <see cref="VideoRenderOptions.PeakNits" /> must be finite and within <c>[100, 10000]</c> inclusive,
    ///         throwing an <see cref="ArgumentOutOfRangeException" /> naming <c>PeakNits</c> otherwise.
    ///     </para>
    /// </summary>
    /// <param name="peakNits">
    ///     <para>待测的源峰值亮度（nits）。</para>
    ///     <para>Source peak luminance in nits under test.</para>
    /// </param>
    /// <param name="shouldThrow">
    ///     <para>预期是否抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Whether an <see cref="ArgumentOutOfRangeException" /> is expected.</para>
    /// </param>
    [TestCase(99.9f, true)]
    [TestCase(100f, false)]
    [TestCase(1000f, false)]
    [TestCase(10000f, false)]
    [TestCase(10000.1f, true)]
    [TestCase(0f, true)]
    [TestCase(-1f, true)]
    [TestCase(float.NaN, true)]
    [TestCase(float.PositiveInfinity, true)]
    [TestCase(float.NegativeInfinity, true)]
    public void VideoRenderOptions_RequiresPeakNitsWithinHundredToTenThousand(float peakNits, bool shouldThrow)
    {
        VideoRenderOptions options = new() { PeakNits = peakNits };

        Assert.That(() => options.Validate(),
                    shouldThrow ? ThrowsArgumentOutOfRange(nameof(VideoRenderOptions.PeakNits)) : Throws.Nothing,
                    $"{peakNits}");
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="VideoRenderOptions.TargetNits" /> 必须为有限值且位于 <c>[50, 1000]</c>（含端点），
    ///         违反时抛出 <see cref="ArgumentOutOfRangeException" /> 并指向 <c>TargetNits</c>。
    ///     </para>
    ///     <para>
    ///         Verifies <see cref="VideoRenderOptions.TargetNits" /> must be finite and within <c>[50, 1000]</c> inclusive,
    ///         throwing an <see cref="ArgumentOutOfRangeException" /> naming <c>TargetNits</c> otherwise.
    ///     </para>
    /// </summary>
    /// <param name="targetNits">
    ///     <para>待测的目标显示峰值亮度（nits）。</para>
    ///     <para>Target display peak luminance in nits under test.</para>
    /// </param>
    /// <param name="shouldThrow">
    ///     <para>预期是否抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Whether an <see cref="ArgumentOutOfRangeException" /> is expected.</para>
    /// </param>
    [TestCase(49.9f, true)]
    [TestCase(50f, false)]
    [TestCase(203f, false)]
    [TestCase(1000f, false)]
    [TestCase(1000.1f, true)]
    [TestCase(0f, true)]
    [TestCase(-1f, true)]
    [TestCase(float.NaN, true)]
    [TestCase(float.PositiveInfinity, true)]
    [TestCase(float.NegativeInfinity, true)]
    public void VideoRenderOptions_RequiresTargetNitsWithinFiftyToThousand(float targetNits, bool shouldThrow)
    {
        VideoRenderOptions options = new() { TargetNits = targetNits };

        Assert.That(() => options.Validate(),
                    shouldThrow ? ThrowsArgumentOutOfRange(nameof(VideoRenderOptions.TargetNits)) : Throws.Nothing,
                    $"{targetNits}");
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="VideoRenderOptions.Validate" /> 的字段校验顺序：缩放滤镜、目标传输函数、源峰值、目标峰值，
    ///         多个字段同时非法时报告最先校验的字段。
    ///     </para>
    ///     <para>
    ///         Verifies the field validation order of <see cref="VideoRenderOptions.Validate" />: scaling filter, target transfer, source peak,
    ///         then target peak, reporting the earliest validated field when several are invalid at once.
    ///     </para>
    /// </summary>
    [Test]
    public void VideoRenderOptions_ValidateChecksFieldsInDeclaredOrder()
    {
        VideoRenderOptions allInvalid = new()
        {
            ScalingFilter    = (ScalingFilter)99,
            TargetTransfer   = TransferFunction.Pq,
            PeakNits         = 10f,
            TargetNits       = 10f,
        };

        Assert.That(() => allInvalid.Validate(), ThrowsArgumentOutOfRange(nameof(VideoRenderOptions.ScalingFilter)));

        VideoRenderOptions transferFirst = allInvalid with { ScalingFilter = ScalingFilter.CatmullRom };
        Assert.That(() => transferFirst.Validate(), ThrowsArgumentOutOfRange(nameof(VideoRenderOptions.TargetTransfer)));

        VideoRenderOptions peakFirst = transferFirst with { TargetTransfer = TransferFunction.Srgb };
        Assert.That(() => peakFirst.Validate(), ThrowsArgumentOutOfRange(nameof(VideoRenderOptions.PeakNits)));

        VideoRenderOptions targetOnly = peakFirst with { PeakNits = 1000f };
        Assert.That(() => targetOnly.Validate(), ThrowsArgumentOutOfRange(nameof(VideoRenderOptions.TargetNits)));
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="HdrToneMapParameters" /> 是不可变的值类型：相同参数的实例相等，
    ///         <c>with</c> 表达式生成互不影响的新实例，原实例保持不变。
    ///     </para>
    ///     <para>
    ///         Verifies <see cref="HdrToneMapParameters" /> is an immutable value type: instances built from equal arguments compare equal,
    ///         and a <c>with</c> expression yields an independent new instance while the original stays unchanged.
    ///     </para>
    /// </summary>
    [Test]
    public void HdrToneMapParameters_IsAnImmutableValueWithRecordSemantics()
    {
        HdrToneMapParameters original = new(true, TransferFunction.Pq, TransferFunction.Srgb, 10000f, 203f, 0f, 0f, 1f, true,
                                            Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        HdrToneMapParameters rebuilt   = new(true, TransferFunction.Pq, TransferFunction.Srgb, 10000f, 203f, 0f, 0f, 1f, true,
                                             Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        HdrToneMapParameters disabled  = original with { ToneMappingEnabled = false, NeedsPass = false };

        Assert.That(rebuilt, Is.EqualTo(original));
        Assert.That(original with { }, Is.EqualTo(original));
        Assert.That(disabled, Is.Not.EqualTo(original));
        Assert.That(original.NeedsPass, Is.True);
        Assert.That(original.ToneMappingEnabled, Is.True);
        Assert.That(disabled.SourcePeakNits, Is.EqualTo(original.SourcePeakNits));
        Assert.That(disabled.GamutRow0, Is.EqualTo(original.GamutRow0));
    }

    /// <summary>
    ///     <para>验证 <see cref="IVideoRenderEngine" /> 公开了 <see cref="IVideoRenderEngine.RenderOptions" /> 与 <see cref="IVideoRenderEngine.SubmitFrame" /> 契约成员。</para>
    ///     <para>Verifies <see cref="IVideoRenderEngine" /> exposes the <see cref="IVideoRenderEngine.RenderOptions" /> and <see cref="IVideoRenderEngine.SubmitFrame" /> contract members.</para>
    /// </summary>
    [Test]
    public void IVideoRenderEngine_ExposesRenderOptionsAndSubmitFrame()
    {
        Type engineType = typeof(IVideoRenderEngine);

        PropertyInfo? optionsProperty = engineType.GetProperty(nameof(IVideoRenderEngine.RenderOptions));
        Assert.That(optionsProperty, Is.Not.Null);
        Assert.That(optionsProperty!.PropertyType, Is.EqualTo(typeof(VideoRenderOptions)));
        Assert.That(optionsProperty.CanRead, Is.True);
        Assert.That(optionsProperty.CanWrite, Is.True);

        MethodInfo? submitMethod = engineType.GetMethod(nameof(IVideoRenderEngine.SubmitFrame));
        Assert.That(submitMethod, Is.Not.Null);
        Assert.That(submitMethod!.ReturnType, Is.EqualTo(typeof(void)));

        ParameterInfo[] parameters = submitMethod.GetParameters();
        Assert.That(parameters, Has.Length.EqualTo(1));
        Assert.That(parameters[0].ParameterType, Is.EqualTo(typeof(VideoFrameData)));
    }

    private static VideoFrameDescriptor CreateDescriptor(int width, int height, PixelFormat format) =>
        new(width, height, format, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited);

    // 逐分量判断向量是否有限：NaN 与自身的相等比较恒为假，不能把含 NaN 的向量交给 Is.EqualTo 之类的相等约束。
    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static VideoFrameDescriptor[] CreateAllFormatDescriptors(int width, int height) =>
    [
        CreateDescriptor(width, height, PixelFormat.Yuv420P),
        CreateDescriptor(width, height, PixelFormat.Nv12),
        CreateDescriptor(width, height, PixelFormat.Yuv420P10Le),
        CreateDescriptor(width, height, PixelFormat.P010),
    ];

    // 精确匹配异常类型并要求 ParamName 指向越界的那一维，避免被同方法内其他参数校验抛出的同类异常蒙混通过。
    private static IResolveConstraint ThrowsEvenDimensionViolation(string expectedParamName) =>
        Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo(expectedParamName);

    // 精确匹配异常类型并要求 ParamName 指向指定的参数，用于 HDR 元数据与渲染选项的字段校验。
    private static IResolveConstraint ThrowsArgumentOutOfRange(string expectedParamName) =>
        Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo(expectedParamName);
}
