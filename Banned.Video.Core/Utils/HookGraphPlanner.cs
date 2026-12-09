using Banned.Video.Core.Models;
using System.Globalization;
using System.Numerics;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>建图期规划器：把一份已解析的 <see cref="MpvHookShader" /> 按阶段展开为可执行 Pass 序列，完成 <c>//!WHEN</c> 裁剪、
///         <c>//!WIDTH</c> / <c>//!HEIGHT</c> 求值与尺寸校验、<c>//!BIND</c> 可用性校验，并累计 <c>//!OFFSET</c>。</para>
///     <para>Graph-build planner: expands a parsed <see cref="MpvHookShader" /> into an executable pass sequence per stage, performing
///         <c>//!WHEN</c> pruning, <c>//!WIDTH</c> / <c>//!HEIGHT</c> evaluation and validation, <c>//!BIND</c> availability checks, and
///         <c>//!OFFSET</c> accumulation.</para>
/// </summary>
/// <remarks>
///     <para>
///         本类型不触碰任何图形 API，全部输入输出均为 <c>Banned.Video.Core</c> 类型，因此可在无 GPU 环境下单元测试。
///         规划只执行一次（或脚本或尺寸变化时），不在每帧热路径调用，允许分配。
///     </para>
///     <para>
///         This type touches no graphics API; every input and output is a <c>Banned.Video.Core</c> type, so it is unit-testable without
///         a GPU. Planning runs once (or when the shader or size changes) and never on the per-frame hot path, so allocation is allowed.
///     </para>
/// </remarks>
public static class HookGraphPlanner
{
    /// <summary>
    ///     <para>为指定阶段规划可执行 Pass 序列。</para>
    ///     <para>Plans the executable pass sequence for the specified stage.</para>
    /// </summary>
    /// <param name="shader">
    ///     <para>已解析的着色器模型。</para>
    ///     <para>The parsed shader model.</para>
    /// </param>
    /// <param name="stage">
    ///     <para>本次规划的阶段；只接受 <see cref="MpvHookStage.Luma" /> 与 <see cref="MpvHookStage.Main" />。</para>
    ///     <para>Stage to plan; only <see cref="MpvHookStage.Luma" /> and <see cref="MpvHookStage.Main" /> are accepted.</para>
    /// </param>
    /// <param name="outputWidth">
    ///     <para>最终输出宽度（像素），用于 <c>OUTPUT.w</c>。</para>
    ///     <para>Final output width in pixels, used for <c>OUTPUT.w</c>.</para>
    /// </param>
    /// <param name="outputHeight">
    ///     <para>最终输出高度（像素），用于 <c>OUTPUT.h</c>。</para>
    ///     <para>Final output height in pixels, used for <c>OUTPUT.h</c>.</para>
    /// </param>
    /// <param name="nativeWidth">
    ///     <para>原始视频帧宽度（像素），用于 <c>NATIVE.w</c>。</para>
    ///     <para>Native decoded frame width in pixels, used for <c>NATIVE.w</c>.</para>
    /// </param>
    /// <param name="nativeHeight">
    ///     <para>原始视频帧高度（像素），用于 <c>NATIVE.h</c>。</para>
    ///     <para>Native decoded frame height in pixels, used for <c>NATIVE.h</c>.</para>
    /// </param>
    /// <param name="stageInputWidth">
    ///     <para>阶段初始主槽宽度（像素）：<c>LUMA</c> 为归一化后的亮度平面宽度，<c>MAIN</c> 为源域 RGBA 纹理宽度。</para>
    ///     <para>Initial main-slot width in pixels: the normalized luma plane width for <c>LUMA</c>, the source-domain RGBA width for <c>MAIN</c>.</para>
    /// </param>
    /// <param name="stageInputHeight">
    ///     <para>阶段初始主槽高度（像素）。</para>
    ///     <para>Initial main-slot height in pixels.</para>
    /// </param>
    /// <param name="lumaOutputWidth">
    ///     <para>亮度阶段最终输出宽度（像素），供 <c>LUMA.w</c> 查询；规划 <c>LUMA</c> 阶段时传当前阶段尺寸即可。规划 <c>MAIN</c> 阶段且 <paramref name="externalSlots" /> 提供了 <c>LUMA</c> 槽时，以该槽宽度为准，保证尺寸变量与 <c>//!BIND LUMA</c> 一致。</para>
    ///     <para>Final luma-stage output width in pixels for <c>LUMA.w</c>; pass the current stage size while planning the <c>LUMA</c> stage. When planning <c>MAIN</c> and <paramref name="externalSlots" /> supplies a <c>LUMA</c> slot, that slot's width wins so the size variable agrees with <c>//!BIND LUMA</c>.</para>
    /// </param>
    /// <param name="lumaOutputHeight">
    ///     <para>亮度阶段最终输出高度（像素），规则同 <paramref name="lumaOutputWidth" />。</para>
    ///     <para>Final luma-stage output height in pixels; same rule as <paramref name="lumaOutputWidth" />.</para>
    /// </param>
    /// <param name="maxImageDimension">
    ///     <para>设备允许的最大 2D 图像边长（像素）；尺寸求值结果超出该值时剔除该 Pass。</para>
    ///     <para>Maximum 2D image dimension allowed by the device; a pass is dropped when an evaluated size exceeds it.</para>
    /// </param>
    /// <param name="externalSlots">
    ///     <para>阶段开始前已存在、可被 <c>//!BIND</c> 与尺寸变量引用的外部纹理槽；为 <see langword="null" /> 时只暴露当前阶段主槽。</para>
    ///     <para>External texture slots that already exist before the stage runs and are visible to <c>//!BIND</c> and size variables; when <see langword="null" /> only the current stage main slot is exposed.</para>
    /// </param>
    /// <param name="initialAccumulatedOffset">
    ///     <para>从上游脚本继承的累积偏移（阶段纹理像素）；本脚本的 <c>//!OFFSET</c> 在其基础上继续累积，<c>ALIGN</c> 会把它作为采样修正消费掉。</para>
    ///     <para>Accumulated offset inherited from upstream scripts in stage texels; this shader's <c>//!OFFSET</c> keeps accumulating on top of it, and <c>ALIGN</c> consumes it as a sampling correction.</para>
    /// </param>
    /// <returns>
    ///     <para>该阶段的建图结果；没有任何可执行 Pass 时 <see cref="HookGraphPlan.HasWork" /> 为 <see langword="false" />。</para>
    ///     <para>The stage plan; <see cref="HookGraphPlan.HasWork" /> is <see langword="false" /> when no pass remains executable.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="shader" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="shader" /> is <see langword="null" />.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>阶段不是 <c>LUMA</c> / <c>MAIN</c>，传入的尺寸或上限不是正数，或某个外部槽的名称、宽高非法。</para>
    ///     <para>The stage is neither <c>LUMA</c> nor <c>MAIN</c>, a size or limit is not positive, or an external slot has an illegal name, width, or height.</para>
    /// </exception>
    public static HookGraphPlan Plan(
        MpvHookShader shader, MpvHookStage stage,
        int outputWidth, int outputHeight, int nativeWidth, int nativeHeight,
        int stageInputWidth, int stageInputHeight,
        int lumaOutputWidth, int lumaOutputHeight,
        int maxImageDimension,
        IReadOnlyList<HookExternalSlot>? externalSlots = null,
        Vector2 initialAccumulatedOffset = default)
    {
        ArgumentNullException.ThrowIfNull(shader);

        if (stage is not (MpvHookStage.Luma or MpvHookStage.Main))
            throw new ArgumentOutOfRangeException(nameof(stage), stage, "只支持规划 LUMA 与 MAIN 阶段。");

        ValidatePositive(outputWidth, nameof(outputWidth));
        ValidatePositive(outputHeight, nameof(outputHeight));
        ValidatePositive(nativeWidth, nameof(nativeWidth));
        ValidatePositive(nativeHeight, nameof(nativeHeight));
        ValidatePositive(stageInputWidth, nameof(stageInputWidth));
        ValidatePositive(stageInputHeight, nameof(stageInputHeight));
        ValidatePositive(maxImageDimension, nameof(maxImageDimension));

        HookTextureEnvironment environment = new(stage, stageInputWidth, stageInputHeight, externalSlots);
        List<HookPlannedPass> passes = new();
        List<HookDiagnostic> diagnostics = new();
        List<int> whenPrunedPassIndices = new();
        Vector2 accumulatedOffset = initialAccumulatedOffset;

        for (int passIndex = 0; passIndex < shader.Passes.Count; passIndex++)
        {
            MpvHookPass pass = shader.Passes[passIndex];

            if (!DeclaresStage(pass, stage)) continue;

            // MAIN 阶段的 LUMA 指向外部纹理：尺寸变量 LUMA.w / LUMA.h 必须与 //!BIND LUMA 看到同一个槽尺寸，
            // 否则按 LUMA.w 计算输出尺寸的脚本会与绑定的纹理脱钩。环境里没有该槽时沿用调用方传入的亮度阶段尺寸。
            int contextLumaWidth  = lumaOutputWidth;
            int contextLumaHeight = lumaOutputHeight;
            if (stage == MpvHookStage.Main && environment.TryGetSize("LUMA", out int boundLumaWidth, out int boundLumaHeight))
            {
                contextLumaWidth  = boundLumaWidth;
                contextLumaHeight = boundLumaHeight;
            }

            HookEvaluationContext context = environment.CreateEvaluationContext(
                outputWidth, outputHeight, nativeWidth, nativeHeight,
                contextLumaWidth, contextLumaHeight, environment.CurrentWidth, environment.CurrentHeight);

            // //!WHEN 先于一切副作用求值：为假时跳过该 Pass，既不更新纹理环境也不改变累积偏移。
            // 这里单独记录索引：它是唯一一种"按条件合法跳过"的剪除，调用方据此区分条件跳过硬失败。
            if (!pass.WhenTokens.IsEmpty && !RpnEvaluator.EvaluateCondition(pass.WhenTokens.Span, in context))
            {
                whenPrunedPassIndices.Add(passIndex);
                continue;
            }

            int plannedWidth  = environment.CurrentWidth;
            int plannedHeight = environment.CurrentHeight;

            if (!pass.WidthTokens.IsEmpty)
            {
                double value = RpnEvaluator.Evaluate(pass.WidthTokens.Span, in context);
                if (!TryValidateExtent(value, maxImageDimension, out int width))
                {
                    diagnostics.Add(BuildSizeDiagnostic(shader, pass, passIndex, "WIDTH", pass.WidthExpression, value, maxImageDimension));
                    continue;
                }

                plannedWidth = width;
            }

            if (!pass.HeightTokens.IsEmpty)
            {
                double value = RpnEvaluator.Evaluate(pass.HeightTokens.Span, in context);
                if (!TryValidateExtent(value, maxImageDimension, out int height))
                {
                    diagnostics.Add(BuildSizeDiagnostic(shader, pass, passIndex, "HEIGHT", pass.HeightExpression, value, maxImageDimension));
                    continue;
                }

                plannedHeight = height;
            }

            if (!TryResolveBindings(pass, passIndex, shader, environment, diagnostics, out string[] bindings, out Vector4[] textureInfo))
                continue;

            // 执行图始终使用 RGBA16F 中间纹理，无法按 //!COMPONENTS 切换单/双通道格式；
            // 声明 1..3 个通道的脚本仍能运行，但输出通道数并非真正裁剪，必须让调用方看到这一点。
            if (pass.Components is > 0 and < 4)
            {
                diagnostics.Add(new HookDiagnostic(
                    HookDiagnosticSeverity.Warning,
                    $"//!COMPONENTS {pass.Components} 未按通道裁剪：执行图统一使用 RGBA16F，未使用的通道保持为 0",
                    shader.Name, passIndex, pass.LineNumber));
            }

            bool overwritesCurrentStage = HookTextureSlots.OverwritesCurrentStage(pass.SaveTarget, stage);

            Vector2 alignOffset = Vector2.Zero;
            if (pass.OffsetAlign && overwritesCurrentStage)
            {
                // ALIGN 用继承的累积偏移修正本 Pass 对当前槽的采样坐标，随后把累积偏移归零。
                alignOffset       = -accumulatedOffset;
                accumulatedOffset = Vector2.Zero;
            }
            else if (overwritesCurrentStage)
            {
                // 覆盖主槽即意味着输出尺寸可能变化：先把继承偏移换算到新的像素单位，再叠加本 Pass 声明的位移。
                // 旁路 //!SAVE 不改变主槽，因此不动累积偏移。
                float scaleX = environment.CurrentWidth > 0 ? (float)plannedWidth / environment.CurrentWidth : 1f;
                float scaleY = environment.CurrentHeight > 0 ? (float)plannedHeight / environment.CurrentHeight : 1f;
                accumulatedOffset = new Vector2(
                    accumulatedOffset.X * scaleX + (pass.HasOffset ? pass.OffsetX : 0f),
                    accumulatedOffset.Y * scaleY + (pass.HasOffset ? pass.OffsetY : 0f));
            }

            passes.Add(new HookPlannedPass(
                passIndex, pass.SaveTarget, overwritesCurrentStage, plannedWidth, plannedHeight,
                bindings, textureInfo, alignOffset));

            environment.SetSlot(pass.SaveTarget, plannedWidth, plannedHeight);
        }

        return new HookGraphPlan(
            stage, passes.ToArray(), diagnostics.ToArray(),
            environment.CurrentWidth, environment.CurrentHeight, accumulatedOffset,
            whenPrunedPassIndices.Count == 0 ? Array.Empty<int>() : whenPrunedPassIndices.ToArray());
    }

    /// <summary>
    ///     <para>把 <see cref="HookGraphPlan.Diagnostics" /> 与着色器加载期诊断合并成一个便于展示的序列。</para>
    ///     <para>Combines <see cref="HookGraphPlan.Diagnostics" /> with the shader's load-time diagnostics into one presentable sequence.</para>
    /// </summary>
    /// <param name="shader">
    ///     <para>已解析的着色器模型。</para>
    ///     <para>The parsed shader model.</para>
    /// </param>
    /// <param name="plans">
    ///     <para>需要合并建图期诊断的阶段计划。</para>
    ///     <para>Stage plans whose build-time diagnostics should be merged.</para>
    /// </param>
    /// <returns>
    ///     <para>加载期诊断在前、各阶段建图期诊断在后的合并序列。</para>
    ///     <para>The merged sequence with load-time diagnostics first, followed by each stage's build-time diagnostics.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="shader" /> 或 <paramref name="plans" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="shader" /> or <paramref name="plans" /> is <see langword="null" />.</para>
    /// </exception>
    public static HookDiagnostic[] MergeDiagnostics(MpvHookShader shader, params HookGraphPlan?[] plans)
    {
        ArgumentNullException.ThrowIfNull(shader);
        ArgumentNullException.ThrowIfNull(plans);

        int total = shader.Diagnostics.Count;
        for (int i = 0; i < plans.Length; i++)
        {
            if (plans[i] is not null) total += plans[i]!.Diagnostics.Count;
        }

        HookDiagnostic[] merged = new HookDiagnostic[total];
        int index = 0;

        for (int i = 0; i < shader.Diagnostics.Count; i++) merged[index++] = shader.Diagnostics[i];

        for (int i = 0; i < plans.Length; i++)
        {
            HookGraphPlan? plan = plans[i];
            if (plan is null) continue;

            for (int d = 0; d < plan.Diagnostics.Count; d++) merged[index++] = plan.Diagnostics[d];
        }

        return merged;
    }

    private static bool DeclaresStage(MpvHookPass pass, MpvHookStage stage)
    {
        for (int i = 0; i < pass.Stages.Count; i++)
        {
            if (pass.Stages[i] == stage) return true;
        }

        return false;
    }

    // 尺寸必须是有限值且落在 [1, maxImageDimension] 内，否则会把非法值传给 VkImage 创建。
    private static bool TryValidateExtent(double value, int maxImageDimension, out int extent)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 1.0 || value > maxImageDimension)
        {
            extent = 0;
            return false;
        }

        extent = checked((int)Math.Round(value, MidpointRounding.AwayFromZero));
        return extent >= 1;
    }

    private static bool TryResolveBindings(
        MpvHookPass pass, int passIndex, MpvHookShader shader, HookTextureEnvironment environment,
        List<HookDiagnostic> diagnostics, out string[] bindings, out Vector4[] textureInfo)
    {
        bindings    = Array.Empty<string>();
        textureInfo = Array.Empty<Vector4>();

        // 绑定必须全部在 Pass 执行前的纹理环境中存在；任一缺失即级联跳过，避免采样到未定义纹理。
        for (int i = 0; i < pass.Bindings.Count; i++)
        {
            if (environment.TryGetSize(pass.Bindings[i], out _, out _)) continue;

            diagnostics.Add(new HookDiagnostic(
                HookDiagnosticSeverity.Warning,
                $"//!BIND 引用的纹理 \"{pass.Bindings[i]}\" 在当前纹理环境中不存在，跳过该 Pass",
                shader.Name, passIndex, pass.LineNumber));
            return false;
        }

        bindings    = new string[pass.Bindings.Count];
        textureInfo = new Vector4[pass.Bindings.Count];

        for (int i = 0; i < pass.Bindings.Count; i++)
        {
            bindings[i] = pass.Bindings[i];
            environment.TryGetSize(pass.Bindings[i], out int width, out int height);

            textureInfo[i] = new Vector4(width, height,
                                         width > 0 ? 1f / width : 0f,
                                         height > 0 ? 1f / height : 0f);
        }

        return true;
    }

    private static HookDiagnostic BuildSizeDiagnostic(
        MpvHookShader shader, MpvHookPass pass, int passIndex,
        string directive, string? expression, double value, int maxImageDimension) =>
        new(HookDiagnosticSeverity.Error,
            string.Create(CultureInfo.InvariantCulture,
                          $"//!{directive} 表达式 \"{expression}\" 求值为 {value}，不在 [1, {maxImageDimension}] 内，跳过该 Pass"),
            shader.Name, passIndex, pass.LineNumber);

    private static void ValidatePositive(int value, string parameterName)
    {
        if (value < 1) throw new ArgumentOutOfRangeException(parameterName, value, "尺寸与上限必须为正。");
    }
}