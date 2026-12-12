using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using System.Buffers.Binary;

namespace Banned.Video.Sandbox.Services;

/// <summary>
///     <para>复用带行尾填充的平面缓冲，生成并提交沙盒测试帧。</para>
///     <para>Generates and submits sandbox test frames using reusable planes with row padding.</para>
/// </summary>
internal sealed class SandboxFrameSource
{
    private const byte PaddingSentinel = 0xAA;
    private const int SmpteWidth = 1280;
    private const int SmpteHeight = 720;
    private const int DiagonalGridWidth = 320;
    private const int DiagonalGridHeight = 180;
    private const int HdrChartWidth = 1280;
    private const int HdrChartHeight = 720;
    private const int DarkChartWidth = 1280;
    private const int DarkChartHeight = 720;

    private byte[] _plane0Buffer = [];
    private byte[] _plane1Buffer = [];
    private byte[] _plane2Buffer = [];

    /// <summary>
    ///     <para>获取最后成功提交的描述符。</para>
    ///     <para>Gets the descriptor of the last successful submission.</para>
    /// </summary>
    internal VideoFrameDescriptor LastSubmittedDescriptor { get; private set; }

    /// <summary>
    ///     <para>提交平面合法但超出设备图像宽度上限的 NV12 帧，验证上传失败后的恢复。</para>
    ///     <para>Submits valid NV12 planes wider than the device image limit to exercise recovery from an upload failure.</para>
    /// </summary>
    internal static void SubmitOversizedNv12(IVideoRenderEngine engine)
    {
        var desc = new VideoFrameDescriptor(131072, 2, PixelFormat.Nv12, ColorMatrix.Bt709,
                                            ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Limited);
        byte[] y = new byte[desc.GetCompactPlaneSize(0)];
        byte[] uv = new byte[desc.GetCompactPlaneSize(1)];
        engine.SubmitFrame(new VideoFrameData(desc, new VideoFramePlane(y, desc.GetPlaneRowBytes(0)),
                                              new VideoFramePlane(uv, desc.GetPlaneRowBytes(1))));
    }

    /// <summary>
    ///     <para>角标仅适用于有限范围三平面 10 位暗场图，边长须为帧内正偶数。</para>
    ///     <para>Markers require a limited-range planar 10-bit dark chart and a positive even side that fits the frame.</para>
    /// </summary>
    internal static bool CanStampMarker(SandboxPattern pattern, VideoFrameDescriptor descriptor, int size, ColorRange? reportedRange = null) =>
        pattern == SandboxPattern.DarkGradientChart &&
        descriptor is { PixelFormat: PixelFormat.Yuv420P10Le, ColorRange: ColorRange.Limited } &&
        reportedRange is null or ColorRange.Limited &&
        size > 0 &&
        (size & 1) == 0 &&
        size <= Math.Min(descriptor.Width, descriptor.Height);

    /// <summary>
    ///     <para>按指定格式生成测试图，允许单独指定上报范围并在暗场图中写入亮度标记。</para>
    ///     <para>Generates a pattern with optional range metadata override and a luma marker for dark charts.</para>
    /// </summary>
    internal void Submit(IVideoRenderEngine engine, SandboxPattern pattern, VideoFrameDescriptor descriptor,
                         ColorRange? reportedRange = null, (int Size, bool Bright)? marker = null)
    {
        if (marker is { } requested && !CanStampMarker(pattern, descriptor, requested.Size, reportedRange))
            throw new ArgumentException("Parity markers require a YUV420P10LE Limited dark chart and a positive even size within the frame.", nameof(marker));

        Span<byte> span0 = PreparePlane(ref _plane0Buffer, descriptor, 0, out int stride0);
        Span<byte> span1 = PreparePlane(ref _plane1Buffer, descriptor, 1, out int stride1);
        Span<byte> span2 = default;
        int stride2 = 0;
        if (descriptor.PlaneCount == 3)
            span2 = PreparePlane(ref _plane2Buffer, descriptor, 2, out stride2);

        switch (pattern)
        {
            case SandboxPattern.DiagonalGrid:
                SyntheticTestBench.GenerateDiagonalGrid(descriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
            case SandboxPattern.PqStepChart:
                SyntheticTestBench.GeneratePqStepChart(descriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
            case SandboxPattern.HlgTestChart:
                SyntheticTestBench.GenerateHlgTestChart(descriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
            case SandboxPattern.DarkGradientChart:
                SyntheticTestBench.GenerateDarkGradientChart(descriptor, span0, stride0, span1, stride1, span2, stride2);
                if (marker is { } stamp) StampMarker(descriptor, span0, stride0, stamp.Size, stamp.Bright);
                break;
            default:
                SyntheticTestBench.GenerateSmpteBars(descriptor, span0, stride0, span1, stride1, span2, stride2);
                break;
        }

        VideoFrameDescriptor submitted = reportedRange is { } range ? descriptor with { ColorRange = range } : descriptor;
        engine.SubmitFrame(new VideoFrameData(submitted, new VideoFramePlane(span0, stride0), new VideoFramePlane(span1, stride1),
                                            descriptor.PlaneCount == 3 ? new VideoFramePlane(span2, stride2) : default));
        LastSubmittedDescriptor = submitted;
    }

    /// <summary>
    ///     <para>准备有效平面并用哨兵值填充每行尾部。</para>
    ///     <para>Prepares a plane and fills each row's padding with a sentinel.</para>
    /// </summary>
    private static Span<byte> PreparePlane(ref byte[] buffer, VideoFrameDescriptor descriptor, int index, out int stride)
    {
        int rowBytes = descriptor.GetPlaneRowBytes(index);
        int height = descriptor.GetPlaneHeight(index);
        // 刻意构造 64 字节对齐并额外追加 64 字节行尾填充的非紧凑 Stride，持续验证上传剥离无错位。
        stride = ((rowBytes + 63) & ~63) + 64;
        int size = checked(stride * height);
        if (buffer.Length < size) buffer = new byte[size];

        Span<byte> plane = buffer.AsSpan(0, size);
        for (int y = 0; y < height; y++)
            plane.Slice(y * stride + rowBytes, stride - rowBytes).Fill(PaddingSentinel);
        return plane;
    }

    /// <summary>
    ///     <para>在暗场图右下角写入交替帧标记。</para>
    ///     <para>Stamps an alternating frame marker in the dark chart's bottom-right corner.</para>
    /// </summary>
    private static void StampMarker(VideoFrameDescriptor descriptor, Span<byte> luma, int stride, int markerSize, bool brightMarker)
    {
        // 仅在右下角 markerSize × markerSize 源像素写入 10-bit Limited 白/黑标记，其余全部像素与原暗场图逐位一致。
        int startX = descriptor.Width - markerSize;
        int startY = descriptor.Height - markerSize;
        ushort lumaCode = brightMarker ? (ushort)940 : (ushort)64;
        for (int y = startY; y < descriptor.Height; y++)
        {
            int rowOffset = y * stride;
            for (int x = startX; x < descriptor.Width; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(luma.Slice(rowOffset + x * 2, 2), lumaCode);
        }
    }

    /// <summary>
    ///     <para>根据图案和可选的元数据覆盖值创建描述符。</para>
    ///     <para>Creates the pattern descriptor with optional metadata overrides.</para>
    /// </summary>
    internal static VideoFrameDescriptor CreateDescriptor(
        SandboxPattern pattern,
        PixelFormat format,
        ColorMatrix matrix,
        ColorRange range,
        ColorPrimaries? descriptorPrimaries = null,
        VideoFrameDescriptor? descriptorTemplate = null)
    {
        (int width, int height) = pattern switch
        {
            SandboxPattern.DiagonalGrid      => (DiagonalGridWidth, DiagonalGridHeight),
            SandboxPattern.PqStepChart       => (HdrChartWidth, HdrChartHeight),
            SandboxPattern.HlgTestChart      => (HdrChartWidth, HdrChartHeight),
            SandboxPattern.DarkGradientChart => (DarkChartWidth, DarkChartHeight),
            _                                => (SmpteWidth, SmpteHeight),
        };

        // 原色优先级：显式指定 > 描述符模板的原色 > 矩阵的常规搭配（BT.601 / BT.2020 矩阵配同号原色，其余即 BT.709 矩阵配 BT.709 原色）。
        ColorPrimaries primaries = descriptorPrimaries ?? descriptorTemplate?.ColorPrimaries ?? (matrix switch
        {
            ColorMatrix.Bt601  => ColorPrimaries.Bt601,
            ColorMatrix.Bt2020 => ColorPrimaries.Bt2020,
            _                  => ColorPrimaries.Bt709,
        });

        // 传输函数与静态 HDR 元数据取自 SyntheticTestBench 为该图案给出的推荐描述符，与合成内容保持自洽（SMPTE 与斜线网格图没有推荐描述符，
        // 即 sRGB 且无 HDR 元数据）；调用方给出描述符模板时改以模板为准，用于同一图案的 PQ 等变体。
        VideoFrameDescriptor recommended = pattern switch
        {
            SandboxPattern.PqStepChart       => SyntheticTestBench.CreatePqStepChartDescriptor(format),
            SandboxPattern.HlgTestChart      => SyntheticTestBench.CreateHlgTestChartDescriptor(format),
            SandboxPattern.DarkGradientChart => SyntheticTestBench.CreateDarkGradientChartDescriptor(format),
            _                                => default,
        };

        // 模板只出借传输函数、HDR 元数据与上面的原色回退值；宽高、像素格式、矩阵与范围一律由其余参数决定。
        VideoFrameDescriptor reference = descriptorTemplate ?? recommended;

        return new VideoFrameDescriptor(width, height, format, matrix, primaries, reference.TransferFunction, range, reference.HdrMetadata);
    }
}
