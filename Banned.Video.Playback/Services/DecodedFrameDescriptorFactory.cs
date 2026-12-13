using Banned.Video.Core.Models;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>把 FFmpeg 层解码帧的取值映射为核心层帧描述符的无状态工厂。FFmpeg 层不引用核心层，核心视图只在这里构造。</para>
///     <para>Stateless factory that maps the values of an FFmpeg-layer decoded frame to the core frame descriptor. The FFmpeg layer does not reference the core layer, so the core view is built only here.</para>
/// </summary>
/// <remarks>
///     <para>
///         映射全且显式：每个枚举取值逐一列出，不做隐式数值强转。取值不属于目标字段的合法子集（例如矩阵字段里出现
///         <see cref="MediaColorValue.Pq" />）时抛出 <see cref="ArgumentOutOfRangeException" />，不被静默替换成默认值——
///         默认策略已在 FFmpeg 层合并完毕，这里不做任何回退。返回的描述符已通过 <see cref="VideoFrameDescriptor.Validate" />，
///         成功路径零堆分配。
///     </para>
///     <para>
///         The mapping is total and explicit: every enumeration value is listed one by one without implicit numeric casts. A value outside the
///         legal subset of its target field (for example <see cref="MediaColorValue.Pq" /> in the matrix field) throws
///         <see cref="ArgumentOutOfRangeException" /> and is never silently replaced by a default — the default policy has already been merged
///         in the FFmpeg layer, so nothing falls back here. The returned descriptor has passed <see cref="VideoFrameDescriptor.Validate" />,
///         and the success path does not allocate.
///     </para>
/// </remarks>
internal static class DecodedFrameDescriptorFactory
{
    /// <summary>
    ///     <para>由解码帧构造核心层帧描述符：像素格式、宽高、四个颜色字段与 HDR 静态元数据逐项映射。</para>
    ///     <para>Builds the core frame descriptor from a decoded frame, mapping the pixel format, dimensions, the four color fields and the HDR static metadata item by item.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>尚未释放的解码帧。</para>
    ///     <para>A decoded frame that has not been disposed.</para>
    /// </param>
    /// <returns>
    ///     <para>可直接用于同步提交的核心层帧描述符。</para>
    ///     <para>A core frame descriptor ready for the synchronous submission.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="frame" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="frame" /> is <see langword="null" />.</para>
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    ///     <para>帧已释放。</para>
    ///     <para>The frame has been disposed.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>像素格式或任一颜色字段不属于其目标字段的合法子集，或尺寸与 HDR 静态元数据不满足核心层约束。</para>
    ///     <para>The pixel format or a color field is outside the legal subset of its target field, or the dimensions or the HDR static metadata violate the core constraints.</para>
    /// </exception>
    public static VideoFrameDescriptor Create(DecodedVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(frame.IsDisposed, frame);

        MediaColorInfo color = frame.Color;
        var descriptor = new VideoFrameDescriptor(
            frame.Width, frame.Height, MapPixelFormat(frame.PixelFormat),
            MapMatrix(color.Matrix), MapPrimaries(color.Primaries), MapTransfer(color.Transfer), MapRange(color.Range),
            new HdrMetadata(frame.Hdr.MasteringDisplayMaxLuminance, frame.Hdr.MasteringDisplayMinLuminance, frame.Hdr.MaxContentLightLevel, frame.Hdr.MaxFrameAverageLightLevel));

        // 这里是核心描述符唯一的构造点：核心层契约（尺寸、枚举与 HDR 元数据的约束）在此守住，不合法的取值不流向渲染引擎。
        descriptor.Validate();
        return descriptor;
    }

    private static PixelFormat MapPixelFormat(MediaPixelFormat format) => format switch
    {
        MediaPixelFormat.Yuv420P     => PixelFormat.Yuv420P,
        MediaPixelFormat.Nv12        => PixelFormat.Nv12,
        MediaPixelFormat.Yuv420P10Le => PixelFormat.Yuv420P10Le,
        MediaPixelFormat.P010        => PixelFormat.P010,
        _                            => throw Undefined(nameof(PixelFormat), format)
    };

    private static ColorMatrix MapMatrix(MediaColorField field) => Require(field, nameof(MediaColorInfo.Matrix)) switch
    {
        MediaColorValue.Bt601  => ColorMatrix.Bt601,
        MediaColorValue.Bt709  => ColorMatrix.Bt709,
        MediaColorValue.Bt2020 => ColorMatrix.Bt2020,
        MediaColorValue.Bt2020ConstantLuminance => throw new ArgumentOutOfRangeException(nameof(MediaColorInfo.Matrix),
            field.Value, "The BT.2020 constant-luminance (bt2020c) transform is unsupported."),
        _                      => throw Undefined(nameof(MediaColorInfo.Matrix), field.Value)
    };

    private static ColorPrimaries MapPrimaries(MediaColorField field) => Require(field, nameof(MediaColorInfo.Primaries)) switch
    {
        MediaColorValue.Bt601  => ColorPrimaries.Bt601,
        MediaColorValue.Bt709  => ColorPrimaries.Bt709,
        MediaColorValue.Bt2020 => ColorPrimaries.Bt2020,
        _                      => throw Undefined(nameof(MediaColorInfo.Primaries), field.Value)
    };

    private static TransferFunction MapTransfer(MediaColorField field) => Require(field, nameof(MediaColorInfo.Transfer)) switch
    {
        MediaColorValue.Srgb   => TransferFunction.Srgb,
        MediaColorValue.Bt1886 => TransferFunction.Bt1886,
        MediaColorValue.Pq     => TransferFunction.Pq,
        MediaColorValue.Hlg    => TransferFunction.Hlg,
        _                      => throw Undefined(nameof(MediaColorInfo.Transfer), field.Value)
    };

    private static ColorRange MapRange(MediaColorField field) => Require(field, nameof(MediaColorInfo.Range)) switch
    {
        MediaColorValue.Limited => ColorRange.Limited,
        MediaColorValue.Full    => ColorRange.Full,
        _                       => throw Undefined(nameof(MediaColorInfo.Range), field.Value)
    };

    // 未指定的取值不属于任何字段的合法子集。先解包再按枚举分支：可空枚举不参与模式匹配，稳态路径上不发生装箱。
    private static MediaColorValue Require(MediaColorField field, string name) => field.Value ?? throw Undefined(name, null);

    private static ArgumentOutOfRangeException Undefined(string paramName, object? value) =>
        new(paramName, value, "The value is outside the legal subset of its target field.");
}
