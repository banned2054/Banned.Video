using Android.App;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls.ApplicationLifetimes;
using Banned.Video.FFmpeg.Models;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Android.Presentation.Controls;
using Banned.Video.Sandbox.Android.Services;
using Banned.Video.Sandbox.Android.Services.M9;

namespace Banned.Video.Sandbox.Android;

/// <summary>
///     <para>为每个活动创建独立的沙盒页面。</para>
///     <para>Creates a separate sandbox page for each activity.</para>
/// </summary>
public sealed class App : global::Avalonia.Application
{
    /// <summary>
    ///     <para>注册当前构建的页面工厂。</para>
    ///     <para>Registers the page factory for this build.</para>
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IActivityApplicationLifetime mobile)
#if ANDROID_EGL_PROBE
            mobile.MainViewFactory = static () => new AndroidProbePage();
#elif M85_ACCEPTANCE
            mobile.MainViewFactory = static () => PlaybackActivity.SynthMode
                ? new SynthComparePage()
                : new PlaybackPage(PlaybackActivity.Run);
#else
            mobile.MainViewFactory = static () => new PlaybackPage(PlaybackActivity.Run);
#endif
        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>
///     <para>在进程内初始化一次 Avalonia。</para>
///     <para>Initializes Avalonia once per process.</para>
/// </summary>
[ApplicationAttribute]
public sealed class SandboxApplication : AvaloniaAndroidApplication<App>
{
    /// <summary>
    ///     <para>包装系统创建的应用句柄。</para>
    ///     <para>Wraps the system application handle.</para>
    /// </summary>
    public SandboxApplication(nint handle, JniHandleOwnership ownership) : base(handle, ownership) { }

    /// <summary>
    ///     <para>探测构建仅允许 EGL，普通构建保留 Vulkan 优先顺序。</para>
    ///     <para>Requires EGL for probes and keeps Vulkan first in regular builds.</para>
    /// </summary>
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
        base.CustomizeAppBuilder(builder).With(new AndroidPlatformOptions
        {
#if ANDROID_EGL_PROBE
            RenderingMode = [AndroidRenderingMode.Egl],
#else
            RenderingMode = ProcessName?.EndsWith(":egl", System.StringComparison.Ordinal) == true
                ? [AndroidRenderingMode.Egl]
                : [AndroidRenderingMode.Vulkan, AndroidRenderingMode.Egl, AndroidRenderingMode.Software],
#endif
        });
}

/// <summary>
///     <para>将前后台变化转发给播放页。</para>
///     <para>Forwards foreground changes to the playback page.</para>
/// </summary>
public abstract class PlaybackActivity : AvaloniaMainActivity
{
#if M85_ACCEPTANCE
    internal static bool GridSample;
    internal static bool SynthMode;
    internal static long SoakSeconds;
    internal static global::Android.Views.View? CurrentRoot;
    private WindowSamples? _samples;
#endif
    internal static PlaybackRun Run;
    private static System.WeakReference<PlaybackActivity>? s_currentActivity;
    private PlaybackPage? _audioPage;
    private AndroidAudioHostBridge? _audioBridge;
    private bool _resumed;

    /// <summary>
    ///     <para>通过当前活动弱引用为指定页面绑定已打开的音频会话，仅当页面仍为活动内容时生效，并返回实际绑定的活动实例。</para>
    ///     <para>Binds an open audio session for the specified page through a weak activity reference only while it is active content, returning the bound activity.</para>
    /// </summary>
    internal static bool TryBindM9AudioSession<TFrame>(
        PlaybackPage page, MediaTrackInfo? selectedTrack, AndroidAudioSessionPolicy policy,
        AudioPlaybackCoordinator<TFrame> coordinator, AAudioOutput output, System.Action? apply,
        out PlaybackActivity? boundActivity) where TFrame : class, System.IDisposable
    {
        boundActivity = null;
        if (s_currentActivity is { } current &&
            current.TryGetTarget(out PlaybackActivity? activity) &&
            ReferenceEquals(activity.Content, page) &&
            activity.BindM9AudioSession(selectedTrack, policy, coordinator, output, apply))
        {
            boundActivity = activity;
            return true;
        }
        return false;
    }

    /// <summary>
    ///     <para>若当前活动弱引用仍关联指定页面，则解除其音频宿主监听并归还焦点。</para>
    ///     <para>Unbinds audio host listeners and releases focus if the weak activity reference still associates with the specified page.</para>
    /// </summary>
    internal static void UnbindM9AudioSessionIfCurrent(PlaybackPage page)
    {
        if (s_currentActivity is { } current &&
            current.TryGetTarget(out PlaybackActivity? activity) &&
            (ReferenceEquals(activity.Content, page) || ReferenceEquals(activity._audioPage, page)))
            activity.UnbindM9AudioSession();
    }

    /// <summary>
    ///     <para>若本活动当前音频宿主仍绑定在指定页面上，则解除监听并归还焦点。</para>
    ///     <para>Unbinds listeners and releases focus if this activity's audio host is still bound to the specified page.</para>
    /// </summary>
    internal void UnbindM9AudioSessionIfBound(PlaybackPage page)
    {
        if (ReferenceEquals(_audioPage, page)) UnbindM9AudioSession();
    }

    /// <summary>
    ///     <para>若本活动当前音频宿主仍绑定在指定页面上，则重新向系统申请音频焦点。</para>
    ///     <para>Reacquires system audio focus if this activity's audio host is still bound to the specified page.</para>
    /// </summary>
    internal bool ReacquireAudioFocusIfBound(PlaybackPage page)
    {
        if (!ReferenceEquals(_audioPage, page) || _audioBridge is not { } bridge) return false;
        bridge.RequestFocus();
        return true;
    }

    /// <summary>
    ///     <para>仅在前台为明确选中的音轨绑定已打开的音频会话。调用方在关闭输出前解除绑定。</para>
    ///     <para>Binds an open audio session to an explicitly selected track in the foreground. Unbind before closing the output.</para>
    /// </summary>
    internal bool BindM9AudioSession<TFrame>(
        MediaTrackInfo? selectedTrack, AndroidAudioSessionPolicy policy,
        AudioPlaybackCoordinator<TFrame> coordinator, AAudioOutput output) where TFrame : class, System.IDisposable =>
        BindM9AudioSession(selectedTrack, policy, coordinator, output, null);

    /// <summary>
    ///     <para>仅在前台为明确选中的音轨绑定已打开的音频会话，并允许传入统一策略应用回调。调用方在关闭输出前解除绑定。</para>
    ///     <para>Binds an open audio session to an explicitly selected track in the foreground with an optional policy-apply callback. Unbind before closing the output.</para>
    /// </summary>
    internal bool BindM9AudioSession<TFrame>(
        MediaTrackInfo? selectedTrack, AndroidAudioSessionPolicy policy,
        AudioPlaybackCoordinator<TFrame> coordinator, AAudioOutput output,
        System.Action? apply) where TFrame : class, System.IDisposable
    {
        UnbindM9AudioSession();
        if (!_resumed ||
            Content is not PlaybackPage { IsLoaded: true } page ||
            selectedTrack is not { Kind: MediaTrackKind.Audio } ||
            !policy.WantsPlay ||
            !output.IsOpen) return false;

        policy.OnVisibilityChange(AndroidHostVisibility.Foreground);
        System.Action effectiveApply = apply ?? (() => policy.ApplyTo(coordinator, output));
        _audioBridge = new AndroidAudioHostBridge(this, policy, effectiveApply);
        _audioPage = page;
        page.DetachedFromVisualTree += OnAudioPageDetached;
        return true;
    }

    /// <summary>
    ///     <para>页面移出可视树时立即归还焦点。</para>
    ///     <para>Releases focus as soon as the page leaves the visual tree.</para>
    /// </summary>
    private void OnAudioPageDetached(object? sender, VisualTreeAttachmentEventArgs args) => UnbindM9AudioSession();

    /// <summary>
    ///     <para>解除宿主监听，协调器和设备仍由会话所有者释放。</para>
    ///     <para>Removes host listeners while leaving coordinator and device disposal to the session owner.</para>
    /// </summary>
    internal void UnbindM9AudioSession()
    {
        if (_audioPage != null) _audioPage.DetachedFromVisualTree -= OnAudioPageDetached;
        _audioPage = null;
        var bridge = _audioBridge;
        _audioBridge = null;
        bridge?.Dispose();
    }

    /// <inheritdoc />
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        s_currentActivity = new System.WeakReference<PlaybackActivity>(this);
        Run = PlaybackRun.Select(this is EglActivity, Intent?.GetStringExtra("group"),
                                 Intent?.GetStringExtra("size"), Intent?.GetLongExtra("fail", -1) ?? -1,
                                 Intent?.GetBooleanExtra("hold", false) == true,
                                 Intent?.GetBooleanExtra("skia", false) == true,
                                 Intent?.GetBooleanExtra("audio", false) == true);
#if M85_ACCEPTANCE
        GridSample = Intent?.GetBooleanExtra("grid", false) == true;
        SynthMode = Intent?.GetBooleanExtra("synth", false) == true;
        SoakSeconds = Intent?.GetLongExtra("soakSec", 0) ?? 0;
#endif
        base.OnCreate(savedInstanceState);
    }

    /// <summary>
    ///     <para>恢复时从头播放。</para>
    ///     <para>Restarts playback on resume.</para>
    /// </summary>
    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        _audioBridge?.OnResume();
#if M85_ACCEPTANCE
        CurrentRoot = Window?.DecorView;
        if (!SynthMode && Intent?.GetBooleanExtra("pixels", false) == true && Window?.DecorView is { } root)
        {
            _samples = new WindowSamples();
            root.PostDelayed(() => _samples?.Start(root), 400);
        }
#endif
        (Content as PlaybackPage)?.SetResumed(true);
    }

    /// <summary>
    ///     <para>进入后台时停止提交。</para>
    ///     <para>Stops submission on pause.</para>
    /// </summary>
    protected override void OnPause()
    {
        _resumed = false;
        _audioBridge?.OnPause();
        (Content as PlaybackPage)?.SetResumed(false);
#if M85_ACCEPTANCE
        _samples?.Stop();
        _samples = null;
#endif
        base.OnPause();
    }

    /// <summary>
    ///     <para>活动销毁时兜底释放音频焦点与广播监听。</para>
    ///     <para>Releases focus and broadcast listeners on activity destruction even if the page did not detach.</para>
    /// </summary>
    protected override void OnDestroy()
    {
        try
        {
            UnbindM9AudioSession();
            if (s_currentActivity is { } current &&
                current.TryGetTarget(out PlaybackActivity? target) &&
                ReferenceEquals(target, this))
                s_currentActivity = null;
        }
        finally
        {
            base.OnDestroy();
        }
    }
}

/// <summary>
///     <para>沿用默认后端顺序的回读入口。</para>
///     <para>Readback entry with the default backend order.</para>
/// </summary>
[Activity(Name = "org.banned.video.m8sandbox.MainActivity", Label = "Video M8", MainLauncher = true,
#if ANDROID_SKIA_PROBE || M85_ACCEPTANCE
          ScreenOrientation = global::Android.Content.PM.ScreenOrientation.SensorLandscape,
#endif
          Exported = true, Theme = "@style/Theme.AppCompat.NoActionBar")]
public sealed class MainActivity : PlaybackActivity;

/// <summary>
///     <para>独立进程确保在 Avalonia 初始化之前选定 EGL。</para>
///     <para>Uses a separate process to select EGL before Avalonia initializes.</para>
/// </summary>
[Activity(Name = "org.banned.video.m8sandbox.EglActivity", Process = ":egl", Exported = true,
#if M85_ACCEPTANCE
          ScreenOrientation = global::Android.Content.PM.ScreenOrientation.SensorLandscape,
#endif
          Theme = "@style/Theme.AppCompat.NoActionBar")]
public sealed class EglActivity : PlaybackActivity;
