namespace Banned.Video.Core.Models;

/// <summary>
///     <para>共享提交未产生令牌时，可保留目标并跳过本次提交的原因。</para>
///     <para>Reasons to keep the target and skip a shared submission that produced no token.</para>
/// </summary>
internal enum SharedFrameSkipReason
{
    /// <summary>
    ///     <para>已成功提交，或没有可确认的跳帧原因。</para>
    ///     <para>The submission succeeded or there is no confirmed reason to skip.</para>
    /// </summary>
    None,

    /// <summary>
    ///     <para>GPU 仍在使用所需资源，下一拍可重试。</para>
    ///     <para>The GPU still uses a required resource. Retry on the next tick.</para>
    /// </summary>
    GpuBusy,

    /// <summary>
    ///     <para>当前源帧不兼容，等待新的源帧。</para>
    ///     <para>The current source frame is incompatible. Wait for a new frame.</para>
    /// </summary>
    FrameRejected
}
