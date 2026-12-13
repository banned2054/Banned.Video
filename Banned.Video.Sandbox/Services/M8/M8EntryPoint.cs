using Banned.Video.Sandbox.Utils;

namespace Banned.Video.Sandbox.Services.M8;

/// <summary>
///     <para>M8 验收入口：解析并校验 <c>--m8-*</c> 参数，分流无窗口模式并决定进程退出码。必须在 Avalonia 桌面生命周期之前调用；参数或环境不满足时直接以参数错误退出，绝不退回默认窗口，全程不触碰任何 Avalonia 类型。</para>
///     <para>M8 verification entry: parses and validates the <c>--m8-*</c> switches, dispatches windowless modes and decides the process exit code. It must be called before the Avalonia desktop lifetime; unsatisfied arguments or environment end right away with the argument error, never falling back to the default window, and no Avalonia type is touched throughout.</para>
/// </summary>
/// <remarks>
///     <para>
///         退出码：<c>0</c> 该模式完整执行且全部检查通过；<c>1</c> 处理或验证失败（含取消、超时与报告写入失败）；
///         <c>2</c> 参数或环境不满足。
///     </para>
///     <para>
///         Exit codes: <c>0</c> when the mode ran completely and every check passed; <c>1</c> for a processing or verification
///         failure (including cancellation, timeout and report write failure); <c>2</c> when the arguments or environment are not
///         satisfied.
///     </para>
/// </remarks>
internal static class M8EntryPoint
{
    /// <summary>
    ///     <para>该模式完整执行且全部检查通过时的退出码。</para>
    ///     <para>Exit code when the mode ran completely and every check passed.</para>
    /// </summary>
    internal const int PassExitCode = 0;

    /// <summary>
    ///     <para>处理或验证失败时的退出码，含取消、超时与报告写入失败。</para>
    ///     <para>Exit code for a processing or verification failure, including cancellation, timeout and report write failure.</para>
    /// </summary>
    internal const int RunFailedExitCode = 1;

    /// <summary>
    ///     <para>参数或环境不满足时的退出码。</para>
    ///     <para>Exit code when the arguments or environment are not satisfied.</para>
    /// </summary>
    internal const int ArgumentsRejectedExitCode = 2;

    /// <summary>
    ///     <para>校验参数后执行后台任务，或将窗口请求交给桌面宿主。</para>
    ///     <para>Validates arguments before running background work or dispatching to the desktop host.</para>
    /// </summary>
    internal static int Run(string[] args, Func<M8RunArguments, int> runWindow)
    {
        M8ArgumentResult parsed = M8Arguments.Parse(args);
        if (!parsed.Succeeded) return Reject(parsed.Error);

        M8ArgumentResult validated = M8Arguments.Validate(parsed.Arguments!);
        if (!validated.Succeeded) return Reject(validated.Error);

        M8RunArguments arguments = validated.Arguments!;
        try
        {
            return arguments.Mode switch
            {
                M8Mode.Decode or M8Mode.Readback => RunHeadless(arguments),
                M8Mode.Window => runWindow(arguments),
                _ => ArgumentsRejectedExitCode,
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 运行器与写入器已把预期内的失败转成结论；走到这里的是未预期异常，报告可能没有写出。
            Console.Error.WriteLine($"M8 运行器发生未预期异常，报告可能未写出：{exception.GetType().Name}: {exception.Message} / " +
                                    $"The M8 runner hit an unexpected exception and the report may be missing: {exception.GetType().Name}: {exception.Message}");
            return RunFailedExitCode;
        }
    }

    private static int Reject(M8ArgumentError error)
    {
        Console.Error.WriteLine(error.Message);
        return ArgumentsRejectedExitCode;
    }

    /// <summary>
    ///     <para>解析实际运行选项并将同一组选项写入报告。</para>
    ///     <para>Resolves the effective options and records the same values in the report.</para>
    /// </summary>
    private static int RunHeadless(M8RunArguments arguments)
    {
        bool readback = arguments.Mode == M8Mode.Readback;
        int timeout = arguments.TimeoutMilliseconds ?? M8Arguments.DefaultTimeoutMilliseconds;
        var limit = TimeSpan.FromMilliseconds(timeout);
        M8Report report;
        M8ArgumentsSection options;
        if (readback)
        {
            var request = new M8ReadbackRequest(arguments.InputPath, arguments.TargetWidth ?? M8Arguments.DefaultReadbackWidth,
                                                arguments.TargetHeight ?? M8Arguments.DefaultReadbackHeight, arguments.Expect ?? M8Arguments.NoExpect,
                                                arguments.Dither ?? false, arguments.Deband ?? false, limit);
            report = M8ReadbackRunner.Run(request);
            options = new M8ArgumentsSection(M8Arguments.ToText(arguments.Mode), request.InputPath, arguments.ReportPath, request.Width, request.Height,
                                             request.Expect, request.Dither, request.Deband, timeout);
        }
        else
        {
            report = M8DecodeRunner.RunBounded(arguments.InputPath, limit, M8DecodeRunner.Run);
            options = new M8ArgumentsSection(M8Arguments.ToText(arguments.Mode), arguments.InputPath, arguments.ReportPath, arguments.TargetWidth,
                                             arguments.TargetHeight, arguments.Expect ?? M8Arguments.NoExpect, arguments.Dither, arguments.Deband, timeout);
        }

        report.Arguments = options;
        // 参数校验先于运行发生，检查项表里也排在最前。
        report.Checks.Insert(0, new M8Check(M8CheckNames.ArgumentsValid, M8CheckStatus.Pass,
                                            $"参数已通过 M8 专用解析与环境校验：{arguments.InputPath} / The arguments passed the dedicated M8 parsing and environment validation: {arguments.InputPath}"));

        // 本检查项随报告一起写出：读者能完整解析到它，就说明文件确实以 FileMode.CreateNew 写完了；
        // 写入中途失败时留下的是不完整文件，进程以退出码 1 结束并把原因写到标准错误。
        report.SetCheck(M8CheckNames.ReportWritten, M8CheckStatus.Pass,
                        $"报告以 FileMode.CreateNew 写到新文件：{arguments.ReportPath} / The report is written with FileMode.CreateNew to a new file: {arguments.ReportPath}");
        report.ApplyOutcome();
        if (M8ReportWriter.TryWrite(arguments.ReportPath, report, out string? error)) return report.ExitCode;

        Console.Error.WriteLine(error);
        return RunFailedExitCode;
    }
}
