namespace Banned.Video.Playback.Models;

/// <summary>
///     <para>Android 音频焦点状态。</para>
///     <para>Android audio focus state.</para>
/// </summary>
internal enum AndroidAudioFocusState
{
    /// <summary>
    ///     <para>已获得焦点，可正常播放。</para>
    ///     <para>Focus granted for normal playback.</para>
    /// </summary>
    Granted,
    /// <summary>
    ///     <para>短暂丢失，须暂停等待恢复。</para>
    ///     <para>Transient loss requiring a pause until focus returns.</para>
    /// </summary>
    TransientLoss,
    /// <summary>
    ///     <para>短暂丢失但允许压低增益续播。</para>
    ///     <para>Transient loss allowing ducked continuation.</para>
    /// </summary>
    TransientLossCanDuck,
    /// <summary>
    ///     <para>永久丢失，须主动清除播放意图。</para>
    ///     <para>Permanent loss requiring the play intent to be cleared.</para>
    /// </summary>
    PermanentLoss
}

/// <summary>
///     <para>宿主应用的前后台可见性。</para>
///     <para>Host application foreground or background visibility.</para>
/// </summary>
internal enum AndroidHostVisibility
{
    /// <summary>
    ///     <para>前台可见。</para>
    ///     <para>Visible in the foreground.</para>
    /// </summary>
    Foreground,
    /// <summary>
    ///     <para>退到后台。</para>
    ///     <para>Moved to the background.</para>
    /// </summary>
    Background
}

/// <summary>
///     <para>音频输出路由状态。</para>
///     <para>Audio output route state.</para>
/// </summary>
internal enum AndroidRouteState
{
    /// <summary>
    ///     <para>输出路由就绪。</para>
    ///     <para>Output route ready.</para>
    /// </summary>
    Ready,
    /// <summary>
    ///     <para>耳机拔出等变为外放的通知。</para>
    ///     <para>Notified of a switch to loudspeaker such as headset unplugging.</para>
    /// </summary>
    NoisyUnplugged,
    /// <summary>
    ///     <para>输出设备不可用。</para>
    ///     <para>Output device unavailable.</para>
    /// </summary>
    DeviceLost
}

/// <summary>
///     <para>当前阻止播放的原因分类。</para>
///     <para>Reason classification for why playback is currently blocked.</para>
/// </summary>
internal enum AndroidBlockReason
{
    /// <summary>
    ///     <para>无阻塞。</para>
    ///     <para>No blocker.</para>
    /// </summary>
    None,
    /// <summary>
    ///     <para>用户主动暂停。</para>
    ///     <para>Paused by user intent.</para>
    /// </summary>
    UserPaused,
    /// <summary>
    ///     <para>音频焦点永久丢失。</para>
    ///     <para>Audio focus permanently lost.</para>
    /// </summary>
    FocusPermanentLoss,
    /// <summary>
    ///     <para>音频焦点短暂丢失。</para>
    ///     <para>Audio focus transiently lost.</para>
    /// </summary>
    FocusTransientLoss,
    /// <summary>
    ///     <para>宿主位于后台。</para>
    ///     <para>Host is in the background.</para>
    /// </summary>
    Background,
    /// <summary>
    ///     <para>耳机拔出避免外放。</para>
    ///     <para>Headset unplugged to avoid loudspeaker playback.</para>
    /// </summary>
    NoisyUnplugged,
    /// <summary>
    ///     <para>输出设备丢失。</para>
    ///     <para>Output device lost.</para>
    /// </summary>
    RouteLost
}

/// <summary>
///     <para>四个独立状态轴合成后的统一播放决策。</para>
///     <para>Unified playback decision composed from four independent state axes.</para>
/// </summary>
internal readonly record struct AndroidAudioDecision(
    bool ShouldPlay,
    bool IsBlocked,
    float DuckGainMultiplier,
    AndroidBlockReason BlockReason);
