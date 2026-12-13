using Banned.Video.Avalonia.Models;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>渲染节拍被跳过的原因，与 <see cref="VideoView" /> 节拍入口的早退分支一一对应，成员顺序与判断顺序一致。</para>
///     <para>Reasons a render tick is skipped, matching the early-exit branches of the <see cref="VideoView" /> tick entry one to one in evaluation order.</para>
/// </summary>
internal enum VideoTickSkipReason
{
    /// <summary>
    ///     <para>控件不在可视树中。</para>
    ///     <para>The control is not attached to the visual tree.</para>
    /// </summary>
    NotAttached,

    /// <summary>
    ///     <para>帧调度已因致命错误停止。</para>
    ///     <para>Frame scheduling has stopped because of a fatal error.</para>
    /// </summary>
    SchedulingFailed,

    /// <summary>
    ///     <para>控件正在关停并排空呈现目标。</para>
    ///     <para>The control is shutting down and draining its presentation targets.</para>
    /// </summary>
    ShuttingDown,

    /// <summary>
    ///     <para>直出表面或合成目标的分离尚未确认完成。</para>
    ///     <para>Detaching the direct surface or a composition target is not confirmed yet.</para>
    /// </summary>
    DrainUnconfirmed,

    /// <summary>
    ///     <para>未绑定引擎，或引擎尚未完成初始化。</para>
    ///     <para>No engine is bound, or the bound engine is not initialized yet.</para>
    /// </summary>
    NoEngine,

    /// <summary>
    ///     <para>控件没有顶层窗口、顶层窗口不可见，或控件自身不可见。</para>
    ///     <para>The control has no top level, its top level is not visible, or the control itself is not effectively visible.</para>
    /// </summary>
    NotVisible,

    /// <summary>
    ///     <para>顶层窗口处于最小化状态。</para>
    ///     <para>The top level window is minimized.</para>
    /// </summary>
    Minimized,

    /// <summary>
    ///     <para>控件的物理像素宽度或高度不大于 0。</para>
    ///     <para>The physical pixel width or height of the control is not greater than zero.</para>
    /// </summary>
    NoSize,
}

/// <summary>
///     <para>标识播放会话中的一帧。</para>
///     <para>Identifies one frame within a playback session.</para>
/// </summary>
internal readonly record struct VideoFrameStamp(long SessionId, long FrameIndex);

/// <summary>
///     <para>在 UI 线程跟踪单帧提交与交付。回调不得抛出异常。</para>
///     <para>Tracks one frame through submission and delivery on the UI thread. Callbacks must not throw.</para>
/// </summary>
internal interface IVideoFrameTick
{
    /// <summary>
    ///     <para>报告节拍入口跳过渲染的原因。</para>
    ///     <para>Reports why rendering was skipped at tick entry.</para>
    /// </summary>
    void OnTickSkipped(VideoTickSkipReason reason);

    /// <summary>
    ///     <para>目标就绪后提供一帧，无新帧时返回 false。</para>
    ///     <para>Supplies a frame once the target is ready, returning false if none is due.</para>
    /// </summary>
    bool BeforeRender(out VideoFrameStamp stamp);

    /// <summary>
    ///     <para>呈现路径已接受此帧。</para>
    ///     <para>The presentation path accepted this frame.</para>
    /// </summary>
    void OnSubmitted(VideoFrameStamp stamp, VideoPresentationPath path);

    /// <summary>
    ///     <para>呈现路径已确认交付。</para>
    ///     <para>The presentation path confirmed delivery.</para>
    /// </summary>
    void OnDelivered(VideoFrameStamp stamp, VideoPresentationPath path);

    /// <summary>
    ///     <para>当前源帧被引擎拒绝且未提交给 GPU。支持恢复的宿主可继续取下一帧。</para>
    ///     <para>The engine rejected the source frame before GPU submission. Hosts that support recovery can request the next frame.</para>
    /// </summary>
    void OnRejected(VideoFrameStamp stamp, string reason) => OnFailed(stamp, reason);

    /// <summary>
    ///     <para>此帧无法交付，结束跟踪。</para>
    ///     <para>Ends tracking because delivery failed.</para>
    /// </summary>
    void OnFailed(VideoFrameStamp stamp, string reason);
}
