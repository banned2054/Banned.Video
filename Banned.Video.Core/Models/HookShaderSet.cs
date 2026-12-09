namespace Banned.Video.Core.Models;

/// <summary>
///     <para>不可变的外部 mpv <c>.hook</c> 着色器快照：按加载顺序保存着色器引用，并携带仅在内容变化时递增的世代号。</para>
///     <para>Immutable snapshot of external mpv <c>.hook</c> shaders: it keeps the shader references in load order together with a generation that increments only when the content changes.</para>
/// </summary>
/// <remarks>
///     <para>
///         快照本身不可变，<see cref="With" /> 在内容（引用序列）未变化时返回同一实例，因此渲染线程可以无锁读取，
///         也可以只比较引用判断是否需要重建渲染图。构造时复制传入序列，不保留调用方集合。
///     </para>
///     <para>
///         The snapshot is immutable and <see cref="With" /> returns the same instance when the content (the reference sequence)
///         is unchanged, so the rendering thread can read it without locking and compare references to decide whether the render
///         graph must be rebuilt. The constructor copies the incoming sequence and never retains the caller's collection.
///     </para>
/// </remarks>
public sealed class HookShaderSet
{
    /// <summary>
    ///     <para>不含任何着色器的空快照，世代号为 <c>0</c>。</para>
    ///     <para>Empty snapshot without shaders, with generation <c>0</c>.</para>
    /// </summary>
    public static HookShaderSet Empty { get; } = new(Array.Empty<MpvHookShader>(), 0);

    private HookShaderSet(MpvHookShader[] shaders, int generation)
    {
        // 用只读包装隔离内部数组：直接暴露数组会让调用方强制转换回 MpvHookShader[] 后改写元素，
        // 使已发布快照在世代号不变的情况下改变内容，渲染器的失效判定随之失效。
        Shaders    = Array.AsReadOnly(shaders);
        Generation = generation;
    }

    /// <summary>
    ///     <para>获取按加载顺序排列的着色器引用；没有着色器时为空集合。</para>
    ///     <para>Gets the shader references in load order, or an empty collection when there are none.</para>
    /// </summary>
    public IReadOnlyList<MpvHookShader> Shaders { get; }

    /// <summary>
    ///     <para>获取快照世代号；内容未变化时保持不变。</para>
    ///     <para>Gets the snapshot generation, which stays unchanged while the content does not change.</para>
    /// </summary>
    public int Generation { get; }

    /// <summary>
    ///     <para>返回包含指定着色器序列的新快照；引用序列与当前快照完全相同时直接返回当前实例。</para>
    ///     <para>Returns a new snapshot holding the given shader sequence, or the current instance when the reference sequence is identical.</para>
    /// </summary>
    /// <param name="shaders">
    ///     <para>新的着色器序列；方法复制其引用，不保留集合本身。</para>
    ///     <para>The new shader sequence; the method copies its references and never retains the collection.</para>
    /// </param>
    /// <returns>
    ///     <para>内容变化时为新快照，否则为当前实例。</para>
    ///     <para>A new snapshot when the content changed, otherwise the current instance.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="shaders" /> 为 <see langword="null" /> 或包含 <see langword="null" /> 元素。</para>
    ///     <para><paramref name="shaders" /> is <see langword="null" /> or contains a <see langword="null" /> element.</para>
    /// </exception>
    public HookShaderSet With(IReadOnlyList<MpvHookShader> shaders)
    {
        ArgumentNullException.ThrowIfNull(shaders);

        if (SameShaders(Shaders, shaders)) return this;

        MpvHookShader[] snapshot = new MpvHookShader[shaders.Count];
        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i] = shaders[i] ?? throw new ArgumentNullException(nameof(shaders), "着色器序列不能包含 null 元素。");
        }

        return new HookShaderSet(snapshot, Generation + 1);
    }

    private static bool SameShaders(IReadOnlyList<MpvHookShader> current, IReadOnlyList<MpvHookShader> requested)
    {
        if (current.Count != requested.Count) return false;

        for (int i = 0; i < current.Count; i++)
        {
            if (!ReferenceEquals(current[i], requested[i])) return false;
        }

        return true;
    }
}