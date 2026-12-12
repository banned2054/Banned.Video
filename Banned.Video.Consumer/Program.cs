#if ANDROID
using Android.App;
using Android.Runtime;
using Avalonia.Android;
using Banned.Video.Consumer.Presentation.Controls;
#else
using Avalonia;
using Banned.Video.Consumer.Utils;
#endif

namespace Banned.Video.Consumer;

#if ANDROID
/// <summary>
///     <para>为应用进程初始化 Avalonia，Activity 重建时沿用同一应用实例。</para>
///     <para>Initializes Avalonia once per process across activity recreation.</para>
/// </summary>
[Application]
public sealed class ConsumerApplication : AvaloniaAndroidApplication<App>
{
    /// <summary>
    ///     <para>包装 Android 创建的应用句柄。</para>
    ///     <para>Wraps the application handle created by Android.</para>
    /// </summary>
    public ConsumerApplication(nint handle, JniHandleOwnership ownership) : base(handle, ownership) { }
}

/// <summary>
///     <para>由 Android 生命周期创建独立消费测试页。</para>
///     <para>Creates the independent consumer page through the Android lifetime.</para>
/// </summary>
[Activity(Label = "Video Consumer", MainLauncher = true, Exported = true,
          Theme = "@style/Theme.AppCompat.NoActionBar")]
public sealed class MainActivity : AvaloniaMainActivity
{
    /// <summary>
    ///     <para>同一视图回到前台时重新启动合成。</para>
    ///     <para>Restarts composition when the same view returns to the foreground.</para>
    /// </summary>
    protected override void OnResume()
    {
        base.OnResume();
        (Content as ConsumerPage)?.SetResumed(true);
    }

    /// <summary>
    ///     <para>在视图可能仍附着时停止提交并开始排空。</para>
    ///     <para>Stops submitting and begins draining even if the view remains attached.</para>
    /// </summary>
    protected override void OnPause()
    {
        (Content as ConsumerPage)?.SetResumed(false);
        base.OnPause();
    }

    /// <summary>
    ///     <para>区分配置变更引起的重建与正常销毁。</para>
    ///     <para>Distinguishes recreation for a configuration change from normal destruction.</para>
    /// </summary>
    protected override void OnDestroy()
    {
        (Content as ConsumerPage)?.Log($"Destroy ChangingConfigurations={IsChangingConfigurations}");
        base.OnDestroy();
    }
}
#else
/// <summary>
///     <para>桌面验收的显式入口，未指定屏幕时只允许无窗口探测。</para>
///     <para>Explicit desktop entry point allowing only headless probes without a display selector.</para>
/// </summary>
internal static class Program
{
    /// <summary>
    ///     <para>将每个阶段写入本次运行独立的报告。</para>
    ///     <para>Writes each stage to this run's dedicated report.</para>
    /// </summary>
    internal static void Log(string line) => File.AppendAllText(_report, line + Environment.NewLine);

    private static string _report = string.Empty;

    /// <summary>
    ///     <para>运行首帧探测或指定副屏上的消费自检。</para>
    ///     <para>Runs a first-frame probe or a consumer check on the specified secondary screen.</para>
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is not ["--probe", _] && args is not ["--selftest", _, _]) return 2;
        _report = Path.GetFullPath(args[1]);
        try
        {
            File.WriteAllText(_report, string.Empty);
            if (args[0] == "--probe")
            {
                MediaSample.Verify(Log, CancellationToken.None);
                Log("Probe PASS");
                return 0;
            }

            return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            return 1;
        }
    }
}
#endif
