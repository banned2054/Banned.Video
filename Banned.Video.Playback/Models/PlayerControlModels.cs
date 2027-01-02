namespace Banned.Video.Playback.Models;

/// <summary>
///     <para>面向播放控制协调器的高层生命周期状态。</para>
///     <para>High-level lifecycle state exposed by the playback control coordinator.</para>
/// </summary>
internal enum PlayerState
{
    /// <summary>
    ///     <para>未设置媒体源或已关闭清空。</para>
    ///     <para>No media source is set or the player has been closed.</para>
    /// </summary>
    Empty,
    /// <summary>
    ///     <para>已接受媒体源，正在清理旧会话或异步打开新源。</para>
    ///     <para>Source accepted; closing previous session or opening the new source.</para>
    /// </summary>
    Opening,
    /// <summary>
    ///     <para>已完成打开与初始预备，但尚未请求自动播放。</para>
    ///     <para>Opened and prepared without an active play request.</para>
    /// </summary>
    Ready,
    /// <summary>
    ///     <para>播放意图有效且无阻塞、暂离或缓冲中断，媒体时钟正常运行。</para>
    ///     <para>Play intent is active with no blocking, detachment or buffering.</para>
    /// </summary>
    Playing,
    /// <summary>
    ///     <para>播放意图有效，但因预缓冲、欠载、系统中断或设备恢复暂时阻塞。</para>
    ///     <para>Play intent is active but blocked by prebuffer, underrun, interruption or recovery.</para>
    /// </summary>
    Buffering,
    /// <summary>
    ///     <para>用户主动暂停，媒体位置冻结。</para>
    ///     <para>Explicitly paused by the user with media position frozen.</para>
    /// </summary>
    Paused,
    /// <summary>
    ///     <para>正在建立新的定位时间段。</para>
    ///     <para>Establishing a new seek segment.</para>
    /// </summary>
    Seeking,
    /// <summary>
    ///     <para>已停止并释放活动会话，保留媒体源路径，位置归零。</para>
    ///     <para>Stopped with active session released, source retained and position reset to zero.</para>
    /// </summary>
    Stopped,
    /// <summary>
    ///     <para>媒体自然播完，保留末帧状态且仅通知一次。</para>
    ///     <para>Natural end reached with end state retained and notified once.</para>
    /// </summary>
    Ended,
    /// <summary>
    ///     <para>当前请求或清理遇到不可恢复错误。</para>
    ///     <para>The current request or cleanup encountered an unrecoverable fault.</para>
    /// </summary>
    Failed
}

/// <summary>
///     <para>进入 <see cref="PlayerState.Buffering" /> 状态的细分原因。</para>
///     <para>Specific reason for being in <see cref="PlayerState.Buffering" />.</para>
/// </summary>
internal enum BufferingReason
{
    /// <summary>
    ///     <para>无缓冲阻塞。</para>
    ///     <para>Not buffering.</para>
    /// </summary>
    None,
    /// <summary>
    ///     <para>起播预缓冲尚未就绪。</para>
    ///     <para>Initial startup prebuffering is in progress.</para>
    /// </summary>
    StartupPrebuffer,
    /// <summary>
    ///     <para>播放途中发生欠载再缓冲。</para>
    ///     <para>Playback underrun rebuffering is in progress.</para>
    /// </summary>
    Underrun,
    /// <summary>
    ///     <para>系统焦点丢失、后台挂起或视觉树暂离引起的阻塞。</para>
    ///     <para>Blocked by system focus loss, backgrounding or visual-tree detachment.</para>
    /// </summary>
    SystemInterrupted,
    /// <summary>
    ///     <para>音频或呈现设备正在恢复重建。</para>
    ///     <para>Audio or presentation device recovery is in progress.</para>
    /// </summary>
    DeviceRecovery
}

/// <summary>
///     <para>播放控制层暴露的不可变故障诊断信息。</para>
///     <para>Immutable fault diagnostic exposed by the playback control layer.</para>
/// </summary>
internal sealed record PlayerFaultInfo(
    PlaybackFaultStage Stage, string Message, long SessionGeneration,
    bool IsRecoverable = true, int NativeErrorCode = 0);

/// <summary>
///     <para>播放控制协调器在单次状态转换后原子发布的不可变状态快照。</para>
///     <para>Immutable state snapshot atomically published by the playback control coordinator after each transition.</para>
/// </summary>
internal readonly record struct PlayerSnapshot(
    PlayerState State, BufferingReason BufferingReason, long CommandId,
    long SessionGeneration, long SegmentGeneration, string? SourcePath,
    TimeSpan Position, TimeSpan? Duration, bool CanSeek,
    bool IsPausedByUser, bool IsBlockedBySystem, bool IsDetached,
    int EndedCount, PlayerFaultInfo? Fault, bool HasActiveSession);
