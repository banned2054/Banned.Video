using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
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
    ///     <para>桌面生命周期就绪后创建并指定 <see cref="MainWindow" />，随后交回基类完成其余初始化。</para>
    ///     <para>Creates and assigns <see cref="MainWindow" /> once the desktop lifetime is ready, then hands back to the base implementation for the remaining initialization.</para>
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
