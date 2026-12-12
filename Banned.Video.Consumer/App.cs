using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
#if !ANDROID
using Avalonia.Threading;
#endif
using Banned.Video.Consumer.Presentation.Controls;

namespace Banned.Video.Consumer;

/// <summary>
///     <para>由平台入口提供生命周期，两个宿主复用同一测试页。</para>
///     <para>Uses the platform lifetime to host the same test page on both targets.</para>
/// </summary>
public sealed class App : Application
{
    /// <summary>
    ///     <para>加载按钮样式。</para>
    ///     <para>Loads button styles.</para>
    /// </summary>
    public override void Initialize() => Styles.Add(new FluentTheme());

    /// <summary>
    ///     <para>在平台准备就绪后挂载测试页。</para>
    ///     <para>Attaches the test page when the platform is ready.</para>
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
#if ANDROID
        if (ApplicationLifetime is IActivityApplicationLifetime mobile)
            mobile.MainViewFactory = static () => new ConsumerPage();
#else
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            StartDesktop(desktop);
#endif
        base.OnFrameworkInitializationCompleted();
    }

#if !ANDROID
    /// <summary>
    ///     <para>只在唯一匹配尺寸、缩放和位置的副屏上显示窗口，选屏失败直接退出。</para>
    ///     <para>Shows a window only on a unique secondary display matching size, scale and position.</para>
    /// </summary>
    private static void StartDesktop(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var window = new Window
        {
            Width = 800, Height = 450,
            CanResize = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Title = "Banned.Video Consumer"
        };

        var screen = window.Screens.All.SingleOrDefault(candidate =>
        {
            var b = candidate.Bounds;
            string key = FormattableString.Invariant($"{b.Width}x{b.Height}@{candidate.Scaling},{b.X},{b.Y}");
            Program.Log($"Display={key} Primary={candidate.IsPrimary}");
            return !candidate.IsPrimary && key == desktop.Args?[2];
        });
        if (screen is null ||
            screen.WorkingArea.Width < (window.Width + 128) * screen.Scaling ||
            screen.WorkingArea.Height < (window.Height + 128) * screen.Scaling)
        {
            Program.Log("No matching secondary screen with sufficient space.");
            Dispatcher.UIThread.Post(() => desktop.Shutdown(2));
            return;
        }

        window.Position = new PixelPoint(screen.WorkingArea.X + (int)(64 * screen.Scaling),
                                         screen.WorkingArea.Y + (int)(64 * screen.Scaling));
        var page = new ConsumerPage();
        bool finished = false;
        window.Closing += (_, e) =>
        {
            if (finished) return;
            e.Cancel = true;
            page.Cancel();
        };
        window.Opened += async (_, _) => await page.RunDesktopAsync(Program.Log, exitCode =>
        {
            finished = true;
            desktop.Shutdown(exitCode);
        });
        window.Content = page;
        desktop.MainWindow = window;
    }
#endif
}
