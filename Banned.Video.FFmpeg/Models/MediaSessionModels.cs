using Banned.Video.FFmpeg.Models;

namespace Banned.Video.FFmpeg;

/// <summary>
///     <para>打开或读取媒体失败时的错误类别。</para>
///     <para>Error category of a failed media open or read.</para>
/// </summary>
internal enum MediaErrorKind
{
    /// <summary>
    ///     <para>没有错误。</para>
    ///     <para>No error.</para>
    /// </summary>
    None,

    /// <summary>
    ///     <para>输入路径或容器格式不在允许范围内。</para>
    ///     <para>The input path or container format is outside the allowed scope.</para>
    /// </summary>
    RejectedInput,

    /// <summary>
    ///     <para>随应用交付的原生库缺失、版本不符或导出符号缺失。</para>
    ///     <para>The packaged native library is missing, has an incompatible version or lacks an exported symbol.</para>
    /// </summary>
    NativeLibraryUnavailable,

    /// <summary>
    ///     <para>读取文件或输入流时发生 I/O 错误。</para>
    ///     <para>An I/O error occurred while reading the file or input stream.</para>
    /// </summary>
    IoError,

    /// <summary>
    ///     <para>输入数据无法被解复用或内容损坏。</para>
    ///     <para>The input data cannot be demuxed or is corrupt.</para>
    /// </summary>
    InvalidData,

    /// <summary>
    ///     <para>容器内没有任何视频轨。</para>
    ///     <para>The container has no video track at all.</para>
    /// </summary>
    NoVideo,

    /// <summary>
    ///     <para>容器内只有封面图，没有可播放的视频轨。</para>
    ///     <para>The container only has cover art and no playable video track.</para>
    /// </summary>
    OnlyCoverArt,

    /// <summary>
    ///     <para>存在视频轨，但本机 FFmpeg 构建没有对应的解码器。</para>
    ///     <para>Video tracks exist but the local FFmpeg build has no decoder for them.</para>
    /// </summary>
    NoDecoder,

    /// <summary>
    ///     <para>视频轨或解码帧的像素格式无法映射到核心层支持的布局。</para>
    ///     <para>The pixel format of the video track or decoded frame cannot be mapped to a supported core layout.</para>
    /// </summary>
    UnsupportedPixelFormat,

    /// <summary>
    ///     <para>宽高等参数无效，例如 4:2:0 要求的偶数尺寸不满足。</para>
    ///     <para>Invalid parameters such as dimensions that violate the even-size requirement of 4:2:0.</para>
    /// </summary>
    InvalidParameters,

    /// <summary>
    ///     <para>解码器打开失败或解码过程中报错。</para>
    ///     <para>The decoder failed to open or reported an error while decoding.</para>
    /// </summary>
    DecoderError,

    /// <summary>
    ///     <para>操作被取消。</para>
    ///     <para>The operation was canceled.</para>
    /// </summary>
    Canceled,

    /// <summary>
    ///     <para>未归类的失败。</para>
    ///     <para>Unclassified failure.</para>
    /// </summary>
    Unknown
}

/// <summary>
///     <para>一次失败的类别、消息、原生错误码与补充细节。</para>
///     <para>Category, message, native error code and supplementary detail of one failure.</para>
/// </summary>
/// <param name="Kind">
///     <para>错误类别。</para>
///     <para>Error category.</para>
/// </param>
/// <param name="Message">
///     <para>可读的错误消息。</para>
///     <para>Readable error message.</para>
/// </param>
/// <param name="NativeErrorCode">
///     <para>FFmpeg 返回的负错误码，没有则为零。</para>
///     <para>Negative error code returned by FFmpeg, or zero when there is none.</para>
/// </param>
/// <param name="Detail">
///     <para>补充细节，例如 FFmpeg 的错误原文。</para>
///     <para>Supplementary detail such as the original FFmpeg error text.</para>
/// </param>
internal readonly record struct MediaError(MediaErrorKind Kind, string Message, int NativeErrorCode = 0, string? Detail = null)
{
    /// <summary>
    ///     <para>表示没有错误。</para>
    ///     <para>Represents the absence of an error.</para>
    /// </summary>
    internal static MediaError None => new(MediaErrorKind.None, string.Empty);
}

/// <summary>
///     <para>一次打开调用的结果：成功时携带轨道快照，失败时携带具体错误。</para>
///     <para>Result of one open call: the track snapshot on success, or the specific error on failure.</para>
/// </summary>
/// <param name="succeeded">
///     <para>是否成功打开并建立了持续解码状态。</para>
///     <para>Whether the input was opened and a continuous decode state was established.</para>
/// </param>
/// <param name="tracks">
///     <para>成功时的轨道快照，失败时为 null。</para>
///     <para>The track snapshot on success, or null on failure.</para>
/// </param>
/// <param name="error">
///     <para>失败时的错误，成功时为零值。</para>
///     <para>The error on failure, or the default value on success.</para>
/// </param>
internal readonly struct MediaOpenResult(bool succeeded, MediaTrackSnapshot? tracks, MediaError error)
{
    /// <summary>
    ///     <para>是否成功打开并建立了持续解码状态。</para>
    ///     <para>Whether the input was opened and a continuous decode state was established.</para>
    /// </summary>
    public readonly bool Succeeded = succeeded;

    /// <summary>
    ///     <para>成功时的轨道快照，失败时为 null。</para>
    ///     <para>The track snapshot on success, or null on failure.</para>
    /// </summary>
    public readonly MediaTrackSnapshot? Tracks = tracks;

    /// <summary>
    ///     <para>失败时的错误，成功时为零值。</para>
    ///     <para>The error on failure, or the default value on success.</para>
    /// </summary>
    public readonly MediaError Error = error;
}

/// <summary>
///     <para>一次读取调用的状态。</para>
///     <para>Status of one read call.</para>
/// </summary>
internal enum MediaReadStatus
{
    /// <summary>
    ///     <para>取得一帧，调用方取得唯一所有权。</para>
    ///     <para>A frame was produced and the caller takes sole ownership.</para>
    /// </summary>
    Frame,

    /// <summary>
    ///     <para>解码器已排空，输入正常结束。</para>
    ///     <para>The decoder has drained and the input ended normally.</para>
    /// </summary>
    EndOfStream,

    /// <summary>
    ///     <para>发生错误。</para>
    ///     <para>An error occurred.</para>
    /// </summary>
    Failed,

    /// <summary>
    ///     <para>操作被取消。</para>
    ///     <para>The operation was canceled.</para>
    /// </summary>
    Canceled
}

/// <summary>
///     <para>一次读取调用的结果：状态、帧与错误。</para>
///     <para>Status, frame and error of one read call.</para>
/// </summary>
/// <param name="status">
///     <para>读取状态。</para>
///     <para>Read status.</para>
/// </param>
/// <param name="frame">
///     <para>状态为 <see cref="MediaReadStatus.Frame" /> 时的帧，其余为 null。</para>
///     <para>The frame for <see cref="MediaReadStatus.Frame" />, or null otherwise.</para>
/// </param>
/// <param name="error">
///     <para>失败或取消时的错误，其余为零值。</para>
///     <para>The error on failure or cancellation, or the default value otherwise.</para>
/// </param>
internal readonly struct MediaReadResult(MediaReadStatus status, DecodedVideoFrame? frame, MediaError error)
{
    /// <summary>
    ///     <para>读取状态。</para>
    ///     <para>Read status.</para>
    /// </summary>
    public readonly MediaReadStatus Status = status;

    /// <summary>
    ///     <para>状态为 <see cref="MediaReadStatus.Frame" /> 时非空且调用方取得唯一所有权，用完必须释放；其余状态为 null。</para>
    ///     <para>Non-null only for <see cref="MediaReadStatus.Frame" />, where the caller takes sole ownership and must dispose it; null otherwise.</para>
    /// </summary>
    public readonly DecodedVideoFrame? Frame = frame;

    /// <summary>
    ///     <para>失败或取消时的错误，其余为零值。</para>
    ///     <para>The error on failure or cancellation, or the default value otherwise.</para>
    /// </summary>
    public readonly MediaError Error = error;
}

/// <summary>
///     <para>持续解码过程中的阶段点，供阶段钩子观察与注入。</para>
///     <para>Stage points of continuous decoding, observed and perturbed by the stage hook.</para>
/// </summary>
internal enum MediaDecodeStage
{
    /// <summary>
    ///     <para>解码状态已全部建立。</para>
    ///     <para>The decode state has been fully established.</para>
    /// </summary>
    Opened,

    /// <summary>
    ///     <para>读到属于目标视频轨的数据包。</para>
    ///     <para>A packet of the target video track was read.</para>
    /// </summary>
    TargetPacketRead,

    /// <summary>
    ///     <para>目标数据包已被解码器接受。</para>
    ///     <para>The decoder accepted the target packet.</para>
    /// </summary>
    TargetPacketSent,

    /// <summary>
    ///     <para>解码器交出一帧。</para>
    ///     <para>The decoder produced a frame.</para>
    /// </summary>
    FrameReceived,

    /// <summary>
    ///     <para>解复用器报告输入正常结束。</para>
    ///     <para>The demuxer reported a normal end of input.</para>
    /// </summary>
    InputEof,

    /// <summary>
    ///     <para>排空信号已被解码器接受。</para>
    ///     <para>The decoder accepted the drain signal.</para>
    /// </summary>
    DrainRequested,

    /// <summary>
    ///     <para>解码器排空完成。</para>
    ///     <para>The decoder finished draining.</para>
    /// </summary>
    DrainCompleted
}

/// <summary>
///     <para>解码帧自身无法转换为本层可表示的帧几何或颜色取值时抛出的异常，携带应报告的错误类别。</para>
///     <para>Thrown when a decoded frame cannot be converted into the plane geometry or color values representable by this layer, carrying the error category to report.</para>
/// </summary>
/// <param name="message">
///     <para>可读的失败原因。</para>
///     <para>Readable reason of the failure.</para>
/// </param>
/// <param name="kind">
///     <para>应报告的错误类别。</para>
///     <para>Error category to report.</para>
/// </param>
internal sealed class MediaFrameFormatException(string message, MediaErrorKind kind) : Exception(message)
{
    /// <summary>
    ///     <para>应报告的错误类别。</para>
    ///     <para>Error category to report.</para>
    /// </summary>
    internal MediaErrorKind Kind { get; } = kind;
}
