using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>打开媒体失败时抛出的异常，携带解码层给出的完整错误，供宿主区分「打不开」与「播放中故障」。</para>
///     <para>Thrown when opening the media fails, carrying the complete error from the decoding layer so that the host can tell "cannot open" from "a fault during playback".</para>
/// </summary>
/// <remarks>
///     <para>消息取自错误的原文；类别、原生错误码与补充细节保持在 <see cref="Error" /> 中，不做改写。</para>
///     <para>The message is the error's own text; the category, native error code and supplementary detail are kept unchanged in <see cref="Error" />.</para>
/// </remarks>
internal sealed class MediaPlaybackOpenException : Exception
{
    /// <summary>
    ///     <para>用解码层的错误创建异常，消息即该错误的原文。</para>
    ///     <para>Creates the exception from the decoding layer's error; the message is that error's own text.</para>
    /// </summary>
    /// <param name="error">
    ///     <para>打开失败的类别、消息、原生错误码与补充细节。</para>
    ///     <para>The category, message, native error code and supplementary detail of the failed open.</para>
    /// </param>
    public MediaPlaybackOpenException(MediaError error) : base(error.Message)
    {
        Error = error;
    }

    /// <summary>
    ///     <para>打开失败的完整错误，类别、原生错误码与补充细节均保持原样。</para>
    ///     <para>The complete error of the failed open, with its category, native error code and supplementary detail kept as they were.</para>
    /// </summary>
    public MediaError Error { get; }
}
