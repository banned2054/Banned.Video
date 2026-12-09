using System.Numerics;

namespace Banned.Video.Core.Models;

/// <summary>
///     <para>建图期规划出的单个可执行 <c>.hook</c> Pass：输出尺寸、绑定及其尺寸、偏移语义与在源着色器中的索引。</para>
///     <para>A single executable <c>.hook</c> pass planned at graph-build time: output size, bindings with their sizes, offset semantics, and its index in the source shader.</para>
/// </summary>
/// <param name="PassIndex">
///     <para>该 Pass 在 <see cref="MpvHookShader.Passes" /> 中的索引。</para>
///     <para>Index of the pass in <see cref="MpvHookShader.Passes" />.</para>
/// </param>
/// <param name="SaveTarget">
///     <para><c>//!SAVE</c> 目标名。</para>
///     <para>The <c>//!SAVE</c> target name.</para>
/// </param>
/// <param name="OverwritesCurrentStage">
///     <para>该 Pass 的输出是否覆盖当前阶段主槽。</para>
///     <para>Whether the pass output overwrites the current stage main slot.</para>
/// </param>
/// <param name="OutputWidth">
///     <para>输出宽度（像素），已通过建图期尺寸校验。</para>
///     <para>Output width in pixels, already validated at graph-build time.</para>
/// </param>
/// <param name="OutputHeight">
///     <para>输出高度（像素），已通过建图期尺寸校验。</para>
///     <para>Output height in pixels, already validated at graph-build time.</para>
/// </param>
/// <param name="Bindings">
///     <para>该 Pass 实际绑定的纹理名，顺序与 <c>binding = 1..N</c> 一致。</para>
///     <para>Texture names actually bound by the pass, ordered to match <c>binding = 1..N</c>.</para>
/// </param>
/// <param name="BindingTextureInfo">
///     <para>与 <see cref="Bindings" /> 一一对应的 <c>uTexInfo</c> 数据：<c>xy</c> 为尺寸、<c>zw</c> 为尺寸倒数。</para>
///     <para><c>uTexInfo</c> data aligned with <see cref="Bindings" />: <c>xy</c> holds the size and <c>zw</c> its reciprocal.</para>
/// </param>
/// <param name="AlignOffset">
///     <para><c>//!OFFSET ALIGN</c> 为真时需要施加给当前槽采样坐标的负累积偏移（阶段纹理像素）；否则为 <see cref="Vector2.Zero" />。</para>
///     <para>The negated accumulated offset in stage texels to apply to the current-slot sampling coordinates when <c>//!OFFSET ALIGN</c> is set, otherwise <see cref="Vector2.Zero" />.</para>
/// </param>
public readonly record struct HookPlannedPass(
    int                             PassIndex,
    string                          SaveTarget,
    bool                            OverwritesCurrentStage,
    int                             OutputWidth,
    int                             OutputHeight,
    IReadOnlyList<string>           Bindings,
    IReadOnlyList<Vector4>          BindingTextureInfo,
    Vector2                         AlignOffset);

/// <summary>
///     <para>某个阶段的建图结果：可执行 Pass 序列、建图期诊断、阶段最终输出尺寸与累积偏移。</para>
///     <para>Graph-build result for one stage: the executable pass sequence, build-time diagnostics, the stage's final output size, and the accumulated offset.</para>
/// </summary>
/// <remarks>
///     <para>
///         <see cref="Passes" /> 只含通过 <c>//!WHEN</c>、尺寸校验与绑定校验的 Pass；被剔除的 Pass 在 <see cref="Diagnostics" />
///         中说明原因。没有可执行 Pass 时 <see cref="HasWork" /> 为 <see langword="false" />，调用方应完全跳过该阶段并保持直通。
///     </para>
///     <para>
///         <see cref="Passes" /> holds only passes that survived <c>//!WHEN</c>, size validation, and binding validation; removed
///         passes are explained in <see cref="Diagnostics" />. When no pass remains, <see cref="HasWork" /> is <see langword="false" />
///         and the caller must skip the stage entirely and stay on the pass-through path.
///     </para>
/// </remarks>
public sealed class HookGraphPlan
{
    internal HookGraphPlan(
        MpvHookStage stage, HookPlannedPass[] passes, HookDiagnostic[] diagnostics,
        int outputWidth, int outputHeight, Vector2 accumulatedOffset, int[] whenPrunedPassIndices)
    {
        Stage                 = stage;
        Passes                = passes;
        Diagnostics           = diagnostics;
        OutputWidth           = outputWidth;
        OutputHeight          = outputHeight;
        AccumulatedOffset     = accumulatedOffset;
        WhenPrunedPassIndices = whenPrunedPassIndices;
    }

    /// <summary>
    ///     <para>获取该计划所属的阶段。</para>
    ///     <para>Gets the stage this plan belongs to.</para>
    /// </summary>
    public MpvHookStage Stage { get; }

    /// <summary>
    ///     <para>获取按执行顺序排列的可执行 Pass。</para>
    ///     <para>Gets the executable passes in execution order.</para>
    /// </summary>
    public IReadOnlyList<HookPlannedPass> Passes { get; }

    /// <summary>
    ///     <para>获取建图期诊断；没有诊断时为空数组。</para>
    ///     <para>Gets the graph-build diagnostics, or an empty array when there are none.</para>
    /// </summary>
    public IReadOnlyList<HookDiagnostic> Diagnostics { get; }

    /// <summary>
    ///     <para>获取阶段最终输出宽度（像素）：最后一个有效覆盖主槽的 Pass 输出，没有覆盖时等于初始宽度。</para>
    ///     <para>Gets the stage's final output width in pixels: the last valid main-slot overwrite, or the initial width when nothing overwrote it.</para>
    /// </summary>
    public int OutputWidth { get; }

    /// <summary>
    ///     <para>获取阶段最终输出高度（像素）。</para>
    ///     <para>Gets the stage's final output height in pixels.</para>
    /// </summary>
    public int OutputHeight { get; }

    /// <summary>
    ///     <para>获取阶段累积偏移（阶段纹理像素），供 Stage 1 或 Stage 5 对齐使用。</para>
    ///     <para>Gets the stage's accumulated offset in stage texels, consumed by Stage 1 or Stage 5 for alignment.</para>
    /// </summary>
    public Vector2 AccumulatedOffset { get; }

    /// <summary>
    ///     <para>获取因 <c>//!WHEN</c> 求值为假而在建图期被剪除的 Pass 索引，按声明顺序排列；没有此类剪除时为空集合。</para>
    ///     <para>Gets the indexes of passes pruned at graph-build time because their <c>//!WHEN</c> evaluated to false, in declaration order, or an empty collection when there are none.</para>
    /// </summary>
    /// <remarks>
    ///     <para>本集合只反映 <c>//!WHEN</c> 求值为假这一种剪除原因；因尺寸非法或绑定缺失被剔除的 Pass 不出现在这里，其成因记录在 <see cref="Diagnostics" />。</para>
    ///     <para>This collection reflects only pruning caused by a false <c>//!WHEN</c>; passes dropped for an illegal size or a missing binding never appear here and are explained in <see cref="Diagnostics" />.</para>
    /// </remarks>
    public IReadOnlyList<int> WhenPrunedPassIndices { get; }

    /// <summary>
    ///     <para>获取是否存在需要执行的 Pass。</para>
    ///     <para>Gets whether any pass needs to execute.</para>
    /// </summary>
    public bool HasWork => Passes.Count > 0;
}