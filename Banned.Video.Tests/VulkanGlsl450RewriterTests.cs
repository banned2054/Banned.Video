using Banned.Video.Core.Models;
using Banned.Video.Vulkan.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="VulkanGlsl450Rewriter" />：固定头部与 UBO 结构、按声明顺序去重的采样器绑定、
///         每个绑定的 mpv 语义宏与双 <c>texOff</c> 重载、<c>#version</c> 剥离、<c>main</c> 入口包装，
///         以及非法绑定名与槽位溢出的显式报错。</para>
///     <para>Verifies <see cref="VulkanGlsl450Rewriter" />: the fixed header and UBO layout, samplers bound in deduplicated
///         declaration order, the mpv-semantic macros and both <c>texOff</c> overloads per binding, <c>#version</c> stripping,
///         the <c>main</c> entry wrapper, and explicit failures for invalid binding names and slot overflow.</para>
/// </summary>
[TestFixture]
public sealed class VulkanGlsl450RewriterTests
{
    private const string TrinityBody =
        """
        vec4 hook()
        {
            return HOOKED_texOff(0);
        }
        """;

    private static MpvHookPass CreatePass(params string[] bindings) => new()
    {
        Stages = new[] { MpvHookStage.Main },
        Bindings = bindings,
        SourceBody = TrinityBody,
    };

    /// <summary>
    ///     <para>验证单绑定 Pass 的输出包含固定头部、UBO 与 <c>vec2</c>/<c>float</c> 两个 <c>texOff</c> 重载。</para>
    ///     <para>Verifies a single-binding pass emits the fixed header, the UBO, and both the <c>vec2</c> and <c>float</c> <c>texOff</c> overloads.</para>
    /// </summary>
    [Test]
    public void Rewrite_SingleBinding_EmitsHeaderUboAndTexOffOverloads()
    {
        string glsl = VulkanGlsl450Rewriter.Rewrite(CreatePass("HOOKED"));

        Assert.Multiple(() =>
        {
            Assert.That(glsl, Does.StartWith("#version 450\n"));
            Assert.That(glsl, Does.Contain("layout(location = 0) in vec2 vUv;"));
            Assert.That(glsl, Does.Contain("layout(location = 0) out vec4 oFragColor;"));
            Assert.That(glsl, Does.Contain("layout(std140, set = 0, binding = 0) uniform HookUniforms"));
            Assert.That(glsl, Does.Contain("vec4 uTexInfo[16];"));
            Assert.That(glsl, Does.Contain("layout(set = 0, binding = 1) uniform sampler2D uTex_1;"));
            Assert.That(glsl, Does.Contain("vec4 HOOKED_texOff(vec2 off)"));
            Assert.That(glsl, Does.Contain("vec4 HOOKED_texOff(float off)"));
            Assert.That(glsl, Does.Contain("vec4 HOOKED_tex(vec2 pos)"));
            Assert.That(glsl, Does.Contain("#define HOOKED_size"));
            Assert.That(glsl, Does.Contain("uHook.uTexInfo[0]"));
            Assert.That(glsl, Does.Contain("#define OUTPUT_size (uHook.uOutputInfo.xy)"));
            Assert.That(glsl, Does.Contain("#define frame       int(uHook.uFrameInfo.x)"));
            Assert.That(glsl, Does.Contain("#define random      (uHook.uFrameInfo.y)"));
        });
    }

    /// <summary>
    ///     <para>验证多绑定按 <see cref="MpvHookPass.Bindings" /> 顺序分配 <c>binding = 1..N</c>，且 <c>uTexInfo</c> 下标等于 binding 序号减一。</para>
    ///     <para>Verifies multiple bindings receive <c>binding = 1..N</c> in <see cref="MpvHookPass.Bindings" /> order and the <c>uTexInfo</c> index equals the binding index minus one.</para>
    /// </summary>
    [Test]
    public void Rewrite_MultipleBindings_AssignsSequentialBindings()
    {
        string glsl = VulkanGlsl450Rewriter.Rewrite(CreatePass("LUMA", "FEATURE1", "MODEL1"));

        Assert.Multiple(() =>
        {
            Assert.That(glsl, Does.Contain("layout(set = 0, binding = 1) uniform sampler2D uTex_1;"));
            Assert.That(glsl, Does.Contain("layout(set = 0, binding = 2) uniform sampler2D uTex_2;"));
            Assert.That(glsl, Does.Contain("layout(set = 0, binding = 3) uniform sampler2D uTex_3;"));
            Assert.That(glsl, Does.Contain("vec4 LUMA_texOff(vec2 off) { return texture(uTex_1, LUMA_pos + off * LUMA_pt); }"));
            Assert.That(glsl, Does.Contain("vec4 FEATURE1_texOff(vec2 off) { return texture(uTex_2, FEATURE1_pos + off * FEATURE1_pt); }"));
            Assert.That(glsl, Does.Contain("vec4 MODEL1_texOff(float off) { return texture(uTex_3, MODEL1_pos + vec2(off) * MODEL1_pt); }"));
            Assert.That(glsl, Does.Contain("#define FEATURE1_size (uHook.uTexInfo[1].xy)"));
            Assert.That(glsl, Does.Contain("#define MODEL1_pt"));
            Assert.That(glsl, Does.Contain("(uHook.uTexInfo[2].zw)"));
            Assert.That(glsl.IndexOf("uTex_1", StringComparison.Ordinal),
                        Is.LessThan(glsl.IndexOf("uTex_2", StringComparison.Ordinal)));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!OFFSET ALIGN</c> 的对齐偏移只作用于当前阶段主槽（<c>HOOKED</c> 与阶段主名），旁路命名纹理的 <c>_pos</c> 不受影响。</para>
    ///     <para>Verifies the <c>//!OFFSET ALIGN</c> offset only affects the current stage main slot (<c>HOOKED</c> and the stage main name), leaving side named textures' <c>_pos</c> untouched.</para>
    /// </summary>
    [Test]
    public void Rewrite_AlignmentOffset_AppliesOnlyToCurrentStageSlot()
    {
        // 显式绑定 MAIN 别名以同时覆盖"阶段主名"与"旁路命名纹理"两种角色。
        MpvHookPass pass = new()
        {
            Stages = new[] { MpvHookStage.Main },
            Bindings = new[] { "HOOKED", "MAIN", "TMP" },
            SourceBody = TrinityBody,
        };

        string glsl = VulkanGlsl450Rewriter.Rewrite(pass, MpvHookStage.Main);

        Assert.Multiple(() =>
        {
            // 当前阶段主槽的两处别名都带对齐偏移。
            Assert.That(MacroBody(glsl, "HOOKED_pos"), Is.EqualTo("(vUv + (uHook.uFrameInfo.zw * HOOKED_pt))"));
            Assert.That(MacroBody(glsl, "MAIN_pos"), Is.EqualTo("(vUv + (uHook.uFrameInfo.zw * MAIN_pt))"));

            // 旁路命名纹理保持原样，否则 ALIGN Pass 会把它二次平移。
            Assert.That(MacroBody(glsl, "TMP_pos"), Is.EqualTo("vUv"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>LUMA</c> 阶段把 <c>LUMA</c> 视为当前槽、把 <c>MAIN</c> 视为旁路纹理。</para>
    ///     <para>Verifies the <c>LUMA</c> stage treats <c>LUMA</c> as the current slot and <c>MAIN</c> as a side texture.</para>
    /// </summary>
    [Test]
    public void Rewrite_AlignmentOffset_UsesStageSpecificMainName()
    {
        MpvHookPass pass = new()
        {
            Stages = new[] { MpvHookStage.Luma },
            Bindings = new[] { "HOOKED", "LUMA", "MAIN" },
            SourceBody = TrinityBody,
        };

        string glsl = VulkanGlsl450Rewriter.Rewrite(pass, MpvHookStage.Luma);

        Assert.Multiple(() =>
        {
            Assert.That(MacroBody(glsl, "HOOKED_pos"), Is.EqualTo("(vUv + (uHook.uFrameInfo.zw * HOOKED_pt))"));
            Assert.That(MacroBody(glsl, "LUMA_pos"), Is.EqualTo("(vUv + (uHook.uFrameInfo.zw * LUMA_pt))"));
            Assert.That(MacroBody(glsl, "MAIN_pos"), Is.EqualTo("vUv"));
        });
    }

    // 取出指定 _pos 宏的替换体，避开 AppendDefine 的列宽对齐空格；宏不存在时返回空串以便断言给出清晰差异。
    private static string MacroBody(string glsl, string macroName)
    {
        foreach (string line in glsl.Split('\n'))
        {
            string prefix = "#define " + macroName;
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (line.Length > prefix.Length && line[prefix.Length] is not ' ') continue;

            return line[prefix.Length..].Trim();
        }

        return $"<宏 {macroName} 未生成>";
    }

    /// <summary>
    ///     <para>验证与改写器注入的全局宏同名的绑定名（如 <c>OUTPUT</c>）被显式拒绝，而不是产生难以定位的宏重定义错误。</para>
    ///     <para>Verifies a binding name colliding with an injected global macro (such as <c>OUTPUT</c>) is rejected explicitly instead of producing a hard-to-locate macro redefinition error.</para>
    /// </summary>
    [TestCase("OUTPUT")]
    [TestCase("frame")]
    [TestCase("random")]
    public void Rewrite_ReservedBindingName_Throws(string reservedName)
    {
        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() => VulkanGlsl450Rewriter.Rewrite(CreatePass(reservedName)))!;

        Assert.Multiple(() =>
        {
            Assert.That(exception.Message, Does.Contain($"\"{reservedName}\""));
            Assert.That(exception.Message, Does.Contain("保留标识符"));
        });
    }

    /// <summary>
    ///     <para>验证重复绑定名按 Ordinal 去重，只保留首次声明位置并只生成一组宏与采样器。</para>
    ///     <para>Verifies duplicate binding names are deduplicated ordinally, keeping only the first declaration and emitting one macro set and sampler.</para>
    /// </summary>
    [Test]
    public void Rewrite_DuplicateBindingNames_AreDeduplicated()
    {
        string glsl = VulkanGlsl450Rewriter.Rewrite(CreatePass("HOOKED", "HOOKED", "TMP", "HOOKED"));

        Assert.Multiple(() =>
        {
            Assert.That(glsl, Does.Contain("layout(set = 0, binding = 1) uniform sampler2D uTex_1;"));
            Assert.That(glsl, Does.Contain("layout(set = 0, binding = 2) uniform sampler2D uTex_2;"));
            Assert.That(glsl, Does.Not.Contain("binding = 3"));
            Assert.That(glsl, Does.Contain("vec4 TMP_texOff(float off) { return texture(uTex_2,"));
            Assert.That(CountOccurrences(glsl, "#define HOOKED_size"), Is.EqualTo(1));
            Assert.That(CountOccurrences(glsl, "vec4 HOOKED_tex(vec2 pos)"), Is.EqualTo(1));
        });
    }

    /// <summary>
    ///     <para>验证代码体中整行的 <c>#version</c> 声明被剥离，输出只保留改写器自身的 <c>#version 450</c>。</para>
    ///     <para>Verifies a whole-line <c>#version</c> declaration in the body is stripped so only the rewriter's own <c>#version 450</c> remains.</para>
    /// </summary>
    [Test]
    public void Rewrite_StripsVersionDirectiveFromBody()
    {
        MpvHookPass pass = new()
        {
            Stages = new[] { MpvHookStage.Main },
            Bindings = new[] { "HOOKED" },
            SourceBody = "#version 450\n" + TrinityBody,
        };

        string glsl = VulkanGlsl450Rewriter.Rewrite(pass);

        Assert.Multiple(() =>
        {
            Assert.That(CountOccurrences(glsl, "#version"), Is.EqualTo(1));
            Assert.That(glsl, Does.StartWith("#version 450\n"));
            Assert.That(glsl, Does.Contain("vec4 hook()"));
        });
    }

    /// <summary>
    ///     <para>验证输出尾部包含调用 <c>hook()</c> 的 <c>void main()</c> 入口，且位于代码体之后。</para>
    ///     <para>Verifies the output ends with a <c>void main()</c> entry calling <c>hook()</c>, placed after the body.</para>
    /// </summary>
    [Test]
    public void Rewrite_AppendsMainEntryCallingHook()
    {
        string glsl = VulkanGlsl450Rewriter.Rewrite(CreatePass("HOOKED"));

        Assert.Multiple(() =>
        {
            Assert.That(glsl, Does.Contain("void main()"));
            Assert.That(glsl, Does.Contain("oFragColor = hook();"));
            Assert.That(glsl.IndexOf("oFragColor = hook();", StringComparison.Ordinal),
                        Is.GreaterThan(glsl.IndexOf("vec4 hook()", StringComparison.Ordinal)));
        });
    }

    /// <summary>
    ///     <para>验证无绑定 Pass 只声明 UBO 与全局宏，不声明任何采样器，仍产出完整入口包装。</para>
    ///     <para>Verifies a pass without bindings declares only the UBO and global macros, emits no sampler, and still produces the full entry wrapper.</para>
    /// </summary>
    [Test]
    public void Rewrite_NoBindings_EmitsUboWithoutSamplers()
    {
        MpvHookPass pass = new()
        {
            Stages = new[] { MpvHookStage.Main },
            Bindings = Array.Empty<string>(),
            SourceBody = "vec4 hook() { return vec4(0.0); }",
        };

        string glsl = VulkanGlsl450Rewriter.Rewrite(pass);

        Assert.Multiple(() =>
        {
            Assert.That(glsl, Does.Contain("} uHook;"));
            Assert.That(glsl, Does.Not.Contain("sampler2D"));
            Assert.That(glsl, Does.Not.Contain("uTexInfo[0].xy"));
            Assert.That(glsl, Does.Contain("oFragColor = hook();"));
        });
    }

    /// <summary>
    ///     <para>验证非法绑定名抛出 <see cref="InvalidOperationException" />，且消息包含该名称。</para>
    ///     <para>Verifies an invalid binding name throws <see cref="InvalidOperationException" /> whose message contains the name.</para>
    /// </summary>
    /// <param name="invalidName"><para>非法的绑定名。</para><para>The invalid binding name.</para></param>
    [TestCase("1BAD")]
    [TestCase("BAD-NAME")]
    [TestCase("BAD NAME")]
    [TestCase("")]
    public void Rewrite_RejectsInvalidBindingName(string invalidName)
    {
        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() => VulkanGlsl450Rewriter.Rewrite(CreatePass("HOOKED", invalidName)))!;

        Assert.That(exception.Message, Does.Contain($"\"{invalidName}\""));
    }

    /// <summary>
    ///     <para>验证去重后绑定数超过 15 个槽位时抛出 <see cref="InvalidOperationException" />。</para>
    ///     <para>Verifies more than 15 deduplicated bindings throws <see cref="InvalidOperationException" />.</para>
    /// </summary>
    [Test]
    public void Rewrite_MoreThanFifteenBindings_Throws()
    {
        string[] bindings = Enumerable.Range(0, 16).Select(index => $"T{index}").ToArray();

        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() => VulkanGlsl450Rewriter.Rewrite(CreatePass(bindings)))!;

        Assert.That(exception.Message, Does.Contain("15"));
    }

    /// <summary>
    ///     <para>验证恰好 15 个绑定位于可接受边界并成功改写，与建图期描述符集上限一致。</para>
    ///     <para>Verifies exactly 15 bindings sit on the accepted boundary and rewrite successfully, matching the graph-build descriptor set limit.</para>
    /// </summary>
    [Test]
    public void Rewrite_FifteenBindings_Succeeds()
    {
        string[] bindings = Enumerable.Range(0, 15).Select(index => $"T{index}").ToArray();

        string glsl = VulkanGlsl450Rewriter.Rewrite(CreatePass(bindings));

        Assert.Multiple(() =>
        {
            Assert.That(CountOccurrences(glsl, "uniform sampler2D"), Is.EqualTo(15));
            Assert.That(glsl, Does.Contain("layout(set = 0, binding = 15)"));
            Assert.That(glsl, Does.Not.Contain("layout(set = 0, binding = 16)"));
        });
    }

    /// <summary>
    ///     <para>统计子串在文本中出现的次数。</para>
    ///     <para>Counts the non-overlapping occurrences of a substring in the text.</para>
    /// </summary>
    /// <param name="text"><para>待搜索文本。</para><para>Text to search.</para></param>
    /// <param name="value"><para>要统计的子串。</para><para>Substring to count.</para></param>
    /// <returns><para>出现次数。</para><para>The number of occurrences.</para></returns>
    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int start = 0;

        while ((start = text.IndexOf(value, start, StringComparison.Ordinal)) >= 0)
        {
            count++;
            start += value.Length;
        }

        return count;
    }
}