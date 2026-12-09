using Avalonia;
using System;

namespace Banned.Video.Sandbox;

/// <summary>
///     <para>沙盒进程入口：在 STA 主线程构建 Avalonia 应用并启动经典桌面生命周期。</para>
///     <para>Sandbox process entry point that builds the Avalonia application on the STA main thread and starts the classic desktop lifetime.</para>
/// </summary>
internal static class Program
{
    /// <summary>
    ///     <para>获取命令行指定的自动化验收报告输出路径；未启用自检模式时为 <see langword="null" />。</para>
    ///     <para>Gets the automated self-test report output path specified on the command line, or <see langword="null" /> when self-test mode is not enabled.</para>
    /// </summary>
    internal static string? SelfTestReportPath { get; private set; }

    /// <summary>
    ///     <para>获取命令行指定的自检目标屏选择器（<c>primary</c> 或像素尺寸 <c>WxH</c>）；未启用自检模式或未给出 <c>--selftest-screen</c> 时为 <see langword="null" />。</para>
    ///     <para>Gets the self-test target display selector specified on the command line (<c>primary</c> or a pixel size <c>WxH</c>), or <see langword="null" /> when self-test mode is not enabled or <c>--selftest-screen</c> is absent.</para>
    /// </summary>
    internal static string? SelfTestScreenSelector { get; private set; }

    /// <summary>
    ///     <para>获取命令行指定的外部 mpv <c>.hook</c> / <c>.glsl</c> 脚本路径；未给出 <c>--hook</c> 时为 <see langword="null" />。</para>
    ///     <para>Gets the external mpv <c>.hook</c> / <c>.glsl</c> script path specified on the command line, or <see langword="null" /> when <c>--hook</c> is absent.</para>
    /// </summary>
    internal static string? HookPath { get; private set; }

    /// <summary>
    ///     <para>获取 <c>--hook</c> 开关存在但缺少取值时的错误文本；参数完整或未出现该开关时为 <see langword="null" />。</para>
    ///     <para>Gets the error text recorded when the <c>--hook</c> switch is present without a value, or <see langword="null" /> when the argument is complete or absent.</para>
    /// </summary>
    internal static string? HookArgumentError { get; private set; }

    /// <summary>
    ///     <para>获取或设置自动化验收完成后返回给操作系统的进程退出码（<c>0</c> 表示通过，<c>1</c> 表示失败）。</para>
    ///     <para>Gets or sets the process exit code returned to the operating system after the automated self-test completes (<c>0</c> for pass, <c>1</c> for fail).</para>
    /// </summary>
    internal static int SelfTestExitCode { get; set; }

    /// <summary>
    ///     <para>以命令行参数启动桌面应用；支持可选的 <c>--selftest &lt;reportPath&gt;</c> 自动化验收模式及其 <c>--selftest-screen &lt;selector&gt;</c> 选屏参数，以及可选的 <c>--hook &lt;path&gt;</c> 外部 mpv 着色器，并返回进程退出码。</para>
    ///     <para>Starts the desktop application with the given command-line arguments; supports an optional <c>--selftest &lt;reportPath&gt;</c> automated verification mode with its optional <c>--selftest-screen &lt;selector&gt;</c> display selector and an optional <c>--hook &lt;path&gt;</c> external mpv shader, and returns the process exit code.</para>
    /// </summary>
    /// <param name="args">
    ///     <para>命令行参数；非自检、非 hook 参数原样转交 Avalonia 生命周期。</para>
    ///     <para>Command-line arguments; arguments that are neither self-test nor hook switches are forwarded to the Avalonia lifetime.</para>
    /// </param>
    /// <returns>
    ///     <para>常规模式返回 <c>0</c>；自检模式下全部通过返回 <c>0</c>，存在失败项返回 <c>1</c>。</para>
    ///     <para>Returns <c>0</c> in interactive mode; in self-test mode returns <c>0</c> when all checks pass and <c>1</c> when any check fails.</para>
    /// </returns>
    [STAThread]
    public static int Main(string[] args)
    {
        SelfTestReportPath     = ParseSelfTestReportPath(args);
        // 选屏参数只在自检模式下有意义，其余情况一律忽略。
        SelfTestScreenSelector = SelfTestReportPath is null ? null : ParseSelfTestScreenSelector(args);
        SelfTestExitCode       = SelfTestReportPath is null ? 0 : 1;

        (HookPath, HookArgumentError) = ParseHookPath(args);

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return SelfTestReportPath is null ? 0 : SelfTestExitCode;
    }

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

    private static string? ParseSelfTestReportPath(string[] args)
    {
        const string prefix = "--selftest=";

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--selftest", StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1])
                    ? args[i + 1]
                    : null;
            }

            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string value = arg[prefix.Length..];
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        return null;
    }

    // 仅当命令行出现该开关时返回原始选择器（可能为空，由后续解析判定为失败）；未出现时返回 null 以沿用主屏默认行为。
    private static string? ParseSelfTestScreenSelector(string[] args)
    {
        const string name   = "--selftest-screen";
        const string prefix = "--selftest-screen=";

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Length ? args[i + 1] : string.Empty;

            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return arg[prefix.Length..];
        }

        return null;
    }

    // 同时接受 --hook=<path> 与 --hook <path>；缺少取值时返回错误文本而不是抛异常，交由 UI 展示。
    private static (string? Path, string? Error) ParseHookPath(string[] args)
    {
        const string name   = "--hook";
        const string prefix = "--hook=";

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]))
                    return (args[i + 1], null);

                return (null, "命令行参数 --hook 缺少脚本路径 / The --hook command-line argument is missing its script path.");
            }

            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string value = arg[prefix.Length..];
                if (!string.IsNullOrWhiteSpace(value)) return (value, null);

                return (null, "命令行参数 --hook= 缺少脚本路径 / The --hook= command-line argument is missing its script path.");
            }
        }

        return (null, null);
    }
}
