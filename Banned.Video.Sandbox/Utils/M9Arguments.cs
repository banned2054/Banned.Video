using System.Globalization;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>一次 M9 桌面播放运行的全部参数；路径由 <see cref="M9Arguments.Validate" /> 规范化为完全限定形式，保留用户大小写。</para>
///     <para>Arguments for one M9 desktop playback run; paths are normalized to fully qualified form with user casing preserved by <see cref="M9Arguments.Validate" />.</para>
/// </summary>
internal sealed record M9PlayArguments(
    string InputPath,
    string ReportPath,
    long? DurationMs = null,
    long? MaxFrames = null,
    bool Muted = false,
    string? ScreenSelector = null,
    bool ForceReadback = false,
    bool ExpectShared = false)
{
    /// <summary>
    ///     <para>根据实际交付计数判断共享呈现预期是否满足。</para>
    ///     <para>Checks the shared presentation expectation against actual delivery counts.</para>
    /// </summary>
    internal bool MeetsSharedExpectation(long sharedFrames, long readbackFrames) =>
        !ExpectShared || (sharedFrames > 0 && readbackFrames == 0);
}

/// <summary>
///     <para>M9 播放参数被拒绝的原因类别。</para>
///     <para>Reason category of a rejected M9 playback argument list.</para>
/// </summary>
internal enum M9ArgumentErrorKind
{
    /// <summary>
    ///     <para>没有错误。</para>
    ///     <para>No error.</para>
    /// </summary>
    None,

    /// <summary>
    ///     <para>出现未定义的开关。</para>
    ///     <para>An undefined switch was passed.</para>
    /// </summary>
    UnknownSwitch,

    /// <summary>
    ///     <para>带值开关缺少取值。</para>
    ///     <para>A value-taking switch is missing its value.</para>
    /// </summary>
    MissingValue,

    /// <summary>
    ///     <para>同一开关重复出现。</para>
    ///     <para>The same switch appears more than once.</para>
    /// </summary>
    DuplicateSwitch,

    /// <summary>
    ///     <para>缺少必填开关（<c>--input</c> 或 <c>--report</c>）。</para>
    ///     <para>A required switch (<c>--input</c> or <c>--report</c>) is missing.</para>
    /// </summary>
    MissingRequired,

    /// <summary>
    ///     <para>与其他独立模式（<c>--m8*</c>、<c>--selftest*</c>、<c>--hook*</c>、<c>--m9-wasapi-silent</c>）混用。</para>
    ///     <para>Mixed with another exclusive mode (<c>--m8*</c>, <c>--selftest*</c>, <c>--hook*</c>, <c>--m9-wasapi-silent</c>).</para>
    /// </summary>
    ConflictingMode,

    /// <summary>
    ///     <para>出现非开关位置参数。</para>
    ///     <para>An unexpected positional argument was passed.</para>
    /// </summary>
    UnexpectedArgument,

    /// <summary>
    ///     <para>开关取值无效或组合互斥（例如非正整数、<c>--force-readback</c> 与 <c>--expect-shared</c> 同用）。</para>
    ///     <para>A switch value is invalid or mutually exclusive (such as non-positive integers or combining <c>--force-readback</c> and <c>--expect-shared</c>).</para>
    /// </summary>
    InvalidValue,

    /// <summary>
    ///     <para>输入不是存在的本地常规文件。</para>
    ///     <para>The input is not an existing local regular file.</para>
    /// </summary>
    InputNotLocalFile,

    /// <summary>
    ///     <para>报告文件已存在，拒绝覆盖。</para>
    ///     <para>The report file already exists and is not overwritten.</para>
    /// </summary>
    ReportAlreadyExists,

    /// <summary>
    ///     <para>输入与报告同路径，或报告路径被目录占用。</para>
    ///     <para>Input and report resolve to the same path, or the report path is occupied by a directory.</para>
    /// </summary>
    PathConflict,

    /// <summary>
    ///     <para>报告路径无效或其父目录无法建立。</para>
    ///     <para>The report path is invalid or its parent directory cannot be created.</para>
    /// </summary>
    ReportDirectoryUnwritable
}

/// <summary>
///     <para>一次 M9 参数失败的原因类别与中英双语可读说明。</para>
///     <para>Reason category and readable bilingual explanation of one M9 argument failure.</para>
/// </summary>
internal readonly record struct M9ArgumentError(M9ArgumentErrorKind Kind, string Message);

/// <summary>
///     <para>M9 参数解析或环境校验结果。</para>
///     <para>Result of parsing or validating M9 playback arguments.</para>
/// </summary>
internal readonly struct M9ArgumentResult(bool succeeded, M9PlayArguments? arguments, M9ArgumentError error)
{
    /// <summary>
    ///     <para>是否成功。</para>
    ///     <para>Whether parsing or validation succeeded.</para>
    /// </summary>
    public readonly bool Succeeded = succeeded;

    /// <summary>
    ///     <para>成功时的参数，失败时为空。</para>
    ///     <para>Parsed arguments on success, or null on failure.</para>
    /// </summary>
    public readonly M9PlayArguments? Arguments = arguments;

    /// <summary>
    ///     <para>失败时的错误，成功时类别为 <see cref="M9ArgumentErrorKind.None" />。</para>
    ///     <para>Error on failure, or <see cref="M9ArgumentErrorKind.None" /> on success.</para>
    /// </summary>
    public readonly M9ArgumentError Error = error;
}

/// <summary>
///     <para>M9 桌面有声播放入口（<c>--m9-play</c>）的纯解析与环境校验。</para>
///     <para>Pure argument parsing and environment validation for the M9 desktop playback entry (<c>--m9-play</c>).</para>
/// </summary>
internal static class M9Arguments
{
    internal const string ModeSwitch = "--m9-play";
    private const string OptionPrefix = "--";
    private const char ValueSeparator = '=';

    private enum M9Switch { Mode, Input, Report, DurationMs, MaxFrames, Muted, Screen, ForceReadback, ExpectShared }

    private static readonly (string Name, M9Switch Switch, bool TakesValue)[] SwitchTable =
    [
        ("--m9-play", M9Switch.Mode, false),
        ("--input", M9Switch.Input, true),
        ("--report", M9Switch.Report, true),
        ("--duration-ms", M9Switch.DurationMs, true),
        ("--max-frames", M9Switch.MaxFrames, true),
        ("--muted", M9Switch.Muted, false),
        ("--screen", M9Switch.Screen, true),
        ("--force-readback", M9Switch.ForceReadback, false),
        ("--expect-shared", M9Switch.ExpectShared, false)
    ];

    /// <summary>
    ///     <para>判断命令行是否请求了 <c>--m9-play</c> 模式（不匹配 <c>--m9-wasapi-silent</c>）。</para>
    ///     <para>Checks whether the command line requests <c>--m9-play</c> mode without matching <c>--m9-wasapi-silent</c>.</para>
    /// </summary>
    internal static bool IsRequested(ReadOnlySpan<string> args)
    {
        foreach (string arg in args)
        {
            if (arg.Equals(ModeSwitch, StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith(ModeSwitch + ValueSeparator, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    ///     <para>纯解析 <c>--m9-play</c> 命令行参数，不访问文件系统；开关忽略大小写并支持 <c>=值</c> 与空格两种形式。</para>
    ///     <para>Parses <c>--m9-play</c> arguments purely without file system access; switches are case-insensitive and support both <c>=value</c> and space forms.</para>
    /// </summary>
    internal static M9ArgumentResult Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        foreach (string arg in args)
        {
            if (arg.StartsWith("--m8", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--selftest", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--hook", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--m9-wasapi-silent", StringComparison.OrdinalIgnoreCase))
                return Fail(M9ArgumentErrorKind.ConflictingMode, $"--m9-play 不能与 {arg} 混用。 / --m9-play cannot be combined with {arg}.");
        }

        string? input = null;
        string? report = null;
        string? screen = null;
        long? durationMs = null;
        long? maxFrames = null;
        bool muted = false;
        bool forceReadback = false;
        bool expectShared = false;
        var seen = new bool[SwitchTable.Length];

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith(OptionPrefix, StringComparison.Ordinal))
                return Fail(M9ArgumentErrorKind.UnexpectedArgument, $"--m9-play 不接受位置参数：{arg}。 / --m9-play does not accept positional arguments: {arg}.");

            int sep = arg.IndexOf(ValueSeparator);
            ReadOnlySpan<char> name = sep < 0 ? arg.AsSpan() : arg.AsSpan(0, sep);
            int row = FindSwitch(name);
            if (row < 0)
                return Fail(M9ArgumentErrorKind.UnknownSwitch, $"未知开关：{arg}。 / Unknown switch: {arg}.");
            if (seen[row])
                return Fail(M9ArgumentErrorKind.DuplicateSwitch, $"开关重复出现：{SwitchTable[row].Name}。 / Duplicate switch: {SwitchTable[row].Name}.");
            seen[row] = true;

            var entry = SwitchTable[row];
            if (!entry.TakesValue)
            {
                if (sep >= 0)
                    return Fail(M9ArgumentErrorKind.InvalidValue, $"{entry.Name} 不接受取值。 / {entry.Name} takes no value.");
                if (entry.Switch == M9Switch.Muted) muted = true;
                else if (entry.Switch == M9Switch.ForceReadback) forceReadback = true;
                else if (entry.Switch == M9Switch.ExpectShared) expectShared = true;
                continue;
            }

            string value;
            if (sep >= 0)
            {
                value = arg[(sep + 1)..];
            }
            else
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith(OptionPrefix, StringComparison.Ordinal))
                    return Fail(M9ArgumentErrorKind.MissingValue, $"开关 {entry.Name} 缺少取值。 / Switch {entry.Name} is missing its value.");
                value = args[++i];
            }
            if (string.IsNullOrWhiteSpace(value))
                return Fail(M9ArgumentErrorKind.MissingValue, $"开关 {entry.Name} 缺少取值。 / Switch {entry.Name} is missing its value.");

            switch (entry.Switch)
            {
                case M9Switch.Input: input = value; break;
                case M9Switch.Report: report = value; break;
                case M9Switch.Screen: screen = value; break;
                case M9Switch.DurationMs:
                    if (!TryParsePositiveInt64(value, out long ms))
                        return Fail(M9ArgumentErrorKind.InvalidValue, $"--duration-ms 必须为正整数：{value}。 / --duration-ms must be a positive integer: {value}.");
                    durationMs = ms;
                    break;
                case M9Switch.MaxFrames:
                    if (!TryParsePositiveInt64(value, out long frames))
                        return Fail(M9ArgumentErrorKind.InvalidValue, $"--max-frames 必须为正整数：{value}。 / --max-frames must be a positive integer: {value}.");
                    maxFrames = frames;
                    break;
            }
        }

        if (!seen[0])
            return Fail(M9ArgumentErrorKind.MissingRequired, "缺少 --m9-play 开关。 / Missing required --m9-play switch.");
        if (input is null || report is null)
        {
            string missing = input is null && report is null ? "--input、--report" : input is null ? "--input" : "--report";
            return Fail(M9ArgumentErrorKind.MissingRequired, $"缺少必填开关：{missing}。 / Missing required switch(es): {missing}.");
        }
        if (forceReadback && expectShared)
            return Fail(M9ArgumentErrorKind.InvalidValue, "--force-readback 与 --expect-shared 互斥。 / --force-readback and --expect-shared are mutually exclusive.");

        var parsed = new M9PlayArguments(input, report, durationMs, maxFrames, muted, screen, forceReadback, expectShared);
        return new M9ArgumentResult(true, parsed, new M9ArgumentError(M9ArgumentErrorKind.None, string.Empty));
    }

    /// <summary>
    ///     <para>校验输入本地常规文件与全新报告路径，成功时返回规范化后的完全限定路径并保留大小写。</para>
    ///     <para>Validates the local regular input file and non-existent report path, returning normalized fully qualified paths with casing preserved.</para>
    /// </summary>
    internal static M9ArgumentResult Validate(M9PlayArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.DurationMs is <= 0)
            return Fail(M9ArgumentErrorKind.InvalidValue, "--duration-ms 必须为正整数。 / --duration-ms must be positive.");
        if (arguments.MaxFrames is <= 0)
            return Fail(M9ArgumentErrorKind.InvalidValue, "--max-frames 必须为正整数。 / --max-frames must be positive.");
        if (arguments is { ForceReadback: true, ExpectShared: true })
            return Fail(M9ArgumentErrorKind.InvalidValue, "--force-readback 与 --expect-shared 互斥。 / --force-readback and --expect-shared are mutually exclusive.");

        if (ValidateInputPath(arguments.InputPath, out string inputPath) is { } inputProblem)
            return Fail(M9ArgumentErrorKind.InputNotLocalFile, inputProblem);
        if (ValidateReportPath(arguments.ReportPath, out string reportPath) is { } reportProblem)
            return Fail(M9ArgumentErrorKind.ReportDirectoryUnwritable, reportProblem);
        if (string.Equals(inputPath, reportPath, StringComparison.OrdinalIgnoreCase))
            return Fail(M9ArgumentErrorKind.PathConflict, $"输入与报告不能是同一路径：{arguments.InputPath}。 / Input and report cannot be the same path: {arguments.InputPath}.");
        if (File.Exists(reportPath))
            return Fail(M9ArgumentErrorKind.ReportAlreadyExists, $"报告文件已存在，拒绝覆盖：{arguments.ReportPath}。 / The report file already exists: {arguments.ReportPath}.");
        if (Directory.Exists(reportPath))
            return Fail(M9ArgumentErrorKind.PathConflict, $"报告路径被目录占用：{arguments.ReportPath}。 / The report path is taken by a directory: {arguments.ReportPath}.");
        if (EnsureReportDirectory(reportPath, arguments.ReportPath) is { } dirProblem)
            return Fail(M9ArgumentErrorKind.ReportDirectoryUnwritable, dirProblem);

        return new M9ArgumentResult(
            true,
            arguments with { InputPath = inputPath, ReportPath = reportPath },
            new M9ArgumentError(M9ArgumentErrorKind.None, string.Empty));
    }

    /// <summary>
    ///     <para>按名称忽略大小写查找已定义开关。</para>
    ///     <para>Looks up a defined switch name ignoring case.</para>
    /// </summary>
    private static int FindSwitch(ReadOnlySpan<char> name)
    {
        for (int i = 0; i < SwitchTable.Length; i++)
        {
            if (name.Equals(SwitchTable[i].Name.AsSpan(), StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    /// <summary>
    ///     <para>解析严格为十进制正整数的 64 位计数。</para>
    ///     <para>Parses a strictly positive decimal 64-bit integer.</para>
    /// </summary>
    private static bool TryParsePositiveInt64(string value, out long parsed)
    {
        parsed = 0;
        foreach (char c in value)
        {
            if (c is < '0' or > '9') return false;
        }
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed > 0;
    }

    /// <summary>
    ///     <para>对输入与报告共享的本地普通文件路径校验，规范化前后均拒绝 URL、UNC、扩展设备命名空间与保留设备名。</para>
    ///     <para>Shared local regular-file path validation for input and report, rejecting URLs, UNC, extended device namespaces and reserved device names before and after normalization.</para>
    /// </summary>
    private static string? ValidateLocalRegularPath(string path, string roleCn, string roleEn, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return $"{roleCn}路径为空。 / The {roleEn} path is empty.";
        if (path.Contains("://", StringComparison.Ordinal))
            return $"{roleCn}不允许 URL：{path}。 / URL {roleEn} is not allowed: {path}.";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return $"{roleCn}不允许 UNC 与设备路径：{path}。 / UNC and device paths are not allowed for {roleEn}: {path}.";
        if (path.StartsWith("/dev/", StringComparison.Ordinal) || path.StartsWith("/proc/", StringComparison.Ordinal))
            return $"{roleCn}不允许设备路径：{path}。 / Device paths are not allowed for {roleEn}: {path}.";
        if (path.Length >= 2 && path[1] == ':' && !Path.IsPathFullyQualified(path))
            return $"{roleCn}不接受盘符相对路径：{path}。 / Drive-relative paths are not accepted for {roleEn}: {path}.";
        try { fullPath = Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return $"{roleCn}路径无效：{error.Message} / Invalid {roleEn} path: {error.Message}";
        }
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath.StartsWith("//", StringComparison.Ordinal) || IsDevicePath(fullPath))
            return $"{roleCn}不允许 UNC 或设备路径：{path}。 / UNC or device paths are not allowed for {roleEn}: {path}.";
        string fileName = Path.GetFileName(fullPath);
        if (fileName.Length == 0 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return $"{roleCn}路径不是有效的文件路径：{path}。 / Invalid {roleEn} file path: {path}.";
        return null;
    }

    /// <summary>
    ///     <para>校验本地常规输入文件，拒绝 URL、UNC、设备路径、目录或不存在路径。</para>
    ///     <para>Validates a local regular input file, rejecting URLs, UNC, device paths, directories and missing files.</para>
    /// </summary>
    private static string? ValidateInputPath(string path, out string fullPath)
    {
        if (ValidateLocalRegularPath(path, "输入", "input", out fullPath) is { } syntaxProblem)
            return syntaxProblem;
        try
        {
            if ((File.GetAttributes(fullPath) & FileAttributes.Directory) != 0)
                return $"输入是目录而非文件：{fullPath}。 / Input is a directory, not a file: {fullPath}.";
        }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
        {
            return $"输入文件不存在：{fullPath}。 / Input file does not exist: {fullPath}.";
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            return $"无法访问输入文件 {fullPath}：{error.Message} / Cannot access input file {fullPath}: {error.Message}";
        }
        return null;
    }

    /// <summary>
    ///     <para>校验报告文件路径必须为本地普通文件路径。</para>
    ///     <para>Validates that the report path is a local regular file path.</para>
    /// </summary>
    private static string? ValidateReportPath(string path, out string fullPath) =>
        ValidateLocalRegularPath(path, "报告", "report", out fullPath);

    /// <summary>
    ///     <para>确保报告父目录存在且可创建。</para>
    ///     <para>Ensures the report parent directory exists or can be created.</para>
    /// </summary>
    private static string? EnsureReportDirectory(string reportPath, string userPath)
    {
        string? directory = Path.GetDirectoryName(reportPath);
        if (string.IsNullOrEmpty(directory)) return $"报告路径缺少目录部分：{userPath}。 / Report path has no directory: {userPath}.";
        try { Directory.CreateDirectory(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"报告目录不可用：{error.Message} / Report directory is unusable: {error.Message}";
        }
        return null;
    }

    /// <summary>
    ///     <para>识别 Windows 保留设备名或设备命名空间路径。</para>
    ///     <para>Detects Windows reserved device names or device namespace paths.</para>
    /// </summary>
    private static bool IsDevicePath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\.\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            return true;
        string stem = Path.GetFileName(fullPath);
        int dot = stem.IndexOf('.');
        if (dot >= 0) stem = stem[..dot];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return true;
        return stem.Length == 4 &&
               (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               stem[3] is >= '1' and <= '9';
    }

    /// <summary>
    ///     <para>构造失败的参数校验结果。</para>
    ///     <para>Builds a failed argument validation result.</para>
    /// </summary>
    private static M9ArgumentResult Fail(M9ArgumentErrorKind kind, string message) =>
        new(false, null, new M9ArgumentError(kind, message));
}
