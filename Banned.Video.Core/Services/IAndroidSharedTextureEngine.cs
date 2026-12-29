using Banned.Video.Core.Models;

namespace Banned.Video.Core.Services;

/// <summary>
///     <para>串行交接 Android 共享缓冲区与逐帧栅栏。</para>
///     <para>Exchanges Android shared buffers and per-frame fences serially.</para>
/// </summary>
internal interface IAndroidSharedTextureEngine : ISharedTextureRenderEngine, ISharedFrameSubmission
{
    /// <summary>
    ///     <para>探测生产端能力，仅在探测异常时返回错误说明。</para>
    ///     <para>Probes producer capabilities, reporting errors only for probe failures.</para>
    /// </summary>
    bool ProbeAndroidSharedTexture(out string? error);

    /// <summary>
    ///     <para>附着共享目标，导出句柄借用至分离前。</para>
    ///     <para>Attaches a shared target with handles borrowed until detach.</para>
    /// </summary>
    void AttachAndroidSharedTarget(int pixelWidth, int pixelHeight, int bufferCount);

    /// <summary>
    ///     <para>一次性领取序号与生产栅栏，成功时 -1 表示已满足。</para>
    ///     <para>Takes the serial and ready fence once. On success -1 means already signaled.</para>
    /// </summary>
    bool TryTakeAndroidFence(SharedTextureFrameToken token, out long serial, out int readyFd);

    /// <summary>
    ///     <para>接管所有非负描述符，包括过期归还。已采样但无栅栏时隔离槽位。</para>
    ///     <para>Owns every nonnegative descriptor even on stale returns. Quarantines sampled slots without fences.</para>
    /// </summary>
    void ReturnAndroidFrame(SharedTextureFrameToken token, long serial, bool sampled, int doneFd);
}
