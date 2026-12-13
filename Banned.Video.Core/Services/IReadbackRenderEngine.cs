using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Banned.Video.Avalonia")]
[assembly: InternalsVisibleTo("Banned.Video.Tests")]
[assembly: InternalsVisibleTo("Banned.Video.Vulkan")]
[assembly: InternalsVisibleTo("Banned.Video.Sandbox")]

namespace Banned.Video.Core.Services;

/// <summary>
///     <para>可选的离屏合成能力。宿主串行调用，先取已完成帧，再尝试提交下一帧。</para>
///     <para>Optional offscreen composition. The host serializes calls, first consuming a completed frame and then trying to submit the next.</para>
/// </summary>
internal interface IReadbackRenderEngine : IVideoRenderEngine
{
    /// <summary>
    ///     <para>获取离屏目标是否仍由引擎持有，包括排空期间。</para>
    ///     <para>Gets whether the engine still owns an offscreen target, including while draining.</para>
    /// </summary>
    bool IsReadbackTargetAttached { get; }

    /// <summary>
    ///     <para>获取设备是否已不可复用，须先分离目标再恢复。</para>
    ///     <para>Gets whether the device cannot be reused until the target is detached for recovery.</para>
    /// </summary>
    bool IsDeviceUnusable { get; }

    /// <summary>
    ///     <para>获取所选图形适配器的名称。</para>
    ///     <para>Gets the name of the selected graphics adapter.</para>
    /// </summary>
    string AdapterName { get; }

    /// <summary>
    ///     <para>获取引擎累计交给宿主的回读帧数。</para>
    ///     <para>Gets the total number of readback frames delivered to the host.</para>
    /// </summary>
    long ReadbackFrameCount { get; }

    /// <summary>
    ///     <para>获取累计复制到宿主的像素字节数，不含行尾填充。</para>
    ///     <para>Gets the cumulative pixel bytes copied to the host, excluding row padding.</para>
    /// </summary>
    long ReadbackBytes { get; }

    /// <summary>
    ///     <para>获取最近一帧从提交到宿主复制完成的耗时，含轮询间隔。</para>
    ///     <para>Gets the last submission-to-copy latency, including polling intervals.</para>
    /// </summary>
    TimeSpan LastReadbackLatency { get; }

    /// <summary>
    ///     <para>以正的物理像素尺寸附着离屏目标，与其他呈现目标互斥。</para>
    ///     <para>Attaches an exclusive offscreen target with positive physical pixel dimensions.</para>
    /// </summary>
    void AttachReadbackTarget(int pixelWidth, int pixelHeight);

    /// <summary>
    ///     <para>尝试提交一帧。缓冲区忙或源帧参数不受支持时返回 false，保留目标和未消费帧。</para>
    ///     <para>Attempts to submit a frame. Returns false when busy or the source frame is unsupported, retaining the target and any unread frame.</para>
    /// </summary>
    bool RenderReadbackFrame();

    /// <summary>
    ///     <para>最近一次回读提交是否拒绝了源帧。暂忙时为 false。</para>
    ///     <para>Indicates whether the last readback submission rejected its source frame. False when busy.</para>
    /// </summary>
    bool LastReadbackFrameRejected => false;

    /// <summary>
    ///     <para>将已完成帧逐行复制到宿主锁定的自顶向下、不透明 BGRA8888 位图，复制后归还槽位。无可用帧时返回 false 且不写入。</para>
    ///     <para>Copies a completed frame to a host-locked top-down opaque BGRA8888 bitmap and releases its slot. Returns false without writing if no frame is ready.</para>
    /// </summary>
    /// <remarks>
    ///     <para>目标须容纳附着高度的全部行，每行至少为附着宽度的四倍字节。地址只在调用期间借用。</para>
    ///     <para>The destination must hold the attached height in rows of at least four bytes per attached pixel. Its address is borrowed only for this call.</para>
    /// </remarks>
    bool TryCopyReadbackFrame(nint destination, int rowBytes);

    /// <summary>
    ///     <para>停止提交后调用，异步等待在途帧并丢弃未消费结果。重复分离共用在途任务，成功后才能重新附着或释放引擎。</para>
    ///     <para>Call after stopping submission to asynchronously drain work and discard unconsumed results. Concurrent detaches share the pending task. Await success before reattaching or disposing.</para>
    /// </summary>
    Task DetachReadbackTargetAsync();
}
