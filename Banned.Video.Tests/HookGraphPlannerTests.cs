using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using System.Numerics;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="HookGraphPlanner" /> 的建图语义：<c>//!WHEN</c> 裁剪、<c>//!WIDTH</c> / <c>//!HEIGHT</c> 求值与非法尺寸剔除、
///         <c>//!BIND</c> 缺失级联跳过、<c>//!SAVE</c> 槽位与尺寸传递、<c>//!OFFSET</c> 累积与 <c>ALIGN</c> 归零、外部纹理槽注入，
///         以及阶段最终输出尺寸。</para>
///     <para>Verifies <see cref="HookGraphPlanner" /> semantics: <c>//!WHEN</c> pruning, <c>//!WIDTH</c> / <c>//!HEIGHT</c> evaluation and
///         illegal-size rejection, cascade skipping on missing <c>//!BIND</c>, <c>//!SAVE</c> slot and size propagation, <c>//!OFFSET</c>
///         accumulation with <c>ALIGN</c> reset, external texture slot injection, and the stage's final output size.</para>
/// </summary>
[TestFixture]
public sealed class HookGraphPlannerTests
{
    private const int MaxDimension = 16384;

    private static HookGraphPlan Plan(
        string source, MpvHookStage stage = MpvHookStage.Main,
        int outputWidth = 1920, int outputHeight = 1080,
        int nativeWidth = 640, int nativeHeight = 360,
        int stageInputWidth = 640, int stageInputHeight = 360,
        IReadOnlyList<HookExternalSlot>? externalSlots = null,
        Vector2 initialAccumulatedOffset = default) =>
        HookGraphPlanner.Plan(
            MpvHookParser.Parse("test.hook", source), stage,
            outputWidth, outputHeight, nativeWidth, nativeHeight,
            stageInputWidth, stageInputHeight,
            stageInputWidth, stageInputHeight, MaxDimension,
            externalSlots, initialAccumulatedOffset);

    /// <summary>
    ///     <para>验证 <c>//!WHEN</c> 为假的 Pass 被剔除且不改变纹理环境与累积偏移，为真的 Pass 保留。</para>
    ///     <para>Verifies a pass whose <c>//!WHEN</c> is false is pruned without touching the texture environment or accumulated offset, while a true pass is kept.</para>
    /// </summary>
    [Test]
    public void Plan_PrunesPassByWhenCondition()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WIDTH HOOKED.w 2 *
            //!WHEN HOOKED.w 1000 >
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan narrow = Plan(source);
        Assert.Multiple(() =>
        {
            Assert.That(narrow.Passes, Is.Empty, "640 > 1000 is false");
            Assert.That(narrow.HasWork, Is.False);
            Assert.That(narrow.OutputWidth, Is.EqualTo(640), "pruned pass must not change the main slot");
        });

        HookGraphPlan wide = Plan(source, stageInputWidth: 1280, stageInputHeight: 720);
        Assert.Multiple(() =>
        {
            Assert.That(wide.Passes, Has.Count.EqualTo(1));
            Assert.That(wide.OutputWidth, Is.EqualTo(2560));
            // 未声明 //!HEIGHT 时沿用当前槽高度，不跟随 WIDTH 的倍率。
            Assert.That(wide.OutputHeight, Is.EqualTo(720));
        });
    }

    /// <summary>
    ///     <para>验证未声明 <c>//!WIDTH</c> / <c>//!HEIGHT</c> 时沿用当前槽尺寸，且输出尺寸随覆盖主槽传递到后续 Pass。</para>
    ///     <para>Verifies an undeclared <c>//!WIDTH</c> / <c>//!HEIGHT</c> reuses the current slot size and that output size propagates to later passes through main-slot overwrites.</para>
    /// </summary>
    [Test]
    public void Plan_PropagatesSizeThroughMainSlotOverwrites()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WIDTH HOOKED.w 2 *
            //!HEIGHT HOOKED.h 2 *
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            //!WIDTH HOOKED.w 2 *
            //!HEIGHT HOOKED.h 2 *
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        Assert.That(plan.Passes, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].OutputWidth, Is.EqualTo(1280));
            Assert.That(plan.Passes[1].OutputWidth, Is.EqualTo(1280), "inherits the previous overwrite");
            Assert.That(plan.Passes[2].OutputWidth, Is.EqualTo(2560));
            Assert.That(plan.OutputWidth, Is.EqualTo(2560));
            Assert.That(plan.OutputHeight, Is.EqualTo(1440));
        });
    }

    /// <summary>
    ///     <para>验证写入旁路名称不改变主槽尺寸，且该名称可在后续 Pass 的 <c>//!BIND</c> 与尺寸表达式中使用。</para>
    ///     <para>Verifies a side-name save leaves the main-slot size untouched and that the name is usable by later passes in <c>//!BIND</c> and size expressions.</para>
    /// </summary>
    [Test]
    public void Plan_SideSaveDoesNotTouchMainSlotButIsBindable()
    {
        const string source =
            """
            //!HOOK MAIN
            //!SAVE TMP
            //!WIDTH HOOKED.w 4 /
            //!HEIGHT HOOKED.h 4 /
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            //!BIND HOOKED TMP
            vec4 hook() { return HOOKED_tex(HOOKED_pos) + TMP_tex(TMP_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        Assert.That(plan.Passes, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].OverwritesCurrentStage, Is.False);
            Assert.That(plan.Passes[0].OutputWidth, Is.EqualTo(160));
            Assert.That(plan.Passes[1].Bindings, Is.EqualTo(new[] { "HOOKED", "TMP" }));
            Assert.That(plan.OutputWidth, Is.EqualTo(640), "side save must not resize the main slot");
        });

        // uTexInfo 的 xy 为尺寸、zw 为倒数，TMP 是 160x90。
        Vector4 tmpInfo = plan.Passes[1].BindingTextureInfo[1];
        Assert.Multiple(() =>
        {
            Assert.That(tmpInfo.X, Is.EqualTo(160f));
            Assert.That(tmpInfo.Y, Is.EqualTo(90f));
            Assert.That(tmpInfo.Z, Is.EqualTo(1f / 160f).Within(1e-7));
            Assert.That(tmpInfo.W, Is.EqualTo(1f / 90f).Within(1e-7));
        });
    }

    /// <summary>
    ///     <para>验证尺寸表达式求值为 0、非有限值或超出设备上限时剔除该 Pass 并产出 Error 诊断，不把非法尺寸带入后续建图。</para>
    ///     <para>Verifies a size evaluating to zero, a non-finite value, or a value beyond the device limit drops the pass with an Error diagnostic instead of propagating an illegal extent.</para>
    /// </summary>
    /// <param name="widthExpression"><para>非法的 <c>//!WIDTH</c> 表达式。</para><para>The illegal <c>//!WIDTH</c> expression.</para></param>
    [TestCase("MISSING.w")]
    [TestCase("0 HOOKED.w *")]
    [TestCase("1 0 / HOOKED.w *")]
    [TestCase("HOOKED.w 99999 *")]
    public void Plan_RejectsIllegalEvaluatedSize(string widthExpression)
    {
        string source = "//!HOOK MAIN\n//!WIDTH " + widthExpression + "\nvec4 hook() { return HOOKED_tex(HOOKED_pos); }";

        HookGraphPlan plan = Plan(source);

        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes, Is.Empty);
            Assert.That(plan.Diagnostics, Has.Count.EqualTo(1));
            Assert.That(plan.Diagnostics[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Error));
            Assert.That(plan.Diagnostics[0].Message, Does.Contain("WIDTH"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!BIND</c> 引用不存在的纹理时跳过该 Pass 并记录 Warning，后续 Pass 因此缺失依赖时同样级联跳过。</para>
    ///     <para>Verifies a pass binding an unavailable texture is skipped with a Warning, and later passes depending on it are skipped in cascade.</para>
    /// </summary>
    [Test]
    public void Plan_CascadeSkipsOnMissingBinding()
    {
        const string source =
            """
            //!HOOK MAIN
            //!BIND MISSING
            vec4 hook() { return MISSING_tex(MISSING_pos); }
            //!HOOK MAIN
            //!BIND MISSING
            //!SAVE STEP1
            vec4 hook() { return MISSING_tex(MISSING_pos); }
            //!HOOK MAIN
            //!BIND STEP1
            vec4 hook() { return STEP1_tex(STEP1_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        // 前两个 Pass 都因缺失 MISSING 被跳过，STEP1 从未产生，第三个 Pass 必须级联跳过。
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes, Is.Empty);
            Assert.That(plan.Diagnostics, Has.Count.EqualTo(3));
            Assert.That(plan.Diagnostics[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Warning));
            Assert.That(plan.Diagnostics[0].Message, Does.Contain("MISSING"));
            Assert.That(plan.Diagnostics[1].Message, Does.Contain("MISSING"));
            Assert.That(plan.Diagnostics[2].Message, Does.Contain("STEP1"), "cascade skip of the dependent pass");
        });
    }

    /// <summary>
    ///     <para>验证数值 <c>//!OFFSET</c> 只在覆盖主槽时按缩放比例累积，写入旁路纹理时忽略。</para>
    ///     <para>Verifies a numeric <c>//!OFFSET</c> accumulates with the resize ratio only on main-slot overwrites and is ignored for side saves.</para>
    /// </summary>
    [Test]
    public void Plan_AccumulatesNumericOffsetOnlyOnMainSlot()
    {
        const string source =
            """
            //!HOOK MAIN
            //!OFFSET 2 3
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            //!SAVE TMP
            //!OFFSET 100 100
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            //!WIDTH HOOKED.w 2 *
            //!HEIGHT HOOKED.h 2 *
            //!OFFSET 1 1
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        Assert.That(plan.Passes, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            // 第二次是旁路保存，不累积；第三次把已有 (2,3) 按 2× 缩放后加 (1,1)。
            Assert.That(plan.AccumulatedOffset.X, Is.EqualTo(5f).Within(1e-5));
            Assert.That(plan.AccumulatedOffset.Y, Is.EqualTo(7f).Within(1e-5));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!OFFSET ALIGN</c> 把继承的累积偏移作为负采样修正暴露给该 Pass，并把累积偏移归零。</para>
    ///     <para>Verifies <c>//!OFFSET ALIGN</c> exposes the inherited accumulated offset as a negated sampling correction for that pass and resets the accumulation to zero.</para>
    /// </summary>
    [Test]
    public void Plan_AlignOffsetConsumesAccumulationAndResets()
    {
        const string source =
            """
            //!HOOK MAIN
            //!OFFSET 4 6
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            //!OFFSET ALIGN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            //!OFFSET 1 2
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        Assert.That(plan.Passes, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].AlignOffset, Is.EqualTo(Vector2.Zero));
            Assert.That(plan.Passes[1].AlignOffset.X, Is.EqualTo(-4f).Within(1e-5));
            Assert.That(plan.Passes[1].AlignOffset.Y, Is.EqualTo(-6f).Within(1e-5));

            // ALIGN 已把累积归零，最后一次数值偏移从零重新累积。
            Assert.That(plan.AccumulatedOffset.X, Is.EqualTo(1f).Within(1e-5));
            Assert.That(plan.AccumulatedOffset.Y, Is.EqualTo(2f).Within(1e-5));
        });
    }

    /// <summary>
    ///     <para>验证只规划所选阶段：同一份脚本的 <c>LUMA</c> 与 <c>MAIN</c> Pass 不会互相串入。</para>
    ///     <para>Verifies only the requested stage is planned: <c>LUMA</c> and <c>MAIN</c> passes in one shader never leak into each other.</para>
    /// </summary>
    [Test]
    public void Plan_SelectsOnlyRequestedStage()
    {
        const string source =
            """
            //!HOOK LUMA
            vec4 hook() { return vec4(HOOKED_tex(HOOKED_pos).r); }
            //!HOOK MAIN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK CHROMA
            vec4 hook() { return vec4(0.0); }
            """;

        MpvHookShader shader = MpvHookParser.Parse("both.hook", source);

        HookGraphPlan luma = HookGraphPlanner.Plan(
            shader, MpvHookStage.Luma, 1920, 1080, 640, 360, 640, 360, 640, 360, MaxDimension);
        HookGraphPlan main = HookGraphPlanner.Plan(
            shader, MpvHookStage.Main, 1920, 1080, 640, 360, 640, 360, 640, 360, MaxDimension);

        Assert.Multiple(() =>
        {
            Assert.That(luma.Passes, Has.Count.EqualTo(1));
            Assert.That(luma.Passes[0].PassIndex, Is.Zero);
            Assert.That(main.Passes, Has.Count.EqualTo(1));
            Assert.That(main.Passes[0].PassIndex, Is.EqualTo(1));
        });
    }

    /// <summary>
    ///     <para>验证 <c>OUTPUT</c> 与 <c>NATIVE</c> 变量在建图期按参数解析，而不是退回 0。</para>
    ///     <para>Verifies <c>OUTPUT</c> and <c>NATIVE</c> variables resolve from the arguments at graph-build time instead of falling back to zero.</para>
    /// </summary>
    [Test]
    public void Plan_ResolvesOutputAndNativeVariables()
    {
        // 宽：1920 / 640 * 2 = 6；高：1080 / 360 * 2 = 6。两个变量都必须真正参与运算，退回 0 会得到 0 并被剔除。
        const string source =
            """
            //!HOOK MAIN
            //!WIDTH OUTPUT.w NATIVE.w / 2 *
            //!HEIGHT OUTPUT.h NATIVE.h / 2 *
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source, outputWidth: 1920, outputHeight: 1080, nativeWidth: 640, nativeHeight: 360);

        Assert.That(plan.Passes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].OutputWidth, Is.EqualTo(6));
            Assert.That(plan.Passes[0].OutputHeight, Is.EqualTo(6));
        });
    }

    /// <summary>
    ///     <para>验证真实脚本形态的 <c>//!WHEN OUTPUT.w MAIN.w / 1.2 &gt;</c> 在建图期按呈现目标与阶段尺寸的比较结果决定是否执行。</para>
    ///     <para>Verifies the real-script form <c>//!WHEN OUTPUT.w MAIN.w / 1.2 &gt;</c> decides execution at graph-build time from the ratio of the presentation target to the stage size.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         这是 Anime4K / FSRCNNX 的实际条件形式：<c>OUTPUT</c> 必须是最终呈现尺寸，若把它当成源视频尺寸，
    ///         比值恒为 1 且所有 Pass 都会静默跳过，表现为"零报错零出图"。
    ///     </para>
    ///     <para>
    ///         This is the actual condition form used by Anime4K and FSRCNNX: <c>OUTPUT</c> must be the final presentation size.
    ///         Treating it as the source video size makes the ratio exactly 1, so every pass is silently skipped and the symptom
    ///         is "no errors, no output".
    ///     </para>
    /// </remarks>
    [Test]
    public void Plan_RealScriptWhenCondition_DependsOnOutputSize()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WHEN OUTPUT.w MAIN.w / 1.200 > OUTPUT.h MAIN.h / 1.200 > *
            //!WIDTH MAIN.w 2 *
            //!HEIGHT MAIN.h 2 *
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        // 源 640x360 放大到 1920x1080：两个方向的比值都是 3，条件为真。
        HookGraphPlan upscaled = Plan(source, outputWidth: 1920, outputHeight: 1080,
                                     stageInputWidth: 640, stageInputHeight: 360);

        // 源与呈现尺寸相同（1×）：比值都是 1，条件为假，Pass 必须被剔除。
        HookGraphPlan identical = Plan(source, outputWidth: 640, outputHeight: 360,
                                       stageInputWidth: 640, stageInputHeight: 360);

        Assert.Multiple(() =>
        {
            Assert.That(upscaled.Passes, Has.Count.EqualTo(1), "放大时应执行该 Pass。");
            Assert.That(upscaled.Passes[0].OutputWidth, Is.EqualTo(1280));
            Assert.That(identical.Passes, Is.Empty, "1× 时 //!WHEN 应跳过该 Pass。");
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!COMPONENTS</c> 声明 1..3 个通道时产出"未按通道裁剪"的警告，声明 4 或 0 时不产出。</para>
    ///     <para>Verifies <c>//!COMPONENTS</c> declaring 1..3 channels emits a "not channelled" warning, while 4 or 0 emits none.</para>
    /// </summary>
    [Test]
    public void Plan_WarnsWhenComponentsCannotBeHonored()
    {
        const string threeChannels =
            """
            //!HOOK MAIN
            //!COMPONENTS 3
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        const string fourChannels =
            """
            //!HOOK MAIN
            //!COMPONENTS 4
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan warned = Plan(threeChannels);
        HookGraphPlan accepted = Plan(fourChannels);

        Assert.Multiple(() =>
        {
            Assert.That(warned.Diagnostics, Has.Count.EqualTo(1));
            Assert.That(warned.Diagnostics[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Warning));
            Assert.That(warned.Diagnostics[0].Message, Does.Contain("COMPONENTS"));
            Assert.That(accepted.Diagnostics, Is.Empty);
        });
    }

    /// <summary>
    ///     <para>验证不支持的阶段被拒绝。</para>
    ///     <para>Verifies unsupported stages are rejected.</para>
    /// </summary>
    [Test]
    public void Plan_RejectsUnsupportedStage()
    {
        MpvHookShader shader = MpvHookParser.Parse("main.hook", "//!HOOK MAIN\nvec4 hook() { return HOOKED_tex(HOOKED_pos); }");

        Assert.Throws<ArgumentOutOfRangeException>(() => HookGraphPlanner.Plan(
            shader, MpvHookStage.Chroma, 1920, 1080, 640, 360, 640, 360, 640, 360, MaxDimension));
    }

    /// <summary>
    ///     <para>验证 <c>MAIN</c> 脚本通过 <c>//!BIND HOOKED LUMA</c> 绑定亮度阶段输出：提供 <c>LUMA</c> 外部槽时 Pass 可执行且绑定信息正确，不提供时 Pass 被跳过。</para>
    ///     <para>Verifies a <c>MAIN</c> script binding the luma-stage output through <c>//!BIND HOOKED LUMA</c>: a provided <c>LUMA</c> external slot makes the
    ///         pass executable with correct binding metadata, while omitting it skips the pass.</para>
    /// </summary>
    [Test]
    public void Plan_MainStageBindsLumaExternalSlot()
    {
        const string source =
            """
            //!HOOK MAIN
            //!BIND HOOKED LUMA
            vec4 hook() { return HOOKED_tex(HOOKED_pos) + LUMA_tex(LUMA_pos).rrrr; }
            """;

        HookExternalSlot luma = new("LUMA", 1280, 720);
        HookGraphPlan bound = Plan(source, externalSlots: [luma]);

        Assert.Multiple(() =>
        {
            Assert.That(bound.HasWork, Is.True, "LUMA slot provided by the caller must satisfy //!BIND");
            Assert.That(bound.Passes, Has.Count.EqualTo(1));
            Assert.That(bound.Passes[0].Bindings, Is.EqualTo(new[] { "HOOKED", "LUMA" }));
            Assert.That(bound.Diagnostics, Is.Empty);
        });

        Vector4 lumaInfo = bound.Passes[0].BindingTextureInfo[1];
        Assert.Multiple(() =>
        {
            Assert.That(lumaInfo.X, Is.EqualTo(1280f));
            Assert.That(lumaInfo.Y, Is.EqualTo(720f));
            Assert.That(lumaInfo.Z, Is.EqualTo(1f / 1280f).Within(1e-7));
            Assert.That(lumaInfo.W, Is.EqualTo(1f / 720f).Within(1e-7));
        });

        // 回归对照：没有外部 LUMA 槽时，该 Pass 因绑定缺失被跳过，阶段不可执行。
        HookGraphPlan unbound = Plan(source);
        Assert.Multiple(() =>
        {
            Assert.That(unbound.HasWork, Is.False);
            Assert.That(unbound.Passes, Is.Empty);
            Assert.That(unbound.Diagnostics, Has.Count.EqualTo(1));
            Assert.That(unbound.Diagnostics[0].Message, Does.Contain("LUMA"));
        });
    }

    /// <summary>
    ///     <para>验证尺寸变量 <c>LUMA.w</c> 与 <c>//!BIND LUMA</c> 看到同一个外部槽尺寸，而不是回落到调用方传入的亮度阶段尺寸。</para>
    ///     <para>Verifies the size variable <c>LUMA.w</c> sees the same external slot size as <c>//!BIND LUMA</c> instead of the luma-stage size passed by the caller.</para>
    /// </summary>
    [Test]
    public void Plan_LumaVariableResolvesToExternalSlotSize()
    {
        const string source =
            """
            //!HOOK MAIN
            //!BIND HOOKED LUMA
            //!WIDTH LUMA.w
            vec4 hook() { return HOOKED_tex(HOOKED_pos) + LUMA_tex(LUMA_pos).rrrr; }
            """;

        HookGraphPlan plan = Plan(source, externalSlots: [new HookExternalSlot("LUMA", 1280, 720)]);

        Assert.That(plan.HasWork, Is.True);
        Assert.That(plan.OutputWidth, Is.EqualTo(1280));
    }

    /// <summary>
    ///     <para>验证外部槽名称按大小写不敏感匹配：脚本写 <c>//!BIND luma</c> 仍能绑定到名为 <c>LUMA</c> 的外部槽。</para>
    ///     <para>Verifies external slot names match case-insensitively: <c>//!BIND luma</c> still binds the slot named <c>LUMA</c>.</para>
    /// </summary>
    [Test]
    public void Plan_ExternalSlotNameMatchingIsCaseInsensitive()
    {
        const string source =
            """
            //!HOOK MAIN
            //!BIND luma
            vec4 hook() { return luma_tex(luma_pos).rrrr; }
            """;

        HookGraphPlan plan = Plan(source, externalSlots: [new HookExternalSlot("LUMA", 1280, 720)]);

        Assert.That(plan.HasWork, Is.True);
        Assert.That(plan.Passes, Has.Count.EqualTo(1));
        Assert.That(plan.Passes[0].Bindings, Is.EqualTo(new[] { "luma" }));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].BindingTextureInfo[0].X, Is.EqualTo(1280f));
            Assert.That(plan.Passes[0].BindingTextureInfo[0].Y, Is.EqualTo(720f));
        });
    }

    /// <summary>
    ///     <para>验证外部槽不能改写当前阶段主槽：在 <c>LUMA</c> 阶段提供的 <c>LUMA</c> 外部槽被忽略，主槽尺寸仍由阶段输入参数唯一决定。</para>
    ///     <para>Verifies an external slot cannot shadow the current stage main slot: a <c>LUMA</c> external slot supplied while planning the <c>LUMA</c> stage is
    ///         ignored and the main-slot size stays governed by the stage input parameters.</para>
    /// </summary>
    [Test]
    public void Plan_ExternalSlotCannotShadowCurrentMainSlot()
    {
        const string source =
            """
            //!HOOK LUMA
            //!WIDTH LUMA.w
            vec4 hook() { return vec4(HOOKED_tex(HOOKED_pos).r); }
            """;

        HookGraphPlan plan = Plan(source, MpvHookStage.Luma,
                                  externalSlots: [new HookExternalSlot("LUMA", 800, 600)],
                                  stageInputWidth: 640, stageInputHeight: 360);

        Assert.That(plan.HasWork, Is.True);
        Assert.That(plan.OutputWidth, Is.EqualTo(640), "main-slot size must not be replaced by an external slot");
    }

    /// <summary>
    ///     <para>验证继承的累积偏移被 <c>//!OFFSET ALIGN</c> 作为负采样修正消费，并把累积偏移归零。</para>
    ///     <para>Verifies an inherited accumulated offset is consumed by <c>//!OFFSET ALIGN</c> as a negated sampling correction and then reset to zero.</para>
    /// </summary>
    [Test]
    public void Plan_ThreadsInitialAccumulatedOffset()
    {
        const string source =
            """
            //!HOOK MAIN
            //!OFFSET ALIGN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source, initialAccumulatedOffset: new Vector2(3f, -2f));

        Assert.That(plan.Passes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].AlignOffset, Is.EqualTo(new Vector2(-3f, 2f)));
            Assert.That(plan.AccumulatedOffset, Is.EqualTo(Vector2.Zero));
        });
    }

    /// <summary>
    ///     <para>验证继承的累积偏移在数值 <c>//!OFFSET</c> 处按本脚本输出/输入比例缩放，再加本次数值偏移。</para>
    ///     <para>Verifies an inherited accumulated offset is scaled by this shader's output/input ratio at a numeric <c>//!OFFSET</c> and then incremented by it.</para>
    /// </summary>
    [Test]
    public void Plan_ScalesInheritedOffsetOnNumericOffset()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WIDTH HOOKED.w 2 *
            //!OFFSET 0.5 0
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source, initialAccumulatedOffset: new Vector2(2f, 0f));

        Assert.That(plan.Passes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].OutputWidth, Is.EqualTo(1280), "the 2x width is what makes the ratio 2");
            Assert.That(plan.AccumulatedOffset.X, Is.EqualTo(4.5f).Within(1e-5));
            Assert.That(plan.AccumulatedOffset.Y, Is.Zero);
        });
    }

    /// <summary>
    ///     <para>验证继承的累积偏移在只改尺寸、未声明数值 <c>//!OFFSET</c> 的覆盖 Pass 处同样按输出/输入比例重标定。</para>
    ///     <para>Verifies an inherited accumulated offset is rescaled by the output/input ratio on a sizing overwrite that declares no numeric <c>//!OFFSET</c>.</para>
    /// </summary>
    [Test]
    public void Plan_RescalesInheritedOffsetWhenLaterScriptChangesSize()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WIDTH HOOKED.w 2 *
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source, initialAccumulatedOffset: new Vector2(2f, 0f));

        Assert.That(plan.Passes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].OutputWidth, Is.EqualTo(1280), "the 2x width is what makes the ratio 2");
            Assert.That(plan.AccumulatedOffset, Is.EqualTo(new Vector2(4f, 0f)));
        });
    }

    /// <summary>
    ///     <para>验证既不改尺寸也不声明 <c>//!OFFSET</c> 的覆盖 Pass 保持继承的累积偏移不变（恒等缩放）。</para>
    ///     <para>Verifies an overwrite pass that neither resizes nor declares <c>//!OFFSET</c> leaves the inherited accumulated offset unchanged (identity scaling).</para>
    /// </summary>
    [Test]
    public void Plan_KeepsInheritedOffsetWithoutSizeChangeOrOffset()
    {
        const string source =
            """
            //!HOOK MAIN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source, initialAccumulatedOffset: new Vector2(2f, -1f));

        Assert.That(plan.Passes, Has.Count.EqualTo(1));
        Assert.That(plan.AccumulatedOffset, Is.EqualTo(new Vector2(2f, -1f)));
    }

    /// <summary>
    ///     <para>验证旁路 <c>//!SAVE</c> 写入即改变尺寸也不重标定继承的累积偏移，因为主槽尺寸未被触碰。</para>
    ///     <para>Verifies a side <c>//!SAVE</c> write does not rescale the inherited accumulated offset even when it changes size, since the main slot is untouched.</para>
    /// </summary>
    [Test]
    public void Plan_DoesNotRescaleInheritedOffsetForSideSave()
    {
        const string source =
            """
            //!HOOK MAIN
            //!SAVE TMP
            //!WIDTH HOOKED.w 2 *
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source, initialAccumulatedOffset: new Vector2(2f, 0f));

        Assert.That(plan.Passes, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes[0].OverwritesCurrentStage, Is.False);
            Assert.That(plan.Passes[0].OutputWidth, Is.EqualTo(1280));
            Assert.That(plan.AccumulatedOffset, Is.EqualTo(new Vector2(2f, 0f)));
        });
    }

    /// <summary>
    ///     <para>验证 <see cref="HookTextureEnvironment" /> 在构造期拒绝非法阶段与非法外部槽，避免把无效槽带入建图。</para>
    ///     <para>Verifies <see cref="HookTextureEnvironment" /> rejects an illegal stage and illegal external slots at construction so invalid slots never reach graph building.</para>
    /// </summary>
    [Test]
    public void HookTextureEnvironment_RejectsIllegalStageAndExternalSlots()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new HookTextureEnvironment(MpvHookStage.Chroma, 640, 360));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new HookTextureEnvironment(MpvHookStage.Unknown, 640, 360));

            Assert.Throws<ArgumentOutOfRangeException>(
                () => _ = new HookTextureEnvironment(MpvHookStage.Main, 640, 360, [new HookExternalSlot(string.Empty, 1280, 720)]));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => _ = new HookTextureEnvironment(MpvHookStage.Main, 640, 360, [new HookExternalSlot("LUMA", 0, 720)]));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => _ = new HookTextureEnvironment(MpvHookStage.Main, 640, 360, [new HookExternalSlot("LUMA", 1280, -1)]));
        });
    }

    /// <summary>
    ///     <para>验证 <see cref="HookGraphPlanner.MergeDiagnostics" /> 先输出着色器加载期诊断，再按顺序附上各阶段建图期诊断。</para>
    ///     <para>Verifies <see cref="HookGraphPlanner.MergeDiagnostics" /> emits shader load-time diagnostics first, then each stage's build-time diagnostics in order.</para>
    /// </summary>
    [Test]
    public void MergeDiagnostics_OrdersLoadTimeBeforeBuildTime()
    {
        const string source =
            """
            //!HOOK CHROMA
            vec4 hook() { return vec4(0.0); }
            //!HOOK MAIN
            //!BIND MISSING
            vec4 hook() { return MISSING_tex(MISSING_pos); }
            """;

        MpvHookShader shader = MpvHookParser.Parse("merge.hook", source);
        HookGraphPlan main = HookGraphPlanner.Plan(
            shader, MpvHookStage.Main, 1920, 1080, 640, 360, 640, 360, 640, 360, MaxDimension);

        HookDiagnostic[] merged = HookGraphPlanner.MergeDiagnostics(shader, null, main);

        Assert.That(merged, Has.Length.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(merged[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Info), "load-time CHROMA notice");
            Assert.That(merged[1].Severity, Is.EqualTo(HookDiagnosticSeverity.Warning), "build-time missing binding");
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!WHEN</c> 求值为假的 Pass 索引被记录在 <see cref="HookGraphPlan.WhenPrunedPassIndices" /> 中，且该 Pass 不进入可执行序列。</para>
    ///     <para>Verifies a pass whose <c>//!WHEN</c> evaluates false has its index recorded in <see cref="HookGraphPlan.WhenPrunedPassIndices" /> and is absent from the executable sequence.</para>
    /// </summary>
    [Test]
    public void Plan_RecordsWhenPrunedPassIndices()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WHEN 0
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        Assert.Multiple(() =>
        {
            Assert.That(plan.WhenPrunedPassIndices, Is.EqualTo(new[] { 0 }));
            Assert.That(plan.Passes, Has.Count.EqualTo(1));
            Assert.That(plan.Passes[0].PassIndex, Is.EqualTo(1));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!WHEN</c> 为真、仅因绑定缺失被剔除的 Pass 不被记入 <see cref="HookGraphPlan.WhenPrunedPassIndices" />；这是"条件为真却被误判为条件跳过"的回归用例。</para>
    ///     <para>Verifies a pass whose <c>//!WHEN</c> is true and which is dropped only for a missing binding is not recorded in <see cref="HookGraphPlan.WhenPrunedPassIndices" />; this is the regression case for "condition true but misreported as a conditional skip".</para>
    /// </summary>
    [Test]
    public void Plan_DoesNotRecordBindingFailureAsWhenPrune()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WHEN 1
            //!BIND MISSING
            vec4 hook() { return MISSING_tex(MISSING_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        Assert.Multiple(() =>
        {
            Assert.That(plan.WhenPrunedPassIndices, Is.Empty, "the //!WHEN was true; pruning came from the missing binding");
            Assert.That(plan.Passes, Is.Empty);
            Assert.That(plan.Diagnostics, Has.Count.EqualTo(1));
            Assert.That(plan.Diagnostics[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Warning));
            Assert.That(plan.Diagnostics[0].Message, Does.Contain("MISSING"));
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!WHEN</c> 为真、仅因尺寸求值非法被剔除的 Pass 不被记入 <see cref="HookGraphPlan.WhenPrunedPassIndices" />。</para>
    ///     <para>Verifies a pass whose <c>//!WHEN</c> is true and which is dropped only for an illegal evaluated size is not recorded in <see cref="HookGraphPlan.WhenPrunedPassIndices" />.</para>
    /// </summary>
    [Test]
    public void Plan_DoesNotRecordSizeRejectionAsWhenPrune()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WHEN 1
            //!WIDTH 0 HOOKED.w *
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        Assert.Multiple(() =>
        {
            Assert.That(plan.WhenPrunedPassIndices, Is.Empty, "the //!WHEN was true; pruning came from the illegal size");
            Assert.That(plan.Passes, Is.Empty);
            Assert.That(plan.Diagnostics, Has.Count.EqualTo(1));
            Assert.That(plan.Diagnostics[0].Severity, Is.EqualTo(HookDiagnosticSeverity.Error));
            Assert.That(plan.Diagnostics[0].Message, Does.Contain("WIDTH"));
        });
    }

    /// <summary>
    ///     <para>验证没有任何 Pass 因 <c>//!WHEN</c> 被剪除时 <see cref="HookGraphPlan.WhenPrunedPassIndices" /> 为空集合。</para>
    ///     <para>Verifies <see cref="HookGraphPlan.WhenPrunedPassIndices" /> is empty when no pass is pruned by <c>//!WHEN</c>.</para>
    /// </summary>
    [Test]
    public void Plan_WhenPrunedIndicesAreEmptyWhenNothingPruned()
    {
        const string source =
            """
            //!HOOK MAIN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan plan = Plan(source);

        Assert.Multiple(() =>
        {
            Assert.That(plan.Passes, Has.Count.EqualTo(2));
            Assert.That(plan.WhenPrunedPassIndices, Is.Empty);
        });
    }

    /// <summary>
    ///     <para>验证 <see cref="HookGraphPlan.WhenPrunedPassIndices" /> 按声明顺序排列，且只含该阶段的 Pass 索引。</para>
    ///     <para>Verifies <see cref="HookGraphPlan.WhenPrunedPassIndices" /> follows declaration order and holds only the matching stage's pass indexes.</para>
    /// </summary>
    [Test]
    public void Plan_WhenPrunedIndicesFollowDeclarationOrder()
    {
        const string source =
            """
            //!HOOK MAIN
            //!WHEN 0
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK LUMA
            //!WHEN 0
            vec4 hook() { return vec4(HOOKED_tex(HOOKED_pos).r); }
            //!HOOK MAIN
            //!WHEN 0
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            //!HOOK MAIN
            //!WHEN 0
            vec4 hook() { return HOOKED_tex(HOOKED_pos); }
            """;

        HookGraphPlan main = Plan(source);
        HookGraphPlan luma = Plan(source, MpvHookStage.Luma);

        Assert.Multiple(() =>
        {
            Assert.That(main.WhenPrunedPassIndices, Is.EqualTo(new[] { 0, 3, 4 }), "declaration order, LUMA pass omitted");
            Assert.That(main.Passes, Has.Count.EqualTo(1));
            Assert.That(main.Passes[0].PassIndex, Is.EqualTo(1));
            Assert.That(luma.WhenPrunedPassIndices, Is.EqualTo(new[] { 2 }));
        });
    }
}