using Banned.Video.Core.Models;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>建图期按 <c>//!SAVE</c> 执行顺序维护的纹理环境快照：记录当前阶段主槽与命名旁路纹理的尺寸，供 <see cref="RpnEvaluator" /> 解析尺寸变量。</para>
///     <para>Texture environment snapshot maintained at graph-build time in <c>//!SAVE</c> execution order: it records the sizes of the current stage main slot and named side textures so <see cref="RpnEvaluator" /> can resolve size variables.</para>
/// </summary>
/// <remarks>
///     <para>
///         本类型只在建图期使用，不在每帧热路径：<see cref="SetSlot" /> 会分配名称字符串。名称按 <see cref="StringComparison.OrdinalIgnoreCase" />
///         匹配；<c>HOOKED</c> 与阶段主名始终解析到当前阶段主槽，与 <see cref="HookTextureSlots.OverwritesCurrentStage" /> 的判定一致。
///     </para>
///     <para>
///         This type is used at graph-build time only and never on the per-frame hot path: <see cref="SetSlot" /> allocates the name
///         string. Names match with <see cref="StringComparison.OrdinalIgnoreCase" />, and <c>HOOKED</c> plus the stage main name always
///         resolve to the current stage main slot, consistent with <see cref="HookTextureSlots.OverwritesCurrentStage" />.
///     </para>
/// </remarks>
public sealed class HookTextureEnvironment
{
    private readonly List<Entry> _named = new();

    /// <summary>
    ///     <para>使用当前阶段的初始主槽尺寸初始化纹理环境，并可预先登记阶段开始前已存在的纹理槽。</para>
    ///     <para>Initializes the texture environment with the initial main-slot size of the current stage and optionally pre-registers texture slots that already exist before the stage runs.</para>
    /// </summary>
    /// <param name="stage">
    ///     <para>正在构建执行序列的阶段；只接受 <see cref="MpvHookStage.Luma" /> 与 <see cref="MpvHookStage.Main" />。</para>
    ///     <para>The stage whose execution sequence is being built; only <see cref="MpvHookStage.Luma" /> and <see cref="MpvHookStage.Main" /> are accepted.</para>
    /// </param>
    /// <param name="width">
    ///     <para>当前阶段主槽初始宽度（像素），必须为正。</para>
    ///     <para>Initial width of the current stage main slot in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>当前阶段主槽初始高度（像素），必须为正。</para>
    ///     <para>Initial height of the current stage main slot in pixels; must be positive.</para>
    /// </param>
    /// <param name="externalSlots">
    ///     <para>阶段开始前已存在的外部纹理槽，按 <c>//!BIND</c> 名称登记；解析到当前阶段主槽的名称被忽略，同名槽以后出现者覆盖先出现者；为 <see langword="null" /> 或空时行为与仅传主槽尺寸一致。</para>
    ///     <para>External texture slots that already exist before the stage runs, registered under their <c>//!BIND</c> names; names resolving to the current stage main slot are ignored, and a repeated name replaces the earlier entry. When <see langword="null" /> or empty, behavior matches passing only the main-slot size.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>阶段不是 <c>LUMA</c> / <c>MAIN</c>，宽或高不是正数，或某个外部槽的名称、宽高非法。</para>
    ///     <para>The stage is neither <c>LUMA</c> nor <c>MAIN</c>, the width or height is not positive, or an external slot has an illegal name, width, or height.</para>
    /// </exception>
    public HookTextureEnvironment(
        MpvHookStage stage, int width, int height,
        IReadOnlyList<HookExternalSlot>? externalSlots = null)
    {
        if (stage is not (MpvHookStage.Luma or MpvHookStage.Main))
            throw new ArgumentOutOfRangeException(nameof(stage), stage, "只支持 LUMA 与 MAIN 阶段。");

        if (width < 1) throw new ArgumentOutOfRangeException(nameof(width), width, "主槽宽度必须为正。");
        if (height < 1) throw new ArgumentOutOfRangeException(nameof(height), height, "主槽高度必须为正。");

        Stage         = stage;
        CurrentWidth  = width;
        CurrentHeight = height;

        if (externalSlots is null) return;

        for (int i = 0; i < externalSlots.Count; i++)
        {
            HookExternalSlot slot = externalSlots[i];
            if (string.IsNullOrEmpty(slot.Name))
                throw new ArgumentOutOfRangeException(nameof(externalSlots), slot.Name, "外部纹理槽名称不能为空。");
            if (slot.Width < 1)
                throw new ArgumentOutOfRangeException(nameof(externalSlots), slot.Width, "外部纹理槽宽度必须为正。");
            if (slot.Height < 1)
                throw new ArgumentOutOfRangeException(nameof(externalSlots), slot.Height, "外部纹理槽高度必须为正。");

            // 主槽尺寸只能由构造参数决定：外部槽即使与主槽同名也不得改写它，直接丢弃该条。
            if (HookTextureSlots.OverwritesCurrentStage(slot.Name, stage)) continue;

            SetSlot(slot.Name, slot.Width, slot.Height);
        }
    }

    /// <summary>
    ///     <para>获取纹理环境所属的阶段。</para>
    ///     <para>Gets the stage this environment belongs to.</para>
    /// </summary>
    public MpvHookStage Stage { get; }

    /// <summary>
    ///     <para>获取当前阶段主槽宽度（像素）。</para>
    ///     <para>Gets the current stage main slot width in pixels.</para>
    /// </summary>
    public int CurrentWidth { get; private set; }

    /// <summary>
    ///     <para>获取当前阶段主槽高度（像素）。</para>
    ///     <para>Gets the current stage main slot height in pixels.</para>
    /// </summary>
    public int CurrentHeight { get; private set; }

    /// <summary>
    ///     <para>获取命名旁路纹理数量。</para>
    ///     <para>Gets the number of named side textures.</para>
    /// </summary>
    public int NamedTextureCount => _named.Count;

    /// <summary>
    ///     <para>把一次 <c>//!SAVE</c> 的结果写入环境：覆盖当前阶段主槽时更新主槽尺寸，否则登记或更新同名旁路纹理。</para>
    ///     <para>Records the result of one <c>//!SAVE</c>: overwriting the current stage main slot updates its size, otherwise the same-named side texture is added or updated.</para>
    /// </summary>
    /// <param name="saveTarget">
    ///     <para><c>//!SAVE</c> 目标名。</para>
    ///     <para>The <c>//!SAVE</c> target name.</para>
    /// </param>
    /// <param name="width">
    ///     <para>该 Pass 输出的宽度（像素），必须为正。</para>
    ///     <para>Output width of the pass in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>该 Pass 输出的高度（像素），必须为正。</para>
    ///     <para>Output height of the pass in pixels; must be positive.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽或高不是正数。</para>
    ///     <para>The width or height is not positive.</para>
    /// </exception>
    public void SetSlot(ReadOnlySpan<char> saveTarget, int width, int height)
    {
        if (width < 1) throw new ArgumentOutOfRangeException(nameof(width), width, "纹理宽度必须为正。");
        if (height < 1) throw new ArgumentOutOfRangeException(nameof(height), height, "纹理高度必须为正。");

        if (HookTextureSlots.OverwritesCurrentStage(saveTarget, Stage))
        {
            CurrentWidth  = width;
            CurrentHeight = height;
            return;
        }

        string name = new(saveTarget);

        for (int i = 0; i < _named.Count; i++)
        {
            if (!string.Equals(_named[i].Name, name, StringComparison.OrdinalIgnoreCase)) continue;

            _named[i] = new Entry(name, width, height);
            return;
        }

        _named.Add(new Entry(name, width, height));
    }

    /// <summary>
    ///     <para>查询纹理尺寸：<c>HOOKED</c> 与阶段主名返回主槽尺寸，其余名称按旁路纹理查找。</para>
    ///     <para>Looks up a texture size: <c>HOOKED</c> and the stage main name return the main-slot size, while other names are resolved as side textures.</para>
    /// </summary>
    /// <param name="textureName">
    ///     <para>待查询的纹理名。</para>
    ///     <para>Texture name to look up.</para>
    /// </param>
    /// <param name="width">
    ///     <para>找到时的宽度（像素）。</para>
    ///     <para>Width in pixels when found.</para>
    /// </param>
    /// <param name="height">
    ///     <para>找到时的高度（像素）。</para>
    ///     <para>Height in pixels when found.</para>
    /// </param>
    /// <returns>
    ///     <para>找到该名称时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the name was found.</para>
    /// </returns>
    public bool TryGetSize(ReadOnlySpan<char> textureName, out int width, out int height)
    {
        if (HookTextureSlots.OverwritesCurrentStage(textureName, Stage))
        {
            width  = CurrentWidth;
            height = CurrentHeight;
            return true;
        }

        for (int i = 0; i < _named.Count; i++)
        {
            if (!_named[i].Name.AsSpan().Equals(textureName, StringComparison.OrdinalIgnoreCase)) continue;

            width  = _named[i].Width;
            height = _named[i].Height;
            return true;
        }

        width  = 0;
        height = 0;
        return false;
    }

    /// <summary>
    ///     <para>按当前环境构造 <see cref="HookEvaluationContext" />，把命名纹理查询接到本类型。</para>
    ///     <para>Builds a <see cref="HookEvaluationContext" /> from the current environment, wiring the named-texture lookup to this instance.</para>
    /// </summary>
    /// <param name="outputWidth">
    ///     <para>最终输出宽度（像素）。</para>
    ///     <para>Final output width in pixels.</para>
    /// </param>
    /// <param name="outputHeight">
    ///     <para>最终输出高度（像素）。</para>
    ///     <para>Final output height in pixels.</para>
    /// </param>
    /// <param name="nativeWidth">
    ///     <para>原始视频帧宽度（像素）。</para>
    ///     <para>Native decoded frame width in pixels.</para>
    /// </param>
    /// <param name="nativeHeight">
    ///     <para>原始视频帧高度（像素）。</para>
    ///     <para>Native decoded frame height in pixels.</para>
    /// </param>
    /// <param name="lumaWidth">
    ///     <para>亮度阶段最终输出宽度（像素）。</para>
    ///     <para>Final luma-stage output width in pixels.</para>
    /// </param>
    /// <param name="lumaHeight">
    ///     <para>亮度阶段最终输出高度（像素）。</para>
    ///     <para>Final luma-stage output height in pixels.</para>
    /// </param>
    /// <param name="mainWidth">
    ///     <para>主图像阶段最终输出宽度（像素）。</para>
    ///     <para>Final main-stage output width in pixels.</para>
    /// </param>
    /// <param name="mainHeight">
    ///     <para>主图像阶段最终输出高度（像素）。</para>
    ///     <para>Final main-stage output height in pixels.</para>
    /// </param>
    /// <returns>
    ///     <para>可直接传给 <see cref="RpnEvaluator.Evaluate" /> 的求值上下文。</para>
    ///     <para>An evaluation context ready for <see cref="RpnEvaluator.Evaluate" />.</para>
    /// </returns>
    public HookEvaluationContext CreateEvaluationContext(
        int outputWidth, int outputHeight, int nativeWidth, int nativeHeight,
        int lumaWidth, int lumaHeight, int mainWidth, int mainHeight) =>
        new(outputWidth, outputHeight, nativeWidth, nativeHeight,
            CurrentWidth, CurrentHeight, lumaWidth, lumaHeight, mainWidth, mainHeight)
        {
            NamedTextureSizes = LookupNamed,
        };

    private bool LookupNamed(ReadOnlySpan<char> textureName, out int width, out int height) =>
        TryGetSize(textureName, out width, out height);

    private readonly record struct Entry(string Name, int Width, int Height);
}