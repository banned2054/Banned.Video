namespace Banned.Video.Core.Models;

/// <summary>
///     <para>mpv <c>.hook</c> 着色器 Pass 的挂接阶段。</para>
///     <para>Hook stage at which an mpv <c>.hook</c> shader pass attaches.</para>
/// </summary>
public enum MpvHookStage
{
    /// <summary>
    ///     <para>未识别或未声明的阶段。</para>
    ///     <para>Unrecognized or undeclared stage.</para>
    /// </summary>
    Unknown = 0,

    /// <summary>
    ///     <para>亮度平面阶段，位于 YUV 转 RGB 矩阵之前。</para>
    ///     <para>Luma plane stage executed before the YUV-to-RGB matrix.</para>
    /// </summary>
    Luma = 1,

    /// <summary>
    ///     <para>主图像阶段（RGB 域），位于 YUV 转 RGB 与去色带之后。</para>
    ///     <para>Main image stage (RGB domain) executed after YUV-to-RGB conversion and Deband.</para>
    /// </summary>
    Main = 2,

    /// <summary>
    ///     <para>色度平面阶段；当前管线不提供该阶段执行点。</para>
    ///     <para>Chroma plane stage; the current pipeline exposes no execution point for it.</para>
    /// </summary>
    Chroma = 3,

    /// <summary>
    ///     <para>解码后的原生图像阶段；当前管线不提供该阶段执行点。</para>
    ///     <para>Decoded native image stage; the current pipeline exposes no execution point for it.</para>
    /// </summary>
    Native = 4,

    /// <summary>
    ///     <para>最终输出阶段（缩放之后）；当前管线不提供该阶段执行点。</para>
    ///     <para>Final output stage after scaling; the current pipeline exposes no execution point for it.</para>
    /// </summary>
    Output = 5,
}

/// <summary>
///     <para>逆波兰表达式记号的种类。</para>
///     <para>Kind of a reverse Polish notation token.</para>
/// </summary>
public enum RpnTokenKind
{
    /// <summary>
    ///     <para>数值字面量。</para>
    ///     <para>Numeric literal.</para>
    /// </summary>
    Number = 0,

    /// <summary>
    ///     <para>纹理尺寸变量，例如 <c>HOOKED.w</c>。</para>
    ///     <para>Texture size variable, such as <c>HOOKED.w</c>.</para>
    /// </summary>
    Variable = 1,

    /// <summary>
    ///     <para>运算符、数学函数或栈操作。</para>
    ///     <para>Operator, math function, or stack operation.</para>
    /// </summary>
    Operator = 2,
}

/// <summary>
///     <para>逆波兰表达式支持的运算符、数学函数与栈操作。</para>
///     <para>Operators, math functions, and stack operations supported by the reverse Polish notation evaluator.</para>
/// </summary>
public enum RpnOperator
{
    /// <summary>
    ///     <para>加法。</para>
    ///     <para>Addition.</para>
    /// </summary>
    Add = 0,

    /// <summary>
    ///     <para>减法。</para>
    ///     <para>Subtraction.</para>
    /// </summary>
    Subtract = 1,

    /// <summary>
    ///     <para>乘法。</para>
    ///     <para>Multiplication.</para>
    /// </summary>
    Multiply = 2,

    /// <summary>
    ///     <para>除法。</para>
    ///     <para>Division.</para>
    /// </summary>
    Divide = 3,

    /// <summary>
    ///     <para>取余。</para>
    ///     <para>Remainder.</para>
    /// </summary>
    Modulo = 4,

    /// <summary>
    ///     <para>幂运算。</para>
    ///     <para>Power.</para>
    /// </summary>
    Pow = 5,

    /// <summary>
    ///     <para>平方根。</para>
    ///     <para>Square root.</para>
    /// </summary>
    Sqrt = 6,

    /// <summary>
    ///     <para>自然指数。</para>
    ///     <para>Natural exponential.</para>
    /// </summary>
    Exp = 7,

    /// <summary>
    ///     <para>自然对数。</para>
    ///     <para>Natural logarithm.</para>
    /// </summary>
    Log = 8,

    /// <summary>
    ///     <para>绝对值。</para>
    ///     <para>Absolute value.</para>
    /// </summary>
    Abs = 9,

    /// <summary>
    ///     <para>向下取整。</para>
    ///     <para>Round towards negative infinity.</para>
    /// </summary>
    Floor = 10,

    /// <summary>
    ///     <para>向上取整。</para>
    ///     <para>Round towards positive infinity.</para>
    /// </summary>
    Ceil = 11,

    /// <summary>
    ///     <para>就近取整。</para>
    ///     <para>Round to nearest.</para>
    /// </summary>
    Round = 12,

    /// <summary>
    ///     <para>二元最小值。</para>
    ///     <para>Binary minimum.</para>
    /// </summary>
    Min = 13,

    /// <summary>
    ///     <para>二元最大值。</para>
    ///     <para>Binary maximum.</para>
    /// </summary>
    Max = 14,

    /// <summary>
    ///     <para>三元夹取 <c>clamp(x, min, max)</c>。</para>
    ///     <para>Ternary clamp <c>clamp(x, min, max)</c>.</para>
    /// </summary>
    Clamp = 15,

    /// <summary>
    ///     <para>三元插值 <c>mix(x, y, a)</c>。</para>
    ///     <para>Ternary interpolation <c>mix(x, y, a)</c>.</para>
    /// </summary>
    Mix = 16,

    /// <summary>
    ///     <para>二元阶跃 <c>step(edge, x)</c>。</para>
    ///     <para>Binary step <c>step(edge, x)</c>.</para>
    /// </summary>
    Step = 17,

    /// <summary>
    ///     <para>三元平滑阶跃 <c>smoothstep(e0, e1, x)</c>。</para>
    ///     <para>Ternary smooth step <c>smoothstep(e0, e1, x)</c>.</para>
    /// </summary>
    SmoothStep = 18,

    /// <summary>
    ///     <para>正弦。</para>
    ///     <para>Sine.</para>
    /// </summary>
    Sin = 19,

    /// <summary>
    ///     <para>余弦。</para>
    ///     <para>Cosine.</para>
    /// </summary>
    Cos = 20,

    /// <summary>
    ///     <para>正切。</para>
    ///     <para>Tangent.</para>
    /// </summary>
    Tan = 21,

    /// <summary>
    ///     <para>大于比较，真为 <c>1</c>、假为 <c>0</c>。</para>
    ///     <para>Greater-than comparison yielding <c>1</c> for true and <c>0</c> for false.</para>
    /// </summary>
    Greater = 22,

    /// <summary>
    ///     <para>小于比较，真为 <c>1</c>、假为 <c>0</c>。</para>
    ///     <para>Less-than comparison yielding <c>1</c> for true and <c>0</c> for false.</para>
    /// </summary>
    Less = 23,

    /// <summary>
    ///     <para>大于等于比较，真为 <c>1</c>、假为 <c>0</c>。</para>
    ///     <para>Greater-or-equal comparison yielding <c>1</c> for true and <c>0</c> for false.</para>
    /// </summary>
    GreaterOrEqual = 24,

    /// <summary>
    ///     <para>小于等于比较，真为 <c>1</c>、假为 <c>0</c>。</para>
    ///     <para>Less-or-equal comparison yielding <c>1</c> for true and <c>0</c> for false.</para>
    /// </summary>
    LessOrEqual = 25,

    /// <summary>
    ///     <para>相等比较，真为 <c>1</c>、假为 <c>0</c>。</para>
    ///     <para>Equality comparison yielding <c>1</c> for true and <c>0</c> for false.</para>
    /// </summary>
    Equal = 26,

    /// <summary>
    ///     <para>不等比较，真为 <c>1</c>、假为 <c>0</c>。</para>
    ///     <para>Inequality comparison yielding <c>1</c> for true and <c>0</c> for false.</para>
    /// </summary>
    NotEqual = 27,

    /// <summary>
    ///     <para>逻辑非（一元）：输入为零得 <c>1</c>，否则得 <c>0</c>。</para>
    ///     <para>Logical negation (unary): yields <c>1</c> for a zero input and <c>0</c> otherwise.</para>
    /// </summary>
    Not = 28,

    /// <summary>
    ///     <para>逻辑与（二元）：两者非零得 <c>1</c>。</para>
    ///     <para>Logical conjunction (binary): yields <c>1</c> when both operands are non-zero.</para>
    /// </summary>
    And = 29,

    /// <summary>
    ///     <para>逻辑或（二元）：任一非零得 <c>1</c>。</para>
    ///     <para>Logical disjunction (binary): yields <c>1</c> when either operand is non-zero.</para>
    /// </summary>
    Or = 30,

    /// <summary>
    ///     <para>逻辑异或（二元）：仅一个非零得 <c>1</c>。</para>
    ///     <para>Logical exclusive or (binary): yields <c>1</c> when exactly one operand is non-zero.</para>
    /// </summary>
    Xor = 31,

    /// <summary>
    ///     <para>复制栈顶元素。</para>
    ///     <para>Duplicates the top of the stack.</para>
    /// </summary>
    Duplicate = 32,

    /// <summary>
    ///     <para>交换栈顶两个元素。</para>
    ///     <para>Exchanges the top two stack elements.</para>
    /// </summary>
    Exchange = 33,

    /// <summary>
    ///     <para>弹出栈顶元素。</para>
    ///     <para>Pops the top of the stack.</para>
    /// </summary>
    Pop = 34,
}

/// <summary>
///     <para>纹理尺寸变量所属的纹理槽；<see cref="Named" /> 表示按 <c>//!SAVE</c> 名称查询的命名纹理。</para>
///     <para>Texture slot a size variable refers to; <see cref="Named" /> denotes a named texture resolved by its <c>//!SAVE</c> name.</para>
/// </summary>
public enum HookSizeVariable
{
    /// <summary>
    ///     <para>建图期无法确定的变量（例如 <c>frame</c> 或 <c>random</c>），求值为 <c>0.0</c>。</para>
    ///     <para>Variable that cannot be determined at graph-build time (such as <c>frame</c> or <c>random</c>), evaluating to <c>0.0</c>.</para>
    /// </summary>
    Undefined = 0,

    /// <summary>
    ///     <para><c>OUTPUT</c>：最终输出尺寸。</para>
    ///     <para><c>OUTPUT</c>: final output size.</para>
    /// </summary>
    Output = 1,

    /// <summary>
    ///     <para><c>NATIVE</c>：解码后的原始视频帧尺寸。</para>
    ///     <para><c>NATIVE</c>: native decoded video frame size.</para>
    /// </summary>
    Native = 2,

    /// <summary>
    ///     <para><c>HOOKED</c>：当前阶段主纹理尺寸。</para>
    ///     <para><c>HOOKED</c>: size of the current stage main texture.</para>
    /// </summary>
    Hooked = 3,

    /// <summary>
    ///     <para><c>LUMA</c>：亮度阶段最终输出尺寸。</para>
    ///     <para><c>LUMA</c>: final output size of the luma stage.</para>
    /// </summary>
    Luma = 4,

    /// <summary>
    ///     <para><c>MAIN</c>：主图像阶段最终输出尺寸。</para>
    ///     <para><c>MAIN</c>: final output size of the main stage.</para>
    /// </summary>
    Main = 5,

    /// <summary>
    ///     <para>按名称查询的纹理（同阶段先前 <c>//!SAVE</c> 产生的命名纹理）。</para>
    ///     <para>Texture resolved by name (a named texture produced by an earlier <c>//!SAVE</c> in the same stage).</para>
    /// </summary>
    Named = 6,
}

/// <summary>
///     <para>逆波兰表达式的单个记号：数值字面量、纹理尺寸变量或运算符。</para>
///     <para>A single reverse Polish notation token: a numeric literal, a texture size variable, or an operator.</para>
/// </summary>
/// <param name="Kind">
///     <para>记号种类，决定其余字段中哪些有效。</para>
///     <para>Token kind deciding which of the remaining fields are meaningful.</para>
/// </param>
/// <param name="Operator">
///     <para><see cref="RpnTokenKind.Operator" /> 时的运算符。</para>
///     <para>Operator when <see cref="Kind" /> is <see cref="RpnTokenKind.Operator" />.</para>
/// </param>
/// <param name="Variable">
///     <para><see cref="RpnTokenKind.Variable" /> 时的纹理槽。</para>
///     <para>Texture slot when <see cref="Kind" /> is <see cref="RpnTokenKind.Variable" />.</para>
/// </param>
/// <param name="IsHeight">
///     <para><see cref="RpnTokenKind.Variable" /> 时是否为高度（<c>.h</c> 或 <c>.height</c>）查询。</para>
///     <para>Whether the variable queries height (<c>.h</c> or <c>.height</c>) when <see cref="Kind" /> is <see cref="RpnTokenKind.Variable" />.</para>
/// </param>
/// <param name="Number">
///     <para><see cref="RpnTokenKind.Number" /> 时的字面量数值。</para>
///     <para>Literal value when <see cref="Kind" /> is <see cref="RpnTokenKind.Number" />.</para>
/// </param>
/// <param name="TextureName">
///     <para><see cref="HookSizeVariable.Named" /> 时按名称查询的纹理名；其他情况为 <see langword="null" />。</para>
///     <para>Texture name resolved by name for <see cref="HookSizeVariable.Named" />, otherwise <see langword="null" />.</para>
/// </param>
public readonly record struct RpnToken(
    RpnTokenKind     Kind,
    RpnOperator      Operator,
    HookSizeVariable Variable,
    bool             IsHeight,
    double           Number,
    string?          TextureName)
{
    /// <summary>
    ///     <para>创建一个数值字面量记号。</para>
    ///     <para>Creates a numeric literal token.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>字面量数值。</para>
    ///     <para>Literal value.</para>
    /// </param>
    /// <returns>
    ///     <para>新的数值记号。</para>
    ///     <para>A new numeric token.</para>
    /// </returns>
    public static RpnToken CreateNumber(double value) =>
        new(RpnTokenKind.Number, default, HookSizeVariable.Undefined, false, value, null);

    /// <summary>
    ///     <para>创建一个纹理尺寸变量记号。</para>
    ///     <para>Creates a texture size variable token.</para>
    /// </summary>
    /// <param name="variable">
    ///     <para>纹理槽。</para>
    ///     <para>Texture slot.</para>
    /// </param>
    /// <param name="isHeight">
    ///     <para>是否为高度查询；<see langword="false" /> 表示宽度查询。</para>
    ///     <para>Whether this queries height; <see langword="false" /> queries width.</para>
    /// </param>
    /// <param name="textureName">
    ///     <para><see cref="HookSizeVariable.Named" /> 时的纹理名，其他槽传 <see langword="null" />。</para>
    ///     <para>Texture name for <see cref="HookSizeVariable.Named" />, <see langword="null" /> for other slots.</para>
    /// </param>
    /// <returns>
    ///     <para>新的变量记号。</para>
    ///     <para>A new variable token.</para>
    /// </returns>
    public static RpnToken CreateVariable(HookSizeVariable variable, bool isHeight, string? textureName = null) =>
        new(RpnTokenKind.Variable, default, variable, isHeight, 0.0, textureName);

    /// <summary>
    ///     <para>创建一个运算符记号。</para>
    ///     <para>Creates an operator token.</para>
    /// </summary>
    /// <param name="op">
    ///     <para>运算符、数学函数或栈操作。</para>
    ///     <para>Operator, math function, or stack operation.</para>
    /// </param>
    /// <returns>
    ///     <para>新的运算符记号。</para>
    ///     <para>A new operator token.</para>
    /// </returns>
    public static RpnToken CreateOperator(RpnOperator op) =>
        new(RpnTokenKind.Operator, op, HookSizeVariable.Undefined, false, 0.0, null);
}

/// <summary>
///     <para>按名称查询纹理尺寸的回调；名称区分大小写，未定义时返回 <see langword="false" />。</para>
///     <para>Callback resolving texture sizes by name; names are case-sensitive and undefined names return <see langword="false" />.</para>
/// </summary>
/// <param name="textureName">
///     <para>待查询的纹理名（例如 <c>HOOKED</c> 或 <c>TMP</c>）。</para>
///     <para>Texture name to resolve (for example <c>HOOKED</c> or <c>TMP</c>).</para>
/// </param>
/// <param name="width">
///     <para>找到时的纹理宽度（像素）。</para>
///     <para>Texture width in pixels when found.</para>
/// </param>
/// <param name="height">
///     <para>找到时的纹理高度（像素）。</para>
///     <para>Texture height in pixels when found.</para>
/// </param>
/// <returns>
///     <para>找到该名称时为 <see langword="true" />。</para>
///     <para><see langword="true" /> when the name was found.</para>
/// </returns>
public delegate bool HookTextureSizeLookup(ReadOnlySpan<char> textureName, out int width, out int height);

/// <summary>
///     <para>逆波兰表达式求值期的建图上下文：向求值器提供 <c>OUTPUT</c>、<c>NATIVE</c>、<c>HOOKED</c>、<c>LUMA</c>、<c>MAIN</c> 与命名纹理的尺寸。</para>
///     <para>Graph-build evaluation context for reverse Polish expressions: provides the sizes of <c>OUTPUT</c>, <c>NATIVE</c>, <c>HOOKED</c>, <c>LUMA</c>, <c>MAIN</c>, and named textures.</para>
/// </summary>
/// <param name="OutputWidth">
///     <para><c>OUTPUT</c> 宽度（像素）。</para>
///     <para><c>OUTPUT</c> width in pixels.</para>
/// </param>
/// <param name="OutputHeight">
///     <para><c>OUTPUT</c> 高度（像素）。</para>
///     <para><c>OUTPUT</c> height in pixels.</para>
/// </param>
/// <param name="NativeWidth">
///     <para><c>NATIVE</c> 宽度（像素），即未缩放的原始视频帧宽度。</para>
///     <para><c>NATIVE</c> width in pixels, that is the unscaled source video frame width.</para>
/// </param>
/// <param name="NativeHeight">
///     <para><c>NATIVE</c> 高度（像素）。</para>
///     <para><c>NATIVE</c> height in pixels.</para>
/// </param>
/// <param name="HookedWidth">
///     <para><c>HOOKED</c> 宽度（像素），即当前阶段主纹理宽度。</para>
///     <para><c>HOOKED</c> width in pixels, that is the current stage main texture width.</para>
/// </param>
/// <param name="HookedHeight">
///     <para><c>HOOKED</c> 高度（像素）。</para>
///     <para><c>HOOKED</c> height in pixels.</para>
/// </param>
/// <param name="LumaWidth">
///     <para><c>LUMA</c> 宽度（像素）。</para>
///     <para><c>LUMA</c> width in pixels.</para>
/// </param>
/// <param name="LumaHeight">
///     <para><c>LUMA</c> 高度（像素）。</para>
///     <para><c>LUMA</c> height in pixels.</para>
/// </param>
/// <param name="MainWidth">
///     <para><c>MAIN</c> 宽度（像素）。</para>
///     <para><c>MAIN</c> width in pixels.</para>
/// </param>
/// <param name="MainHeight">
///     <para><c>MAIN</c> 高度（像素）。</para>
///     <para><c>MAIN</c> height in pixels.</para>
/// </param>
/// <remarks>
///     <para>
///         命名纹理通过可选的 <see cref="NamedTextureSizes" /> 回调解析；回调为空或返回 <see langword="false" /> 时该尺寸变量求值为 <c>0.0</c>。
///     </para>
///     <para>
///         Named textures are resolved through the optional <see cref="NamedTextureSizes" /> callback; when it is missing or returns <see langword="false" /> the size variable evaluates to <c>0.0</c>.
///     </para>
/// </remarks>
public readonly record struct HookEvaluationContext(
    int OutputWidth,
    int OutputHeight,
    int NativeWidth,
    int NativeHeight,
    int HookedWidth,
    int HookedHeight,
    int LumaWidth,
    int LumaHeight,
    int MainWidth,
    int MainHeight)
{
    /// <summary>
    ///     <para>获取或初始化命名纹理尺寸查询回调；为 <see langword="null" /> 时所有命名纹理尺寸求值为 <c>0.0</c>。</para>
    ///     <para>Gets or initializes the named texture size lookup; when <see langword="null" /> every named texture size evaluates to <c>0.0</c>.</para>
    /// </summary>
    public HookTextureSizeLookup? NamedTextureSizes { get; init; }
}

/// <summary>
///     <para>单个 mpv <c>.hook</c> Pass 的解析结果：挂接阶段、绑定、输出目标、尺寸与条件表达式、组件数与偏移，以及原始 GLSL 代码体。</para>
///     <para>Parse result of a single mpv <c>.hook</c> pass: hook stages, bindings, save target, size and condition expressions, component count, offset, and the raw GLSL body.</para>
/// </summary>
/// <remarks>
///     <para>集合属性在 <c>init</c> 赋值时复制：实例不保留调用方的可变集合，赋值后修改原集合不会改变已发布的实例。</para>
///     <para>Collection properties are copied on <c>init</c> assignment: the instance never retains a caller's mutable collection, so mutating the source afterwards cannot change a published instance.</para>
/// </remarks>
public sealed class MpvHookPass
{
    private readonly IReadOnlyList<MpvHookStage> _stages     = Array.Empty<MpvHookStage>();
    private readonly IReadOnlyList<string>       _stageNames = Array.Empty<string>();
    private readonly IReadOnlyList<string>       _bindings   = Array.Empty<string>();

    /// <summary>
    ///     <para>获取 <c>//!DESC</c> 描述文本；未声明时为空字符串。</para>
    ///     <para>Gets the <c>//!DESC</c> description text, or an empty string when undeclared.</para>
    /// </summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    ///     <para>获取该 Pass 的 <c>//!HOOK</c> 指令所在行号（从 1 开始），用于诊断。</para>
    ///     <para>Gets the 1-based line number of the pass's <c>//!HOOK</c> directive, used for diagnostics.</para>
    /// </summary>
    public int LineNumber { get; init; }

    /// <summary>
    ///     <para>获取该 Pass 声明的挂接阶段集合；同一 Pass 可以来自多行 <c>//!HOOK</c>。</para>
    ///     <para>Gets the hook stages declared by the pass; a single pass may collect stages from multiple <c>//!HOOK</c> lines.</para>
    /// </summary>
    /// <remarks>
    ///     <para>赋值时复制为数组；赋 <see langword="null" /> 得到空集合。</para>
    ///     <para>Copied into an array on assignment; assigning <see langword="null" /> yields an empty collection.</para>
    /// </remarks>
    public required IReadOnlyList<MpvHookStage> Stages
    {
        get => _stages;
        init => _stages = value is null ? Array.Empty<MpvHookStage>() : value.ToArray();
    }

    /// <summary>
    ///     <para>获取与 <see cref="Stages" /> 一一对应的原始阶段名，保留源码大小写，用于诊断定位；未由解析器填充时为空数组。</para>
    ///     <para>Gets the raw stage names aligned with <see cref="Stages" />, preserving source casing for diagnostics; empty when not populated by the parser.</para>
    /// </summary>
    /// <remarks>
    ///     <para>解析器总是产出与 <see cref="Stages" /> 等长的序列，但公开的 <c>init</c> 访问器不强制该约束；消费方必须容忍其长度小于 <see cref="Stages" />，不能直接按索引访问。</para>
    ///     <para>The parser always produces a sequence as long as <see cref="Stages" />, but the public <c>init</c> accessor does not enforce it; consumers must tolerate a shorter sequence and must not index it directly.</para>
    ///     <para>赋值时复制为数组，赋 <see langword="null" /> 得到空集合。</para>
    ///     <para>Copied into an array on assignment; assigning <see langword="null" /> yields an empty collection.</para>
    /// </remarks>
    public IReadOnlyList<string> StageNames
    {
        get => _stageNames;
        init => _stageNames = value is null ? Array.Empty<string>() : value.ToArray();
    }

    /// <summary>
    ///     <para>获取 <c>//!BIND</c> 声明的纹理名（去重并保持声明顺序）；未声明时为空数组，解析器会补默认单元素 <c>HOOKED</c>。</para>
    ///     <para>Gets the texture names declared by <c>//!BIND</c> (deduplicated in declaration order); empty when undeclared, in which case the parser supplies the single entry <c>HOOKED</c>.</para>
    /// </summary>
    /// <remarks>
    ///     <para>赋值时复制为数组；赋 <see langword="null" /> 得到空集合。</para>
    ///     <para>Copied into an array on assignment; assigning <see langword="null" /> yields an empty collection.</para>
    /// </remarks>
    public IReadOnlyList<string> Bindings
    {
        get => _bindings;
        init => _bindings = value is null ? Array.Empty<string>() : value.ToArray();
    }

    /// <summary>
    ///     <para>获取 <c>//!SAVE</c> 输出目标名；未声明时为 <c>HOOKED</c>。</para>
    ///     <para>Gets the <c>//!SAVE</c> output target name, or <c>HOOKED</c> when undeclared.</para>
    /// </summary>
    public string SaveTarget { get; init; } = "HOOKED";

    /// <summary>
    ///     <para>获取 <c>//!WIDTH</c> 原始表达式文本；未声明时为 <see langword="null" />。</para>
    ///     <para>Gets the raw <c>//!WIDTH</c> expression text, or <see langword="null" /> when undeclared.</para>
    /// </summary>
    public string? WidthExpression { get; init; }

    /// <summary>
    ///     <para>获取 <c>//!WIDTH</c> 预编译记号序列；为空表示沿用输入宽度。</para>
    ///     <para>Gets the precompiled <c>//!WIDTH</c> token sequence; empty means the input width is reused.</para>
    /// </summary>
    public ReadOnlyMemory<RpnToken> WidthTokens { get; init; }

    /// <summary>
    ///     <para>获取 <c>//!HEIGHT</c> 原始表达式文本；未声明时为 <see langword="null" />。</para>
    ///     <para>Gets the raw <c>//!HEIGHT</c> expression text, or <see langword="null" /> when undeclared.</para>
    /// </summary>
    public string? HeightExpression { get; init; }

    /// <summary>
    ///     <para>获取 <c>//!HEIGHT</c> 预编译记号序列；为空表示沿用输入高度。</para>
    ///     <para>Gets the precompiled <c>//!HEIGHT</c> token sequence; empty means the input height is reused.</para>
    /// </summary>
    public ReadOnlyMemory<RpnToken> HeightTokens { get; init; }

    /// <summary>
    ///     <para>获取 <c>//!WHEN</c> 原始表达式文本；未声明时为 <see langword="null" />。</para>
    ///     <para>Gets the raw <c>//!WHEN</c> expression text, or <see langword="null" /> when undeclared.</para>
    /// </summary>
    public string? WhenExpression { get; init; }

    /// <summary>
    ///     <para>获取 <c>//!WHEN</c> 预编译记号序列；为空表示该 Pass 无条件执行。</para>
    ///     <para>Gets the precompiled <c>//!WHEN</c> token sequence; empty means the pass always runs.</para>
    /// </summary>
    public ReadOnlyMemory<RpnToken> WhenTokens { get; init; }

    /// <summary>
    ///     <para>获取 <c>//!COMPONENTS</c> 声明的组件数；<c>0</c> 表示跟随输入纹理。</para>
    ///     <para>Gets the component count declared by <c>//!COMPONENTS</c>; <c>0</c> means it follows the input texture.</para>
    /// </summary>
    public int Components { get; init; }

    /// <summary>
    ///     <para>获取是否声明了数值 <c>//!OFFSET</c>（此时 <see cref="OffsetX" /> 与 <see cref="OffsetY" /> 生效）。</para>
    ///     <para>Gets whether a numeric <c>//!OFFSET</c> was declared (then <see cref="OffsetX" /> and <see cref="OffsetY" /> apply).</para>
    /// </summary>
    public bool HasOffset { get; init; }

    /// <summary>
    ///     <para>获取数值 <c>//!OFFSET</c> 的水平像素偏移。</para>
    ///     <para>Gets the horizontal pixel offset of a numeric <c>//!OFFSET</c>.</para>
    /// </summary>
    public float OffsetX { get; init; }

    /// <summary>
    ///     <para>获取数值 <c>//!OFFSET</c> 的垂直像素偏移。</para>
    ///     <para>Gets the vertical pixel offset of a numeric <c>//!OFFSET</c>.</para>
    /// </summary>
    public float OffsetY { get; init; }

    /// <summary>
    ///     <para>获取是否声明了 <c>//!OFFSET ALIGN</c>：先用继承的累积偏移修正采样坐标，再把累积偏移归零。</para>
    ///     <para>Gets whether <c>//!OFFSET ALIGN</c> was declared: the inherited accumulated offset corrects sampling coordinates and is then reset to zero.</para>
    /// </summary>
    public bool OffsetAlign { get; init; }

    /// <summary>
    ///     <para>获取 Pass 的原始 GLSL 代码体（不含 <c>//!</c> 指令行）。</para>
    ///     <para>Gets the raw GLSL body of the pass (excluding <c>//!</c> directive lines).</para>
    /// </summary>
    public string SourceBody { get; init; } = string.Empty;
}

/// <summary>
///     <para>一个 mpv <c>.hook</c> 文件的解析结果：逻辑名、源码 SHA-256 摘要与按出现顺序排列的 Pass 集合。</para>
///     <para>Parse result of an mpv <c>.hook</c> file: logical name, SHA-256 digest of the source, and the passes in declaration order.</para>
/// </summary>
/// <remarks>
///     <para>构造时复制传入集合：实例不保留调用方的可变集合，发布后内容不再随外部改动而变化。</para>
///     <para>The constructor copies the incoming collections: the instance never retains a caller's mutable collection, so published content cannot change through outside mutation.</para>
/// </remarks>
public sealed class MpvHookShader
{
    /// <summary>
    ///     <para>使用逻辑名、源码摘要与 Pass 集合初始化着色器模型。</para>
    ///     <para>Initializes the shader model from a logical name, a source digest, and the pass collection.</para>
    /// </summary>
    /// <param name="name">
    ///     <para>着色器逻辑名（通常为文件名）。</para>
    ///     <para>Shader logical name, usually the file name.</para>
    /// </param>
    /// <param name="sourceHash">
    ///     <para>源码的 SHA-256 摘要（小写十六进制）。</para>
    ///     <para>SHA-256 digest of the source in lowercase hexadecimal.</para>
    /// </param>
    /// <param name="passes">
    ///     <para>按声明顺序排列的 Pass 集合；构造时复制，不保留调用方集合。</para>
    ///     <para>Passes in declaration order; copied at construction, the caller's collection is not retained.</para>
    /// </param>
    /// <param name="diagnostics">
    ///     <para>加载期诊断记录；为 <see langword="null" /> 时使用空集合。构造时复制，不保留调用方集合。</para>
    ///     <para>Load-time diagnostics; an empty collection is used when <see langword="null" />. Copied at construction, the caller's collection is not retained.</para>
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="name" />、<paramref name="sourceHash" /> 或 <paramref name="passes" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="name" />, <paramref name="sourceHash" />, or <paramref name="passes" /> is <see langword="null" />.</para>
    /// </exception>
    public MpvHookShader(
        string name, string sourceHash, IReadOnlyList<MpvHookPass> passes,
        IReadOnlyList<HookDiagnostic>? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(sourceHash);
        ArgumentNullException.ThrowIfNull(passes);

        Name        = name;
        SourceHash  = sourceHash;
        Passes      = passes.ToArray();
        Diagnostics = diagnostics is null ? Array.Empty<HookDiagnostic>() : diagnostics.ToArray();
    }

    /// <summary>
    ///     <para>获取着色器逻辑名（通常为文件名）。</para>
    ///     <para>Gets the shader logical name, usually the file name.</para>
    /// </summary>
    public string Name { get; }

    /// <summary>
    ///     <para>获取源码的 SHA-256 摘要（小写十六进制），用于缓存与失效判定。</para>
    ///     <para>Gets the SHA-256 digest of the source in lowercase hexadecimal, used for caching and invalidation.</para>
    /// </summary>
    public string SourceHash { get; }

    /// <summary>
    ///     <para>获取按声明顺序排列的 Pass 集合。</para>
    ///     <para>Gets the passes in declaration order.</para>
    /// </summary>
    public IReadOnlyList<MpvHookPass> Passes { get; }

    /// <summary>
    ///     <para>获取加载期诊断记录；没有诊断时为空数组。</para>
    ///     <para>Gets the load-time diagnostics, or an empty array when there are none.</para>
    /// </summary>
    public IReadOnlyList<HookDiagnostic> Diagnostics { get; }
}

/// <summary>
///     <para>着色器加载与建图诊断的严重级别。</para>
///     <para>Severity of a shader load or graph-build diagnostic.</para>
/// </summary>
public enum HookDiagnosticSeverity
{
    /// <summary>
    ///     <para>信息：Pass 被按规则跳过，不影响呈现。</para>
    ///     <para>Information: the pass was skipped by rule and presentation is unaffected.</para>
    /// </summary>
    Info = 0,

    /// <summary>
    ///     <para>警告：结果可用但可能不是用户预期。</para>
    ///     <para>Warning: the outcome is usable but may not match user intent.</para>
    /// </summary>
    Warning = 1,

    /// <summary>
    ///     <para>错误：该着色器或渲染图不可用，已回退。</para>
    ///     <para>Error: the shader or render graph is unusable and rendering fell back.</para>
    /// </summary>
    Error = 2,
}

/// <summary>
///     <para>一条着色器加载或渲染图构建诊断记录，携带严重级别、着色器名、Pass 索引与行号用于定位。</para>
///     <para>A shader load or render graph build diagnostic carrying severity, shader name, pass index, and line number for localization.</para>
/// </summary>
/// <param name="Severity">
///     <para>诊断严重级别。</para>
///     <para>Diagnostic severity.</para>
/// </param>
/// <param name="Message">
///     <para>面向用户的诊断文本。</para>
///     <para>User-facing diagnostic text.</para>
/// </param>
/// <param name="ShaderName">
///     <para>相关着色器逻辑名；与具体着色器无关时为空字符串。</para>
///     <para>Related shader logical name, or an empty string when the diagnostic is not shader-specific.</para>
/// </param>
/// <param name="PassIndex">
///     <para>相关 Pass 的索引；不适用时为 <c>-1</c>。</para>
///     <para>Index of the related pass, or <c>-1</c> when not applicable.</para>
/// </param>
/// <param name="LineNumber">
///     <para>相关源码行号（从 1 开始）；不适用时为 <c>0</c>。</para>
///     <para>Related 1-based source line number, or <c>0</c> when not applicable.</para>
/// </param>
public readonly record struct HookDiagnostic(
    HookDiagnosticSeverity Severity,
    string                 Message,
    string                 ShaderName,
    int                    PassIndex,
    int                    LineNumber);
