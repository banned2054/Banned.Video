namespace Banned.Video.Core.Services;

/// <summary>
///     <para>可选的直出呈现诊断。实现方用 <see cref="FrameRejectedException" /> 标记可恢复的单帧拒绝。</para>
///     <para>Optional direct presentation diagnostics. Implementations signal recoverable input rejection with <see cref="FrameRejectedException" />.</para>
/// </summary>
internal interface IDirectFrameSubmission
{
    /// <summary>
    ///     <para>累计成功直出呈现次数，跳帧或等待输入时不增加。</para>
    ///     <para>Counts successful direct presents, excluding skipped frames and waits for input.</para>
    /// </summary>
    long PresentedFrameCount { get; }
}
