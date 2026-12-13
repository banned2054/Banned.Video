namespace Banned.Video.FFmpeg.Models;

/// <summary>
///     <para>FFmpeg 层可表示的 4:2:0 像素布局；与核心层互不引用，向核心层像素格式的映射由提交侧负责。</para>
///     <para>4:2:0 pixel layouts representable by the FFmpeg layer; it shares no reference with the core layer, and the mapping to the core pixel format is done by the submitting side.</para>
/// </summary>
internal enum MediaPixelFormat
{
    /// <summary>
    ///     <para>3 平面 8-bit 4:2:0：Y、U、V 各一个独立平面。</para>
    ///     <para>Three-plane 8-bit 4:2:0 with one separate plane each for Y, U and V.</para>
    /// </summary>
    Yuv420P,

    /// <summary>
    ///     <para>2 平面 8-bit 4:2:0：Y 平面与 UV 交错平面。</para>
    ///     <para>Two-plane 8-bit 4:2:0 with a Y plane and an interleaved UV plane.</para>
    /// </summary>
    Nv12,

    /// <summary>
    ///     <para>3 平面 10-bit 小端 4:2:0：有效数据位于 16 位容器的低 10 位。</para>
    ///     <para>Three-plane 10-bit little-endian 4:2:0 with active data in the low 10 bits of a 16-bit container.</para>
    /// </summary>
    Yuv420P10Le,

    /// <summary>
    ///     <para>2 平面 10-bit 小端 4:2:0：有效数据位于 16 位容器的高 10 位，UV 交错。</para>
    ///     <para>Two-plane 10-bit little-endian 4:2:0 with active data in the high 10 bits of a 16-bit container and interleaved UV.</para>
    /// </summary>
    P010
}

/// <summary>
///     <para>一个颜色字段的取值来源。</para>
///     <para>Where the value of one color field came from.</para>
/// </summary>
internal enum MediaColorFieldSource
{
    /// <summary>
    ///     <para>流级与帧级都未指定。</para>
    ///     <para>Specified neither at stream level nor at frame level.</para>
    /// </summary>
    Unspecified,

    /// <summary>
    ///     <para>取自流级信息（容器或编解码参数）。</para>
    ///     <para>Taken from stream-level information (container or codec parameters).</para>
    /// </summary>
    Stream,

    /// <summary>
    ///     <para>取自解码帧自身的标签。</para>
    ///     <para>Taken from the decoded frame's own tags.</para>
    /// </summary>
    Frame,

    /// <summary>
    ///     <para>两级都未给出可表示的值，按默认策略填充。</para>
    ///     <para>Neither level provided a representable value, so the default policy applies.</para>
    /// </summary>
    Default
}

/// <summary>
///     <para>解码元数据中的颜色取值，包括可识别但无法渲染的常量亮度矩阵。</para>
///     <para>Decoded metadata values, including the identifiable constant-luminance matrix that cannot be rendered.</para>
/// </summary>
internal enum MediaColorValue
{
    /// <summary>
    ///     <para>ITU-R BT.601 标清矩阵系数或色域。</para>
    ///     <para>ITU-R BT.601 standard-definition matrix coefficients or primaries.</para>
    /// </summary>
    Bt601,

    /// <summary>
    ///     <para>ITU-R BT.709 高清矩阵系数或色域。</para>
    ///     <para>ITU-R BT.709 high-definition matrix coefficients or primaries.</para>
    /// </summary>
    Bt709,

    /// <summary>
    ///     <para>ITU-R BT.2020 超高清矩阵系数或色域。</para>
    ///     <para>ITU-R BT.2020 ultra-high-definition matrix coefficients or primaries.</para>
    /// </summary>
    Bt2020,

    /// <summary>
    ///     <para>标准 sRGB 传输函数；与核心层的同名取值对应。</para>
    ///     <para>Standard sRGB transfer function; corresponds to the same-named core value.</para>
    /// </summary>
    Srgb,

    /// <summary>
    ///     <para>ITU-R BT.1886 参考显示器传输函数。</para>
    ///     <para>ITU-R BT.1886 reference display transfer function.</para>
    /// </summary>
    Bt1886,

    /// <summary>
    ///     <para>SMPTE ST.2084 感知量化（PQ）传输函数。</para>
    ///     <para>SMPTE ST.2084 Perceptual Quantizer (PQ) transfer function.</para>
    /// </summary>
    Pq,

    /// <summary>
    ///     <para>ITU-R BT.2100 混合对数伽马（HLG）传输函数。</para>
    ///     <para>ITU-R BT.2100 Hybrid Log-Gamma (HLG) transfer function.</para>
    /// </summary>
    Hlg,

    /// <summary>
    ///     <para>受限（TV）量程。</para>
    ///     <para>Limited (TV) range.</para>
    /// </summary>
    Limited,

    /// <summary>
    ///     <para>全（PC）量程。</para>
    ///     <para>Full (PC) range.</para>
    /// </summary>
    Full,

    /// <summary>
    ///     <para>ITU-R BT.2020 常量亮度矩阵标记。</para>
    ///     <para>ITU-R BT.2020 constant-luminance matrix tag.</para>
    /// </summary>
    Bt2020ConstantLuminance
}

/// <summary>
///     <para>单个颜色字段的取值、原始名称、来源与诊断。</para>
///     <para>Value, raw name, source and diagnostic of a single color field.</para>
/// </summary>
/// <param name="Value">
///     <para>可表示的取值；未指定或无法表示时为 null。</para>
    ///     <para>Representable value; null when unspecified or not representable.</para>
    /// </param>
/// <param name="RawName">
///     <para>FFmpeg 公开名称（如 <c>bt709</c>）；两级都未指定时为 null。</para>
    ///     <para>FFmpeg public name such as <c>bt709</c>; null when neither level specifies a value.</para>
    /// </param>
/// <param name="Source">
///     <para>取值来源。</para>
    ///     <para>Where the value came from.</para>
    /// </param>
/// <param name="Diagnostic">
///     <para>说明「已明确但无法表示」等原因，无则为 null。</para>
    ///     <para>Explains cases such as an explicit but unrepresentable value; null otherwise.</para>
    /// </param>
internal readonly record struct MediaColorField(MediaColorValue? Value, string? RawName, MediaColorFieldSource Source, string? Diagnostic);

/// <summary>
///     <para>矩阵、原色、传输函数与量程四个字段及色度位置名称的颜色信息。</para>
///     <para>Color information covering matrix, primaries, transfer, range and the chroma location name.</para>
/// </summary>
/// <param name="Matrix">
///     <para>Y'CbCr 到 R'G'B' 的矩阵系数。</para>
    ///     <para>Y'CbCr-to-R'G'B' matrix coefficients.</para>
/// </param>
/// <param name="Primaries">
///     <para>三原色色域。</para>
    ///     <para>Color primaries.</para>
/// </param>
/// <param name="Transfer">
///     <para>传输函数。</para>
    ///     <para>Transfer function.</para>
/// </param>
/// <param name="Range">
///     <para>量化量程。</para>
    ///     <para>Quantized range.</para>
/// </param>
/// <param name="ChromaLocation">
///     <para>色度采样位置的原始名称，仅作诊断。</para>
    ///     <para>Raw name of the chroma location, for diagnostics only.</para>
/// </param>
internal readonly record struct MediaColorInfo(
    MediaColorField Matrix,
    MediaColorField Primaries,
    MediaColorField Transfer,
    MediaColorField Range,
    string? ChromaLocation);

/// <summary>
///     <para>帧侧或流侧 HDR 静态元数据的原始读数：母版亮度为有理数 cd/m²，内容亮度为整数 nit。</para>
    ///     <para>Raw readings of HDR static metadata from the frame or the stream: mastering luminance as rational cd/m² and content light levels as integer nits.</para>
/// </summary>
/// <param name="HasMasteringDisplay">
///     <para>是否存在母版显示元数据。</para>
///     <para>Whether mastering display metadata is present.</para>
/// </param>
/// <param name="MaxLuminanceNumerator">
///     <para>母版最大亮度分子（cd/m²）。</para>
    ///     <para>Numerator of the mastering maximum luminance (cd/m²).</para>
/// </param>
/// <param name="MaxLuminanceDenominator">
///     <para>母版最大亮度分母。</para>
    ///     <para>Denominator of the mastering maximum luminance.</para>
/// </param>
/// <param name="MinLuminanceNumerator">
///     <para>母版最小亮度分子（cd/m²）。</para>
    ///     <para>Numerator of the mastering minimum luminance (cd/m²).</para>
/// </param>
/// <param name="MinLuminanceDenominator">
///     <para>母版最小亮度分母。</para>
    ///     <para>Denominator of the mastering minimum luminance.</para>
/// </param>
/// <param name="HasContentLight">
///     <para>是否存在内容亮度级别元数据。</para>
    ///     <para>Whether content light level metadata is present.</para>
/// </param>
/// <param name="MaxContentLightLevel">
///     <para>最大内容亮度级别 MaxCLL（nit）。</para>
    ///     <para>Maximum Content Light Level, MaxCLL, in nits.</para>
/// </param>
/// <param name="MaxFrameAverageLightLevel">
///     <para>最大帧平均亮度级别 MaxFALL（nit）。</para>
    ///     <para>Maximum Frame-Average Light Level, MaxFALL, in nits.</para>
/// </param>
internal readonly record struct MediaHdrSideData(
    bool HasMasteringDisplay,
    int MaxLuminanceNumerator,
    int MaxLuminanceDenominator,
    int MinLuminanceNumerator,
    int MinLuminanceDenominator,
    bool HasContentLight,
    int MaxContentLightLevel,
    int MaxFrameAverageLightLevel);

/// <summary>
///     <para>合并并通过有效性检查的 HDR 静态元数据，各字段单位均为 nit，零表示未提供。</para>
    ///     <para>Merged and validated HDR static metadata; every field is in nits and zero means not provided.</para>
/// </summary>
/// <param name="MasteringDisplayMaxLuminance">
///     <para>母版显示器最大亮度（nit），零表示未提供。</para>
    ///     <para>Mastering display maximum luminance in nits; zero when absent.</para>
    /// </param>
/// <param name="MasteringDisplayMinLuminance">
///     <para>母版显示器最小亮度（nit），零表示未提供。</para>
    ///     <para>Mastering display minimum luminance in nits; zero when absent.</para>
    /// </param>
/// <param name="MaxContentLightLevel">
///     <para>最大内容亮度级别 MaxCLL（nit），零表示未提供。</para>
    ///     <para>Maximum Content Light Level, MaxCLL, in nits; zero when absent.</para>
/// </param>
/// <param name="MaxFrameAverageLightLevel">
///     <para>最大帧平均亮度级别 MaxFALL（nit），零表示未提供。</para>
    ///     <para>Maximum Frame-Average Light Level, MaxFALL, in nits; zero when absent.</para>
/// </param>
internal readonly record struct MediaHdrMetadata(
    float MasteringDisplayMaxLuminance,
    float MasteringDisplayMinLuminance,
    float MaxContentLightLevel,
    float MaxFrameAverageLightLevel)
{
    /// <summary>
    ///     <para>有效母版最大亮度的元数据来源。</para>
    ///     <para>Metadata source of the valid mastering display maximum luminance.</para>
    /// </summary>
    internal MediaColorFieldSource MasteringDisplayMaxLuminanceSource { get; init; }

    /// <summary>
    ///     <para>有效 MaxCLL 的元数据来源。</para>
    ///     <para>Metadata source of the valid MaxCLL.</para>
    /// </summary>
    internal MediaColorFieldSource MaxContentLightLevelSource { get; init; }

    /// <summary>
    ///     <para>未提供任何 HDR 元数据的默认实例（四个字段均为零）。</para>
    ///     <para>Default instance carrying no HDR metadata (all four fields are zero).</para>
    /// </summary>
    internal static MediaHdrMetadata None => default;
}
