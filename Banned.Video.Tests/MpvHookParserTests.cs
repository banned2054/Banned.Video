using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using System.Security.Cryptography;
using System.Text;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="MpvHookParser" />：Pass 切分、全部支持指令的解析语义、默认值与去重规则、
///         未支持指令的显式报错、非法格式诊断，以及源码摘要的稳定性。</para>
///     <para>Verifies <see cref="MpvHookParser" />: pass splitting, the parse semantics of every supported directive, default and
///         deduplication rules, explicit failures for unsupported directives, malformed-input diagnostics, and the stability of the
///         source digest.</para>
/// </summary>
[TestFixture]
public sealed class MpvHookParserTests
{
    private const int HookedWidth  = 640;
    private const int HookedHeight = 360;

    private const string FullHook =
        """
        //!DESC 两倍亮度升采样
        //!HOOK LUMA
        //!BIND HOOKED
        //!SAVE HOOKED
        //!WIDTH HOOKED.w 2 *
        //!HEIGHT HOOKED.h 2 *
        //!WHEN HOOKED.w 640 >
        //!COMPONENTS 1
        //!OFFSET 1 2
        vec4 hook()
        {
            return HOOKED_texOff(0);
        }
        """;

    private static HookEvaluationContext CreateContext(int hookedWidth = HookedWidth, int hookedHeight = HookedHeight) =>
        new(hookedWidth * 2, hookedHeight * 2, hookedWidth, hookedHeight, hookedWidth, hookedHeight,
            hookedWidth, hookedHeight, hookedWidth, hookedHeight);

    /// <summary>
    ///     <para>验证单个 Pass 的全部支持指令都被解析到对应模型字段，且原始 GLSL 代码体被完整保留。</para>
    ///     <para>Verifies every supported directive of a single pass maps onto the model fields and the raw GLSL body is preserved.</para>
    /// </summary>
    [Test]
    public void Parse_SinglePass_ReadsAllSupportedDirectives()
    {
        MpvHookShader shader = MpvHookParser.Parse("full.hook", FullHook);

        Assert.That(shader.Name, Is.EqualTo("full.hook"));
        Assert.That(shader.Passes, Has.Count.EqualTo(1));

        MpvHookPass pass = shader.Passes[0];
        Assert.Multiple(() =>
        {
            Assert.That(pass.Description, Is.EqualTo("两倍亮度升采样"));
            Assert.That(pass.Stages, Is.EqualTo(new[] { MpvHookStage.Luma }));
            Assert.That(pass.StageNames, Is.EqualTo(new[] { "LUMA" }));
            Assert.That(pass.Bindings, Is.EqualTo(new[] { "HOOKED" }));
            Assert.That(pass.SaveTarget, Is.EqualTo("HOOKED"));
            Assert.That(pass.WidthExpression, Is.EqualTo("HOOKED.w 2 *"));
            Assert.That(pass.HeightExpression, Is.EqualTo("HOOKED.h 2 *"));
            Assert.That(pass.WhenExpression, Is.EqualTo("HOOKED.w 640 >"));
            Assert.That(pass.Components, Is.EqualTo(1));
            Assert.That(pass.HasOffset, Is.True);
            Assert.That(pass.OffsetX, Is.EqualTo(1f));
            Assert.That(pass.OffsetY, Is.EqualTo(2f));
            Assert.That(pass.OffsetAlign, Is.False);
            Assert.That(pass.SourceBody, Does.Contain("vec4 hook()"));
            Assert.That(pass.SourceBody, Does.Contain("HOOKED_texOff(0);"));
            Assert.That(pass.LineNumber, Is.EqualTo(2));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!WIDTH</c>、<c>//!HEIGHT</c> 与 <c>//!WHEN</c> 的记号序列在解析期已编译，可直接按建图上下文求值。</para>
    ///     <para>Verifies the <c>//!WIDTH</c>, <c>//!HEIGHT</c>, and <c>//!WHEN</c> token sequences are compiled during parsing and can be evaluated directly against the graph-build context.</para>
    /// </summary>
    [Test]
    public void Parse_CompilesSizeAndConditionTokens()
    {
        MpvHookPass pass = MpvHookParser.Parse("full.hook", FullHook).Passes[0];
        HookEvaluationContext context = CreateContext();

        Assert.Multiple(() =>
        {
            Assert.That(RpnEvaluator.Evaluate(pass.WidthTokens.Span, in context), Is.EqualTo(HookedWidth * 2.0));
            Assert.That(RpnEvaluator.Evaluate(pass.HeightTokens.Span, in context), Is.EqualTo(HookedHeight * 2.0));
            Assert.That(RpnEvaluator.EvaluateCondition(pass.WhenTokens.Span, in context), Is.False, "640 > 640 is false");
        });

        HookEvaluationContext wider = CreateContext(1280, 720);
        Assert.That(RpnEvaluator.EvaluateCondition(pass.WhenTokens.Span, in wider), Is.True, "1280 > 640 is true");
    }

    /// <summary>
    ///     <para>验证遇到下一个 <c>//!HOOK</c> 时切分新 Pass，且未声明 <c>//!BIND</c> 与 <c>//!SAVE</c> 时分别默认 <c>HOOKED</c>。</para>
    ///     <para>Verifies a new pass starts at the next <c>//!HOOK</c> and that undeclared <c>//!BIND</c> and <c>//!SAVE</c> default to <c>HOOKED</c>.</para>
    /// </summary>
    [Test]
    public void Parse_MultiplePasses_SplitOnHookDirective()
    {
        const string source =
            """
            //!HOOK LUMA
            //!BIND HOOKED
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            vec4 hook() { return vec4(1.0); }
            """;

        MpvHookShader shader = MpvHookParser.Parse("multi.hook", source);

        Assert.That(shader.Passes, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(shader.Passes[0].Stages, Is.EqualTo(new[] { MpvHookStage.Luma }));
            Assert.That(shader.Passes[1].Stages, Is.EqualTo(new[] { MpvHookStage.Main }));
            Assert.That(shader.Passes[1].Bindings, Is.EqualTo(new[] { "HOOKED" }));
            Assert.That(shader.Passes[1].SaveTarget, Is.EqualTo("HOOKED"));
            Assert.That(shader.Passes[1].LineNumber, Is.EqualTo(4));
            Assert.That(shader.Passes[1].SourceBody, Does.Contain("vec4(1.0)"));
            Assert.That(shader.Passes[1].SourceBody, Does.Not.Contain("HOOKED_pos"));
        });
    }

    /// <summary>
    ///     <para>验证首个 <c>//!HOOK</c> 之前的 <c>//!DESC</c> 归属下一个 Pass，而 Pass 内的 <c>//!DESC</c> 直接作用于当前 Pass。</para>
    ///     <para>Verifies a <c>//!DESC</c> preceding the first <c>//!HOOK</c> belongs to the next pass, while a <c>//!DESC</c> inside a pass applies to the current pass.</para>
    /// </summary>
    [Test]
    public void Parse_DescriptionBeforeHook_AppliesToNextPass()
    {
        const string source =
            """
            //!DESC 第一个 Pass
            //!HOOK LUMA
            vec4 hook() { return vec4(0.5); }
            //!DESC 第二个 Pass
            //!HOOK MAIN
            vec4 hook() { return vec4(0.25); }
            """;

        MpvHookShader shader = MpvHookParser.Parse("desc.hook", source);

        Assert.Multiple(() =>
        {
            Assert.That(shader.Passes[0].Description, Is.EqualTo("第一个 Pass"));
            Assert.That(shader.Passes[1].Description, Is.EqualTo("第二个 Pass"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!BIND</c> 跨多行累加并按声明顺序去重，<c>//!OFFSET ALIGN</c> 只设置对齐标志。</para>
    ///     <para>Verifies <c>//!BIND</c> accumulates across lines with deduplication in declaration order and <c>//!OFFSET ALIGN</c> only sets the alignment flag.</para>
    /// </summary>
    [Test]
    public void Parse_BindingsAccumulateAndOffsetAlignIsRecorded()
    {
        const string source =
            """
            //!HOOK MAIN
            //!BIND HOOKED TMP
            //!BIND HOOKED LUMA
            //!OFFSET ALIGN
            vec4 hook() { return HOOKED_tex(HOOKED_pos) + TMP_tex(TMP_pos) + LUMA_tex(LUMA_pos); }
            """;

        MpvHookPass pass = MpvHookParser.Parse("bind.hook", source).Passes[0];

        Assert.Multiple(() =>
        {
            Assert.That(pass.Bindings, Is.EqualTo(new[] { "HOOKED", "TMP", "LUMA" }));
            Assert.That(pass.OffsetAlign, Is.True);
            Assert.That(pass.HasOffset, Is.False);
        });
    }

    /// <summary>
    ///     <para>验证阶段名映射：连续的 <c>//!HOOK</c> 行合并进同一 Pass 且每行只贡献一个阶段，<c>RGB</c> 映射为未知阶段，
    ///         <c>MAINPRESUB</c> 映射为主图像阶段，<c>OUTPUT</c> 映射为输出阶段。</para>
    ///     <para>Verifies stage name mapping: consecutive <c>//!HOOK</c> lines merge into one pass with one stage each, <c>RGB</c>
    ///         maps to an unknown stage, <c>MAINPRESUB</c> maps to the main stage, and <c>OUTPUT</c> maps to the output stage.</para>
    /// </summary>
    [Test]
    public void Parse_MapsStageNames()
    {
        const string source =
            """
            //!HOOK LUMA
            //!HOOK CHROMA
            //!HOOK NATIVE
            vec4 hook() { return vec4(0.0); }
            //!HOOK RGB
            vec4 hook() { return vec4(0.0); }
            //!HOOK MAINPRESUB
            vec4 hook() { return vec4(0.0); }
            //!HOOK OUTPUT
            vec4 hook() { return vec4(0.0); }
            """;

        MpvHookShader shader = MpvHookParser.Parse("stages.hook", source);

        Assert.That(shader.Passes, Has.Count.EqualTo(4));
        Assert.Multiple(() =>
        {
            Assert.That(shader.Passes[0].Stages, Is.EqualTo(new[] { MpvHookStage.Luma, MpvHookStage.Chroma, MpvHookStage.Native }));
            Assert.That(shader.Passes[0].LineNumber, Is.EqualTo(1));
            Assert.That(shader.Passes[1].Stages, Is.EqualTo(new[] { MpvHookStage.Unknown }));
            Assert.That(shader.Passes[2].Stages, Is.EqualTo(new[] { MpvHookStage.Main }));
            Assert.That(shader.Passes[3].Stages, Is.EqualTo(new[] { MpvHookStage.Output }));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!COMPUTE</c> 被显式拒绝，且异常信息包含指令名与行号。</para>
    ///     <para>Verifies <c>//!COMPUTE</c> is rejected explicitly with the directive name and line number in the message.</para>
    /// </summary>
    [Test]
    public void Parse_RejectsComputePass()
    {
        const string source =
            """
            //!HOOK MAIN
            //!COMPUTE 16 16
            void hook() { }
            """;

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => MpvHookParser.Parse("compute.hook", source))!;

        Assert.Multiple(() =>
        {
            Assert.That(exception.Message, Does.Contain("COMPUTE"));
            Assert.That(exception.Message, Does.Contain("第 2 行"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!TEXTURE</c> 与 <c>//!PARAM</c> 被显式拒绝，且异常信息包含指令名与行号。</para>
    ///     <para>Verifies <c>//!TEXTURE</c> and <c>//!PARAM</c> are rejected explicitly with the directive name and line number in the message.</para>
    /// </summary>
    /// <param name="directive"><para>未支持的指令行。</para><para>The unsupported directive line.</para></param>
    /// <param name="expectedName"><para>异常信息中应出现的指令名。</para><para>Directive name expected in the message.</para></param>
    [TestCase("//!TEXTURE lut", "TEXTURE")]
    [TestCase("//!PARAM strength", "PARAM")]
    public void Parse_RejectsTextureAndParam(string directive, string expectedName)
    {
        string source = "//!HOOK MAIN\n" + directive + "\nvec4 hook() { return vec4(0.0); }";

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => MpvHookParser.Parse("unsupported.hook", source))!;

        Assert.Multiple(() =>
        {
            Assert.That(exception.Message, Does.Contain(expectedName));
            Assert.That(exception.Message, Does.Contain("第 2 行"));
        });
    }

    /// <summary>
    ///     <para>验证未知 <c>//!</c> 指令、代码出现在 <c>//!HOOK</c> 之前、Pass 缺少代码体、无 <c>//!HOOK</c> 的输入与非法 <c>//!COMPONENTS</c> 都以 <see cref="FormatException" /> 报错。</para>
    ///     <para>Verifies unknown <c>//!</c> directives, code before <c>//!HOOK</c>, a pass without a body, input without any <c>//!HOOK</c>, and invalid <c>//!COMPONENTS</c> all fail with <see cref="FormatException" />.</para>
    /// </summary>
    /// <param name="source"><para>非法输入。</para><para>The malformed input.</para></param>
    [TestCase("//!HOOK MAIN\n//!FOO bar\nvec4 hook() { return vec4(0.0); }")]
    [TestCase("vec4 hook() { return vec4(0.0); }")]
    [TestCase("//!HOOK MAIN\n//!BIND HOOKED")]
    [TestCase("")]
    [TestCase("//!DESC 只有描述")]
    [TestCase("//!HOOK MAIN\n//!COMPONENTS 5\nvec4 hook() { return vec4(0.0); }")]
    [TestCase("//!HOOK MAIN\n//!COMPONENTS x\nvec4 hook() { return vec4(0.0); }")]
    [TestCase("//!HOOK MAIN\n//!SAVE\nvec4 hook() { return vec4(0.0); }")]
    [TestCase("//!HOOK MAIN\n//!BIND\nvec4 hook() { return vec4(0.0); }")]
    [TestCase("//!HOOK MAIN\n//!OFFSET 1\nvec4 hook() { return vec4(0.0); }")]
    [TestCase("//!HOOK MAIN\n//!WIDTH\nvec4 hook() { return vec4(0.0); }")]
    [TestCase("//!HOOK MAIN\n//!WIDTH HOOKED.\nvec4 hook() { return vec4(0.0); }")]
    public void Parse_RejectsMalformedInput(string source) =>
        Assert.Throws<FormatException>(() => MpvHookParser.Parse("malformed.hook", source));

    /// <summary>
    ///     <para>验证 <see cref="MpvHookShader.SourceHash" /> 等于源码 UTF-8 字节的 SHA-256 小写十六进制摘要。</para>
    ///     <para>Verifies <see cref="MpvHookShader.SourceHash" /> equals the lowercase hexadecimal SHA-256 digest of the UTF-8 source bytes.</para>
    /// </summary>
    [Test]
    public void Parse_ComputesSourceHashFromUtf8Bytes()
    {
        MpvHookShader shader = MpvHookParser.Parse("full.hook", FullHook);

        string expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FullHook)));

        Assert.Multiple(() =>
        {
            Assert.That(shader.SourceHash, Is.EqualTo(expected));
            Assert.That(shader.SourceHash, Has.Length.EqualTo(64));
        });
    }

    /// <summary>
    ///     <para>验证首个 <c>//!HOOK</c> 之前的普通 <c>//</c> 注释（如许可证头）被静默跳过，后续着色器仍能正常解析。</para>
    ///     <para>Verifies plain <c>//</c> comments before the first <c>//!HOOK</c> (such as a license header) are skipped silently and the shader still parses.</para>
    /// </summary>
    [Test]
    public void Parse_SkipsCommentPreambleBeforeFirstHook()
    {
        const string source =
            """
            // MIT License
            // Copyright (c) 2026 Banned
            // Permission is hereby granted, free of charge, to any person obtaining a copy

            //!HOOK MAIN
            vec4 hook() { return vec4(1.0); }
            """;

        MpvHookShader shader = MpvHookParser.Parse("licensed.hook", source);

        Assert.That(shader.Passes, Has.Count.EqualTo(1));
        Assert.That(shader.Passes[0].Stages, Is.EqualTo(new[] { MpvHookStage.Main }));
    }

    /// <summary>
    ///     <para>验证开头带 UTF-8 BOM 的源文本可正常解析，且 <see cref="MpvHookShader.SourceHash" /> 仍按含 BOM 的原始文本计算。</para>
    ///     <para>Verifies a source beginning with a UTF-8 BOM parses normally while <see cref="MpvHookShader.SourceHash" /> still covers the original text including the BOM.</para>
    /// </summary>
    [Test]
    public void Parse_StripsUtf8BomForParsingButHashesOriginalSource()
    {
        const string source = "\uFEFF//!HOOK MAIN\nvec4 hook() { return vec4(0.0); }";

        MpvHookShader shader = MpvHookParser.Parse("bom.hook", source);

        Assert.Multiple(() =>
        {
            Assert.That(shader.Passes, Has.Count.EqualTo(1));
            Assert.That(shader.Passes[0].Stages, Is.EqualTo(new[] { MpvHookStage.Main }));
            Assert.That(shader.SourceHash,
                        Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!BIND NATIVE</c> 按不区分大小写匹配在解析期被拒绝，且异常信息包含指令名与行号。</para>
    ///     <para>Verifies <c>//!BIND NATIVE</c> is rejected at parse time with case-insensitive matching and the directive and line number appear in the message.</para>
    /// </summary>
    /// <param name="bindName"><para>绑定的纹理名写法。</para><para>Spelling of the bound texture name.</para></param>
    [TestCase("NATIVE")]
    [TestCase("native")]
    public void Parse_RejectsBindNative(string bindName)
    {
        string source = "//!HOOK MAIN\n//!BIND " + bindName + "\nvec4 hook() { return vec4(0.0); }";

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => MpvHookParser.Parse("native.hook", source))!;

        Assert.Multiple(() =>
        {
            Assert.That(exception.Message, Does.Contain("NATIVE"));
            Assert.That(exception.Message, Does.Contain("第 2 行"));
        });
    }

    /// <summary>
    ///     <para>验证代码体之后的头部指令被拒绝，且异常信息指明指令必须位于 <c>//!HOOK</c> 与代码体之间。</para>
    ///     <para>Verifies a header directive after the body is rejected with a message stating it must precede the body.</para>
    /// </summary>
    [Test]
    public void Parse_RejectsHeaderDirectiveAfterBody()
    {
        const string source =
            """
            //!HOOK MAIN
            vec4 hook() { return vec4(0.0); }
            //!BIND HOOKED
            vec4 hook() { return vec4(1.0); }
            """;

        FormatException exception = Assert.Throws<FormatException>(() => MpvHookParser.Parse("late.hook", source))!;

        Assert.Multiple(() =>
        {
            Assert.That(exception.Message, Does.Contain("代码体之后"));
            Assert.That(exception.Message, Does.Contain("第 3 行"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!COMPONENTS 0</c> 被接受并记录为 <c>0</c>，表示跟随输入纹理。</para>
    ///     <para>Verifies <c>//!COMPONENTS 0</c> is accepted and recorded as <c>0</c>, meaning the input texture is followed.</para>
    /// </summary>
    [Test]
    public void Parse_AcceptsZeroComponents()
    {
        const string source =
            """
            //!HOOK MAIN
            //!COMPONENTS 0
            vec4 hook() { return vec4(0.0); }
            """;

        MpvHookPass pass = MpvHookParser.Parse("components.hook", source).Passes[0];

        Assert.That(pass.Components, Is.EqualTo(0));
    }

    /// <summary>
    ///     <para>验证尺寸与条件表达式引用运行时变量（<c>frame</c> 等）时以 <see cref="NotSupportedException" /> 报错并附带行号。</para>
    ///     <para>Verifies a size or condition expression referencing a runtime variable (<c>frame</c> and friends) fails with <see cref="NotSupportedException" /> and the line number.</para>
    /// </summary>
    [Test]
    public void Parse_RejectsRuntimeVariableInCondition()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WHEN frame 10 >
            vec4 hook() { return vec4(0.0); }
            """;

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => MpvHookParser.Parse("runtime.hook", source))!;

        Assert.Multiple(() =>
        {
            Assert.That(exception.Message, Does.Contain("运行时变量"));
            Assert.That(exception.Message, Does.Contain("第 2 行"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!WIDTH</c> 与 <c>//!HEIGHT</c> 表达式引用运行时变量（<c>frame</c> / <c>random</c> / <c>pos</c> / <c>time</c>）时同样以 <see cref="NotSupportedException" /> 报错并附带行号。</para>
    ///     <para>Verifies <c>//!WIDTH</c> and <c>//!HEIGHT</c> expressions referencing a runtime variable (<c>frame</c>, <c>random</c>, <c>pos</c>, <c>time</c>) also fail with <see cref="NotSupportedException" /> and the line number.</para>
    /// </summary>
    /// <param name="directive"><para>含运行时变量的尺寸指令行。</para><para>The size directive line containing a runtime variable.</para></param>
    [TestCase("//!WIDTH frame 2 *")]
    [TestCase("//!HEIGHT random 100 +")]
    [TestCase("//!WIDTH pos 2 *")]
    [TestCase("//!HEIGHT time 60 *")]
    public void Parse_RejectsRuntimeVariableInSizeExpression(string directive)
    {
        string source = "//!HOOK MAIN\n" + directive + "\nvec4 hook() { return vec4(0.0); }";

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => MpvHookParser.Parse("runtime-size.hook", source))!;

        Assert.Multiple(() =>
        {
            Assert.That(exception.Message, Does.Contain("运行时变量"));
            Assert.That(exception.Message, Does.Contain("第 2 行"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!</c> 指令参数的行尾 <c>//</c> 注释被剥离，<c>//!HOOK</c> 与 <c>//!BIND</c> 只保留有效内容。</para>
    ///     <para>Verifies trailing <c>//</c> comments on directive arguments are stripped so <c>//!HOOK</c> and <c>//!BIND</c> keep only their effective content.</para>
    /// </summary>
    [Test]
    public void Parse_StripsTrailingCommentsFromArguments()
    {
        const string source =
            """
            //!HOOK MAIN // 主图
            //!BIND HOOKED // 绑定
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        MpvHookPass pass = MpvHookParser.Parse("comments.hook", source).Passes[0];

        Assert.Multiple(() =>
        {
            Assert.That(pass.Stages, Is.EqualTo(new[] { MpvHookStage.Main }));
            Assert.That(pass.Bindings, Is.EqualTo(new[] { "HOOKED" }));
        });
    }

    /// <summary>
    ///     <para>验证只含 <c>//</c> 注释的代码体不构成有效 GLSL，Pass 仍因缺少代码体报错。</para>
    ///     <para>Verifies a body made only of <c>//</c> comments is not valid GLSL, so the pass still fails for a missing body.</para>
    /// </summary>
    [Test]
    public void Parse_RejectsCommentOnlyBody()
    {
        const string source =
            """
            //!HOOK MAIN
            // only comments here
            """;

        FormatException exception = Assert.Throws<FormatException>(() => MpvHookParser.Parse("comment-only.hook", source))!;

        Assert.That(exception.Message, Does.Contain("缺少 GLSL 代码体"));
    }

    /// <summary>
    ///     <para>验证加载期诊断：<c>CHROMA</c> 产生一条 Info，未知阶段产生一条 Warning，<c>LUMA</c> 与 <c>MAIN</c> 不产生诊断，
    ///         且诊断携带着色器名、Pass 索引与行号。</para>
    ///     <para>Verifies load-time diagnostics: <c>CHROMA</c> yields one Info, an unknown stage yields one Warning, <c>LUMA</c> and
    ///         <c>MAIN</c> yield none, and each diagnostic carries the shader name, pass index, and line number.</para>
    /// </summary>
    [Test]
    public void Parse_ReportsDiagnosticsForUnexecutedStages()
    {
        const string source =
            """
            //!HOOK LUMA
            vec4 hook() { return vec4(0.0); }
            //!HOOK MAIN
            vec4 hook() { return vec4(0.0); }
            //!HOOK CHROMA
            vec4 hook() { return vec4(0.0); }
            //!HOOK WHATEVER
            vec4 hook() { return vec4(0.0); }
            """;

        MpvHookShader shader = MpvHookParser.Parse("diagnostics.hook", source);

        Assert.That(shader.Passes, Has.Count.EqualTo(4));
        Assert.That(shader.Diagnostics, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(shader.Diagnostics[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Info));
            Assert.That(shader.Diagnostics[0].Message, Does.Contain("CHROMA"));
            Assert.That(shader.Diagnostics[0].ShaderName, Is.EqualTo("diagnostics.hook"));
            Assert.That(shader.Diagnostics[0].PassIndex, Is.EqualTo(2));
            Assert.That(shader.Diagnostics[0].LineNumber, Is.EqualTo(5));

            Assert.That(shader.Diagnostics[1].Severity, Is.EqualTo(HookDiagnosticSeverity.Warning));
            Assert.That(shader.Diagnostics[1].Message, Does.Contain("WHATEVER"));
            Assert.That(shader.Diagnostics[1].PassIndex, Is.EqualTo(3));
            Assert.That(shader.Diagnostics[1].LineNumber, Is.EqualTo(7));
        });
    }

    /// <summary>
    ///     <para>验证诊断保留源码中的原始阶段名并区分已知但不支持、未知两种情形，<c>StageNames</c> 与 <c>Stages</c> 一一对应。</para>
    ///     <para>Verifies diagnostics preserve the raw stage names from the source and distinguish known-but-unsupported stages from
    ///         unknown ones, with <c>StageNames</c> aligned one-to-one with <c>Stages</c>.</para>
    /// </summary>
    [Test]
    public void Parse_PreservesRawStageNamesInDiagnostics()
    {
        const string source =
            """
            //!HOOK luma
            vec4 hook() { return vec4(0.0); }
            //!HOOK Output
            vec4 hook() { return vec4(0.0); }
            //!HOOK rgb
            vec4 hook() { return vec4(0.0); }
            """;

        MpvHookShader shader = MpvHookParser.Parse("raw-stages.hook", source);

        Assert.Multiple(() =>
        {
            Assert.That(shader.Passes[0].Stages, Is.EqualTo(new[] { MpvHookStage.Luma }));
            Assert.That(shader.Passes[0].StageNames, Is.EqualTo(new[] { "luma" }));
            Assert.That(shader.Passes[1].StageNames, Is.EqualTo(new[] { "Output" }));
            Assert.That(shader.Passes[2].StageNames, Is.EqualTo(new[] { "rgb" }));

            // 大小写不敏感匹配阶段，但诊断仍显示源码写法；RGB 是已知名称体系外的阶段，按未知处理。
            Assert.That(shader.Diagnostics, Has.Count.EqualTo(2));
            Assert.That(shader.Diagnostics[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Info));
            Assert.That(shader.Diagnostics[0].Message, Does.Contain("Output"));
            Assert.That(shader.Diagnostics[1].Severity, Is.EqualTo(HookDiagnosticSeverity.Warning));
            Assert.That(shader.Diagnostics[1].Message, Does.Contain("rgb"));
        });
    }

    /// <summary>
    ///     <para>验证整份源码使用 CRLF 换行时解析结果与 LF 一致，代码体不残留回车符。</para>
    ///     <para>Verifies a source using CRLF line endings parses identically to LF and the body carries no stray carriage returns.</para>
    /// </summary>
    [Test]
    public void Parse_AcceptsCrlfLineEndings()
    {
        const string lfSource =
            "//!DESC 换行\n//!HOOK MAIN\n//!BIND HOOKED\nvec4 hook()\n{\n    return HOOKED_tex(HOOKED_pos);\n}\n";
        string crlfSource = lfSource.Replace("\n", "\r\n");

        MpvHookShader lf   = MpvHookParser.Parse("lf.hook", lfSource);
        MpvHookShader crlf = MpvHookParser.Parse("crlf.hook", crlfSource);

        Assert.That(crlf.Passes, Has.Count.EqualTo(lf.Passes.Count));
        Assert.Multiple(() =>
        {
            Assert.That(crlf.Passes[0].LineNumber, Is.EqualTo(lf.Passes[0].LineNumber));
            Assert.That(crlf.Passes[0].Description, Is.EqualTo(lf.Passes[0].Description));
            Assert.That(crlf.Passes[0].Bindings, Is.EqualTo(lf.Passes[0].Bindings));
            Assert.That(crlf.Passes[0].SourceBody, Is.EqualTo(lf.Passes[0].SourceBody));
            Assert.That(crlf.Passes[0].SourceBody, Does.Not.Contain("\r"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!OFFSET ALIGN</c> 与数值偏移互斥：后出现的指令覆盖先出现的语义，两者不会同时置位。</para>
    ///     <para>Verifies <c>//!OFFSET ALIGN</c> and a numeric offset are mutually exclusive: the later directive overrides the
    ///         earlier semantics and both never stay set together.</para>
    /// </summary>
    /// <param name="offsetLines"><para>两条 <c>//!OFFSET</c> 指令。</para><para>The two <c>//!OFFSET</c> directives.</para></param>
    /// <param name="expectAlign"><para>期望最终是否为对齐模式。</para><para>Whether alignment mode is expected to win.</para></param>
    [TestCase("//!OFFSET 1 2\n//!OFFSET ALIGN", true)]
    [TestCase("//!OFFSET ALIGN\n//!OFFSET 3 4", false)]
    public void Parse_OffsetDirectivesOverrideEachOther(string offsetLines, bool expectAlign)
    {
        string source = "//!HOOK MAIN\n" + offsetLines + "\nvec4 hook() { return vec4(0.0); }";

        MpvHookPass pass = MpvHookParser.Parse("offset.hook", source).Passes[0];

        Assert.Multiple(() =>
        {
            Assert.That(pass.OffsetAlign, Is.EqualTo(expectAlign));
            Assert.That(pass.HasOffset, Is.EqualTo(!expectAlign));
            Assert.That(pass.OffsetX, Is.EqualTo(expectAlign ? 0.0f : 3.0f));
            Assert.That(pass.OffsetY, Is.EqualTo(expectAlign ? 0.0f : 4.0f));
        });
    }

    /// <summary>
    ///     <para>验证空行也计入物理行号，首个 <c>//!HOOK</c> 位于第 4 行时 Pass 记录的行号同样为 4。</para>
    ///     <para>Verifies blank lines count toward physical line numbers, so a <c>//!HOOK</c> on line 4 yields a pass line number of 4.</para>
    /// </summary>
    [Test]
    public void Parse_CountsBlankLinesForLineNumbers()
    {
        const string source = "\n// 注释\n\n//!HOOK MAIN\n\nvec4 hook() { return vec4(0.0); }\n";

        MpvHookShader shader = MpvHookParser.Parse("blank-lines.hook", source);

        Assert.That(shader.Passes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(shader.Passes[0].LineNumber, Is.EqualTo(4));
            // HOOK 与首行代码之间的空行不产生前导换行。
            Assert.That(shader.Passes[0].SourceBody, Does.Not.StartWith("\n"));
        });
    }

    /// <summary>
    ///     <para>验证代码体内部空行保留为 <see cref="MpvHookPass.SourceBody" /> 中的空行，且 <c>//!HOOK</c> 之后的空行不会产生前导换行。</para>
    ///     <para>Verifies interior blank lines survive into <see cref="MpvHookPass.SourceBody" /> while blank lines after <c>//!HOOK</c> never create a leading newline.</para>
    /// </summary>
    [Test]
    public void Parse_PreservesInteriorBlankLinesInBody()
    {
        const string source = "//!HOOK MAIN\nvec4 a();\n\nvec4 b();\n";

        MpvHookPass pass = MpvHookParser.Parse("interior-blank.hook", source).Passes[0];

        Assert.Multiple(() =>
        {
            Assert.That(pass.SourceBody, Does.Contain("a();\n\nvec4 b();"));
            Assert.That(pass.SourceBody, Does.Not.StartWith("\n"));
        });
    }

    /// <summary>
    ///     <para>验证“文件共 N 行”按真实物理行数统计：行终止符不计入额外行，末尾换行不产生空行。</para>
    ///     <para>Verifies the "file has N lines" message reports the true physical line count: terminators add no extra lines and a trailing newline creates no empty line.</para>
    /// </summary>
    /// <param name="source"><para>不含 <c>//!HOOK</c> 的源码。</para><para>Source without any <c>//!HOOK</c>.</para></param>
    /// <param name="expectedLines"><para>期望的物理行数。</para><para>Expected physical line count.</para></param>
    [TestCase("\n\n// 注释\n", 3)]
    [TestCase("// 注释\n", 1)]
    [TestCase("// 注释\n\n", 2)]
    public void Parse_ReportsPhysicalLineCount(string source, int expectedLines)
    {
        FormatException exception = Assert.Throws<FormatException>(() => MpvHookParser.Parse("lines.hook", source))!;

        Assert.That(exception.Message, Does.Contain($"文件共 {expectedLines} 行"));
    }

    /// <summary>
    ///     <para>验证诊断中的行号同样计入前置空行：两条空行之后的 <c>CHROMA</c> Pass 报告第 3 行。</para>
    ///     <para>Verifies diagnostic line numbers also count preceding blank lines: a <c>CHROMA</c> pass after two blank lines reports line 3.</para>
    /// </summary>
    [Test]
    public void Parse_DiagnosticLineNumberCountsLeadingBlankLines()
    {
        const string source = "\n\n//!HOOK CHROMA\nvec4 hook() { return vec4(0.0); }\n";

        MpvHookShader shader = MpvHookParser.Parse("diagnostic-lines.hook", source);

        Assert.That(shader.Diagnostics, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(shader.Diagnostics[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Info));
            Assert.That(shader.Diagnostics[0].LineNumber, Is.EqualTo(3));
        });
    }
}