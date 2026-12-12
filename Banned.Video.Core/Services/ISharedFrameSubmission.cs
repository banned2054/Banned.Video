using Banned.Video.Core.Models;

namespace Banned.Video.Core.Services;

/// <summary>
///     <para>可选的共享帧提交诊断，区分 GPU 暂忙、源帧被拒绝与其他无效令牌。</para>
///     <para>Optional shared submission diagnostics distinguishing GPU contention, rejected frames and other invalid tokens.</para>
/// </summary>
internal interface ISharedFrameSubmission
{
    /// <summary>
    ///     <para>尝试提交一帧，通过 <paramref name="skipReason" /> 报告本次跳帧原因。</para>
    ///     <para>Attempts a submission and reports the reason for skipping this frame through <paramref name="skipReason" />.</para>
    /// </summary>
    SharedTextureFrameToken RenderSharedFrame(out SharedFrameSkipReason skipReason);
}
