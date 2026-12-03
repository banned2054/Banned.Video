using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using NUnit.Framework.Constraints;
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
    ///     <para>验证 <see cref="VideoRenderOptions" /> 默认使用 <see cref="ScalingFilter.CatmullRom" /> 并支持自定义初始化。</para>
    ///     <para>Verifies <see cref="VideoRenderOptions" /> defaults to <see cref="ScalingFilter.CatmullRom" /> and supports custom initialization.</para>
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
}
