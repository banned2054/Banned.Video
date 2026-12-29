using Android.App;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls.ApplicationLifetimes;
using Banned.Video.Sandbox.Android.Presentation.Controls;
using Banned.Video.Sandbox.Android.Services;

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

    /// <inheritdoc />
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Run = PlaybackRun.Select(this is EglActivity, Intent?.GetStringExtra("group"),
                                 Intent?.GetStringExtra("size"), Intent?.GetLongExtra("fail", -1) ?? -1,
                                 Intent?.GetBooleanExtra("hold", false) == true,
                                 Intent?.GetBooleanExtra("skia", false) == true);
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
        (Content as PlaybackPage)?.SetResumed(false);
#if M85_ACCEPTANCE
        _samples?.Stop();
        _samples = null;
#endif
        base.OnPause();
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
