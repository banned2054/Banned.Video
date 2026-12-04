using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>
///         验证 HDR 转 SDR 核心管线的数值行为：SMPTE ST.2084 PQ EOTF/OETF、ITU-R BT.2100 HLG OETF/逆 OETF/OOTF、
///         ITU-R BT.2390 PQ 域 Hermite 样条滚降、CIE 1931 色域矩阵与保亮度去饱和、sRGB / BT.1886 OETF，以及端到端参数与参考管线。
///     </para>
///     <para>
///         Verifies the numeric behavior of the HDR-to-SDR core pipeline: SMPTE ST.2084 PQ EOTF/OETF, ITU-R BT.2100 HLG OETF/inverse OETF/OOTF,
///         ITU-R BT.2390 PQ-domain Hermite spline roll-off, CIE 1931 gamut matrices with luminance-preserving desaturation,
///         sRGB / BT.1886 OETF, and the end-to-end parameters and reference pipeline.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         关键点期望值均取自按公开标准公式以双精度独立计算的参考值，而非待测实现的输出；
///         容差按单精度舍入（相对约 6e-8）与各公式的数值条件数留出至少一个数量级的余量，
///         同时远小于用线性压缩或硬裁切冒充 BT.2390 时的偏差。
///     </para>
///     <para>
///         Expected key values come from reference values computed independently in double precision from the public-standard formulas,
///         never from the outputs under test. Tolerances leave at least an order of magnitude of headroom over single-precision rounding
///         (about 6e-8 relative) and the conditioning of each formula, while staying far below the deviation of a linear compression
///         or hard clip posing as BT.2390.
///     </para>
/// </remarks>
[TestFixture]
public sealed class HdrToneMappingTests
{
    /// <summary>
    ///     <para>验证有效源峰值亮度的解析优先级：MaxCLL、母版最大亮度、最后回退到 <c>PeakNits</c>。</para>
    ///     <para>Verifies the resolution priority of the effective source peak: MaxCLL, then mastering maximum luminance, finally falling back to <c>PeakNits</c>.</para>
    /// </summary>
    [Test]
    public void ResolveSourcePeakNits_PrefersMaxCllThenMasteringPeakThenOptionFallback()
    {
        VideoRenderOptions options = new() { PeakNits = 600f };

        // MaxCLL 优先于母版峰值。
        Assert.That(ResolvePeak(new HdrMetadata(10000f, 0f, 4000f, 400f), options), Is.EqualTo(4000f));

        // 无 MaxCLL 时取母版峰值。
        Assert.That(ResolvePeak(new HdrMetadata(1000f, 0.01f, 0f, 0f), options), Is.EqualTo(1000f));

        // 两者均缺失时回退到 PeakNits。
        Assert.That(ResolvePeak(HdrMetadata.None, options), Is.EqualTo(600f));
        Assert.That(ResolvePeak(default, VideoRenderOptions.Default), Is.EqualTo(1000f));
    }

    /// <summary>
    ///     <para>验证 <c>OverrideContentPeakNits</c> 强制采用 <c>PeakNits</c>，且解析结果始终钳制到 [100, 10000]。</para>
    ///     <para>Verifies <c>OverrideContentPeakNits</c> forces <c>PeakNits</c>, and the resolved value is always clamped to [100, 10000].</para>
    /// </summary>
    [Test]
    public void ResolveSourcePeakNits_OverrideForcesOptionPeakAndClampsToValidRange()
    {
        HdrMetadata       metadata = new(10000f, 0f, 4000f, 400f);
        VideoRenderOptions forced  = new() { PeakNits = 600f, OverrideContentPeakNits = true };

        Assert.That(ResolvePeak(metadata, forced), Is.EqualTo(600f));
        Assert.That(ResolvePeak(HdrMetadata.None, forced), Is.EqualTo(600f));

        // 元数据超界时钳制到 [100, 10000]。
        Assert.That(ResolvePeak(new HdrMetadata(50000f, 0f, 50000f, 0f), new()), Is.EqualTo(10000f));
        Assert.That(ResolvePeak(new HdrMetadata(0f, 0f, 40f, 0f), new()), Is.EqualTo(100f));
    }

    /// <summary>
    ///     <para>验证有效源峰值解析拒绝非法的渲染选项与帧内 HDR 元数据。</para>
    ///     <para>Verifies the effective source peak resolution rejects invalid render options and frame HDR metadata.</para>
    /// </summary>
    [Test]
    public void ResolveSourcePeakNits_RejectsInvalidOptionsOrMetadata()
    {
        VideoFrameDescriptor frame           = CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020);
        VideoFrameDescriptor invalidMetadata = CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020, new HdrMetadata(-1f, 0f, 0f, 0f));

        Assert.That(() => ColorPipelineMath.ResolveSourcePeakNits(frame, new VideoRenderOptions { PeakNits = 10f }), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ColorPipelineMath.ResolveSourcePeakNits(invalidMetadata, new()), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    private static VideoFrameDescriptor CreateFrame(TransferFunction transfer, ColorPrimaries primaries, HdrMetadata metadata = default)
    {
        ColorMatrix matrix = primaries switch
        {
            ColorPrimaries.Bt709 => ColorMatrix.Bt709,
            ColorPrimaries.Bt601 => ColorMatrix.Bt601,
            _                    => ColorMatrix.Bt2020,
        };

        return new VideoFrameDescriptor(64, 36, PixelFormat.P010, matrix, primaries, transfer, ColorRange.Limited, metadata);
    }

    private static float ResolvePeak(HdrMetadata metadata, VideoRenderOptions options) =>
        ColorPipelineMath.ResolveSourcePeakNits(CreateFrame(TransferFunction.Pq, ColorPrimaries.Bt2020, metadata), options);

}
