using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>会话后端打开成功后返回的活动实例及初始媒体元数据。</para>
///     <para>Active session instance and initial media metadata returned after a successful backend open.</para>
/// </summary>
/// <param name="Instance"><para>已建立的活动会话实例。</para><para>Opened active session instance.</para></param>
/// <param name="Duration"><para>已知媒体时长；未知时为空。</para><para>Known media duration, or null when unknown.</para></param>
/// <param name="CanSeek"><para>是否支持定位。</para><para>Whether seeking is supported.</para></param>
/// <param name="InitialPosition"><para>初始媒体位置。</para><para>Initial media position.</para></param>
internal readonly record struct PlayerOpenResult(
    IPlayerSessionInstance Instance,
    TimeSpan? Duration,
    bool CanSeek,
    TimeSpan InitialPosition);

/// <summary>
///     <para>供 <see cref="PlaybackController" /> 驱动的最小会话后端工厂契约，解耦状态机与具体解码/模拟实现。</para>
///     <para>Minimal session backend factory contract driven by <see cref="PlaybackController" />, decoupling the state machine from concrete or mock backends.</para>
/// </summary>
internal interface IPlayerSessionBackend
{
    /// <summary>
    ///     <para>按指定路径与会话代次异步打开新会话；允许由取消令牌打断等待。</para>
    ///     <para>Asynchronously opens a new session for the specified path and session generation, supporting cancellation.</para>
    /// </summary>
    Task<PlayerOpenResult> OpenAsync(string path, long sessionGeneration, CancellationToken cancellationToken);
}

/// <summary>
///     <para>单个已打开播放会话实例的最小控制与不可取消清理契约。</para>
///     <para>Minimal control and non-cancellable cleanup contract for a single opened playback session instance.</para>
/// </summary>
internal interface IPlayerSessionInstance
{
    /// <summary>
    ///     <para>转发用户暂停或恢复意图。</para>
    ///     <para>Forwards user pause or resume intent.</para>
    /// </summary>
    void SetUserPaused(bool paused);

    /// <summary>
    ///     <para>转发系统焦点或路由阻塞状态。</para>
    ///     <para>Forwards system focus or route blocking state.</para>
    /// </summary>
    void SetSystemBlocked(bool blocked);

    /// <summary>
    ///     <para>转发宿主视觉树脱离或重新附着状态。</para>
    ///     <para>Forwards host visual-tree detachment or reattachment state.</para>
    /// </summary>
    void SetDetached(bool detached);

    /// <summary>
    ///     <para>请求停止活动输出与生产端，等待后续不可取消关闭完成回收。</para>
    ///     <para>Requests stopping active output and producers ahead of non-cancellable close cleanup.</para>
    /// </summary>
    void RequestStop();

    /// <summary>
    ///     <para>执行不可取消的会话清理与资源回收；失败或超时时抛异常以保留所有权供后续重试。</para>
    ///     <para>Performs non-cancellable session cleanup; throws on failure or timeout so ownership is retained for retry.</para>
    /// </summary>
    ValueTask CloseAsync();
}
