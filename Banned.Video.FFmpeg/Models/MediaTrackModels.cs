namespace Banned.Video.FFmpeg.Models;

/// <summary>
///     <para>容器内一条轨道的媒体类型。</para>
///     <para>Media type of a container track.</para>
/// </summary>
internal enum MediaTrackKind
{
    /// <summary>
    ///     <para>未知或其他类型。</para>
    ///     <para>Unknown or other type.</para>
    /// </summary>
    Other,

    /// <summary>
    ///     <para>视频轨，封面图也以视频轨形式出现。</para>
    ///     <para>Video track; cover art appears as a video track as well.</para>
    /// </summary>
    Video,

    /// <summary>
    ///     <para>音频轨，本层只记录信息并丢弃其数据包。</para>
    ///     <para>Audio track; this layer only records it and discards its packets.</para>
    /// </summary>
    Audio,

    /// <summary>
    ///     <para>字幕轨。</para>
    ///     <para>Subtitle track.</para>
    /// </summary>
    Subtitle,

    /// <summary>
    ///     <para>数据轨。</para>
    ///     <para>Data track.</para>
    /// </summary>
    Data,

    /// <summary>
    ///     <para>附件轨，例如内嵌字体。</para>
    ///     <para>Attachment track, such as an embedded font.</para>
    /// </summary>
    Attachment
}

/// <summary>
///     <para>视频轨的流级参数，全部为托管值，不持有原生指针。</para>
///     <para>Stream-level parameters of a video track; all values are managed and no native pointer is held.</para>
/// </summary>
/// <param name="Width">
///     <para>编码宽度（像素），未知为零。</para>
///     <para>Coded width in pixels; zero when unknown.</para>
/// </param>
/// <param name="Height">
///     <para>编码高度（像素），未知为零。</para>
///     <para>Coded height in pixels; zero when unknown.</para>
/// </param>
/// <param name="PixelFormatName">
///     <para>像素格式的 FFmpeg 公开名称（如 <c>yuv420p</c>）。</para>
///     <para>FFmpeg public name of the pixel format, for example <c>yuv420p</c>.</para>
/// </param>
/// <param name="PixelFormat">
///     <para>本层可表示的像素布局；无法表示时为 null。</para>
///     <para>Pixel layout representable by this layer; null when it cannot be represented.</para>
/// </param>
/// <param name="SampleAspectRatioNumerator">
///     <para>流级像素宽高比分子（已约分）；未指定时分子分母同为 0，与明确的 1:1 区分。</para>
///     <para>Numerator of the stream-level sample aspect ratio, reduced; both parts are 0 when unspecified, kept distinct from an explicit 1:1.</para>
/// </param>
/// <param name="SampleAspectRatioDenominator">
///     <para>流级像素宽高比分母（已约分）；未指定时分子分母同为 0。</para>
///     <para>Denominator of the stream-level sample aspect ratio, reduced; both parts are 0 when unspecified.</para>
/// </param>
/// <param name="NominalRateNumerator">
///     <para>标称帧率分子，零表示未知。</para>
///     <para>Numerator of the nominal frame rate; zero means unknown.</para>
/// </param>
/// <param name="NominalRateDenominator">
///     <para>标称帧率分母，零表示未知。</para>
///     <para>Denominator of the nominal frame rate; zero means unknown.</para>
/// </param>
/// <param name="CodecFrameDelay">
///     <para>编解码器报告的延迟帧数（B 帧探测用），未知为 -1。</para>
///     <para>Frame delay reported by the codec, used to detect B-frames; -1 when unknown.</para>
/// </param>
/// <param name="Color">
///     <para>流级（容器或编解码参数）颜色标签，未合并默认值。</para>
///     <para>Stream-level (container or codec parameter) color tags without defaults applied.</para>
/// </param>
internal sealed record MediaVideoTrackInfo(
    int Width,
    int Height,
    string PixelFormatName,
    MediaPixelFormat? PixelFormat,
    int SampleAspectRatioNumerator,
    int SampleAspectRatioDenominator,
    int NominalRateNumerator,
    int NominalRateDenominator,
    int CodecFrameDelay,
    MediaColorInfo Color);

/// <summary>
///     <para>容器内一条轨道的托管快照。</para>
///     <para>Managed snapshot of one container track.</para>
/// </summary>
/// <param name="Index">
///     <para>流索引。</para>
///     <para>Stream index.</para>
/// </param>
/// <param name="Kind">
///     <para>轨道的媒体类型。</para>
///     <para>Media type of the track.</para>
/// </param>
/// <param name="CodecName">
///     <para>编解码器的 FFmpeg 公开名称。</para>
///     <para>FFmpeg public name of the codec.</para>
/// </param>
/// <param name="CodecId">
///     <para>FFmpeg 编解码器 id 的数值。</para>
///     <para>Numeric value of the FFmpeg codec id.</para>
/// </param>
/// <param name="IsDefault">
///     <para>容器是否把该轨标记为默认轨。</para>
///     <para>Whether the container marks the track as default.</para>
/// </param>
/// <param name="IsCoverArt">
///     <para>是否为封面图（<c>attached_pic</c> 声明）。</para>
///     <para>Whether the track is cover art declared as <c>attached_pic</c>.</para>
/// </param>
/// <param name="Language">
///     <para>语言标签，缺失为 null。</para>
///     <para>Language tag, or null when absent.</para>
/// </param>
/// <param name="TimeBaseNumerator">
///     <para>流时间基分子。</para>
///     <para>Numerator of the stream time base.</para>
/// </param>
/// <param name="TimeBaseDenominator">
///     <para>流时间基分母。</para>
///     <para>Denominator of the stream time base.</para>
/// </param>
/// <param name="DurationInTimeBase">
///     <para>以流时间基表示的轨道时长，未知为 null。</para>
///     <para>Track duration in stream time base units, or null when unknown.</para>
/// </param>
/// <param name="Video">
///     <para>仅视频轨非空。</para>
///     <para>Non-null only for video tracks.</para>
/// </param>
internal sealed record MediaTrackInfo(
    int Index,
    MediaTrackKind Kind,
    string CodecName,
    int CodecId,
    bool IsDefault,
    bool IsCoverArt,
    string? Language,
    int TimeBaseNumerator,
    int TimeBaseDenominator,
    long? DurationInTimeBase,
    MediaVideoTrackInfo? Video);

/// <summary>
///     <para>视频轨候选被排除的原因。</para>
///     <para>Reason why a video track candidate was rejected.</para>
/// </summary>
internal enum MediaTrackRejectionReason
{
    /// <summary>
    ///     <para>该轨是封面图。</para>
    ///     <para>The track is cover art.</para>
    /// </summary>
    CoverArt,

    /// <summary>
    ///     <para>本机 FFmpeg 构建没有对应的解码器。</para>
    ///     <para>The local FFmpeg build has no decoder for the codec.</para>
    /// </summary>
    NoDecoder,

    /// <summary>
    ///     <para>像素格式无法映射到核心层支持的布局。</para>
    ///     <para>The pixel format cannot be mapped to a layout supported by the core layer.</para>
    /// </summary>
    UnsupportedPixelFormat,

    /// <summary>
    ///     <para>宽高等参数无效，例如 4:2:0 要求的偶数尺寸不满足。</para>
    ///     <para>Invalid parameters such as dimensions that violate the even-size requirement of 4:2:0.</para>
    /// </summary>
    InvalidParameters,

    /// <summary>
    ///     <para>解码器存在但打开失败。</para>
    ///     <para>A decoder exists but failed to open.</para>
    /// </summary>
    DecoderOpenFailed,

    /// <summary>
    ///     <para>为该轨建立解码状态时失败，但不是解码器本身的打开失败。</para>
    ///     <para>Failed to establish the decode state for the track for reasons other than the decoder open itself.</para>
    /// </summary>
    OpenFailed,

    /// <summary>
    ///     <para>未归类的原因。</para>
    ///     <para>Unclassified reason.</para>
    /// </summary>
    Unknown
}

/// <summary>
///     <para>一条被排除的视频轨候选及其原因。</para>
///     <para>A rejected video track candidate with its reason.</para>
/// </summary>
/// <param name="StreamIndex">
///     <para>被排除候选的流索引。</para>
///     <para>Stream index of the rejected candidate.</para>
/// </param>
/// <param name="Reason">
///     <para>排除原因。</para>
///     <para>Rejection reason.</para>
/// </param>
/// <param name="Detail">
///     <para>便于定位的可读细节。</para>
///     <para>Readable detail for diagnosis.</para>
/// </param>
internal readonly record struct MediaTrackRejection(int StreamIndex, MediaTrackRejectionReason Reason, string Detail);

/// <summary>
///     <para>一次成功打开得到的容器与轨道托管快照。</para>
///     <para>Managed snapshot of the container and its tracks after a successful open.</para>
/// </summary>
/// <param name="FormatName">
///     <para>解复用器的 FFmpeg 公开名称。</para>
///     <para>FFmpeg public name of the demuxer.</para>
/// </param>
/// <param name="FormatLongName">
///     <para>解复用器的完整名称，缺失为 null。</para>
///     <para>Full name of the demuxer, or null when absent.</para>
/// </param>
/// <param name="ContainerDurationInTimeBase">
///     <para>容器时长，以 <c>AV_TIME_BASE</c>（微秒）为单位，未知为 null。</para>
///     <para>Container duration in <c>AV_TIME_BASE</c> units (microseconds), or null when unknown.</para>
/// </param>
/// <param name="Tracks">
///     <para>按流索引排列的全部轨道。</para>
///     <para>All tracks ordered by stream index.</para>
/// </param>
/// <param name="SelectedVideoIndex">
///     <para>选中的视频轨流索引，未选中为 -1。</para>
///     <para>Stream index of the selected video track, or -1 when none is selected.</para>
/// </param>
/// <param name="RejectedVideoCandidates">
///     <para>被排除的视频轨候选及原因。</para>
///     <para>Rejected video track candidates with their reasons.</para>
/// </param>
internal sealed record MediaTrackSnapshot(
    string FormatName,
    string? FormatLongName,
    long? ContainerDurationInTimeBase,
    IReadOnlyList<MediaTrackInfo> Tracks,
    int SelectedVideoIndex,
    IReadOnlyList<MediaTrackRejection> RejectedVideoCandidates);
