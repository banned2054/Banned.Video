using Banned.Video.Core.Models;

namespace Banned.Video.Core.Services;

/// <summary>
///     <para>可选的共享能力诊断，区分能力缺失与探测失败。</para>
///     <para>Optional shared texture diagnostics distinguishing missing capabilities from probe failures.</para>
/// </summary>
internal interface ISharedTextureProbe
{
    /// <summary>
    ///     <para>返回组合是否受支持。仅当探测本身失败时设置错误信息。</para>
    ///     <para>Returns whether the combination is supported. Sets the error only if the probe itself fails.</para>
    /// </summary>
    bool ProbeSharedTexture(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind, out string? error);
}
