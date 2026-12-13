using System.Runtime.InteropServices;
using Banned.Video.Sandbox.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 M8 验收参数的请求判定、纯解析与环境校验：四个开关的两种写法、每一类拒绝原因、忽略大小写的开关名、含空格与中文的路径，以及任何失败都不携带参数、不退回默认窗口。</para>
///     <para>Verifies request detection, pure parsing and environment validation of the M8 verification switches: both spellings of the four switches, every rejection kind, case-insensitive switch names, paths with spaces and Chinese characters, and that no failure ever carries arguments or falls back to the default window.</para>
/// </summary>
[TestFixture]
public sealed class M8ArgumentsTests
{
    // 纯解析不访问文件系统：路径只是字符串，取带盘符的任意名字，并覆盖空格与中文。
    private const string Input = @"C:\M8 媒体\输入 文件.MKV";
    private const string Report = @"C:\M8 媒体\报告 文件.json";

    private string _root = null!;
    private string _inputFile = null!;

    [OneTimeSetUp]
    public void RequireWindows()
    {
        // 设备名、盘符相对路径与不区分大小写的同路径判定都是 Windows 文件系统的规则。
        if (!OperatingSystem.IsWindows()) Assert.Ignore("The M8 argument rules under test are the Windows file system rules.");
    }

    [SetUp]
    public void CreateUniqueDirectoryWithAnInputFile()
    {
        // 每次运行用新的唯一目录：产物从不删除，也不会与以前运行留下的文件互相干扰。
        _root = Path.Combine(M8MediaSamples.Fixture("m8-args"), $"run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _inputFile = Path.Combine(_root, "输入 文件.mkv");
        File.WriteAllBytes(_inputFile, new byte[] { 0x1a, 0x45, 0xdf, 0xa3, 1, 2, 3, 4 });
    }

    /// <summary>
    ///     <para>任一参数以 <c>--m8</c> 开头（忽略大小写）即视为请求 M8 模式，不论它是已定义的开关、未知开关还是只写了前缀。</para>
    ///     <para>Any argument starting with <c>--m8</c> (ignoring case) counts as an M8 request, whether it is a defined switch, an unknown switch or just the prefix.</para>
    /// </summary>
    [TestCase("--m8")]
    [TestCase("--m8-mode=decode")]
    [TestCase("--M8-MODE=decode")]
    [TestCase("--m8-unknown=1")]
    public void IsRequested_TrueForAnyArgumentStartingWithThePrefix(params string[] args)
    {
        Assert.That(M8Arguments.IsRequested(args), Is.True);
        Assert.That(M8Arguments.IsRequested(["plain", .. args]), Is.True, "开关出现在任意位置都算请求。");
    }

    /// <summary>
    ///     <para>没有 <c>--m8</c> 前缀时不算请求：旧自检参数、外部着色器参数、普通路径、单个短横线都不算，路径里出现 m8 也不算。</para>
    ///     <para>Without the <c>--m8</c> prefix nothing is requested: legacy self-test switches, shader switches, plain paths and a single dash do not count, nor does an "m8" inside a path.</para>
    /// </summary>
    [Test]
    public void IsRequested_FalseWithoutThePrefix()
    {
        Assert.That(M8Arguments.IsRequested([]), Is.False);
        Assert.That(M8Arguments.IsRequested(["--selftest", "report.txt", "--selftest-screen=primary"]), Is.False);
        Assert.That(M8Arguments.IsRequested(["--hook", "shader.hook"]), Is.False);
        Assert.That(M8Arguments.IsRequested([@"C:\m8 media\a.mkv"]), Is.False);
        Assert.That(M8Arguments.IsRequested(["-m8-mode=decode"]), Is.False);
        Assert.That(M8Arguments.IsRequested(["--m7-mode=decode"]), Is.False);
    }

    /// <summary>
    ///     <para>「<c>=值</c>」写法一次读入三个必填开关；路径保持原样，不解析也不改大小写；decode 模式下目标尺寸为空。</para>
    ///     <para>The "<c>=value</c>" spelling reads the three required switches; paths are kept verbatim without resolving or recasing, and target dimensions stay null in decode mode.</para>
    /// </summary>
    [Test]
    public void Parse_EqualsFormReadsEverySwitch()
    {
        M8ArgumentResult result = M8Arguments.Parse(["--m8-mode=decode", $"--m8-input={Input}", $"--m8-report={Report}"]);

        Assert.That(result.Succeeded, Is.True, result.Error.Message);
        Assert.That(result.Error.Kind, Is.EqualTo(M8ArgumentErrorKind.None));
        M8RunArguments arguments = result.Arguments!;
        Assert.That(arguments.Mode, Is.EqualTo(M8Mode.Decode));
        Assert.That(arguments.InputPath, Is.EqualTo(Input), "路径保持原样，不改大小写。");
        Assert.That(arguments.ReportPath, Is.EqualTo(Report));
        Assert.That(arguments.TargetWidth, Is.Null);
        Assert.That(arguments.TargetHeight, Is.Null);
    }

    /// <summary>
    ///     <para>「空格 + 值」写法对三个必填开关同样成立，三种模式名都接受。</para>
    ///     <para>The "space + value" spelling works for the three required switches as well, and all three mode names are accepted.</para>
    /// </summary>
    // 测试类保持 public（仓库惯例），internal 枚举以整数值传入。
    [TestCase((int)M8Mode.Decode, "decode")]
    [TestCase((int)M8Mode.Readback, "readback")]
    [TestCase((int)M8Mode.Window, "window")]
    public void Parse_SpaceFormReadsEverySwitch(int expectedCode, string mode)
    {
        M8Mode expected = (M8Mode)expectedCode;
        M8ArgumentResult result = M8Arguments.Parse(["--m8-mode", mode, "--m8-input", Input, "--m8-report", Report]);

        Assert.That(result.Succeeded, Is.True, result.Error.Message);
        Assert.That(result.Arguments!.Mode, Is.EqualTo(expected));
        Assert.That(result.Arguments.InputPath, Is.EqualTo(Input));
        Assert.That(result.Arguments.ReportPath, Is.EqualTo(Report));
    }

    /// <summary>
    ///     <para>两种写法可以混用，开关顺序任意，开关名忽略大小写；模式名也忽略大小写。</para>
    ///     <para>Both spellings can be mixed, the switch order is free, and switch names ignore case; the mode name ignores case as well.</para>
    /// </summary>
    [Test]
    public void Parse_MixesBothFormsInAnyOrderIgnoringSwitchCase()
    {
        M8ArgumentResult result = M8Arguments.Parse(["--M8-REPORT", Report, "--m8-Input=" + Input, "--m8-mode=DECODE"]);

        Assert.That(result.Succeeded, Is.True, result.Error.Message);
        M8RunArguments arguments = result.Arguments!;
        Assert.That(arguments.Mode, Is.EqualTo(M8Mode.Decode));
        Assert.That(arguments.InputPath, Is.EqualTo(Input), "路径保持用户给出的大小写。");
        Assert.That(arguments.ReportPath, Is.EqualTo(Report));
    }

    /// <summary>
    ///     <para><c>ToText</c> 给出三个模式的命令行名称，即报告里的 <c>mode</c> 字段。</para>
    ///     <para><c>ToText</c> returns the command-line name of each mode, which is the <c>mode</c> field of the report.</para>
    /// </summary>
    [Test]
    public void ToText_NamesEveryMode()
    {
        Assert.That(M8Arguments.ToText(M8Mode.Decode), Is.EqualTo("decode"));
        Assert.That(M8Arguments.ToText(M8Mode.Readback), Is.EqualTo("readback"));
        Assert.That(M8Arguments.ToText(M8Mode.Window), Is.EqualTo("window"));
    }

    /// <summary>
    ///     <para>readback 模式下 <c>--m8-size</c> 的两种写法都读出目标尺寸；<c>x</c> 忽略大小写，前导零按十进制处理。</para>
    ///     <para>In readback mode both spellings of <c>--m8-size</c> yield the target size; <c>x</c> ignores case and leading zeros are decimal.</para>
    /// </summary>
    [TestCase("1280x720", 1280, 720)]
    [TestCase("1280X720", 1280, 720)]
    [TestCase("64x64", 64, 64)]
    [TestCase("0128x0720", 128, 720)]
    public void Parse_SizeIsReadForReadback(string size, int width, int height)
    {
        foreach (string[] args in new[]
                 {
                     new[] { "--m8-mode=readback", $"--m8-input={Input}", $"--m8-report={Report}", $"--m8-size={size}" },
                     new[] { "--m8-mode=readback", $"--m8-input={Input}", $"--m8-report={Report}", "--m8-size", size }
                 })
        {
            M8ArgumentResult result = M8Arguments.Parse(args);
            Assert.That(result.Succeeded, Is.True, result.Error.Message);
            Assert.That(result.Arguments!.TargetWidth, Is.EqualTo(width));
            Assert.That(result.Arguments.TargetHeight, Is.EqualTo(height));
        }
    }

    /// <summary>
    ///     <para><c>--m8-size</c> 必须是「正偶数 x 正偶数」：缺一维、零、奇数、带符号、小数、空格或其他分隔符都拒绝。</para>
    ///     <para><c>--m8-size</c> must be "positive even x positive even": a missing dimension, zero, odd values, signs, decimals, spaces or other separators are rejected.</para>
    /// </summary>
    [TestCase("1280")]
    [TestCase("1280x")]
    [TestCase("x720")]
    [TestCase("0x720")]
    [TestCase("1280x0")]
    [TestCase("1281x720")]
    [TestCase("1280x721")]
    [TestCase("-1280x720")]
    [TestCase("+1280x720")]
    [TestCase("1280.0x720")]
    [TestCase("1280 x 720")]
    [TestCase("1280*720")]
    [TestCase("1e3x720")]
    public void Parse_RejectsMalformedSize(string size)
    {
        M8ArgumentResult result = M8Arguments.Parse(["--m8-mode=readback", $"--m8-input={Input}", $"--m8-report={Report}", $"--m8-size={size}"]);

        AssertRejected(result, M8ArgumentErrorKind.InvalidSize);
        Assert.That(result.Error.Message, Does.Contain(size));
    }

    /// <summary>
    ///     <para>readback 之外的模式给出 <c>--m8-size</c> 即拒绝，并说明该开关只属于 readback。</para>
    ///     <para>Giving <c>--m8-size</c> in a mode other than readback is rejected, and the message states that the switch belongs to readback only.</para>
    /// </summary>
    [TestCase("decode")]
    [TestCase("window")]
    public void Parse_RejectsSizeOutsideReadback(string mode)
    {
        M8ArgumentResult result = M8Arguments.Parse([$"--m8-mode={mode}", $"--m8-input={Input}", $"--m8-report={Report}", "--m8-size=1280x720"]);

        AssertRejected(result, M8ArgumentErrorKind.InvalidSize);
        Assert.That(result.Error.Message, Does.Contain("readback"));
    }

    /// <summary>
    ///     <para>开关缺值即拒绝：开关是最后一个参数、取值为空或全空白、空格写法的下一个参数是另一个开关。</para>
    ///     <para>A switch without a value is rejected: it is the last argument, its value is empty or all whitespace, or the next argument of the space spelling is another switch.</para>
    /// </summary>
    [TestCase("--m8-mode")]
    [TestCase("--m8-mode=")]
    [TestCase("--m8-mode=   ")]
    [TestCase("--m8-mode", "--m8-input=x")]
    [TestCase("--m8-input=")]
    [TestCase("--m8-report")]
    [TestCase("--m8-size")]
    public void Parse_RejectsMissingValue(params string[] args)
    {
        AssertRejected(M8Arguments.Parse(args), M8ArgumentErrorKind.MissingValue);
    }

    /// <summary>
    ///     <para>同一开关出现两次即拒绝，不论写法、位置与大小写是否相同。</para>
    ///     <para>The same switch appearing twice is rejected, whatever its spelling, position or casing.</para>
    /// </summary>
    [TestCase("--m8-mode=decode", "--m8-mode=window")]
    [TestCase("--m8-mode=decode", "--M8-MODE=window")]
    [TestCase("--m8-mode=decode", "--m8-mode", "window")]
    [TestCase("--m8-input=a", "--m8-input=b")]
    [TestCase("--m8-input=a", "--m8-INPUT=b")]
    [TestCase("--m8-report=a", "--m8-report=b")]
    [TestCase("--m8-mode=readback", "--m8-size=1280x720", "--m8-size=640x480")]
    public void Parse_RejectsDuplicateSwitch(params string[] args)
    {
        AssertRejected(M8Arguments.Parse(args), M8ArgumentErrorKind.DuplicateSwitch);
    }

    /// <summary>
    ///     <para>以 <c>--m8</c> 开头但不属于已定义的开关一律拒绝为未知开关，并在文本里原样给出该参数。</para>
    ///     <para>Anything starting with <c>--m8</c> that is not one of the defined switches is rejected as an unknown switch, and the message quotes the argument verbatim.</para>
    /// </summary>
    [TestCase("--m8")]
    [TestCase("--m8=")]
    [TestCase("--m8foo=1")]
    [TestCase("--M8-PRESENT=shared")]
    public void Parse_RejectsUnknownSwitch(string argument)
    {
        M8ArgumentResult result = M8Arguments.Parse([argument, "--m8-mode=decode", "--m8-input=x", "--m8-report=y"]);

        AssertRejected(result, M8ArgumentErrorKind.UnknownSwitch);
        Assert.That(result.Error.Message, Does.Contain(argument));
    }

    /// <summary>
    ///     <para>解码模式拒绝仅用于回读的开关。</para>
    ///     <para>Decode mode rejects readback-only switches.</para>
    /// </summary>
    [TestCase("--m8-expect=s01")]
    [TestCase("--m8-dither=off")]
    [TestCase("--m8-deband=on")]
    public void Parse_RejectsReadbackOptionsInDecode(string argument) =>
        AssertRejected(M8Arguments.Parse([argument, "--m8-mode=decode", "--m8-input=x", "--m8-report=y"]),
                       M8ArgumentErrorKind.SwitchNotAllowedForMode);

    /// <summary>
    ///     <para>回读模式接受受控样本和画质选项，两种后台模式均接受最短超时。</para>
    ///     <para>Readback accepts sample and quality options, and both background modes accept the minimum timeout.</para>
    /// </summary>
    [Test]
    public void Parse_ReadsControlledSampleAndTimeout()
    {
        string[] common = ["--m8-input=x", "--m8-report=y", "--m8-timeout=1000"];
        var decode = M8Arguments.Parse(["--m8-mode=decode", .. common]);
        Assert.That(decode.Arguments?.TimeoutMilliseconds, Is.EqualTo(1000), decode.Error.Message);
        var result = M8Arguments.Parse(["--m8-mode=readback", "--m8-expect=s03c", "--m8-dither=off", "--m8-deband=on", .. common]);
        Assert.That(result.Succeeded, Is.True, result.Error.Message);
        Assert.That(result.Arguments!.Expect, Is.EqualTo("s03c"));
        Assert.That(result.Arguments.Dither, Is.False);
        Assert.That(result.Arguments.Deband, Is.True);
        Assert.That(result.Arguments.TimeoutMilliseconds, Is.EqualTo(1000));
    }

    /// <summary>
    ///     <para>模式值不在 decode / readback / window 之内即拒绝；取值不裁剪空白，前后带空格的名称不算数。</para>
    ///     <para>A mode value outside decode / readback / window is rejected; values are not trimmed, so a name with surrounding spaces does not count.</para>
    /// </summary>
    [TestCase("play")]
    [TestCase("decod")]
    [TestCase("decodee")]
    [TestCase("decode ")]
    [TestCase("2")]
    public void Parse_RejectsUnknownMode(string mode)
    {
        M8ArgumentResult result = M8Arguments.Parse([$"--m8-mode={mode}", "--m8-input=x", "--m8-report=y"]);

        AssertRejected(result, M8ArgumentErrorKind.UnknownMode);
        Assert.That(result.Error.Message, Does.Contain(mode.Trim()));
    }

    /// <summary>
    ///     <para>缺少必填开关即拒绝，并按固定顺序一次列出全部缺失的开关名；可选的 <c>--m8-size</c> 不能代替它们。</para>
    ///     <para>A missing required switch is rejected, and every missing switch name is listed at once in a fixed order; the optional <c>--m8-size</c> cannot stand in for them.</para>
    /// </summary>
    [TestCase("--m8-mode、--m8-input、--m8-report")]
    [TestCase("--m8-input、--m8-report", "--m8-mode=decode")]
    [TestCase("--m8-mode、--m8-report", "--m8-input=x")]
    [TestCase("--m8-mode、--m8-input", "--m8-report=y")]
    [TestCase("--m8-report", "--m8-mode=decode", "--m8-input=x")]
    [TestCase("--m8-input", "--m8-mode=decode", "--m8-report=y")]
    [TestCase("--m8-mode、--m8-input、--m8-report", "--m8-size=1280x720")]
    public void Parse_ReportsEveryMissingRequiredSwitch(string missing, params string[] args)
    {
        M8ArgumentResult result = M8Arguments.Parse(args);

        AssertRejected(result, M8ArgumentErrorKind.MissingRequired);
        Assert.That(result.Error.Message, Does.Contain(missing), "缺失的开关按开关表顺序列出。");
    }

    /// <summary>
    ///     <para>与旧自检参数 <c>--selftest*</c> 同时出现即拒绝，不论位置与写法；旧解析器会把空格后的下一个参数当成报告路径，所以混用必须先被挡住。</para>
    ///     <para>Any occurrence together with the legacy <c>--selftest*</c> switches is rejected, whatever the position or spelling; the legacy parser takes the argument after a space as the report path, so mixing must be blocked first.</para>
    /// </summary>
    [TestCase("--m8-mode=decode", "--selftest")]
    [TestCase("--selftest=report.txt", "--m8-mode=decode")]
    [TestCase("--m8-mode=decode", "--m8-input=x", "--m8-report=y", "--selftest-screen=primary")]
    [TestCase("--SELFTEST=r.txt", "--m8-mode=window")]
    [TestCase("--m8-mode", "--selftest=r.txt")]
    public void Parse_RejectsMixingWithSelfTest(params string[] args)
    {
        AssertRejected(M8Arguments.Parse(args), M8ArgumentErrorKind.MixedWithSelfTest);
    }

    /// <summary>
    ///     <para>与外部着色器参数 <c>--hook*</c> 同时出现即拒绝，不论位置与写法。</para>
    ///     <para>Any occurrence together with the <c>--hook*</c> shader switches is rejected, whatever the position or spelling.</para>
    /// </summary>
    [TestCase("--hook", "shader.hook", "--m8-mode=decode")]
    [TestCase("--m8-mode=decode", "--hook=shader.glsl")]
    [TestCase("--HOOK=a.hook", "--m8-mode=decode", "--m8-input=x")]
    public void Parse_RejectsMixingWithHook(params string[] args)
    {
        AssertRejected(M8Arguments.Parse(args), M8ArgumentErrorKind.MixedWithHook);
    }

    /// <summary>
    ///     <para>既不是 M8 开关也不是其取值的其他参数即拒绝：游离的路径、单个短横线或斜杠开头的开关、孤立的 <c>--</c>。</para>
    ///     <para>An argument that is neither an M8 switch nor its value is rejected: a stray path, a switch starting with a single dash or a slash, or a lone <c>--</c>.</para>
    /// </summary>
    [TestCase("extra.txt")]
    [TestCase("-m8-mode=decode")]
    [TestCase("/m8-mode=decode")]
    [TestCase("--")]
    [TestCase("")]
    public void Parse_RejectsUnexpectedArgument(string argument)
    {
        M8ArgumentResult result = M8Arguments.Parse(["--m8-mode=decode", argument, "--m8-input=x", "--m8-report=y"]);

        AssertRejected(result, M8ArgumentErrorKind.UnexpectedArgument);
    }

    /// <summary>
    ///     <para>全部拒绝用例汇总：失败结果一律不携带参数、类别不是 None、文本中英双语且非空，调用方据此直接退出，绝不退回默认窗口。</para>
    ///     <para>Summary over every rejection: a failed result never carries arguments, its kind is not None and its bilingual message is non-empty, so the caller exits right away and never falls back to the default window.</para>
    /// </summary>
    [TestCase("--m8")]
    [TestCase("--m8-mode")]
    [TestCase("--m8-mode", "--m8-mode")]
    [TestCase("--m8-mode=play", "--m8-input=x", "--m8-report=y")]
    [TestCase("--m8-mode=decode", "--selftest")]
    [TestCase("--m8-mode=decode", "--hook=a.hook")]
    [TestCase("--m8-mode=decode", "stray")]
    [TestCase("--m8-mode=decode", "--m8-input=x", "--m8-report=y", "--m8-size=1x1")]
    public void Parse_NoFailureEverCarriesArguments(params string[] args)
    {
        M8ArgumentResult result = M8Arguments.Parse(args);
        Assert.That(result.Succeeded, Is.False, string.Join(' ', args));
        Assert.That(result.Error.Kind, Is.Not.EqualTo(M8ArgumentErrorKind.None));
        Assert.That(result.Arguments, Is.Null);
        Assert.That(result.Error.Message.Trim(), Is.Not.Empty);
        Assert.That(result.Error.Message, Does.Contain(" / "));
    }

    /// <summary>
    ///     <para>环境校验通过时返回完全限定的输入与报告路径：已给出的完全限定路径原样保留（含空格、中文与大小写）。</para>
    ///     <para>When the environment check passes it returns fully qualified input and report paths: a path already fully qualified is kept as given, with its spaces, Chinese characters and casing.</para>
    /// </summary>
    [Test]
    public void Validate_SuccessKeepsFullyQualifiedPathsVerbatim()
    {
        string report = Path.Combine(_root, "报告 文件.json");
        M8ArgumentResult result = M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, report, null, null));

        Assert.That(result.Succeeded, Is.True, result.Error.Message);
        Assert.That(result.Arguments!.InputPath, Is.EqualTo(_inputFile));
        Assert.That(result.Arguments.ReportPath, Is.EqualTo(report));
        Assert.That(result.Arguments.Mode, Is.EqualTo(M8Mode.Decode));
    }

    /// <summary>
    ///     <para>相对路径按当前工作目录解析成完全限定路径后交给运行器；可选开关不改变模式。</para>
    ///     <para>Relative paths resolve against the current working directory into fully qualified paths for the runner; optional switches leave the mode unchanged.</para>
    /// </summary>
    [Test]
    public void Validate_ResolvesRelativePaths()
    {
        string relative = Path.GetRelativePath(Environment.CurrentDirectory, _inputFile);
        Assert.That(Path.IsPathFullyQualified(relative), Is.False, "测试输出目录位于当前工作目录之下。");
        M8ArgumentResult result = M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, relative, Path.Combine(_root, "report.json"), null, null));

        Assert.That(result.Succeeded, Is.True, result.Error.Message);
        Assert.That(Path.IsPathFullyQualified(result.Arguments!.InputPath), Is.True);
        Assert.That(Path.GetFullPath(result.Arguments.InputPath), Is.EqualTo(_inputFile).IgnoreCase, "相对路径解析回同一个文件。");
    }

    /// <summary>
    ///     <para>readback 模式可以给出目标尺寸，校验后原样保留。</para>
    ///     <para>Readback mode may carry a target size, which survives validation unchanged.</para>
    /// </summary>
    [Test]
    public void Validate_KeepsTheReadbackTargetSize()
    {
        M8ArgumentResult result = M8Arguments.Validate(new M8RunArguments(M8Mode.Readback, _inputFile, Path.Combine(_root, "report.json"), 1280, 720));

        Assert.That(result.Succeeded, Is.True, result.Error.Message);
        Assert.That(result.Arguments!.TargetWidth, Is.EqualTo(1280));
        Assert.That(result.Arguments.TargetHeight, Is.EqualTo(720));
    }

    /// <summary>
    ///     <para>目标尺寸只允许在 readback 模式成对给出：其他模式给出、或只给一半，都拒绝。</para>
    ///     <para>A target size is only accepted as a pair in readback mode: giving it in another mode, or giving only half of it, is rejected.</para>
    /// </summary>
    [Test]
    public void Validate_RejectsTargetSizeOutsideReadbackOrHalfPairs()
    {
        string report = Path.Combine(_root, "report.json");
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, report, 1280, 720)), M8ArgumentErrorKind.InvalidSize);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Window, _inputFile, report, 960, 540)), M8ArgumentErrorKind.InvalidSize);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Readback, _inputFile, report, 1280, null)), M8ArgumentErrorKind.InvalidSize);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Readback, _inputFile, report, null, 720)), M8ArgumentErrorKind.InvalidSize);
    }

    /// <summary>
    ///     <para>输入必须是存在的本地常规文件：不存在的路径、目录、空白输入都拒绝。</para>
    ///     <para>The input must be an existing local regular file: a missing path, a directory and blank input are rejected.</para>
    /// </summary>
    [Test]
    public void Validate_RejectsMissingFileDirectoryAndBlankInput()
    {
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, Path.Combine(_root, "missing.mkv"), Path.Combine(_root, "r.json"), null, null)),
                       M8ArgumentErrorKind.InputNotLocalFile);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _root, Path.Combine(_root, "r.json"), null, null)), M8ArgumentErrorKind.InputNotLocalFile);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, "", Path.Combine(_root, "r.json"), null, null)), M8ArgumentErrorKind.InputNotLocalFile);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, "   ", Path.Combine(_root, "r.json"), null, null)), M8ArgumentErrorKind.InputNotLocalFile);
    }

    /// <summary>
    ///     <para>URL、UNC 与设备路径、伪文件系统路径、盘符相对路径和 Windows 保留设备名都不是本地常规文件，一律拒绝，不会去访问网络或设备。</para>
    ///     <para>URLs, UNC and device paths, pseudo-filesystem paths, drive-relative paths and reserved Windows device names are not local regular files and are all rejected without touching the network or any device.</para>
    /// </summary>
    [TestCase("file:///C:/video.mp4")]
    [TestCase("http://example.com/video.mp4")]
    [TestCase("https://example.com/video.mp4")]
    [TestCase("rtp://127.0.0.1:5004")]
    [TestCase(@"\\server\share\video.mkv")]
    [TestCase(@"\\.\PhysicalDrive0")]
    [TestCase(@"\\localhost\c$\video.mkv")]
    [TestCase("//server/share/video.mkv")]
    [TestCase("/dev/sda")]
    [TestCase("/proc/self/fd/0")]
    [TestCase(@"C:video.mkv")]
    [TestCase("NUL")]
    [TestCase("con.txt")]
    [TestCase("COM1")]
    [TestCase(@"C:\video\LPT9.mkv")]
    public void Validate_RejectsNonLocalInput(string path)
    {
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, path, Path.Combine(_root, "r.json"), null, null)), M8ArgumentErrorKind.InputNotLocalFile);
    }

    /// <summary>
    ///     <para>报告文件已存在时拒绝覆盖，原文件内容不变。</para>
    ///     <para>An existing report file is never overwritten and its content stays untouched.</para>
    /// </summary>
    [Test]
    public void Validate_RejectsAnExistingReportWithoutTouchingIt()
    {
        byte[] original = "previous report"u8.ToArray();
        string report = Path.Combine(_root, "existing.json");
        File.WriteAllBytes(report, original);

        M8ArgumentResult result = M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, report, null, null));

        AssertRejected(result, M8ArgumentErrorKind.ReportAlreadyExists);
        Assert.That(File.ReadAllBytes(report), Is.EqualTo(original));
    }

    /// <summary>
    ///     <para>输入与报告是同一路径时拒绝；Windows 文件名不区分大小写，仅大小写不同也算同一路径。</para>
    ///     <para>Input and report being the same path is rejected; Windows file names ignore case, so a path differing only in case counts as the same path.</para>
    /// </summary>
    [Test]
    public void Validate_RejectsTheInputAsReportPath()
    {
        string upperCase = Path.Combine(Path.GetDirectoryName(_inputFile)!, Path.GetFileName(_inputFile).ToUpperInvariant());
        Assert.That(upperCase, Is.Not.EqualTo(_inputFile), "仅大小写不同的路径。");

        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, _inputFile, null, null)), M8ArgumentErrorKind.PathConflict);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, upperCase, null, null)), M8ArgumentErrorKind.PathConflict);
    }

    /// <summary>
    ///     <para>报告路径被一个已存在的目录占用时拒绝，目录保持原样。</para>
    ///     <para>A report path taken by an existing directory is rejected and the directory is left as it is.</para>
    /// </summary>
    [Test]
    public void Validate_RejectsAReportPathTakenByADirectory()
    {
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, _root, null, null)), M8ArgumentErrorKind.PathConflict);
        Assert.That(Directory.Exists(_root), Is.True);
    }

    /// <summary>
    ///     <para>报告路径无效，或其目录无法建立（上级是一个文件、文件名含非法或保留字符、路径为空）时拒绝。</para>
    ///     <para>An invalid report path, or one whose directory cannot be created (its parent is a file, the file name has invalid or reserved characters, or the path is empty), is rejected.</para>
    /// </summary>
    [Test]
    public void Validate_RejectsAReportPathWhoseDirectoryCannotExist()
    {
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, Path.Combine(_inputFile, "report.json"), null, null)),
                       M8ArgumentErrorKind.ReportDirectoryUnwritable);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, Path.Combine(_root, "bad|name.json"), null, null)),
                       M8ArgumentErrorKind.ReportDirectoryUnwritable);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, Path.Combine(_root, "NUL.json"), null, null)),
                       M8ArgumentErrorKind.ReportDirectoryUnwritable);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, "", null, null)), M8ArgumentErrorKind.ReportDirectoryUnwritable);
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, "   ", null, null)), M8ArgumentErrorKind.ReportDirectoryUnwritable);
    }

    /// <summary>
    ///     <para>报告目录不存在时在校验阶段一并建立，随后运行器与写入器直接使用；校验被拒时不建立任何目录。</para>
    ///     <para>A missing report directory is created during validation for the runner and the writer to use; a rejected validation creates no directory.</para>
    /// </summary>
    [Test]
    public void Validate_CreatesAMissingReportDirectoryOnlyOnSuccess()
    {
        string created = Path.Combine(_root, "new", "deep");
        M8ArgumentResult result = M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, _inputFile, Path.Combine(created, "report.json"), null, null));
        Assert.That(result.Succeeded, Is.True, result.Error.Message);
        Assert.That(Directory.Exists(created), Is.True);

        string notCreated = Path.Combine(_root, "rejected");
        AssertRejected(M8Arguments.Validate(new M8RunArguments(M8Mode.Decode, Path.Combine(_root, "missing.mkv"), Path.Combine(notCreated, "report.json"), null, null)),
                       M8ArgumentErrorKind.InputNotLocalFile);
        Assert.That(Directory.Exists(notCreated), Is.False);
    }

    private static void AssertRejected(M8ArgumentResult result, M8ArgumentErrorKind kind)
    {
        Assert.That(result.Succeeded, Is.False, "失败结果绝不携带参数，调用方不得退回默认窗口。");
        Assert.That(result.Arguments, Is.Null);
        Assert.That(result.Error.Kind, Is.EqualTo(kind));
        Assert.That(result.Error.Message.Trim(), Is.Not.Empty);
        Assert.That(result.Error.Message, Does.Contain(" / "), "错误文本必须中英双语。");
    }
}
