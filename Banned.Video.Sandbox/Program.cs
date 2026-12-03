using Avalonia;

namespace Banned.Video.Sandbox;

/// <summary>
///     <para>沙盒进程入口：在 STA 主线程构建 Avalonia 应用并启动经典桌面生命周期。</para>
///     <para>Sandbox process entry point that builds the Avalonia application on the STA main thread and starts the classic desktop lifetime.</para>
/// </summary>
internal static class Program
{
    /// <summary>
    ///     <para>以命令行参数启动桌面应用；Avalonia 要求初始化在主线程上完成。</para>
    ///     <para>Starts the desktop application with the given command-line arguments; Avalonia requires initialization on the main thread.</para>
    /// </summary>
    /// <param name="args">
    ///     <para>命令行参数，原样转交 Avalonia 生命周期。</para>
    ///     <para>Command-line arguments forwarded unchanged to the Avalonia lifetime.</para>
    /// </param>
    [STAThread]
    public static void Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    /// <summary>
    ///     <para>构建 Avalonia 应用生成器；设计器与单元测试也使用此入口。</para>
    ///     <para>Builds the Avalonia app builder; the designer and unit tests also use this entry point.</para>
    /// </summary>
    /// <returns>
    ///     <para>配置了平台探测与 Trace 日志的生成器。</para>
    ///     <para>A builder configured with platform detection and Trace logging.</para>
    /// </returns>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
                  .UsePlatformDetect()
                  .LogToTrace();
}
