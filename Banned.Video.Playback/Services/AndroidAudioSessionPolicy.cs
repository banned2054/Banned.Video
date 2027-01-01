using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>按独立状态轴管理 Android 播放意图、焦点、可见性与路由的纯托管状态机。</para>
///     <para>Pure-managed state machine tracking Android play intent, focus, visibility and route as independent axes.</para>
/// </summary>
internal sealed class AndroidAudioSessionPolicy
{
    /// <summary>
    ///     <para>允许临时压低增益续播的系数。</para>
    ///     <para>Gain multiplier used while ducking is allowed.</para>
    /// </summary>
    internal const float DuckGain = 0.2f;

    /// <summary>
    ///     <para>用户播放意图；只有显式意图变更可将其置真。</para>
    ///     <para>User play intent; only an explicit intent change can set it to true.</para>
    /// </summary>
    internal bool WantsPlay { get; private set; }
    /// <summary>
    ///     <para>音频焦点状态。</para>
    ///     <para>Audio focus state.</para>
    /// </summary>
    internal AndroidAudioFocusState Focus { get; private set; } = AndroidAudioFocusState.Granted;
    /// <summary>
    ///     <para>宿主前后台状态。</para>
    ///     <para>Host foreground or background state.</para>
    /// </summary>
    internal AndroidHostVisibility Visibility { get; private set; } = AndroidHostVisibility.Foreground;
    /// <summary>
    ///     <para>输出路由状态。</para>
    ///     <para>Output route state.</para>
    /// </summary>
    internal AndroidRouteState Route { get; private set; } = AndroidRouteState.Ready;

    /// <summary>
    ///     <para>按优先级确定阻塞原因；永久丢失与耳机拔出优先于用户暂停。</para>
    ///     <para>Determines the blocking reason by priority; permanent loss and noisy unplug take precedence over user pause.</para>
    /// </summary>
    internal AndroidBlockReason BlockReason =>
        Focus == AndroidAudioFocusState.PermanentLoss ? AndroidBlockReason.FocusPermanentLoss :
        Route == AndroidRouteState.NoisyUnplugged ? AndroidBlockReason.NoisyUnplugged :
        !WantsPlay ? AndroidBlockReason.UserPaused :
        Route != AndroidRouteState.Ready ? AndroidBlockReason.RouteLost :
        Focus == AndroidAudioFocusState.TransientLoss ? AndroidBlockReason.FocusTransientLoss :
        Visibility == AndroidHostVisibility.Background ? AndroidBlockReason.Background :
        AndroidBlockReason.None;

    /// <summary>
    ///     <para>统一决策快照。</para>
    ///     <para>Unified decision snapshot.</para>
    /// </summary>
    internal AndroidAudioDecision Decision
    {
        get
        {
            AndroidBlockReason reason = BlockReason;
            bool shouldPlay = reason == AndroidBlockReason.None;
            float gain = shouldPlay && Focus == AndroidAudioFocusState.TransientLossCanDuck ? DuckGain : 1.0f;
            return new AndroidAudioDecision(shouldPlay, !shouldPlay, gain, reason);
        }
    }

    /// <summary>
    ///     <para>设置用户播放或暂停意图；仅此入口可将意图置真。</para>
    ///     <para>Sets explicit user play or pause intent; only this entry can set intent to true.</para>
    /// </summary>
    internal void SetPlayIntent(bool wantsPlay) => WantsPlay = wantsPlay;

    /// <summary>
    ///     <para>处理音频焦点变更；永久丢失清除用户意图，避免后续误自动续播。</para>
    ///     <para>Handles focus changes; permanent loss clears intent to prevent unintended auto-resume.</para>
    /// </summary>
    internal void OnFocusChange(AndroidAudioFocusState focus)
    {
        Focus = focus;
        // 永久丢失必须清除意图，焦点恢复或回到前台均不得自动续播。
        if (focus == AndroidAudioFocusState.PermanentLoss) WantsPlay = false;
    }

    /// <summary>
    ///     <para>处理前后台切换，不改变用户播放意图。</para>
    ///     <para>Handles visibility transitions without changing user play intent.</para>
    /// </summary>
    internal void OnVisibilityChange(AndroidHostVisibility visibility) => Visibility = visibility;

    /// <summary>
    ///     <para>处理路由变更；耳机拔出清除用户意图以避免外放吵人。</para>
    ///     <para>Handles route changes; noisy unplug clears intent to avoid loudspeaker playback.</para>
    /// </summary>
    internal void OnRouteChange(AndroidRouteState route)
    {
        Route = route;
        if (route == AndroidRouteState.NoisyUnplugged) WantsPlay = false;
    }

    /// <summary>
    ///     <para>把决策直接应用到输出端真实 PCM 增益与静音。</para>
    ///     <para>Applies the decision directly to real output PCM gain and mute.</para>
    /// </summary>
    internal AndroidAudioDecision ApplyTo(IAudioGainControl gainControl)
    {
        AndroidAudioDecision decision = Decision;
        gainControl.SetGain(decision.DuckGainMultiplier, !decision.ShouldPlay);
        return decision;
    }

    /// <summary>
    ///     <para>把决策应用到协调器状态，并把 Ducking 系数交给增益回调。</para>
    ///     <para>Applies the decision to coordinator states and forwards the ducking gain to a callback.</para>
    /// </summary>
    internal AndroidAudioDecision ApplyTo<TFrame>(
        AudioPlaybackCoordinator<TFrame> coordinator, Action<float> applyGain) where TFrame : class, IDisposable
    {
        AndroidAudioDecision decision = ApplyStates(coordinator);
        applyGain(decision.DuckGainMultiplier);
        return decision;
    }

    /// <summary>
    ///     <para>把决策同时应用到协调器状态与输出端真实 PCM 增益。</para>
    ///     <para>Applies the decision to coordinator states and real output PCM gain.</para>
    /// </summary>
    internal AndroidAudioDecision ApplyTo<TFrame>(
        AudioPlaybackCoordinator<TFrame> coordinator, IAudioGainControl gainControl) where TFrame : class, IDisposable
    {
        AndroidAudioDecision decision = ApplyStates(coordinator);
        gainControl.SetGain(decision.DuckGainMultiplier, !decision.ShouldPlay);
        return decision;
    }

    /// <summary>
    ///     <para>同步用户暂停意图与系统阻塞状态。</para>
    ///     <para>Synchronizes user pause intent and system blocking.</para>
    /// </summary>
    private AndroidAudioDecision ApplyStates<TFrame>(AudioPlaybackCoordinator<TFrame> coordinator)
        where TFrame : class, IDisposable
    {
        AndroidAudioDecision decision = Decision;
        coordinator.SetPaused(!WantsPlay);
        coordinator.SetBlocked(!decision.ShouldPlay && WantsPlay);
        return decision;
    }
}
