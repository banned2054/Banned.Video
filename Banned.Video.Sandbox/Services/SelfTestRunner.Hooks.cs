using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System.Globalization;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    // A/B 回退分支自检：基准脚本把 LUMA 亮度减半，效果可辨识且 1× 输出不改变尺寸，输入资源因此保持原样；
    // 热换脚本解析合法但 GLSL 类型不匹配（vec4 + mat4 没有可用运算符），编译必然失败。
    internal const string HookFallbackGoodScript =
        """
        //!DESC hot swap baseline luminance halving
        //!HOOK LUMA
        //!BIND HOOKED
        vec4 hook()
        {
            return HOOKED_texOff(0) * 0.5;
        }
        """;

    internal const string HookFallbackBrokenScript =
        """
        //!DESC hot swap broken compile
        //!HOOK LUMA
        //!BIND HOOKED
        vec4 hook()
        {
            return HOOKED_texOff(0) + mat4(1.0);
        }
        """;

    // 逻辑名不带扩展名：两份脚本都不是磁盘上的真实文件，避免与外部加载的脚本混淆。
    private const string HookFallbackGoodName   = "HotSwapGood";
    private const string HookFallbackBrokenName = "HotSwapBroken";

    // 基准场景的像素格式：8-bit 三平面，B 步骤再切到同尺寸的 P010，使回退只由源资源重建触发。
    private const PixelFormat HookFallbackBaseFormat = PixelFormat.Yuv420P;

    // A、B 两步的结果行名固定不变，便于在报告中检索回退分支证据。
    private const string HookHotSwapStepName       = "HookHotSwapFailure_KeepsOldGraph";
    private const string HookSourceRebuildStepName = "HookSourceRebuildFailure_FallsBackToBasePipeline";

    private const string ExternalHookSkipReason =
        "skipped because --hook loaded an external shader; this step installs its own scripts and would overwrite it";

    // 装载与切换后的等待拍数：下一拍内视频控件必然已呈现若干帧，建图尝试与失败指纹抑制都有帧可观测。
    private const int HookFallbackSettleTicks = 10;

    // 观察窗口覆盖十余帧：失败指纹抑制生效时重建增量恒为 1，逐帧重试缺陷会让增量随帧数增长。
    private const int HookFallbackObservationTicks = 10;

    /// <summary>
    ///     <para>热换前的图状态和热换脚本的解析结果。</para>
    ///     <para>Graph state before the hot swap and the replacement script's parse result.</para>
    /// </summary>
    private readonly record struct HookSwap(bool LumaActive, long Presented, int Rebuilds, string Failure);

    /// <summary>
    ///     <para>切换格式前的图与验证层计数，以及切换前后的实际格式。</para>
    ///     <para>Graph and validation counters before the format switch and actual formats on both sides.</para>
    /// </summary>
    private readonly record struct HookSourceChange(
        long Presented, int Rebuilds, uint Errors, uint Warnings, bool LumaActive, PixelFormat Before, PixelFormat After);

    // A/B 回退分支的自检步骤：两步都自行装载脚本，显式传入 --hook 时整体跳过——它们会覆盖用户脚本，
    // 使 HookRequirement 的现场与断言对象不再一致。B 步骤收尾清空快照，后续步骤仍以无 hook 状态运行。
    private void AppendHookFallbackSteps()
    {
        if (Program.HookPath is not null || Program.HookArgumentError is not null)
        {
            _steps.Add(CreateSkippedStep(HookHotSwapStepName));
            _steps.Add(CreateSkippedStep(HookSourceRebuildStepName));
            return;
        }

        // 基准场景固定为 Smpte 1280×720 + YUV420P，与 B 步骤的 P010 目标同尺寸：换格式不能混入尺寸变化。
        // 本准备步骤不产生报告行：好脚本是否真的激活由热换步骤的断言统一给出，前提不成立也只在那里失败。
        string baselineFailure = string.Empty;
        _steps.Add(new TestStep(
            "HookFallbackBaseline",
            HookFallbackSettleTicks,
            () =>
            {
                _window.ApplyConfiguration(SandboxPattern.Smpte, HookFallbackBaseFormat, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false);
                baselineFailure = ApplyHookScript(HookFallbackGoodName, HookFallbackGoodScript);
            },
            () => { }));

        // 热换只替换脚本，确认旧图是否仍可呈现；随后单独换格式触发源资源重建。
        HookSwap swap = default;
        _steps.Add(new TestStep(HookHotSwapStepName, HookFallbackObservationTicks,
                                () =>
                                {
                                    VulkanRenderEngine engine = _window.Engine;
                                    swap = new HookSwap(engine.IsLumaHookActive, engine.PresentedFrameCount, engine.HookGraphRebuildCount,
                                                        ApplyHookScript(HookFallbackBrokenName, HookFallbackBrokenScript));
                                },
                                () => VerifyHotSwapKeepsOldGraph(baselineFailure, swap)));

        HookSourceChange change = default;
        _steps.Add(new TestStep(HookSourceRebuildStepName, HookFallbackObservationTicks,
                                () => change = SwitchHookSourceToP010(),
                                () => VerifySourceRebuildFallsBackToBasePipeline(change)));
    }

    // 显式 --hook 时以跳过行占位：结果项名与正常执行时一致，报告里能直接看出这一步为何没有取证。
    private TestStep CreateSkippedStep(string name) =>
        new(name, 0, () => RecordSkip(name, ExternalHookSkipReason), () => { });

    // 解析失败只返回文本而不抛出：一份脚本语法错误不该让整轮自检中断，失败应由断言带着原因记录。
    private string ApplyHookScript(string name, string source)
    {
        try
        {
            MpvHookShader shader = MpvHookParser.Parse(name, source);
            _window.Engine.SetHookShaders([shader]);
            return string.Empty;
        }
        catch (Exception exception) when (exception is FormatException or NotSupportedException or ArgumentException)
        {
            return $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    // 情况 A：热换脚本编译失败时，输入资源未重建、旧图视图仍存活，因此必须继续用旧图呈现，且只尝试一次重建。
    private void VerifyHotSwapKeepsOldGraph(string baselineFailure, HookSwap swap)
    {
        VulkanRenderEngine engine = _window.Engine;
        int  errorCount     = CountHookDiagnostics(engine, HookDiagnosticSeverity.Error);
        bool lumaActive     = engine.IsLumaHookActive;
        long presentedDelta = engine.PresentedFrameCount - swap.Presented;
        int  rebuildDelta   = engine.HookGraphRebuildCount - swap.Rebuilds;

        List<string> failures = [];
        if (baselineFailure.Length > 0)
            failures.Add($"baseline script parse failed ({baselineFailure})");
        if (!swap.LumaActive)
            failures.Add("the baseline LUMA hook never activated before the hot swap");
        if (swap.Failure.Length > 0)
            failures.Add($"hot-swap script parse failed ({swap.Failure})");
        if (errorCount == 0)
            failures.Add("no compile error was recorded, so the hot swap never attempted a rebuild");
        if (!lumaActive)
            failures.Add("the old graph was dropped instead of being kept for presentation");
        if (presentedDelta <= 0)
            failures.Add("no frame was presented after the hot swap");
        if (rebuildDelta != 1)
        {
            failures.Add(rebuildDelta == 0
                             ? "no graph rebuild happened after the hot swap (increase the observation window)"
                             : $"the graph was rebuilt {rebuildDelta} times instead of once (per-frame retry)");
        }

        string detail = string.Create(
            CultureInfo.InvariantCulture,
            $"errors={errorCount}, lumaActive={lumaActive}, presentedDelta={presentedDelta}, rebuildDelta={rebuildDelta}, baselineLumaActive={swap.LumaActive}");

        RecordResult(HookHotSwapStepName, failures.Count == 0, failures.Count == 0 ? detail : detail + "; " + string.Join("; ", failures));
    }

    // 情况 B：同分辨率换格式会重建源资源，旧图视图随之悬垂；新图仍编译失败时必须回退基础管线而不是沿用旧图。
    private HookSourceChange SwitchHookSourceToP010()
    {
        VulkanRenderEngine engine      = _window.Engine;
        VulkanDiagnostics  diagnostics = engine.Diagnostics;

        long presented = engine.PresentedFrameCount;
        int rebuilds = engine.HookGraphRebuildCount;
        bool lumaActive = engine.IsLumaHookActive;
        PixelFormat format = _window.LastSubmittedDescriptor.PixelFormat;

        // 只改像素格式，图、矩阵、范围与窗口尺寸都不动：源资源重建必须来自格式变化，而不是尺寸变化。
        _window.ApplyConfiguration(SandboxPattern.Smpte, PixelFormat.P010, ColorMatrix.Bt709, ColorRange.Limited, ScalingFilter.CatmullRom, false);
        return new HookSourceChange(presented, rebuilds, diagnostics.ValidationErrorCount, diagnostics.ValidationWarningCount,
                                    lumaActive, format, _window.LastSubmittedDescriptor.PixelFormat);
    }

    private void VerifySourceRebuildFallsBackToBasePipeline(HookSourceChange change)
    {
        VulkanRenderEngine engine      = _window.Engine;
        VulkanDiagnostics  diagnostics = engine.Diagnostics;
        bool lumaActive         = engine.IsLumaHookActive;
        bool mainActive         = engine.IsMainHookActive;
        long presentedDelta     = engine.PresentedFrameCount - change.Presented;
        int  rebuildDelta       = engine.HookGraphRebuildCount - change.Rebuilds;
        long validationErrors   = (long)diagnostics.ValidationErrorCount - change.Errors;
        long validationWarnings = (long)diagnostics.ValidationWarningCount - change.Warnings;

        List<string> failures = [];
        if (change.Before == change.After)
            failures.Add($"the pixel format stayed {change.After}, so the source resources were never rebuilt");

        // 只有当旧图在重建前确实活着，"旧图必须被丢弃"才有可观察的对象；否则本步只证明了没图时不呈现，
        // 与情况 B 无关。步骤 A 若失败，这里如实记录为取证前提不成立，而不是静默通过。
        if (!change.LumaActive)
            failures.Add("no live graph existed before the source rebuild, so dropping it could not be observed (step A did not keep the old graph)");

        if (lumaActive || mainActive)
            failures.Add("the graph kept sampling views of the rebuilt source resources instead of falling back to the base pipeline");
        if (presentedDelta <= 0)
            failures.Add("no frame was presented after the source rebuild");
        if (rebuildDelta != 1)
        {
            failures.Add(rebuildDelta == 0
                             ? "the source rebuild never reached the hook graph (no rebuild attempt)"
                             : $"the graph was rebuilt {rebuildDelta} times after the source rebuild instead of once (per-frame retry)");
        }
        if (validationErrors != 0 || validationWarnings != 0)
            failures.Add($"validation layer reported new errors={validationErrors}, warnings={validationWarnings}");

        string detail = string.Create(
            CultureInfo.InvariantCulture,
            $"lumaActive={lumaActive}, mainActive={mainActive}, presentedDelta={presentedDelta}, rebuildDelta={rebuildDelta}, " +
            $"validationErrors={diagnostics.ValidationErrorCount}, validationWarnings={diagnostics.ValidationWarningCount}, " +
            $"formatBefore={change.Before}, formatAfter={change.After}, " +
            $"lumaActiveBeforeFormat={change.LumaActive}");

        RecordResult(HookSourceRebuildStepName, failures.Count == 0, failures.Count == 0 ? detail : detail + "; " + string.Join("; ", failures));

        // 收尾清空快照：后续表面生命周期与稳态步骤必须回到无 hook 状态，不能残留本次注入的脚本。
        engine.SetHookShaders(Array.Empty<MpvHookShader>());
    }

    private static int CountHookDiagnostics(VulkanRenderEngine engine, HookDiagnosticSeverity severity)
    {
        int count = 0;
        foreach (HookDiagnostic diagnostic in engine.HookDiagnostics)
        {
            if (diagnostic.Severity == severity) count++;
        }

        return count;
    }

    private string? BuildShadercStateLine()
    {
        if (Program.HookPath is null) return null;

        (int misses, int compilations, string? path) = _window.Engine.HookCompilerDiagnostics;
        return string.Create(CultureInfo.InvariantCulture,
            $"[SHADERC] cacheMisses={misses}, compileCount={compilations}, loadedPath={path ?? "none"}, dynamicCodeSupported={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");
    }

    // 仅在命令行显式给出 --hook 时校验外部着色器是否真正生效；未请求 hook 的普通自检保持原有断言集合与报告内容。
    private void EvaluateHookRequirement()
    {
        if (Program.HookPath is null && Program.HookArgumentError is null) return;

        MpvHookShader?     shader     = _window.LoadedHookShader;
        VulkanRenderEngine engine     = _window.Engine;
        bool               lumaActive = engine.IsLumaHookActive;
        bool               mainActive = engine.IsMainHookActive;

        List<string> failures = [];

        // (a) 参数本身有错：路径缺失时窗口只会把错误写进状态文本，必须显式计入失败。
        if (Program.HookArgumentError is not null)
            failures.Add($"argument error: {Program.HookArgumentError}");

        // (b) 文件读取或解析失败；解析成功时 MainWindow 会清掉该错误文本。
        // 参数错误也会被窗口转存到同一字段，此时不重复追加同一条文本。
        if (_window.HookLoadError is not null &&
            !string.Equals(_window.HookLoadError, Program.HookArgumentError, StringComparison.Ordinal))
        {
            failures.Add($"load error: {_window.HookLoadError}");
        }

        // (c) 没有任何错误文本却也没有已加载脚本：脚本从未真正下发到引擎。
        if (shader is null && _window.HookLoadError is null)
            failures.Add("no hook shader is applied to the engine");

        // (d) 建图产出的 Error 分两类：单个 Pass 因尺寸非法被跳过时其余 Pass 仍工作，Spec §4.3 要求保留此前纹理结果，
        // 那种 Error 只如实计入文本；只有图构建立即失败（编译失败、规划异常）才让 hook 整体回退，按失败处理。
        // 两类都是 Error 级诊断，因此必须读引擎的图构建标志，不能靠诊断级别区分。
        int graphErrorCount = 0;
        int warningCount = 0;
        string? firstGraphError = null;
        foreach (HookDiagnostic diagnostic in engine.HookDiagnostics)
        {
            switch (diagnostic.Severity)
            {
                case HookDiagnosticSeverity.Error:
                    firstGraphError ??= diagnostic.Message;
                    graphErrorCount++;
                    break;
                case HookDiagnosticSeverity.Warning:
                    warningCount++;
                    break;
            }
        }

        bool graphBuildFailed = engine.HookGraphBuildFailed;

        if (graphBuildFailed)
        {
            failures.Add(graphErrorCount > 1
                             ? $"graph build failed ({graphErrorCount}), first: {firstGraphError}"
                             : $"graph build failed: {firstGraphError ?? "no diagnostic"}");
        }

        // (e) 阶段声明了 Pass 却未激活时按成因分流：只有建图期确实因 //!WHEN 求值为假剪除了该阶段的全部声明 Pass，
        // 才是 mpv 语义下的合法条件跳过；其余未激活（含绑定缺失、尺寸非法导致的剪除）一律按失败处理。
        // 判定依据是规划器的实际剪除结果而不是脚本是否带 //!WHEN 标记——条件为真的 Pass 同样可能因绑定缺失被剔除。
        // 图构建立即失败时无法把未激活归因于 WHEN 求值，此时一律按失败处理，避免用条件跳过掩盖回退。
        bool whenSkipEligible = !graphBuildFailed;
        List<(MpvHookStage Stage, int DeclaredPasses)> skippedStages = [];
        if (shader is not null)
        {
            ClassifyStageActivation(MpvHookStage.Luma, lumaActive, ResolveDeclaredPassCount(shader, engine, MpvHookStage.Luma),
                                    engine.LumaWhenPrunedPassCount, whenSkipEligible, failures, skippedStages);
            ClassifyStageActivation(MpvHookStage.Main, mainActive, ResolveDeclaredPassCount(shader, engine, MpvHookStage.Main),
                                    engine.MainWhenPrunedPassCount, whenSkipEligible, failures, skippedStages);
        }

        string scriptName = shader?.Name ?? "none";
        if (failures.Count == 0)
        {
            RecordResult("HookRequirement", true,
                         string.Create(CultureInfo.InvariantCulture,
                                       $"script={scriptName}, lumaActive={lumaActive}, mainActive={mainActive}, errors={graphErrorCount}, stageSkips={skippedStages.Count}"));
        }
        else
        {
            // 首个原因打头，其余命中项用 "; " 追加在同一行，失败时无需另查 [HOOK] 汇总。
            RecordResult("HookRequirement", false,
                         string.Create(CultureInfo.InvariantCulture,
                                       $"{string.Join("; ", failures)} [script={scriptName}, lumaActive={lumaActive}, mainActive={mainActive}, warnings={warningCount}]"));
        }

        // 合法跳过紧跟其后独立成行：PASS 行无法表达"某阶段根本没执行过"，失败行也不该吞掉另一阶段的跳过事实。
        foreach ((MpvHookStage skippedStage, int declaredPasses) in skippedStages)
            RecordSkip($"HookRequirement_{GetStageLabel(skippedStage)}", BuildWhenSkipReason(skippedStage, declaredPasses));
    }

    // 声明数优先取建图期统计（与图同源、覆盖快照内全部脚本）；建图未落地时退回脚本自身的静态声明数，
    // 使"图根本没建起来"的情形仍能报告该阶段声明了多少 Pass。
    private static int ResolveDeclaredPassCount(MpvHookShader shader, VulkanRenderEngine engine, MpvHookStage stage)
    {
        int engineDeclared = stage == MpvHookStage.Luma ? engine.LumaDeclaredPassCount : engine.MainDeclaredPassCount;
        if (engineDeclared > 0) return engineDeclared;

        int scriptDeclared = 0;
        foreach (MpvHookPass pass in shader.Passes)
        {
            if (pass.Stages.Contains(stage)) scriptDeclared++;
        }

        return scriptDeclared;
    }

    // 逐阶段判定"声明了 Pass 但未激活"的成因，结果分别进入失败项与合法跳过项两个列表。
    // 判定完全基于建图期实际统计：whenPruned 只统计因 //!WHEN 为假被剪除的 Pass，绑定缺失与尺寸非法不计入。
    private static void ClassifyStageActivation(
        MpvHookStage stage, bool active, int declaredPasses, int whenPrunedPasses, bool whenSkipEligible,
        List<string> failures, List<(MpvHookStage Stage, int DeclaredPasses)> skippedStages)
    {
        if (active) return;
        if (declaredPasses == 0) return;

        // 建图报错时剪除统计不可作为归因依据，直接按失败处理。
        if (!whenSkipEligible)
        {
            failures.Add(string.Format(CultureInfo.InvariantCulture,
                                       "{0} stage is declared by the script but never activated ({1} declared pass(es); " +
                                       "the graph reported errors, so this cannot be attributed to //!WHEN pruning)",
                                       GetStageLabel(stage), declaredPasses));
            return;
        }

        int notWhenPruned = declaredPasses - whenPrunedPasses;
        if (notWhenPruned == 0)
        {
            skippedStages.Add((stage, declaredPasses));
            return;
        }

        // 剩余 Pass 至少有一个不是因条件为假被剪除：可能是绑定缺失、尺寸非法，或规划器根本没走到该 Pass。
        failures.Add(string.Format(CultureInfo.InvariantCulture,
                                   "{0} stage is declared by the script but never activated " +
                                   "({1} declared pass(es), {2} pruned by a false //!WHEN); see graph diagnostics for the remaining {3}",
                                   GetStageLabel(stage), declaredPasses, whenPrunedPasses, notWhenPruned));
    }

    // 描述某阶段被 //!WHEN 全部剪除的事实与依据；跳过理由不含任何实测数值，只说明建图期求值结论。
    private static string BuildWhenSkipReason(MpvHookStage stage, int declaredPasses) =>
        string.Format(CultureInfo.InvariantCulture,
                      "all {0} declared {1} pass(es) were pruned because their //!WHEN evaluated false at plan time; " +
                      "skipping every pass is the documented mpv semantics for this stage, not a load or graph failure",
                      declaredPasses, GetStageLabel(stage));

    private static string GetStageLabel(MpvHookStage stage) =>
        stage == MpvHookStage.Luma ? "LUMA" : "MAIN";

    // 汇总已加载脚本、引擎快照世代、建图诊断与两个阶段的激活状态。
    private string BuildHookStateLine()
    {
        MpvHookShader? shader = _window.LoadedHookShader;
        if (shader is null)
        {
            return _window.HookLoadError is null
                ? "[HOOK] none: no external hook shader loaded"
                : $"[HOOK] none: load error = {_window.HookLoadError}";
        }

        VulkanRenderEngine engine = _window.Engine;
        int lumaPasses = 0;
        int mainPasses = 0;
        foreach (MpvHookPass pass in shader.Passes)
        {
            if (pass.Stages.Contains(MpvHookStage.Luma)) lumaPasses++;
            if (pass.Stages.Contains(MpvHookStage.Main)) mainPasses++;
        }

        string graphDiagnostics = engine.HookDiagnostics.Count == 0
            ? "none"
            : string.Join(" | ", engine.HookDiagnostics.Select(d => $"{d.Severity}: {d.Message}"));

        return string.Create(CultureInfo.InvariantCulture,
            $"[HOOK] script={shader.Name}, hash={shader.SourceHash[..8]}, declaredPasses={shader.Passes.Count} (luma={lumaPasses}, main={mainPasses}), " +
            $"parseDiagnostics={shader.Diagnostics.Count}, engineShaders={engine.HookShaderCount}, generation={engine.HookShaderGeneration}, " +
            $"lumaActive={engine.IsLumaHookActive} ({engine.LumaOutputExtent.width}x{engine.LumaOutputExtent.height}), " +
            $"mainActive={engine.IsMainHookActive} ({engine.MainOutputExtent.width}x{engine.MainOutputExtent.height}), " +
            $"graphDiagnostics={graphDiagnostics}, loadError={_window.HookLoadError ?? "none"}");
    }
}
