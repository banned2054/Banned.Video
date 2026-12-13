using Banned.Video.FFmpeg.Models;
using FFmpeg.AutoGen.Abstractions;

namespace Banned.Video.FFmpeg.Utils;

/// <summary>
///     <para>FFmpeg 公开颜色枚举到本层可表示颜色取值的纯托管映射、逐字段合并与默认策略，以及 HDR 与像素宽高比换算。</para>
///     <para>Pure managed mapping from the public FFmpeg color enums to the color values representable by this layer, per-field merging with the default policy, and HDR / sample aspect ratio conversion.</para>
/// </summary>
/// <remarks>
///     <para>
///         默认策略仅在两级都未给出可表示值时使用：量程取 Limited，传输函数取 Bt1886（SDR 显示参考），
///         矩阵与原色按可见高度是否达到 <see cref="HighDefinitionHeightThreshold" /> 取 Bt709 或 Bt601。
///         同一帧只要已有任一字段明确属于 BT.2020 体系（原色 BT.2020、传输 PQ / HLG 或矩阵 BT.2020），
///         未指定的矩阵与原色按 Bt2020 取默认；传输函数未指定时仍取 Bt1886，不把未知 HDR 强行标成 PQ。
///     </para>
///     <para>
///         The default policy applies only when neither level provides a representable value: range Limited, transfer Bt1886
///         (SDR display reference), and matrix / primaries Bt709 or Bt601 depending on whether the visible height reaches
///         <see cref="HighDefinitionHeightThreshold" />. As soon as any field of the same frame explicitly belongs to the
///         BT.2020 system (BT.2020 primaries, PQ / HLG transfer, or BT.2020 matrix), unspecified matrix and primaries default
///         to Bt2020, while an unspecified transfer still defaults to Bt1886: unknown HDR is never forced to PQ.
///     </para>
/// </remarks>
internal static class MediaColorMapping
{
    /// <summary>
    ///     <para>默认矩阵与原色策略的可见高度阈值：低于 720 行按标清取 Bt601，否则取 Bt709。</para>
    ///     <para>Visible-height threshold of the default matrix / primaries policy: below 720 rows counts as standard definition and takes Bt601, otherwise Bt709.</para>
    /// </summary>
    internal const int HighDefinitionHeightThreshold = 720;

    /// <summary>
    ///     <para>无法表示的已明确值所使用的诊断前缀。</para>
    ///     <para>Diagnostic prefix used for explicit values that cannot be represented.</para>
    /// </summary>
    internal const string UnrepresentablePrefix = "explicit but unrepresentable: ";

    /// <summary>
    ///     <para>映射量程枚举：MPEG 为 Limited，JPEG 为 Full。</para>
    ///     <para>Maps the range enum: MPEG to Limited and JPEG to Full.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>FFmpeg <c>AVColorRange</c> 数值。</para>
    ///     <para>FFmpeg <c>AVColorRange</c> value.</para>
    /// </param>
    /// <param name="source">
    ///     <para>该数值读取自流级还是帧级。</para>
    ///     <para>Whether the value was read at stream level or frame level.</para>
    /// </param>
    /// <returns>
    ///     <para>量程字段。</para>
    ///     <para>The range field.</para>
    /// </returns>
    internal static MediaColorField MapRange(int value, MediaColorFieldSource source)
    {
        var range = (AVColorRange)value;
        if (range is AVColorRange.AVCOL_RANGE_UNSPECIFIED) return Unspecified();
        if (range is AVColorRange.AVCOL_RANGE_MPEG) return new MediaColorField(MediaColorValue.Limited, "mpeg", source, null);
        if (range is AVColorRange.AVCOL_RANGE_JPEG) return new MediaColorField(MediaColorValue.Full, "jpeg", source, null);
        return Unrepresentable($"range({value})", source);
    }

    /// <summary>
    ///     <para>映射原色枚举：BT470BG 与 SMPTE170M 为 Bt601，BT709 为 Bt709，BT2020 为 Bt2020。</para>
    ///     <para>Maps the primaries enum: BT470BG and SMPTE170M to Bt601, BT709 to Bt709, BT2020 to Bt2020.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>FFmpeg <c>AVColorPrimaries</c> 数值。</para>
    ///     <para>FFmpeg <c>AVColorPrimaries</c> value.</para>
    /// </param>
    /// <param name="source">
    ///     <para>该数值读取自流级还是帧级。</para>
    ///     <para>Whether the value was read at stream level or frame level.</para>
    /// </param>
    /// <returns>
    ///     <para>原色字段。</para>
    ///     <para>The primaries field.</para>
    /// </returns>
    internal static MediaColorField MapPrimaries(int value, MediaColorFieldSource source)
    {
        var primaries = (AVColorPrimaries)value;
        // 0（RESERVED0）与 2（UNSPECIFIED）在公开头文件中都不表示任何色域，按未指定处理。
        if (value == 0 || primaries is AVColorPrimaries.AVCOL_PRI_UNSPECIFIED) return Unspecified();
        if (primaries is AVColorPrimaries.AVCOL_PRI_BT470BG or AVColorPrimaries.AVCOL_PRI_SMPTE170M)
            return new MediaColorField(MediaColorValue.Bt601, primaries == AVColorPrimaries.AVCOL_PRI_BT470BG ? "bt470bg" : "smpte170m", source, null);
        if (primaries is AVColorPrimaries.AVCOL_PRI_BT709)
            return new MediaColorField(MediaColorValue.Bt709, "bt709", source, null);
        if (primaries is AVColorPrimaries.AVCOL_PRI_BT2020)
            return new MediaColorField(MediaColorValue.Bt2020, "bt2020", source, null);

        return Unrepresentable(primaries switch
        {
            AVColorPrimaries.AVCOL_PRI_BT470M    => "bt470m",
            AVColorPrimaries.AVCOL_PRI_SMPTE240M => "smpte240m",
            AVColorPrimaries.AVCOL_PRI_FILM      => "film",
            AVColorPrimaries.AVCOL_PRI_SMPTE428  => "smpte428",
            AVColorPrimaries.AVCOL_PRI_SMPTE431  => "smpte431",
            AVColorPrimaries.AVCOL_PRI_SMPTE432  => "smpte432",
            AVColorPrimaries.AVCOL_PRI_EBU3213   => "ebu3213",
            _                                    => $"primaries({value})"
        }, source);
    }

    /// <summary>
    ///     <para>映射传输函数枚举：SMPTE2084 为 Pq，ARIB_STD_B67 为 Hlg，BT709 与 SMPTE170M 为 Bt1886。</para>
    ///     <para>Maps the transfer enum: SMPTE2084 to Pq, ARIB_STD_B67 to Hlg, BT709 and SMPTE170M to Bt1886.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>FFmpeg <c>AVColorTransferCharacteristic</c> 数值。</para>
    ///     <para>FFmpeg <c>AVColorTransferCharacteristic</c> value.</para>
    /// </param>
    /// <param name="source">
    ///     <para>该数值读取自流级还是帧级。</para>
    ///     <para>Whether the value was read at stream level or frame level.</para>
    /// </param>
    /// <returns>
    ///     <para>传输函数字段。</para>
    ///     <para>The transfer field.</para>
    /// </returns>
    internal static MediaColorField MapTransfer(int value, MediaColorFieldSource source)
    {
        var transfer = (AVColorTransferCharacteristic)value;
        if (value == 0 || transfer is AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED) return Unspecified();
        if (transfer is AVColorTransferCharacteristic.AVCOL_TRC_IEC61966_2_1)
            return new MediaColorField(MediaColorValue.Srgb, "iec61966-2-1", source, null);
        if (transfer is AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084)
            return new MediaColorField(MediaColorValue.Pq, "smpte2084", source, null);
        if (transfer is AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67)
            return new MediaColorField(MediaColorValue.Hlg, "arib-std-b67", source, null);
        if (transfer is AVColorTransferCharacteristic.AVCOL_TRC_BT709)
            return new MediaColorField(MediaColorValue.Bt1886, "bt709", source, null);
        if (transfer is AVColorTransferCharacteristic.AVCOL_TRC_SMPTE170M)
            return new MediaColorField(MediaColorValue.Bt1886, "smpte170m", source, null);

        return Unrepresentable(transfer switch
        {
            AVColorTransferCharacteristic.AVCOL_TRC_GAMMA22      => "gamma22",
            AVColorTransferCharacteristic.AVCOL_TRC_GAMMA28      => "gamma28",
            AVColorTransferCharacteristic.AVCOL_TRC_SMPTE240M    => "smpte240m",
            AVColorTransferCharacteristic.AVCOL_TRC_LINEAR       => "linear",
            AVColorTransferCharacteristic.AVCOL_TRC_LOG          => "log",
            AVColorTransferCharacteristic.AVCOL_TRC_LOG_SQRT     => "log_sqrt",
            AVColorTransferCharacteristic.AVCOL_TRC_IEC61966_2_4 => "iec61966-2-4",
            AVColorTransferCharacteristic.AVCOL_TRC_BT1361_ECG   => "bt1361-ecg",
            AVColorTransferCharacteristic.AVCOL_TRC_BT2020_10    => "bt2020-10",
            AVColorTransferCharacteristic.AVCOL_TRC_BT2020_12    => "bt2020-12",
            AVColorTransferCharacteristic.AVCOL_TRC_SMPTE428     => "smpte428",
            _                                                   => $"transfer({value})"
        }, source);
    }

    /// <summary>
    ///     <para>映射矩阵枚举，分别保留 BT.2020 的常量亮度与非恒定亮度标记。</para>
    ///     <para>Maps matrix enums while keeping the BT.2020 constant- and non-constant-luminance tags distinct.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>FFmpeg <c>AVColorSpace</c> 数值。</para>
    ///     <para>FFmpeg <c>AVColorSpace</c> value.</para>
    /// </param>
    /// <param name="source">
    ///     <para>该数值读取自流级还是帧级。</para>
    ///     <para>Whether the value was read at stream level or frame level.</para>
    /// </param>
    /// <returns>
    ///     <para>矩阵字段；常量亮度矩阵带有独立取值及诊断。</para>
    ///     <para>The matrix field, with a distinct value and diagnostic for constant luminance.</para>
    /// </returns>
    internal static MediaColorField MapMatrix(int value, MediaColorFieldSource source)
    {
        var matrix = (AVColorSpace)value;
        // RGB(0) 是一种已明确的非 YUV 矩阵，因此只有 2（UNSPECIFIED）视为未指定。
        if (matrix is AVColorSpace.AVCOL_SPC_UNSPECIFIED) return Unspecified();
        if (matrix is AVColorSpace.AVCOL_SPC_BT470BG or AVColorSpace.AVCOL_SPC_SMPTE170M)
            return new MediaColorField(MediaColorValue.Bt601, matrix == AVColorSpace.AVCOL_SPC_BT470BG ? "bt470bg" : "smpte170m", source, null);
        if (matrix is AVColorSpace.AVCOL_SPC_BT709)
            return new MediaColorField(MediaColorValue.Bt709, "bt709", source, null);
        if (matrix is AVColorSpace.AVCOL_SPC_BT2020_NCL)
            return new MediaColorField(MediaColorValue.Bt2020, "bt2020nc", source, null);
        if (matrix is AVColorSpace.AVCOL_SPC_BT2020_CL)
            return new MediaColorField(MediaColorValue.Bt2020ConstantLuminance, "bt2020c", source,
                                       "The BT.2020 constant-luminance (bt2020c) transform is unsupported.");

        return Unrepresentable(matrix switch
        {
            AVColorSpace.AVCOL_SPC_RGB                => "rgb",
            AVColorSpace.AVCOL_SPC_RESERVED           => "reserved",
            AVColorSpace.AVCOL_SPC_FCC                => "fcc",
            AVColorSpace.AVCOL_SPC_SMPTE240M          => "smpte240m",
            AVColorSpace.AVCOL_SPC_YCGCO              => "ycgco",
            AVColorSpace.AVCOL_SPC_SMPTE2085          => "smpte2085",
            AVColorSpace.AVCOL_SPC_CHROMA_DERIVED_NCL => "chroma-derived-ncl",
            AVColorSpace.AVCOL_SPC_CHROMA_DERIVED_CL  => "chroma-derived-cl",
            AVColorSpace.AVCOL_SPC_ICTCP              => "ictcp",
            AVColorSpace.AVCOL_SPC_IPT_C2             => "ipt-c2",
            AVColorSpace.AVCOL_SPC_YCGCO_RE           => "ycgco-re",
            AVColorSpace.AVCOL_SPC_YCGCO_RO           => "ycgco-ro",
            _                                        => $"matrix({value})"
        }, source);
    }

    /// <summary>
    ///     <para>把色度位置枚举转换为 FFmpeg 公开名称，仅作诊断。</para>
    ///     <para>Converts the chroma location enum to its FFmpeg public name for diagnostics only.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>FFmpeg <c>AVChromaLocation</c> 数值。</para>
    ///     <para>FFmpeg <c>AVChromaLocation</c> value.</para>
    /// </param>
    /// <returns>
    ///     <para>名称，未指定为 null。</para>
    ///     <para>The name, or null when unspecified.</para>
    /// </returns>
    internal static string? ChromaLocationName(int value) => (AVChromaLocation)value switch
    {
        AVChromaLocation.AVCHROMA_LOC_UNSPECIFIED => null,
        AVChromaLocation.AVCHROMA_LOC_LEFT        => "left",
        AVChromaLocation.AVCHROMA_LOC_CENTER      => "center",
        AVChromaLocation.AVCHROMA_LOC_TOPLEFT     => "topleft",
        AVChromaLocation.AVCHROMA_LOC_TOP         => "top",
        AVChromaLocation.AVCHROMA_LOC_BOTTOMLEFT  => "bottomleft",
        AVChromaLocation.AVCHROMA_LOC_BOTTOM      => "bottom",
        _                                        => $"chroma-location({value})"
    };

    /// <summary>
    ///     <para>由像素格式补出其隐含的全量程：<c>yuvj420p</c> 表示全量程。</para>
    ///     <para>Supplies the full range implied by a pixel format: <c>yuvj420p</c> denotes full range.</para>
    /// </summary>
    /// <param name="color">
    ///     <para>原始颜色信息。</para>
    ///     <para>The original color information.</para>
    /// </param>
    /// <param name="pixelFormatName">
    ///     <para>像素格式的 FFmpeg 公开名称。</para>
    ///     <para>FFmpeg public name of the pixel format.</para>
    /// </param>
    /// <param name="source">
    ///     <para>像素格式读取自流级还是帧级。</para>
    ///     <para>Whether the pixel format was read at stream level or frame level.</para>
    /// </param>
    /// <returns>
    ///     <para>量程未指定时补为 Full 的颜色信息，其余情况原样返回。</para>
    ///     <para>The color information with an unspecified range filled as Full, or the original otherwise.</para>
    /// </returns>
    internal static MediaColorInfo ImplyFullRange(MediaColorInfo color, string pixelFormatName, MediaColorFieldSource source) =>
        pixelFormatName != "yuvj420p" || color.Range.Source != MediaColorFieldSource.Unspecified
            ? color
            : color with
            {
                Range = new MediaColorField(MediaColorValue.Full, "jpeg", source, "full range implied by the yuvj420p pixel format.")
            };

    /// <summary>
    ///     <para>逐字段合并流级与帧级颜色信息：帧级有效值优先，其次流级，最后按默认策略填充。</para>
    ///     <para>Merges stream-level and frame-level color information field by field: a valid frame value wins, then the stream value, then the default policy.</para>
    /// </summary>
    /// <param name="stream">
    ///     <para>流级颜色信息。</para>
    ///     <para>Stream-level color information.</para>
    /// </param>
    /// <param name="frame">
    ///     <para>帧级颜色信息。</para>
    ///     <para>Frame-level color information.</para>
    /// </param>
    /// <param name="visibleHeight">
    ///     <para>帧的可见高度（像素），决定默认矩阵与原色。</para>
    ///     <para>Visible frame height in pixels, which selects the default matrix and primaries.</para>
    /// </param>
    /// <returns>
    ///     <para>每个字段都带来源与诊断的合并结果。</para>
    ///     <para>The merged result where every field carries its source and diagnostic.</para>
    /// </returns>
    internal static MediaColorInfo Merge(MediaColorInfo stream, MediaColorInfo frame, int visibleHeight)
    {
        MediaColorField range = Pick(stream.Range, frame.Range);
        MediaColorField primaries = Pick(stream.Primaries, frame.Primaries);
        MediaColorField transfer = Pick(stream.Transfer, frame.Transfer);
        MediaColorField matrix = Pick(stream.Matrix, frame.Matrix);

        bool bt2020 = primaries.Value == MediaColorValue.Bt2020 ||
                      matrix.Value is MediaColorValue.Bt2020 or MediaColorValue.Bt2020ConstantLuminance ||
                      transfer.Value is MediaColorValue.Pq or MediaColorValue.Hlg;
        bool highDefinition = visibleHeight >= HighDefinitionHeightThreshold;

        return new MediaColorInfo(
            Resolve(matrix, bt2020 ? MediaColorValue.Bt2020 : highDefinition ? MediaColorValue.Bt709 : MediaColorValue.Bt601),
            Resolve(primaries, bt2020 ? MediaColorValue.Bt2020 : highDefinition ? MediaColorValue.Bt709 : MediaColorValue.Bt601),
            Resolve(transfer, MediaColorValue.Bt1886),
            Resolve(range, MediaColorValue.Limited),
            frame.ChromaLocation ?? stream.ChromaLocation);
    }

    /// <summary>
    ///     <para>由帧级与流级元数据换算 HDR 静态元数据：帧级优先，其次流级；非法值一律丢弃并记诊断。</para>
    ///     <para>Converts frame-level and stream-level metadata into HDR static metadata: the frame wins over the stream, and invalid values are dropped with a diagnostic.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>帧级元数据读数。</para>
    ///     <para>Frame-level metadata reading.</para>
    /// </param>
    /// <param name="stream">
    ///     <para>流级元数据读数。</para>
    ///     <para>Stream-level metadata reading.</para>
    /// </param>
    /// <param name="diagnostic">
    ///     <para>被丢弃字段的原因，无则为 null。</para>
    ///     <para>Why fields were dropped, or null when nothing was.</para>
    /// </param>
    /// <returns>
    ///     <para>单位为 nit 的 HDR 静态元数据，已通过有效性检查。</para>
    ///     <para>HDR static metadata in nits that passed the validity checks.</para>
    /// </returns>
    internal static MediaHdrMetadata ToHdrMetadata(MediaHdrSideData frame, MediaHdrSideData stream, out string? diagnostic)
    {
        diagnostic = null;
        float max = ReadLuminance(frame, true, ref diagnostic);
        bool frameMax = max > 0;
        if (max == 0) max = ReadLuminance(stream, true, ref diagnostic);
        float min = ReadLuminance(frame, false, ref diagnostic, max);
        if (min == 0) min = ReadLuminance(stream, false, ref diagnostic, max);

        int content = ReadLight(frame, true, ref diagnostic);
        bool frameContent = content > 0;
        if (content == 0) content = ReadLight(stream, true, ref diagnostic);
        int average = ReadLight(frame, false, ref diagnostic);
        if (average == 0) average = ReadLight(stream, false, ref diagnostic);
        return new MediaHdrMetadata(max, min, content, average)
        {
            MasteringDisplayMaxLuminanceSource = PeakSource(max, frameMax),
            MaxContentLightLevelSource = PeakSource(content, frameContent)
        };
    }

    private static MediaColorFieldSource PeakSource(float value, bool fromFrame) =>
        value <= 0 ? MediaColorFieldSource.Unspecified : fromFrame ? MediaColorFieldSource.Frame : MediaColorFieldSource.Stream;

    /// <summary>
    ///     <para>把像素宽高比约分为最简分数。</para>
    ///     <para>Reduces a sample aspect ratio to its lowest terms.</para>
    /// </summary>
    /// <param name="numerator">
    ///     <para>原始分子。</para>
    ///     <para>Raw numerator.</para>
    /// </param>
    /// <param name="denominator">
    ///     <para>原始分母。</para>
    ///     <para>Raw denominator.</para>
    /// </param>
    /// <returns>
    ///     <para>最简分数；任一值非正时为 0/0 表示未知。</para>
    ///     <para>The lowest terms, or 0/0 for unknown when either value is not positive.</para>
    /// </returns>
    internal static (int Numerator, int Denominator) Reduce(int numerator, int denominator)
    {
        if (numerator <= 0 || denominator <= 0) return (0, 0);

        // 欧几里得算法只做 int 取模，不会溢出。
        int a = numerator, b = denominator;
        while (b != 0) (a, b) = (b, a % b);

        return (numerator / a, denominator / a);
    }

    private static MediaColorField Unspecified() => new(null, null, MediaColorFieldSource.Unspecified, null);

    private static MediaColorField Unrepresentable(string name, MediaColorFieldSource source) =>
        new(null, name, source, UnrepresentablePrefix + name);

    // 帧级已明确但无法表示时不回退流级：帧级信息更具体，直接交默认策略并保留诊断。
    private static MediaColorField Pick(MediaColorField stream, MediaColorField frame)
    {
        if (frame.Value is not null || frame.Source != MediaColorFieldSource.Unspecified) return frame;
        if (stream.Value is not null || stream.Source != MediaColorFieldSource.Unspecified) return stream;
        return Unspecified();
    }

    private static MediaColorField Resolve(MediaColorField field, MediaColorValue fallback)
    {
        if (field.Value is not null) return field;
        return field.Source == MediaColorFieldSource.Unspecified
            ? new MediaColorField(fallback, null, MediaColorFieldSource.Default, null)
            : new MediaColorField(fallback, field.RawName, MediaColorFieldSource.Default, field.Diagnostic);
    }

    /// <summary>
    ///     <para>校验单个母版亮度分数，缺失或无效时返回零。</para>
    ///     <para>Validates one mastering luminance fraction and returns zero for missing or invalid values.</para>
    /// </summary>
    private static float ReadLuminance(MediaHdrSideData data, bool maximum, ref string? diagnostic, float peak = 0)
    {
        if (!data.HasMasteringDisplay) return 0;
        int numerator = maximum ? data.MaxLuminanceNumerator : data.MinLuminanceNumerator;
        int denominator = maximum ? data.MaxLuminanceDenominator : data.MinLuminanceDenominator;
        if (denominator > 0 && numerator >= 0 && numerator <= 10000L * denominator)
        {
            float value = (float)((double)numerator / denominator);
            if (peak == 0 || value < peak) return value;
        }

        diagnostic = Join(diagnostic, $"mastering display luminance dropped ({numerator}/{denominator}).");
        return 0;
    }

    /// <summary>
    ///     <para>独立校验 MaxCLL 或 MaxFALL。</para>
    ///     <para>Validates MaxCLL or MaxFALL independently.</para>
    /// </summary>
    private static int ReadLight(MediaHdrSideData data, bool content, ref string? diagnostic)
    {
        if (!data.HasContentLight) return 0;
        int value = content ? data.MaxContentLightLevel : data.MaxFrameAverageLightLevel;
        if (value is >= 0 and <= 10000) return value;
        diagnostic = Join(diagnostic, $"content light level dropped ({(content ? "MaxCLL" : "MaxFALL")}={value}).");
        return 0;
    }

    private static string? Join(string? first, string second) => first is null ? second : first + " " + second;
}
