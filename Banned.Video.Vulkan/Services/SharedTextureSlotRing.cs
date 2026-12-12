using Banned.Video.Core.Models;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>共享纹理槽位从获取到消费者归还的状态。</para>
///     <para>State of a shared texture slot from acquisition through consumer return.</para>
/// </summary>
internal enum SharedTextureSlotState
{
    /// <summary>
    ///     <para>槽位空闲，可被引擎重新获取。</para>
    ///     <para>The slot is free and can be acquired by the engine again.</para>
    /// </summary>
    Free = 0,

    /// <summary>
    ///     <para>槽位已被引擎获取，命令仍在录制或等待 GPU 执行。</para>
    ///     <para>The slot is acquired by the engine while its commands are still recorded or awaiting GPU execution.</para>
    /// </summary>
    Rendering = 1,

    /// <summary>
    ///     <para>槽位已提交给 UI 消费者，正在等待消费完成通知。</para>
    ///     <para>The slot is handed to the UI consumer and awaits its completion notification.</para>
    /// </summary>
    PendingConsumer = 2,

    /// <summary>
    ///     <para>消费者已报告失败，互斥键状态未知，槽位停止复用。</para>
    ///     <para>The consumer reported failure, so the slot is excluded from reuse because its mutex key is unknown.</para>
    /// </summary>
    ConsumerFailed = 3,
}
