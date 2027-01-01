#if ANDROID
using Android.Content;
using Android.Media;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using System;

namespace Banned.Video.Sandbox.Android.Services.M9;

/// <summary>
///     <para>在主线程绑定音频焦点和耳机拔出事件，宿主在生命周期回调中转发可见性并释放绑定。</para>
///     <para>Binds focus and noisy events on the main thread. The host forwards visibility and disposes the binding on that thread.</para>
/// </summary>
internal sealed class AndroidAudioHostBridge : IDisposable
{
    private readonly Context _application;
    private readonly AudioManager _manager;
    private readonly AndroidAudioSessionPolicy _policy;
    private readonly FocusListener _listener;
    private readonly NoisyReceiver _receiver;
    private readonly AudioFocusRequestClass _request;
    private Action? _apply;
    private bool _registered, _requested;

    /// <summary>
    ///     <para>使用应用上下文注册接收器并申请焦点，状态变化后通知宿主应用策略。</para>
    ///     <para>Registers with the application context and requests focus, notifying the host to apply policy changes.</para>
    /// </summary>
    internal AndroidAudioHostBridge(Context context, AndroidAudioSessionPolicy policy, Action apply)
    {
        _application = context.ApplicationContext ?? throw new InvalidOperationException("Missing application context.");
        _manager = _application.GetSystemService(Context.AudioService) as AudioManager
                   ?? throw new InvalidOperationException("Missing audio service.");
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _listener = new FocusListener(this);
        _receiver = new NoisyReceiver(this);
        try
        {
            using var builder = new AudioFocusRequestClass.Builder(AudioFocus.Gain);
            builder.SetOnAudioFocusChangeListener(_listener);
            // 要求系统发送降音回调，由策略统一控制 PCM，避免系统重复衰减。
            builder.SetWillPauseWhenDucked(true);
            _request = builder.Build() ?? throw new InvalidOperationException("Cannot build audio focus request.");
            using var filter = new IntentFilter(AudioManager.ActionAudioBecomingNoisy);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                _application.RegisterReceiver(_receiver, filter, ReceiverFlags.NotExported);
            else
                _application.RegisterReceiver(_receiver, filter);
            _registered = true;
            RequestFocus();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>用户重新播放时可再次申请焦点，未获授权期间保持阻塞。</para>
    ///     <para>Reacquires focus on explicit playback and blocks until granted.</para>
    /// </summary>
    internal void RequestFocus()
    {
        ObjectDisposedException.ThrowIf(_apply == null, this);
        var result = _manager.RequestAudioFocus(_request);
        _requested = true;
        _policy.OnFocusChange(result == AudioFocusRequest.Granted
                                  ? AndroidAudioFocusState.Granted
                                  : AndroidAudioFocusState.TransientLoss);
        _apply();
    }

    /// <summary>
    ///     <para>宿主暂停时阻塞播放。</para>
    ///     <para>Blocks playback on host pause.</para>
    /// </summary>
    internal void OnPause() => SetVisibility(AndroidHostVisibility.Background);

    /// <summary>
    ///     <para>恢复前台可见性，保留用户播放意图。</para>
    ///     <para>Restores foreground visibility while preserving user intent.</para>
    /// </summary>
    internal void OnResume() => SetVisibility(AndroidHostVisibility.Foreground);

    /// <summary>
    ///     <para>转发仍在绑定期间的可见性事件。</para>
    ///     <para>Forwards visibility while bound.</para>
    /// </summary>
    private void SetVisibility(AndroidHostVisibility visibility)
    {
        if (_apply == null) return;
        _policy.OnVisibilityChange(visibility);
        _apply();
    }

    /// <summary>
    ///     <para>幂等解绑接收器并释放焦点及回调对象。</para>
    ///     <para>Idempotently unregisters the receiver and releases focus and callbacks.</para>
    /// </summary>
    public void Dispose()
    {
        if (_apply == null) return;
        _apply = null;
        try
        {
            if (_registered) _application.UnregisterReceiver(_receiver);
        }
        finally
        {
            try
            {
                if (_requested) _manager.AbandonAudioFocusRequest(_request);
            }
            finally
            {
                _request?.Dispose();
                _listener.Dispose();
                _receiver.Dispose();
            }
        }
    }

    /// <summary>
    ///     <para>转发四类系统焦点事件。</para>
    ///     <para>Forwards the four system focus events.</para>
    /// </summary>
    private sealed class FocusListener(AndroidAudioHostBridge owner) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        /// <summary>
        ///     <para>忽略未知事件与解绑后到达的通知。</para>
        ///     <para>Ignores unknown events and notifications after disposal.</para>
        /// </summary>
        public void OnAudioFocusChange(AudioFocus focusChange)
        {
            if (owner._apply == null) return;
            AndroidAudioFocusState? state = focusChange switch
            {
                AudioFocus.Gain => AndroidAudioFocusState.Granted,
                AudioFocus.Loss => AndroidAudioFocusState.PermanentLoss,
                AudioFocus.LossTransient => AndroidAudioFocusState.TransientLoss,
                AudioFocus.LossTransientCanDuck => AndroidAudioFocusState.TransientLossCanDuck,
                _ => null
            };
            if (state == null) return;
            owner._policy.OnFocusChange(state.Value);
            owner._apply();
        }
    }

    /// <summary>
    ///     <para>接收输出路由即将外放的系统广播。</para>
    ///     <para>Receives system broadcasts about imminent noisy routing.</para>
    /// </summary>
    private sealed class NoisyReceiver(AndroidAudioHostBridge owner) : BroadcastReceiver
    {
        /// <summary>
        ///     <para>耳机拔出后清除自动续播意图。</para>
        ///     <para>Clears automatic resume intent on unplug.</para>
        /// </summary>
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (owner._apply == null || intent?.Action != AudioManager.ActionAudioBecomingNoisy) return;
            owner._policy.OnRouteChange(AndroidRouteState.NoisyUnplugged);
            owner._apply();
        }
    }
}
#endif
