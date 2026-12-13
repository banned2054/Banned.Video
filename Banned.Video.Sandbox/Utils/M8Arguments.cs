using System.Globalization;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>M8 验收入口的运行模式。</para>
///     <para>Run mode of the M8 verification entry.</para>
/// </summary>
internal enum M8Mode
{
    /// <summary>
    ///     <para>只解码：读完整个视频并输出有效像素哈希与元数据，不初始化 Avalonia、Vulkan 或音频设备。</para>
    ///     <para>Decode only: reads the whole video and emits effective pixel hashes and metadata without initializing Avalonia, Vulkan or audio devices.</para>
    /// </summary>
    Decode,

    /// <summary>
    ///     <para>离屏回读：驱动真实离屏呈现目标，按帧单步提交并等待复制，用于核对画面。</para>
    ///     <para>Off-screen readback: drives a real off-screen presentation target, submitting frame by frame and waiting for each copy, used to verify the picture.</para>
    /// </summary>
    Readback,

    /// <summary>
    ///     <para>验收窗口：显式打开无声验收窗口，使用真实单调时钟播放。</para>
    ///     <para>Verification window: explicitly opens the silent verification window and plays with the real monot clock.</para>
    /// </summary>
    Window
}

/// <summary>
///     <para>一次 M8 验收运行的全部参数；路径由 <see cref="M8Arguments.Validate" /> 规范化为完全限定形式，大小写保持原样。</para>
///     <para>Every argument of one M8 verification run; paths are normalized to fully qualified form with their casing preserved by <see cref="M8Arguments.Validate" />.</para>
/// </summary>
/// <param name="Mode">
///     <para>运行模式。</para>
///     <para>Run mode.</para>
/// </param>
/// <param name="InputPath">
///     <para>本地输入文件的路径。</para>
///     <para>Path of the local input file.</para>
/// </param>
/// <param name="ReportPath">
///     <para>新报告文件的路径，不得已存在。</para>
///     <para>Path of the new report file; it must not exist yet.</para>
/// </param>
/// <param name="TargetWidth">
///     <para>回读目标的像素宽度，仅 readback 模式可经 <c>--m8-size</c> 给出，其他模式为 null。</para>
///     <para>Pixel width of the readback target; only the readback mode may supply it via <c>--m8-size</c>, null in other modes.</para>
/// </param>
/// <param name="TargetHeight">
///     <para>回读目标的像素高度，仅 readback 模式可经 <c>--m8-size</c> 给出，其他模式为 null。</para>
///     <para>Pixel height of the readback target; only the readback mode may supply it via <c>--m8-size</c>, null in other modes.</para>
/// </param>
/// <param name="Expect">
///     <para>受控样本标识（<c>none</c>、<c>s01</c>、<c>s03a</c>、<c>s03c</c>、<c>s06a</c>、<c>s06b</c>），已转小写；未给出或不在 readback 模式时为 null。</para>
///     <para>Controlled sample id (<c>none</c>, <c>s01</c>, <c>s03a</c>, <c>s03c</c>, <c>s06a</c>, <c>s06b</c>) in lowercase; null when absent or outside the readback mode.</para>
/// </param>
/// <param name="Dither">
///     <para>抖动开关的取值；未给出或不在 readback 模式时为 null。只记录「是否给出」，运行时再套用默认值。</para>
///     <para>Value of the dither switch; null when absent or outside the readback mode. It records only whether it was given; the default is applied at run time.</para>
/// </param>
/// <param name="Deband">
///     <para>去色带开关的取值；未给出或不在 readback 模式时为 null。</para>
///     <para>Value of the deband switch; null when absent or outside the readback mode.</para>
/// </param>
/// <param name="TimeoutMilliseconds">
///     <para>整体看门狗时限（毫秒），窗口最小化期间暂停计时；未给出时为 null，运行时取 <see cref="M8Arguments.DefaultTimeoutMilliseconds" />。</para>
///     <para>Whole-run watchdog limit in milliseconds, paused while minimized; null when absent, and <see cref="M8Arguments.DefaultTimeoutMilliseconds" /> applies at run time.</para>
/// </param>
/// <param name="ScreenSelector">
///     <para>显示前必须唯一匹配的屏幕选择器。</para>
///     <para>Screen selector requiring a unique match before display.</para>
/// </param>
/// <param name="ForceReadback">
///     <para>强制窗口使用兼容回读。</para>
///     <para>Forces compatibility readback in the window.</para>
/// </param>
/// <param name="ExpectShared">
///     <para>要求窗口成功交付共享帧且全程没有回读交付。</para>
///     <para>Requires the window to deliver shared frames without any readback deliveries.</para>
/// </param>
/// <param name="PixelEvidence">
///     <para>显式启用 Windows 前台视频、叠层和裁剪取证场景。</para>
///     <para>Explicitly enables the Windows foreground evidence scene for video, overlay, and clipping.</para>
/// </param>
internal sealed record M8RunArguments(M8Mode Mode, string InputPath, string ReportPath, int? TargetWidth, int? TargetHeight,
                                      string? Expect = null, bool? Dither = null, bool? Deband = null, int? TimeoutMilliseconds = null,
                                      string? ScreenSelector = null, bool ForceReadback = false, bool ExpectShared = false,
                                      bool PixelEvidence = false)
{
    /// <summary>
    ///     <para>根据实际交付计数判断共享呈现预期是否满足。</para>
    ///     <para>Checks the shared presentation expectation against actual delivery counts.</para>
    /// </summary>
    internal bool MeetsSharedExpectation(long sharedFrames, long readbackFrames) =>
        !ExpectShared || (sharedFrames > 0 && readbackFrames == 0);
}

/// <summary>
///     <para>M8 参数被拒绝的原因类别。</para>
///     <para>Reason category of a rejected M8 argument list.</para>
/// </summary>
internal enum M8ArgumentErrorKind
{
    /// <summary>
    ///     <para>没有错误。</para>
    ///     <para>No error.</para>
    /// </summary>
    None,

    /// <summary>
    ///     <para>以 <c>--m8</c> 开头但不属于已定义的开关。</para>
    ///     <para>Starts with <c>--m8</c> but is not a defined switch.</para>
    /// </summary>
    UnknownSwitch,

    /// <summary>
    ///     <para>开关存在但缺少取值。</para>
    ///     <para>The switch is present but has no value.</para>
    /// </summary>
    MissingValue,

    /// <summary>
    ///     <para>同一开关出现了多次。</para>
    ///     <para>The same switch appears more than once.</para>
    /// </summary>
    DuplicateSwitch,

    /// <summary>
    ///     <para>模式取值不在 <c>decode</c> / <c>readback</c> / <c>window</c> 之内。</para>
    ///     <para>The mode value is not one of <c>decode</c> / <c>readback</c> / <c>window</c>.</para>
    /// </summary>
    UnknownMode,

    /// <summary>
    ///     <para>缺少必填开关。</para>
    ///     <para>A required switch is missing.</para>
    /// </summary>
    MissingRequired,

    /// <summary>
    ///     <para>与旧自检参数 <c>--selftest*</c> 同时出现。</para>
    ///     <para>Mixed with the legacy self-test arguments <c>--selftest*</c>.</para>
    /// </summary>
    MixedWithSelfTest,

    /// <summary>
    ///     <para>与外部着色器参数 <c>--hook*</c> 同时出现。</para>
    ///     <para>Mixed with the external shader arguments <c>--hook*</c>.</para>
    /// </summary>
    MixedWithHook,

    /// <summary>
    ///     <para>出现了既不是 M8 开关也不是其取值的其他参数。</para>
    ///     <para>An argument that is neither an M8 switch nor its value.</para>
    /// </summary>
    UnexpectedArgument,

    /// <summary>
    ///     <para><c>--m8-size</c> 不是「正偶数 x 正偶数」，任一维度超出 <c>[64, 8192]</c>，在不允许的模式给出，或与 <c>--m8-expect</c> 声明的样本不配套。</para>
    ///     <para><c>--m8-size</c> is not "positive even x positive even", a dimension is outside <c>[64, 8192]</c>, it is given in a mode that does not allow it, or it does not match the sample declared by <c>--m8-expect</c>.</para>
    /// </summary>
    InvalidSize,

    /// <summary>
    ///     <para>输入不是存在的本地常规文件：URL、UNC 与设备路径、目录或不存在的路径。</para>
    ///     <para>The input is not an existing local regular file: a URL, UNC or device path, a directory or a missing path.</para>
    /// </summary>
    InputNotLocalFile,

    /// <summary>
    ///     <para>报告文件已经存在，拒绝覆盖。</para>
    ///     <para>The report file already exists and is not overwritten.</para>
    /// </summary>
    ReportAlreadyExists,

    /// <summary>
    ///     <para>路径冲突：输入与报告是同一路径，或报告路径被一个目录占用。</para>
    ///     <para>Path conflict: input and report are the same path, or the report path is taken by a directory.</para>
    /// </summary>
    PathConflict,

    /// <summary>
    ///     <para>报告路径无效，或其目录无法建立（被文件占用、无权限）。</para>
    ///     <para>The report path is invalid, or its directory cannot be created (taken by a file, no permission).</para>
    /// </summary>
    ReportDirectoryUnwritable,

    /// <summary>
    ///     <para>开关用在不允许它的运行模式，例如 <c>--m8-expect</c> 出现在 decode 模式。</para>
    ///     <para>A switch is used in a mode that does not allow it, for example <c>--m8-expect</c> in the decode mode.</para>
    /// </summary>
    SwitchNotAllowedForMode,

    /// <summary>
    ///     <para>开关取值不在允许集合内或超出范围，例如 <c>--m8-expect</c> 的未知样本标识、<c>--m8-dither</c> 不是 on / off、<c>--m8-timeout</c> 越界。</para>
    ///     <para>A switch value is outside its allowed set or range, for example an unknown sample id for <c>--m8-expect</c>, a <c>--m8-dither</c> other than on / off, or an out-of-range <c>--m8-timeout</c>.</para>
    /// </summary>
    InvalidSwitchValue
}

/// <summary>
///     <para>一次参数失败的原因类别与可读的双语文本。</para>
///     <para>Reason category and readable bilingual text of one argument failure.</para>
/// </summary>
/// <param name="Kind">
///     <para>原因类别。</para>
///     <para>Reason category.</para>
/// </param>
/// <param name="Message">
///     <para>中文在上、英文在下的可读说明。</para>
///     <para>Readable explanation with Chinese first and English second.</para>
/// </param>
internal readonly record struct M8ArgumentError(M8ArgumentErrorKind Kind, string Message);

/// <summary>
///     <para>M8 参数解析或环境校验的结果：成功时携带参数，失败时携带原因。</para>
///     <para>Result of parsing or validating M8 arguments: carries the arguments on success and the reason on failure.</para>
/// </summary>
/// <param name="succeeded">
///     <para>是否成功。</para>
///     <para>Whether the operation succeeded.</para>
/// </param>
/// <param name="arguments">
///     <para>成功时的参数，失败时为 null。</para>
///     <para>The arguments on success, or null on failure.</para>
/// </param>
/// <param name="error">
///     <para>失败时的原因，成功时类别为 <see cref="M8ArgumentErrorKind.None" />。</para>
///     <para>The reason on failure; the kind is <see cref="M8ArgumentErrorKind.None" /> on success.</para>
/// </param>
internal readonly struct M8ArgumentResult(bool succeeded, M8RunArguments? arguments, M8ArgumentError error)
{
    /// <summary>
    ///     <para>是否成功。</para>
    ///     <para>Whether the operation succeeded.</para>
    /// </summary>
    public readonly bool Succeeded = succeeded;

    /// <summary>
    ///     <para>成功时的参数，失败时为 null。</para>
    ///     <para>The arguments on success, or null on failure.</para>
    /// </summary>
    public readonly M8RunArguments? Arguments = arguments;

    /// <summary>
    ///     <para>失败时的原因，成功时类别为 <see cref="M8ArgumentErrorKind.None" />。</para>
    ///     <para>The reason on failure; the kind is <see cref="M8ArgumentErrorKind.None" /> on success.</para>
    /// </summary>
    public readonly M8ArgumentError Error = error;
}

/// <summary>
///     <para>M8 验收入口的参数解析与环境校验：请求判定、纯解析（不访问文件系统）和路径校验，任何失败都直接给出原因。</para>
///     <para>Argument parsing and environment validation of the M8 verification entry: request detection, pure parsing without file system access and path validation; every failure reports its reason directly.</para>
/// </summary>
/// <remarks>
///     <para>
///         开关比较一律忽略大小写，取值中的路径保持原样大小写。解析只认十个开关：
///         <c>--m8-mode</c>、<c>--m8-input</c>、<c>--m8-report</c>（三种模式），<c>--m8-timeout</c>（全部模式），窗口专用 --m8-screen、--m8-force-readback、--m8-expect-shared 和 --m8-pixel-evidence，
///         以及只属于 readback 的 <c>--m8-size</c>、<c>--m8-expect</c>、<c>--m8-dither</c>、<c>--m8-deband</c>，
///         带值开关支持「<c>=值</c>」与「空格 + 值」两种写法。
///     </para>
///     <para>
///         Switch names are compared ignoring case and the casing of paths in values is preserved. Parsing knows exactly ten
///         switches: <c>--m8-mode</c>, <c>--m8-input</c> and <c>--m8-report</c> (all three modes), <c>--m8-timeout</c> (all modes), window-only --m8-screen, --m8-force-readback, --m8-expect-shared and --m8-pixel-evidence,
///         and the readback-only <c>--m8-size</c>, <c>--m8-expect</c>, <c>--m8-dither</c> and <c>--m8-deband</c>.
///         Switches that take a value accept both "<c>=value</c>" and "space + value".
///     </para>
/// </remarks>
internal static class M8Arguments
{
    /// <summary>
    ///     <para>M8 开关的公共前缀；任一参数以此开头（忽略大小写）即视为请求 M8 模式。</para>
    ///     <para>Common prefix of M8 switches; any argument starting with it (ignoring case) counts as a request for M8 mode.</para>
    /// </summary>
    internal const string SwitchPrefix = "--m8";

    /// <summary>
    ///     <para>readback 模式的默认目标宽度（像素）；受控样本的画面校验按这一尺寸定义。</para>
    ///     <para>Default target width in pixels of the readback mode; the picture checks of the controlled samples are defined at this size.</para>
    /// </summary>
    internal const int DefaultReadbackWidth = 1280;

    /// <summary>
    ///     <para>readback 模式的默认目标高度（像素）。</para>
    ///     <para>Default target height in pixels of the readback mode.</para>
    /// </summary>
    internal const int DefaultReadbackHeight = 720;

    /// <summary>
    ///     <para>离屏目标每个维度的最小像素数。</para>
    ///     <para>Smallest permitted pixel count of each offscreen target dimension.</para>
    /// </summary>
    internal const int MinTargetDimension = 64;

    /// <summary>
    ///     <para>离屏目标每个维度的最大像素数。</para>
    ///     <para>Largest permitted pixel count of each offscreen target dimension.</para>
    /// </summary>
    internal const int MaxTargetDimension = 8192;

    /// <summary>
    ///     <para>整体看门狗的默认时限（毫秒）。</para>
    ///     <para>Default limit of the whole-run watchdog in milliseconds.</para>
    /// </summary>
    internal const int DefaultTimeoutMilliseconds = 120_000;

    /// <summary>
    ///     <para>整体看门狗时限的最小取值（毫秒）。</para>
    ///     <para>Smallest permitted whole-run watchdog limit in milliseconds.</para>
    /// </summary>
    internal const int MinTimeoutMilliseconds = 1_000;

    /// <summary>
    ///     <para>整体看门狗时限的最大取值（毫秒）。</para>
    ///     <para>Largest permitted whole-run watchdog limit in milliseconds.</para>
    /// </summary>
    internal const int MaxTimeoutMilliseconds = 3_600_000;

    /// <summary>
    ///     <para><c>--m8-expect</c> 的「不声明样本」取值：只做通用检查，不做数值比对与布局比对。</para>
    ///     <para>The "no sample declared" value of <c>--m8-expect</c>: only the generic checks run, without numeric or layout comparison.</para>
    /// </summary>
    internal const string NoExpect = "none";

    private const string SelfTestPrefix = "--selftest";
    private const string HookPrefix = "--hook";
    private const string OptionPrefix = "--";
    private const char ValueSeparator = '=';

    // 开关标识：每种开关一个成员，取值的解析按它分派。
    private enum M8Switch { Mode, Input, Report, Size, Expect, Dither, Deband, Timeout, Screen, ForceReadback, ExpectShared, PixelEvidence }

    private static readonly (string Name, M8Switch Switch)[] SwitchTable =
    [
        ("-mode", M8Switch.Mode),
        ("-input", M8Switch.Input),
        ("-report", M8Switch.Report),
        ("-size", M8Switch.Size),
        ("-expect", M8Switch.Expect),
        ("-dither", M8Switch.Dither),
        ("-deband", M8Switch.Deband),
        ("-timeout", M8Switch.Timeout),
        ("-screen", M8Switch.Screen),
        ("-force-readback", M8Switch.ForceReadback),
        ("-expect-shared", M8Switch.ExpectShared),
        ("-pixel-evidence", M8Switch.PixelEvidence),
    ];

    // --m8-expect 的全部合法样本标识；比较忽略大小写，结果一律写成这里的小写形式。
    private static readonly string[] ExpectIds = [NoExpect, "s01", "s03a", "s03c", "s06a", "s06b"];

    /// <summary>
    ///     <para>判断命令行是否请求了 M8 模式：任一参数以 <see cref="SwitchPrefix" /> 开头（忽略大小写）即为请求。</para>
    ///     <para>Decides whether the command line requests M8 mode: any argument starting with <see cref="SwitchPrefix" /> (ignoring case) counts as a request.</para>
    /// </summary>
    /// <param name="args">
    ///     <para>命令行参数。</para>
    ///     <para>Command-line arguments.</para>
    /// </param>
    /// <returns>
    ///     <para>请求了 M8 模式时为 true。</para>
    ///     <para>True when M8 mode is requested.</para>
    /// </returns>
    internal static bool IsRequested(ReadOnlySpan<string> args)
    {
        foreach (string argument in args)
        {
            if (argument.StartsWith(SwitchPrefix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    ///     <para>纯解析命令行，不访问文件系统；只做语法与完整性检查，路径的环境校验由 <see cref="Validate" /> 负责。</para>
    ///     <para>Parses the command line purely without touching the file system; it performs only syntactic and completeness checks, while the environment check of paths belongs to <see cref="Validate" />.</para>
    /// </summary>
    /// <param name="args">
    ///     <para>命令行参数。</para>
    ///     <para>Command-line arguments.</para>
    /// </param>
    /// <returns>
    ///     <para>成功时携带参数；失败时携带原因，绝不退回默认窗口。</para>
    ///     <para>The arguments on success; the reason on failure, and it never falls back to the default window.</para>
    /// </returns>
    internal static M8ArgumentResult Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        // 混用检查先于开关解析：旧自检与外部着色器脚本和 M8 模式互斥，出现在任何位置都直接失败。
        foreach (string argument in args)
        {
            if (argument.StartsWith(SelfTestPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(M8ArgumentErrorKind.MixedWithSelfTest,
                            $"M8 参数不能与 {SelfTestPrefix}* 自检参数混用（{argument}）。 / M8 arguments cannot be mixed with {SelfTestPrefix}* self-test arguments ({argument}).");
            }

            if (argument.StartsWith(HookPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(M8ArgumentErrorKind.MixedWithHook,
                            $"M8 参数不能与 {HookPrefix}* 外部着色器参数混用（{argument}）。 / M8 arguments cannot be mixed with {HookPrefix}* shader arguments ({argument}).");
            }
        }

        M8Mode? mode = null;
        string? input = null, report = null, expect = null, screen = null;
        bool forceReadback = false, expectShared = false, pixelEvidence = false;
        int? width = null, height = null, timeout = null;
        bool? dither = null, deband = null;
        var seen = new bool[SwitchTable.Length];
        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            if (!argument.StartsWith(SwitchPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(M8ArgumentErrorKind.UnexpectedArgument,
                            $"M8 模式不接受其他参数（{argument}）。 / M8 mode does not accept other arguments ({argument}).");
            }

            ReadOnlySpan<char> body = argument.AsSpan(SwitchPrefix.Length);
            int separator = body.IndexOf(ValueSeparator);
            ReadOnlySpan<char> name = separator < 0 ? body : body[..separator];
            int row = FindSwitch(name);
            if (row < 0)
            {
                return Fail(M8ArgumentErrorKind.UnknownSwitch,
                            $"未知开关 {argument}；M8 模式只接受 {DescribeSwitches()}。 / Unknown switch {argument}; M8 mode accepts only {DescribeSwitches()}.");
            }

            if (seen[row])
            {
                return Fail(M8ArgumentErrorKind.DuplicateSwitch,
                            $"开关重复出现：{SwitchPrefix}{SwitchTable[row].Name}。 / The switch {SwitchPrefix}{SwitchTable[row].Name} appears more than once.");
            }

            seen[row] = true;
            if (SwitchTable[row].Switch is M8Switch.ForceReadback or M8Switch.ExpectShared or M8Switch.PixelEvidence)
            {
                if (separator >= 0)
                {
                    string flag = SwitchPrefix + SwitchTable[row].Name;
                    return Fail(M8ArgumentErrorKind.InvalidSwitchValue, $"{flag} 不接受取值。 / {flag} takes no value.");
                }

                switch (SwitchTable[row].Switch)
                {
                    case M8Switch.ForceReadback: forceReadback = true; break;
                    case M8Switch.ExpectShared: expectShared = true; break;
                    case M8Switch.PixelEvidence: pixelEvidence = true; break;
                }
                continue;
            }

            string value;
            if (separator >= 0)
            {
                value = body[(separator + 1)..].ToString();
            }
            else
            {
                // 空格形式以下一个参数为取值；不存在或以 "--" 开头都算缺值，不把另一个开关吞成路径。
                if (i + 1 >= args.Length || args[i + 1].StartsWith(OptionPrefix, StringComparison.Ordinal))
                {
                    return Fail(M8ArgumentErrorKind.MissingValue,
                                $"开关 {argument} 缺少取值。 / The switch {argument} is missing its value.");
                }

                value = args[++i];
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                return Fail(M8ArgumentErrorKind.MissingValue,
                            $"开关 {SwitchPrefix}{SwitchTable[row].Name} 缺少取值。 / The switch {SwitchPrefix}{SwitchTable[row].Name} is missing its value.");
            }

            switch (SwitchTable[row].Switch)
            {
                case M8Switch.Mode:
                    mode = ParseMode(value);
                    if (mode is null)
                    {
                        return Fail(M8ArgumentErrorKind.UnknownMode,
                                    $"未知模式 {value}；模式只能是 decode、readback 或 window。 / Unknown mode {value}; the mode must be decode, readback or window.");
                    }
                    break;
                case M8Switch.Input:
                    input = value;
                    break;
                case M8Switch.Report:
                    report = value;
                    break;
                case M8Switch.Size:
                    if (!TryParseSize(value, out int sizeWidth, out int sizeHeight))
                    {
                        return Fail(M8ArgumentErrorKind.InvalidSize,
                                    $"--m8-size 的取值 {value} 无效；应为正偶数 x 正偶数，例如 1280x720。 / The value {value} of --m8-size is invalid; expected positive even x positive even, for example 1280x720.");
                    }

                    width = sizeWidth;
                    height = sizeHeight;
                    break;
                case M8Switch.Expect:
                    if (!TryParseExpect(value, out string sample))
                    {
                        return Fail(M8ArgumentErrorKind.InvalidSwitchValue,
                                    $"--m8-expect 的取值 {value} 无效；只能是 {string.Join("、", ExpectIds)}。 / The value {value} of --m8-expect is invalid; it must be one of {string.Join("、", ExpectIds)}.");
                    }

                    expect = sample;
                    break;
                case M8Switch.Dither:
                case M8Switch.Deband:
                    bool enabled = value.Equals("on", StringComparison.OrdinalIgnoreCase);
                    if (!enabled && !value.Equals("off", StringComparison.OrdinalIgnoreCase))
                    {
                        string option = SwitchPrefix + SwitchTable[row].Name;
                        return Fail(M8ArgumentErrorKind.InvalidSwitchValue,
                                    $"{option} 的取值 {value} 无效；只能是 on 或 off。 / The value {value} of {option} is invalid; it must be on or off.");
                    }

                    if (SwitchTable[row].Switch == M8Switch.Dither) dither = enabled;
                    else deband = enabled;
                    break;
                case M8Switch.Screen:
                    screen = value;
                    break;
                case M8Switch.Timeout:
                    if (!TryParseTimeout(value, out int timeoutMilliseconds))
                    {
                        return Fail(M8ArgumentErrorKind.InvalidSwitchValue,
                                    $"--m8-timeout 的取值 {value} 无效；应为 {MinTimeoutMilliseconds} 到 {MaxTimeoutMilliseconds} 之间的十进制整数毫秒。 / The value {value} of --m8-timeout is invalid; expected a decimal integer number of milliseconds from {MinTimeoutMilliseconds} to {MaxTimeoutMilliseconds}.");
                    }

                    timeout = timeoutMilliseconds;
                    break;
            }
        }

        // 必填开关按开关表的顺序逐项检查，一次报出全部缺失项。
        string? missing = DescribeMissing(mode is null, input is null, report is null);
        if (missing is not null)
        {
            return Fail(M8ArgumentErrorKind.MissingRequired,
                        $"缺少必填开关：{missing}。 / Missing required switch(es): {missing}.");
        }

        M8Mode requestedMode = mode!.Value;
        if (width is not null && requestedMode != M8Mode.Readback)
        {
            return Fail(M8ArgumentErrorKind.InvalidSize,
                        $"--m8-size 只允许在 readback 模式给出，当前模式为 {ToText(requestedMode)}。 / --m8-size is allowed in readback mode only, but the mode is {ToText(requestedMode)}.");
        }

        var arguments = new M8RunArguments(requestedMode, input!, report!, width, height, expect, dither, deband, timeout,
                                           screen, forceReadback, expectShared, pixelEvidence);
        return ValidateModeOptions(arguments) ?? new M8ArgumentResult(true, arguments, new M8ArgumentError(M8ArgumentErrorKind.None, string.Empty));
    }

    /// <summary>
    ///     <para>校验参数对应的环境：输入必须是存在的本地常规文件（拒绝 URL、目录与设备路径）；报告不得已存在、其目录必须可以建立；输入与报告不得为同一路径；readback 之外不得给出目标尺寸与 readback 专属开关，各开关取值须在允许范围内。</para>
    ///     <para>Validates the environment behind the arguments: the input must be an existing local regular file (URLs, directories and device paths are rejected); the report must not exist and its directory must be creatable; input and report must not be the same path; target dimensions and the readback-only switches are only accepted for readback, and every switch value must lie within its allowed range.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         成功时返回的参数把输入与报告路径规范化为完全限定形式（相对路径按当前工作目录解析，大小写保持原样）。
    ///         目录可写性在这里只做不创建文件的判定：路径有效、目录可以建立（不存在时一并建立）；只读卷与按访问控制的
    ///         拒绝只能在真正以 <c>FileMode.CreateNew</c> 写报告时发现，那时按报告写入失败处理。
    ///     </para>
    ///     <para>
    ///         On success the returned arguments carry the input and report paths normalized to fully qualified form (relative paths
    ///         resolve against the current working directory, casing is preserved). Directory writability is decided here without
    ///         creating any file: the path is valid and the directory can be created (it is created when missing); a read-only volume
    ///         or an access-control denial for the current user surfaces only when the report is actually written with
    ///         <c>FileMode.CreateNew</c> and is then handled as a report write failure.
    ///     </para>
    /// </remarks>
    /// <param name="arguments">
    ///     <para>待校验的参数。</para>
    ///     <para>Arguments to validate.</para>
    /// </param>
    /// <returns>
    ///     <para>成功时携带路径已规范化的参数；失败时携带原因。</para>
    ///     <para>The arguments with normalized paths on success; the reason on failure.</para>
    /// </returns>
    internal static M8ArgumentResult Validate(M8RunArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        bool sized = arguments is { TargetWidth: not null } or { TargetHeight: not null };
        if (sized && (arguments.Mode != M8Mode.Readback || arguments.TargetWidth is null || arguments.TargetHeight is null))
        {
            return Fail(M8ArgumentErrorKind.InvalidSize,
                        $"目标尺寸只允许在 readback 模式成对给出，当前模式为 {ToText(arguments.Mode)}。 / Target dimensions are only accepted as a pair in readback mode, but the mode is {ToText(arguments.Mode)}.");
        }

        // 开关取值与环境无关，但代码构造的参数同样要过这一关：模式允许范围与取值范围在此复核。
        M8ArgumentResult? switchRejection = ValidateSwitches(arguments, sized);
        if (switchRejection is { } rejected) return rejected;

        string? inputProblem = ValidateInputPath(arguments.InputPath, out string inputPath);
        if (inputProblem is not null) return Fail(M8ArgumentErrorKind.InputNotLocalFile, inputProblem);

        string? reportProblem = ValidateReportPath(arguments.ReportPath, out string reportPath);
        if (reportProblem is not null) return Fail(M8ArgumentErrorKind.ReportDirectoryUnwritable, reportProblem);

        // 同一路径按规范化后的完全限定形式比较；Windows 文件名不区分大小写，但报告中保留用户给出的大小写。
        if (string.Equals(inputPath, reportPath, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(M8ArgumentErrorKind.PathConflict,
                        $"输入与报告不能是同一路径：{arguments.InputPath}。 / Input and report cannot be the same path: {arguments.InputPath}.");
        }

        if (File.Exists(reportPath))
        {
            return Fail(M8ArgumentErrorKind.ReportAlreadyExists,
                        $"报告文件已存在，拒绝覆盖：{arguments.ReportPath}。 / The report file already exists and is not overwritten: {arguments.ReportPath}.");
        }

        if (Directory.Exists(reportPath))
        {
            return Fail(M8ArgumentErrorKind.PathConflict,
                        $"报告路径被一个已存在的目录占用：{arguments.ReportPath}。 / The report path is taken by an existing directory: {arguments.ReportPath}.");
        }

        string? directoryProblem = ValidateReportDirectory(reportPath, arguments.ReportPath);
        if (directoryProblem is not null) return Fail(M8ArgumentErrorKind.ReportDirectoryUnwritable, directoryProblem);

        return new M8ArgumentResult(true, arguments with { InputPath = inputPath, ReportPath = reportPath },
                                    new M8ArgumentError(M8ArgumentErrorKind.None, string.Empty));
    }

    /// <summary>
    ///     <para>取得模式的命令行名称，同时用作报告中的 <c>mode</c> 字段。</para>
    ///     <para>Gets the command-line name of a mode, which is also the <c>mode</c> field of the report.</para>
    /// </summary>
    /// <param name="mode">
    ///     <para>运行模式。</para>
    ///     <para>Run mode.</para>
    /// </param>
    /// <returns>
    ///     <para>小写的模式名称。</para>
    ///     <para>The lowercase mode name.</para>
    /// </returns>
    internal static string ToText(M8Mode mode) => mode switch
    {
        M8Mode.Decode => "decode",
        M8Mode.Readback => "readback",
        M8Mode.Window => "window",
        _ => mode.ToString(),
    };

    // 开关名忽略大小写比较（与现有解析器一致），比较在跨度上进行，不产生托管分配。
    private static int FindSwitch(ReadOnlySpan<char> name)
    {
        for (int row = 0; row < SwitchTable.Length; row++)
        {
            if (name.Equals(SwitchTable[row].Name.AsSpan(), StringComparison.OrdinalIgnoreCase)) return row;
        }

        return -1;
    }

    /// <summary>
    ///     <para>仅接受已定义的模式名称，忽略大小写。</para>
    ///     <para>Accepts only defined mode names, ignoring case.</para>
    /// </summary>
    private static M8Mode? ParseMode(string value)
    {
        if (value.Equals("decode", StringComparison.OrdinalIgnoreCase)) return M8Mode.Decode;
        if (value.Equals("readback", StringComparison.OrdinalIgnoreCase)) return M8Mode.Readback;
        if (value.Equals("window", StringComparison.OrdinalIgnoreCase)) return M8Mode.Window;
        return null;
    }

    // 尺寸写成 WxH（x 忽略大小写）：两边都只含十进制数字，并且是正偶数。
    private static bool TryParseSize(ReadOnlySpan<char> value, out int width, out int height)
    {
        width = height = 0;
        int separator = value.IndexOfAny('x', 'X');
        if (separator <= 0 || separator == value.Length - 1) return false;

        return TryParseEven(value[..separator], out width) & TryParseEven(value[(separator + 1)..], out height);
    }

    private static bool TryParseEven(ReadOnlySpan<char> digits, out int value)
    {
        foreach (char digit in digits)
        {
            if (digit is < '0' or > '9')
            {
                value = 0;
                return false;
            }
        }

        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0 && (value & 1) == 0;
    }

    // 样本标识忽略大小写比较，结果写成开关表的小写形式。
    private static bool TryParseExpect(string value, out string sample)
    {
        foreach (string candidate in ExpectIds)
        {
            if (!value.Equals(candidate, StringComparison.OrdinalIgnoreCase)) continue;
            sample = candidate;
            return true;
        }

        sample = string.Empty;
        return false;
    }

    // 时限只接受十进制数字：带符号、小数、空白与其他进制的写法一律拒绝，随后检查取值范围。
    private static bool TryParseTimeout(string value, out int milliseconds)
    {
        milliseconds = 0;
        foreach (char digit in value)
        {
            if (digit is < '0' or > '9') return false;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out milliseconds) &&
               milliseconds >= MinTimeoutMilliseconds && milliseconds <= MaxTimeoutMilliseconds;
    }

    // 复核开关的模式允许范围与取值范围；没有问题时返回 null。代码构造的参数与命令行解析走同一套规则。
    private static M8ArgumentResult? ValidateSwitches(M8RunArguments arguments, bool sized)
    {
        if (ValidateModeOptions(arguments) is { } rejection) return rejection;

        if (sized && (arguments.TargetWidth < MinTargetDimension || arguments.TargetWidth > MaxTargetDimension ||
                      arguments.TargetHeight < MinTargetDimension || arguments.TargetHeight > MaxTargetDimension))
        {
            return Fail(M8ArgumentErrorKind.InvalidSize,
                        $"--m8-size 的取值 {arguments.TargetWidth}x{arguments.TargetHeight} 超出范围；两个维度都必须在 {MinTargetDimension} 到 {MaxTargetDimension} 之间。 / The value {arguments.TargetWidth}x{arguments.TargetHeight} of --m8-size is out of range; both dimensions must be between {MinTargetDimension} and {MaxTargetDimension}.");
        }

        if (arguments.Expect is { } sample)
        {
            if (!TryParseExpect(sample, out _))
            {
                return Fail(M8ArgumentErrorKind.InvalidSwitchValue,
                            $"--m8-expect 的取值 {sample} 无效；只能是 {string.Join("、", ExpectIds)}。 / The value {sample} of --m8-expect is invalid; it must be one of {string.Join("、", ExpectIds)}.");
            }

            // 受控样本的采样坐标按 1280x720 的布局定义，声明样本时目标尺寸只能是它。
            if (sample != NoExpect && sized && (arguments.TargetWidth != DefaultReadbackWidth || arguments.TargetHeight != DefaultReadbackHeight))
            {
                return Fail(M8ArgumentErrorKind.InvalidSize,
                            $"声明 --m8-expect={sample} 时 --m8-size 必须是 {DefaultReadbackWidth}x{DefaultReadbackHeight}（受控样本的画面校验按该尺寸定义），实际为 {arguments.TargetWidth}x{arguments.TargetHeight}。 / With --m8-expect={sample}, --m8-size must be {DefaultReadbackWidth}x{DefaultReadbackHeight} because the picture checks of the controlled samples are defined at that size, but it is {arguments.TargetWidth}x{arguments.TargetHeight}.");
            }
        }

        if (arguments.TimeoutMilliseconds is { } limit && (limit < MinTimeoutMilliseconds || limit > MaxTimeoutMilliseconds))
        {
            return Fail(M8ArgumentErrorKind.InvalidSwitchValue,
                        $"--m8-timeout 的取值 {limit} 超出范围；必须在 {MinTimeoutMilliseconds} 到 {MaxTimeoutMilliseconds} 之间。 / The value {limit} of --m8-timeout is out of range; it must be between {MinTimeoutMilliseconds} and {MaxTimeoutMilliseconds}.");
        }

        return null;
    }

    /// <summary>
    ///     <para>按开关顺序报告首个与模式不兼容的选项，尺寸单独诊断。</para>
    ///     <para>Reports the first incompatible option in switch order. Size has its own diagnostic.</para>
    /// </summary>
    private static M8ArgumentResult? ValidateModeOptions(M8RunArguments arguments)
    {
        string? disallowed = arguments switch
        {
            { Mode: not M8Mode.Readback, Expect: not null } => "--m8-expect",
            { Mode: not M8Mode.Readback, Dither: not null } => "--m8-dither",
            { Mode: not M8Mode.Readback, Deband: not null } => "--m8-deband",
            { Mode: not M8Mode.Window, ScreenSelector: not null } => "--m8-screen",
            { Mode: not M8Mode.Window, ForceReadback: true } => "--m8-force-readback",
            { Mode: not M8Mode.Window, ExpectShared: true } => "--m8-expect-shared",
            { Mode: not M8Mode.Window, PixelEvidence: true } => "--m8-pixel-evidence",
            _ => null
        };
        if (disallowed is not null)
        {
            string mode = ToText(arguments.Mode);
            return Fail(M8ArgumentErrorKind.SwitchNotAllowedForMode,
                        $"{disallowed} 不允许在 {mode} 模式给出。 / {disallowed} is not allowed in the {mode} mode.");
        }

        if (arguments is { ForceReadback: true, ExpectShared: true })
            return Fail(M8ArgumentErrorKind.InvalidSwitchValue,
                        "--m8-expect-shared 与 --m8-force-readback 互斥。 / --m8-expect-shared and --m8-force-readback are mutually exclusive.");

        return null;
    }

    private static string DescribeSwitches() => string.Join("、", SwitchTable.Select(row => SwitchPrefix + row.Name));

    // 按开关表顺序列出缺失的必填开关；没有缺失时返回 null。
    private static string? DescribeMissing(bool mode, bool input, bool report)
    {
        var missing = new List<string>(3);
        if (mode) missing.Add(SwitchPrefix + "-mode");
        if (input) missing.Add(SwitchPrefix + "-input");
        if (report) missing.Add(SwitchPrefix + "-report");
        return missing.Count == 0 ? null : string.Join("、", missing);
    }

    // 输入必须是本地常规文件。规则不弱于解码会话自身的校验：URL、UNC 与设备路径、伪文件系统一律拒绝；
    // 相对路径按当前工作目录解析，依赖各盘当前目录的「盘符相对路径」因含义不确定而拒绝。
    private static string? ValidateInputPath(string path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return $"输入路径为空。 / The input path is empty.";
        if (path.Contains("://", StringComparison.Ordinal))
            return $"输入不允许 URL：{path}。 / URL input is not allowed: {path}.";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return $"输入不允许 UNC 与设备路径：{path}。 / UNC and device paths are not allowed as input: {path}.";
        if (path.StartsWith("/dev/", StringComparison.Ordinal) || path.StartsWith("/proc/", StringComparison.Ordinal))
            return $"输入不允许设备与伪文件系统路径：{path}。 / Device and pseudo-filesystem paths are not allowed as input: {path}.";
        if (path.Length >= 2 && path[1] == ':' && !Path.IsPathFullyQualified(path))
            return $"输入必须是完全限定路径或普通相对路径，不接受盘符相对路径：{path}。 / The input must be fully qualified or plainly relative; drive-relative paths are not accepted: {path}.";

        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return $"输入路径无效：{error.Message} / The input path is invalid: {error.Message}";
        }

        if (IsDevicePath(fullPath))
            return $"输入不允许设备路径：{path}。 / Device paths are not allowed as input: {path}.";

        try
        {
            if ((File.GetAttributes(fullPath) & FileAttributes.Directory) != 0)
                return $"输入是一个目录，不是文件：{fullPath}。 / The input is a directory, not a file: {fullPath}.";
        }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
        {
            return $"输入文件不存在：{fullPath}。 / The input file does not exist: {fullPath}.";
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            return $"无法访问输入文件 {fullPath}：{error.Message} / The input file cannot be accessed at {fullPath}: {error.Message}";
        }

        return null;
    }

    private static string? ValidateReportPath(string path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return $"报告路径为空。 / The report path is empty.";

        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return $"报告路径无效：{error.Message} / The report path is invalid: {error.Message}";
        }

        string fileName = Path.GetFileName(fullPath);
        if (fileName.Length == 0 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDevicePath(fullPath))
            return $"报告路径不是有效的文件路径：{path}。 / The report path is not a valid file path: {path}.";

        return null;
    }

    // 报告目录不存在则建立；建立失败（含路径被文件占用、无权限）视为不可写。
    // 这里不创建任何探针文件：只读卷与按访问控制的拒写只能在真正写报告时发现，届时按报告写入失败处理。
    private static string? ValidateReportDirectory(string reportPath, string userPath)
    {
        string? directory = Path.GetDirectoryName(reportPath);
        if (string.IsNullOrEmpty(directory))
            return $"报告路径没有目录部分：{userPath}。 / The report path has no directory part: {userPath}.";

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"报告目录不可用：{error.Message} / The report directory is unusable: {error.Message}";
        }

        return null;
    }

    // Windows 保留设备名的另一种写法：文件名主干为 CON、PRN、AUX、NUL 或 COM1-9、LPT1-9。
    private static bool IsDevicePath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)) return true;

        string stem = Path.GetFileName(fullPath);
        int dot = stem.IndexOf('.');
        if (dot >= 0) stem = stem[..dot];

        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return true;

        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               stem[3] is >= '1' and <= '9';
    }

    private static M8ArgumentResult Fail(M8ArgumentErrorKind kind, string message) => new(false, null, new M8ArgumentError(kind, message));
}
