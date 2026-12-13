using Android.App;
using Android.Runtime;
using Avalonia.Android;
using Avalonia.Controls.ApplicationLifetimes;
using Banned.Video.Sandbox.Android.Presentation.Controls;

namespace Banned.Video.Sandbox.Android;

/// <summary>
///     <para>为每个活动创建独立的播放页。</para>
///     <para>Creates a separate playback page for each activity.</para>
/// </summary>
public sealed class App : global::Avalonia.Application
{
    /// <summary>
    ///     <para>注册播放页工厂。</para>
    ///     <para>Registers the playback page factory.</para>
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IActivityApplicationLifetime mobile)
            mobile.MainViewFactory = static () => new PlaybackPage();
        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>
///     <para>在进程内初始化一次 Avalonia。</para>
///     <para>Initializes Avalonia once per process.</para>
/// </summary>
[Application]
public sealed class SandboxApplication : AvaloniaAndroidApplication<App>
{
    /// <summary>
    ///     <para>包装系统创建的应用句柄。</para>
    ///     <para>Wraps the system application handle.</para>
    /// </summary>
    public SandboxApplication(nint handle, JniHandleOwnership ownership) : base(handle, ownership) { }
}

/// <summary>
///     <para>将前后台变化转发给播放页。</para>
///     <para>Forwards foreground changes to the playback page.</para>
/// </summary>
[Activity(Label = "Video M8", MainLauncher = true, Exported = true, Theme = "@style/Theme.AppCompat.NoActionBar")]
public sealed class MainActivity : AvaloniaMainActivity
{
    /// <summary>
    ///     <para>恢复时从头播放。</para>
    ///     <para>Restarts playback on resume.</para>
    /// </summary>
    protected override void OnResume()
    {
        base.OnResume();
        (Content as PlaybackPage)?.SetResumed(true);
    }

    /// <summary>
    ///     <para>进入后台时停止提交。</para>
    ///     <para>Stops submission on pause.</para>
    /// </summary>
    protected override void OnPause()
    {
        (Content as PlaybackPage)?.SetResumed(false);
        base.OnPause();
    }
}
