namespace Banned.Video.Core.Models;

/// <summary>
///     <para>mpv <c>.hook</c> 渲染图执行期使用的纹理槽种类。</para>
///     <para>Kinds of texture slots used while executing an mpv <c>.hook</c> render graph.</para>
/// </summary>
public enum HookTextureSlotKind
{
    /// <summary>
    ///     <para>当前阶段主槽：<c>HOOKED</c> 与阶段主名（<c>LUMA</c> 或 <c>MAIN</c>）共同指向它。</para>
    ///     <para>Current stage main slot shared by <c>HOOKED</c> and the stage main name (<c>LUMA</c> or <c>MAIN</c>).</para>
    /// </summary>
    CurrentStage = 0,

    /// <summary>
    ///     <para>由 <c>//!SAVE</c> 产生的命名旁路纹理。</para>
    ///     <para>A named side texture produced by <c>//!SAVE</c>.</para>
    /// </summary>
    Named = 1,
}

/// <summary>
///     <para>解析 <c>//!SAVE</c> 目标在给定阶段下指向的槽：命中当前阶段主槽还是旁路命名纹理。</para>
///     <para>Resolves which slot a <c>//!SAVE</c> target points at for a given stage: the current stage main slot or a side named texture.</para>
/// </summary>
/// <remarks>
///     <para>
///         覆盖判定必须按槽而不是按字符串比较：<c>"HOOKED"</c>、<c>"LUMA"</c>（在 <see cref="MpvHookStage.Luma" /> 阶段）与
///         <c>"MAIN"</c>（在 <see cref="MpvHookStage.Main" /> 阶段）都指向当前阶段主槽，其余名称属于旁路纹理。
///         名称按大小写不敏感匹配，与 <c>//!HOOK</c> 阶段名的匹配约定一致。
///     </para>
///     <para>
///         Overwrite detection must work on slots rather than string comparison: <c>"HOOKED"</c>, <c>"LUMA"</c> (during
///         <see cref="MpvHookStage.Luma" />), and <c>"MAIN"</c> (during <see cref="MpvHookStage.Main" />) all address the current
///         stage main slot, while every other name is a side texture. Names match case-insensitively, consistent with the
///         <c>//!HOOK</c> stage-name convention.
///     </para>
/// </remarks>
public static class HookTextureSlots
{
    /// <summary>
    ///     <para>判断 <c>//!SAVE</c> 目标是否覆盖当前阶段主槽。</para>
    ///     <para>Determines whether a <c>//!SAVE</c> target overwrites the current stage main slot.</para>
    /// </summary>
    /// <param name="saveTarget">
    ///     <para><c>//!SAVE</c> 目标名；未声明时解析器给出 <c>HOOKED</c>。</para>
    ///     <para>The <c>//!SAVE</c> target name; the parser supplies <c>HOOKED</c> when undeclared.</para>
    /// </param>
    /// <param name="stage">
    ///     <para>当前正在执行的阶段。</para>
    ///     <para>The stage currently being executed.</para>
    /// </param>
    /// <returns>
    ///     <para>覆盖当前阶段主槽时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the current stage main slot is overwritten.</para>
    /// </returns>
    public static bool OverwritesCurrentStage(ReadOnlySpan<char> saveTarget, MpvHookStage stage)
    {
        if (saveTarget.Equals("HOOKED", StringComparison.OrdinalIgnoreCase)) return true;

        if (stage == MpvHookStage.Luma) return saveTarget.Equals("LUMA", StringComparison.OrdinalIgnoreCase);
        if (stage == MpvHookStage.Main) return saveTarget.Equals("MAIN", StringComparison.OrdinalIgnoreCase);

        return false;
    }
}