using Avalonia;

namespace Banned.Mpv.Sandbox;

internal static class Program
{
    // Avalonia 要求初始化在主线程上完成。
    [STAThread]
    public static void Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    // Avalonia 设计器与单元测试也使用此入口。
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
                  .UsePlatformDetect()
                  .LogToTrace();
}
