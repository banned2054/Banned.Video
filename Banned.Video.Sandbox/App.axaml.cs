using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Banned.Video.Sandbox.Presentation.Views;

namespace Banned.Video.Sandbox;

/// <summary>
///     <para>沙盒应用的 Avalonia 入口类型，负责加载 XAML 资源并在桌面生命周期就绪后创建主窗口。</para>
///     <para>Avalonia entry type of the sandbox application; it loads XAML resources and creates the main window once the desktop lifetime is ready.</para>
/// </summary>
public sealed partial class App : Application
{
    /// <summary>
    ///     <para>加载 <c>App.axaml</c> 中定义的应用程序资源与主题。</para>
    ///     <para>Loads the application resources and themes defined in <c>App.axaml</c>.</para>
    /// </summary>
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <summary>
    ///     <para>桌面生命周期就绪后创建并指定 <see cref="MainWindow" />；自检选屏失败时不指派主窗口并投递失败退出，随后交回基类完成其余初始化。</para>
    ///     <para>Creates and assigns <see cref="MainWindow" /> once the desktop lifetime is ready; when self-test screen selection fails, leaves the main window unassigned and posts a failure shutdown instead, then hands back to the base implementation for the remaining initialization.</para>
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Program.M9WindowArguments is { } m9Arguments)
            {
                var m9Window = new M9Window(m9Arguments);
                if (m9Window.TryPrepare())
                    desktop.MainWindow = m9Window;
                else
                    Dispatcher.UIThread.Post(() => desktop.Shutdown(Program.SelfTestExitCode));

                base.OnFrameworkInitializationCompleted();
                return;
            }

            if (Program.WindowArguments is { } arguments)
            {
                var playback = new M8Window(arguments);
                if (playback.TryPrepare())
                    desktop.MainWindow = playback;
                else
                    Dispatcher.UIThread.Post(() => desktop.Shutdown(Program.SelfTestExitCode));

                base.OnFrameworkInitializationCompleted();
                return;
            }

            var window = new MainWindow(
                Program.SelfTestReportPath,
                Program.SelfTestScreenSelector,
                exitCode => Program.SelfTestExitCode = exitCode);

            if (window.SelfTestStartupAborted)
            {
                // 选屏失败：MainWindow 保持为 null，生命周期启动时不会展示任何窗口。此时主循环尚未启动，直接 Shutdown 会同步关停
                // Dispatcher 并使随后启动主循环时抛异常，因此投递到主循环内以失败码退出。
                Dispatcher.UIThread.Post(() => desktop.Shutdown(Program.SelfTestExitCode));
            }
            else
            {
                desktop.MainWindow = window;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
