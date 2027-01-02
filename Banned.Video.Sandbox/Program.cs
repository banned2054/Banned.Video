using Avalonia;
using Banned.Video.Sandbox.Services.M8;
using Banned.Video.Sandbox.Utils;
using System;

namespace Banned.Video.Sandbox;

/// <summary>
///     <para>沙盒进程入口：在 STA 主线程构建 Avalonia 应用并启动经典桌面生命周期。</para>
///     <para>Sandbox process entry point that builds the Avalonia application on the STA main thread and starts the classic desktop lifetime.</para>
/// </summary>
internal static class Program
{
    /// <summary>
    ///     <para>已通过校验的 M9 桌面播放参数。</para>
    ///     <para>Validated M9 desktop playback arguments.</para>
    /// </summary>
    internal static M9PlayArguments? M9WindowArguments { get; private set; }

    /// <summary>
    ///     <para>已通过校验的窗口播放参数。</para>
    ///     <para>Validated window playback arguments.</para>
    /// </summary>
    internal static M8RunArguments? WindowArguments { get; private set; }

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
    ///     <para>显式选择自检的 Windows 合成器，空值沿用应用默认值。</para>
    ///     <para>Explicit Windows compositor for the self-test, or null for application defaults.</para>
    /// </summary>
    internal static Win32RenderingMode? SelfTestBackend { get; private set; }

    /// <summary>
    ///     <para>仅运行普通控件合成场景，跳过依赖直出与共享互操作的专项。</para>
    ///     <para>Runs only ordinary composition scenarios, omitting direct and shared interop suites.</para>
    /// </summary>
    internal static bool CompositionOnly { get; private set; }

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
    ///     <para>以命令行参数启动桌面应用；先处理 <c>--m8*</c> M8 验收请求（无窗口模式在 Avalonia 生命周期之前分流并直接返回），再支持可选的 <c>--selftest &lt;reportPath&gt;</c> 自动化验收模式及其 <c>--selftest-screen &lt;selector&gt;</c> 选屏参数，以及可选的 <c>--hook &lt;path&gt;</c> 外部 mpv 着色器，并返回进程退出码。</para>
    ///     <para>Starts the desktop application with the given command-line arguments; it first handles an <c>--m8*</c> M8 verification request (windowless modes branch off before the Avalonia lifetime and return directly), then supports an optional <c>--selftest &lt;reportPath&gt;</c> automated verification mode with its optional <c>--selftest-screen &lt;selector&gt;</c> display selector and an optional <c>--hook &lt;path&gt;</c> external mpv shader, and returns the process exit code.</para>
    /// </summary>
    /// <param name="args">
    ///     <para>命令行参数；M8 参数由专用校验处理，其余非自检、非 hook 参数原样转交 Avalonia 生命周期。</para>
    ///     <para>Command-line arguments; M8 switches go through their dedicated validation and the other arguments that are neither self-test nor hook switches are forwarded to the Avalonia lifetime.</para>
    /// </param>
    /// <returns>
    ///     <para>常规模式或验收成功返回 <c>0</c>，运行或验收失败返回 <c>1</c>，M8 参数或环境不满足返回 <c>2</c>。</para>
    ///     <para>Returns <c>0</c> for interactive use or success, <c>1</c> for run or verification failure and <c>2</c> for invalid M8 arguments or environment.</para>
    /// </returns>
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--m9-wasapi-silent"] && OperatingSystem.IsWindows())
            return Services.M9.Windows.WasapiAudioOutput.ProbeAsync().GetAwaiter().GetResult();

        if (M9Arguments.IsRequested(args))
        {
            M9ArgumentResult parsed = M9Arguments.Parse(args);
            if (!parsed.Succeeded)
            {
                Console.Error.WriteLine(parsed.Error.Message);
                return Services.M9.M9PlaybackRun.ArgumentsRejectedExitCode;
            }
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--m9-play 目前仅支持 Windows WASAPI 桌面播放。 / --m9-play is currently supported on Windows WASAPI only.");
                return Services.M9.M9PlaybackRun.ArgumentsRejectedExitCode;
            }
            M9ArgumentResult validated = M9Arguments.Validate(parsed.Arguments!);
            if (!validated.Succeeded)
            {
                Console.Error.WriteLine(validated.Error.Message);
                return Services.M9.M9PlaybackRun.ArgumentsRejectedExitCode;
            }
            M9WindowArguments = validated.Arguments;
            SelfTestExitCode = Services.M9.M9PlaybackRun.RunFailedExitCode;
            int exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return exitCode == 0 ? SelfTestExitCode : exitCode;
        }

        if (M8Arguments.IsRequested(args))
        {
            return M8EntryPoint.Run(args, arguments =>
            {
                WindowArguments = arguments;
                SelfTestExitCode = M8EntryPoint.RunFailedExitCode;
                int exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
                return exitCode == 0 ? SelfTestExitCode : exitCode;
            });
        }

        SelfTestReportPath     = ParseSelfTestReportPath(args);
        // 选屏参数只在自检模式下有意义，其余情况一律忽略。
        SelfTestScreenSelector = SelfTestReportPath is null ? null : ParseSelfTestScreenSelector(args);
        SelfTestExitCode       = SelfTestReportPath is null ? 0 : 1;
        const string backendPrefix = "--selftest-backend=";
        foreach (string arg in args)
        {
            if (!arg.StartsWith("--selftest", StringComparison.OrdinalIgnoreCase)) continue;
            if (SelfTestReportPath is null || SelfTestReportPath.StartsWith("--", StringComparison.Ordinal)) return 1;

            if (arg.Equals("--selftest-m7-only", StringComparison.OrdinalIgnoreCase)) CompositionOnly = true;
            if (!arg.StartsWith(backendPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            SelfTestBackend = arg.AsSpan(backendPrefix.Length) switch
            {
                "angle" => Win32RenderingMode.AngleEgl,
                "vulkan" => Win32RenderingMode.Vulkan,
                "software" => Win32RenderingMode.Software,
                _ => null
            };
            if (SelfTestBackend is null || !OperatingSystem.IsWindows()) return 1;
        }

        if (SelfTestBackend is Win32RenderingMode.Software or Win32RenderingMode.Vulkan) CompositionOnly = true;

        if (!HookArguments.TryParse(args, CompositionOnly, out var hook))
        {
            Console.Error.WriteLine(hook.Error);
            return 1;
        }

        (HookPath, HookArgumentError) = hook;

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
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
        return SelfTestBackend is { } backend
            ? builder.With(new Win32PlatformOptions { RenderingMode = [backend] })
            : builder;
    }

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

    // 空值和缺失均在窗口显示前拒绝。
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
}
