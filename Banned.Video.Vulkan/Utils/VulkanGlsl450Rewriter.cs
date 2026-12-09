using Banned.Video.Core.Models;
using System.Text;
using System.Text.RegularExpressions;

namespace Banned.Video.Vulkan.Utils;

/// <summary>
///     <para>把单个 mpv <c>.hook</c> Pass 的 GLSL 代码体改写为兼容内置全屏三角形顶点着色器的 Vulkan GLSL 450 片元着色器。</para>
///     <para>Rewrites the GLSL body of one mpv <c>.hook</c> pass into a Vulkan GLSL 450 fragment shader compatible with the built-in fullscreen-triangle vertex shader.</para>
/// </summary>
/// <remarks>
///     <para>
///         输出固定提供 <c>vUv</c> 输入、<c>oFragColor</c> 输出、<c>set = 0, binding = 0</c> 的 <c>std140</c> UBO，并按
///         <see cref="MpvHookPass.Bindings" /> 声明顺序去重后分配 <c>binding = 1..N</c> 的采样器，同时注入 mpv 语义的
///         <c>&lt;NAME&gt;_size</c>、<c>&lt;NAME&gt;_pt</c>、<c>&lt;NAME&gt;_pos</c>、<c>&lt;NAME&gt;_mul</c>、
///         <c>&lt;NAME&gt;_rot</c>、<c>&lt;NAME&gt;_tex</c> 与双 <c>&lt;NAME&gt;_texOff</c> 重载，最后追加调用 <c>hook()</c> 的
///         <c>main</c> 入口。
///     </para>
///     <para>
///         The output always provides the <c>vUv</c> input, the <c>oFragColor</c> output, a <c>std140</c> UBO at
///         <c>set = 0, binding = 0</c>, and samplers at <c>binding = 1..N</c> assigned in deduplicated
///         <see cref="MpvHookPass.Bindings" /> declaration order. It injects the mpv-semantic
///         <c>&lt;NAME&gt;_size</c>, <c>&lt;NAME&gt;_pt</c>, <c>&lt;NAME&gt;_pos</c>, <c>&lt;NAME&gt;_mul</c>,
///         <c>&lt;NAME&gt;_rot</c>, <c>&lt;NAME&gt;_tex</c>, and both <c>&lt;NAME&gt;_texOff</c> overloads, then appends a
///         <c>main</c> entry that calls <c>hook()</c>.
///     </para>
/// </remarks>
internal static partial class VulkanGlsl450Rewriter
{
    /// <summary>
    ///     <para>单个 Pass 允许的最大纹理绑定数；与建图期的描述符集上限一致（<c>binding = 1..15</c>，<c>binding = 0</c> 为 UBO）。</para>
    ///     <para>Maximum texture bindings per pass, matching the graph-build descriptor set limit (<c>binding = 1..15</c> with <c>binding = 0</c> reserved for the UBO).</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         该上限必须与 <c>VulkanHookStageGraph.MaxSampledTextures</c> 相同：改写器放行而建图期拒绝会让整条链在运行时静默回退直通，
    ///         只表现为画面没有变化。
    ///     </para>
    ///     <para>
    ///         This limit must equal <c>VulkanHookStageGraph.MaxSampledTextures</c>: if the rewriter allowed more than the graph builder accepts,
    ///         the whole chain would silently fall back to pass-through at run time and only surface as an unchanged picture.
    ///     </para>
    /// </remarks>
    private const int MaxTextureSlots = 15;

    /// <summary>
    ///     <para>固定头部：<c>#version 450</c> 声明、与全屏三角形顶点着色器匹配的 <c>vUv</c> 输入与唯一颜色输出。</para>
    ///     <para>Fixed header: the <c>#version 450</c> declaration, the <c>vUv</c> input matching the fullscreen-triangle vertex shader, and the single color output.</para>
    /// </summary>
    private const string ShaderHeader = """
        #version 450
        layout(location = 0) in vec2 vUv;
        layout(location = 0) out vec4 oFragColor;
        """;

    /// <summary>
    ///     <para><c>set = 0, binding = 0</c> 的 <c>std140</c> UBO：输出尺寸、帧信息与 16 个纹理的尺寸/采样步长。</para>
    ///     <para>The <c>std140</c> UBO at <c>set = 0, binding = 0</c>: output size, frame info, and the size/sampling step of up to 16 textures.</para>
    /// </summary>
    private const string UniformBlock = """
        layout(std140, set = 0, binding = 0) uniform HookUniforms
        {
            vec4 uOutputInfo;   // xy = OUTPUT_size, zw = OUTPUT_pt
            vec4 uFrameInfo;    // x = float(frame), y = random, zw = uAlignOffset
            vec4 uTexInfo[16];  // xy = <NAME>_size, zw = <NAME>_pt
        } uHook;
        """;

    /// <summary>
    ///     <para>与具体绑定无关的 mpv 全局宏：<c>OUTPUT_size</c>、<c>OUTPUT_pt</c>、<c>frame</c> 与 <c>random</c>。</para>
    ///     <para>Binding-independent mpv global macros: <c>OUTPUT_size</c>, <c>OUTPUT_pt</c>, <c>frame</c>, and <c>random</c>.</para>
    /// </summary>
    private const string GlobalMacros = """
        #define OUTPUT_size (uHook.uOutputInfo.xy)
        #define OUTPUT_pt   (uHook.uOutputInfo.zw)
        #define frame       int(uHook.uFrameInfo.x)
        #define random      (uHook.uFrameInfo.y)
        """;

    /// <summary>
    ///     <para>追加在代码体之后的入口包装，把 <c>hook()</c> 的返回值写入颜色输出。</para>
    ///     <para>Entry wrapper appended after the body, writing the <c>hook()</c> result to the color output.</para>
    /// </summary>
    private const string MainEntry = """
        void main()
        {
            oFragColor = hook();
        }
        """;

    /// <summary>
    ///     <para>把一个 mpv <c>.hook</c> Pass 改写为完整的 Vulkan GLSL 450 片元着色器源码。</para>
    ///     <para>Rewrites one mpv <c>.hook</c> pass into complete Vulkan GLSL 450 fragment shader source.</para>
    /// </summary>
    /// <param name="pass">
    ///     <para>待改写的 Pass，其 <see cref="MpvHookPass.SourceBody" /> 必须定义 <c>vec4 hook()</c>。</para>
    ///     <para>Pass to rewrite; its <see cref="MpvHookPass.SourceBody" /> must define <c>vec4 hook()</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>可直接交给 <c>shaderc</c> 编译的 GLSL 450 源码，行尾统一为 <c>\n</c>。</para>
    ///     <para>GLSL 450 source ready for <c>shaderc</c>, with <c>\n</c> line endings.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         不带阶段的重载按 <c>MAIN</c> 处理，仅当绑定名是 <c>HOOKED</c> 或 <c>MAIN</c> 时让 <c>_pos</c> 受
    ///         <c>uFrameInfo.zw</c> 的对齐偏移影响；旁路命名纹理的采样坐标保持不动。
    ///     </para>
    ///     <para>
    ///         The overload without a stage treats the pass as <c>MAIN</c>: only bindings named <c>HOOKED</c> or <c>MAIN</c>
    ///         let the <c>uFrameInfo.zw</c> alignment offset affect <c>_pos</c>, while side named textures keep their sampling
    ///         coordinates unchanged.
    ///     </para>
    /// </remarks>
    internal static string Rewrite(MpvHookPass pass) => Rewrite(pass, MpvHookStage.Main);

    /// <summary>
    ///     <para>把一个 mpv <c>.hook</c> Pass 改写为完整的 Vulkan GLSL 450 片元着色器源码，并按阶段限定 <c>//!OFFSET ALIGN</c> 的作用范围。</para>
    ///     <para>Rewrites one mpv <c>.hook</c> pass into complete Vulkan GLSL 450 fragment shader source and scopes <c>//!OFFSET ALIGN</c> to the current stage slot.</para>
    /// </summary>
    /// <param name="pass">
    ///     <para>待改写的 Pass，其 <see cref="MpvHookPass.SourceBody" /> 必须定义 <c>vec4 hook()</c>。</para>
    ///     <para>Pass to rewrite; its <see cref="MpvHookPass.SourceBody" /> must define <c>vec4 hook()</c>.</para>
    /// </param>
    /// <param name="stage">
    ///     <para>本 Pass 正在执行的阶段，决定 <c>HOOKED</c> 之外的另一个当前槽名称。</para>
    ///     <para>Stage this pass runs in, determining the second current-slot name besides <c>HOOKED</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>可直接交给 <c>shaderc</c> 编译的 GLSL 450 源码，行尾统一为 <c>\n</c>。</para>
    ///     <para>GLSL 450 source ready for <c>shaderc</c>, with <c>\n</c> line endings.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="pass" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="pass" /> is <see langword="null" />.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>绑定名不是合法 GLSL 标识符、与保留标识符冲突，或去重后的绑定数超过 15 个 UBO 槽位。</para>
    ///     <para>A binding name is not a valid GLSL identifier, collides with a reserved identifier, or the deduplicated binding count exceeds the 15 UBO slots.</para>
    /// </exception>
    internal static string Rewrite(MpvHookPass pass, MpvHookStage stage)
    {
        ArgumentNullException.ThrowIfNull(pass);

        string stageMainName = stage == MpvHookStage.Luma ? "LUMA" : "MAIN";
        string[] bindings = CollectBindingNames(pass);
        StringBuilder builder = new();

        builder.Append(ShaderHeader).Append("\n\n");
        builder.Append(UniformBlock).Append('\n');

        if (bindings.Length > 0)
        {
            builder.Append('\n');
            AppendSamplerDeclarations(builder, bindings);
        }

        builder.Append('\n');
        builder.Append(GlobalMacros).Append('\n');

        if (bindings.Length > 0)
        {
            builder.Append('\n');
            AppendBindingHelpers(builder, bindings, stageMainName);
        }

        builder.Append('\n');
        AppendSourceBody(builder, pass.SourceBody);

        builder.Append('\n').Append(MainEntry).Append('\n');

        return builder.ToString();
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex BindingNamePattern();

    /// <summary>
    ///     <para>校验 <see cref="MpvHookPass.Bindings" /> 的每个名称并按其声明顺序去重。</para>
    ///     <para>Validates every name in <see cref="MpvHookPass.Bindings" /> and deduplicates it in declaration order.</para>
    /// </summary>
    /// <param name="pass">
    ///     <para>提供绑定列表的 Pass。</para>
    ///     <para>Pass providing the binding list.</para>
    /// </param>
    /// <returns>
    ///     <para>去重后的绑定名，顺序与首次声明一致。</para>
    ///     <para>Deduplicated binding names in first-declaration order.</para>
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     <para>存在非法标识符、与保留标识符冲突，或去重后的绑定数超过 15。</para>
    ///     <para>An invalid identifier exists, a name collides with a reserved identifier, or the deduplicated binding count exceeds 15.</para>
    /// </exception>
    private static string[] CollectBindingNames(MpvHookPass pass)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> names = new(capacity: pass.Bindings.Count);

        foreach (string binding in pass.Bindings)
        {
            if (!BindingNamePattern().IsMatch(binding))
            {
                throw new InvalidOperationException(
                    $"Pass「{pass.Description}」的纹理绑定名 \"{binding}\" 不是合法的 GLSL 标识符（需匹配 [A-Za-z_][A-Za-z0-9_]*）。");
            }

            // 改写器会为每个绑定生成 <NAME>_size / <NAME>_pt 等宏；绑定名若与全局宏前缀重名，
            // 生成的头文件会出现宏重定义，错误文本偏离真正的 Pass 来源。
            if (ReservedBindingNames.Contains(binding))
            {
                throw new InvalidOperationException(
                    $"Pass「{pass.Description}」的纹理绑定名 \"{binding}\" 与保留标识符冲突，请改用其他名称。");
            }

            if (seen.Add(binding)) names.Add(binding);
        }

        if (names.Count > MaxTextureSlots)
        {
            throw new InvalidOperationException(
                $"Pass「{pass.Description}」去重后有 {names.Count} 个纹理绑定，超过 uTexInfo 的 {MaxTextureSlots} 个槽位上限。");
        }

        return names.ToArray();
    }

    // 这些名称已被改写器注入的全局宏占用，作为绑定名会与之产生宏重定义。
    private static readonly HashSet<string> ReservedBindingNames = new(StringComparer.Ordinal)
    {
        "OUTPUT", "frame", "random", "uHook",
    };

    /// <summary>
    ///     <para>为每个绑定声明 <c>set = 0</c> 的采样器，binding 序号从 1 开始。</para>
    ///     <para>Declares one <c>set = 0</c> sampler per binding, with binding indices starting at 1.</para>
    /// </summary>
    /// <param name="builder">
    ///     <para>接收着色器源码的构建器。</para>
    ///     <para>Builder receiving the shader source.</para>
    /// </param>
    /// <param name="bindings">
    ///     <para>去重后的绑定名，顺序决定 binding 序号。</para>
    ///     <para>Deduplicated binding names whose order decides the binding indices.</para>
    /// </param>
    private static void AppendSamplerDeclarations(StringBuilder builder, string[] bindings)
    {
        for (int index = 0; index < bindings.Length; index++)
        {
            builder.Append("layout(set = 0, binding = ").Append(index + 1)
                   .Append(") uniform sampler2D uTex_").Append(index + 1).Append(';').Append('\n');
        }
    }

    /// <summary>
    ///     <para>为每个绑定注入 mpv 语义宏、采样函数与双 <c>texOff</c> 重载；<c>uTexInfo</c> 下标按 binding 序号减一映射。</para>
    ///     <para>Injects the mpv-semantic macros, sampling function, and both <c>texOff</c> overloads per binding; the <c>uTexInfo</c> index is the binding index minus one.</para>
    /// </summary>
    /// <param name="builder">
    ///     <para>接收着色器源码的构建器。</para>
    ///     <para>Builder receiving the shader source.</para>
    /// </param>
    /// <param name="bindings">
    ///     <para>去重后的绑定名。</para>
    ///     <para>Deduplicated binding names.</para>
    /// </param>
    /// <param name="stageMainName">
    ///     <para>当前阶段主槽名（<c>LUMA</c> 或 <c>MAIN</c>）；只有它和 <c>HOOKED</c> 受对齐偏移影响。</para>
    ///     <para>Current stage main slot name (<c>LUMA</c> or <c>MAIN</c>); only it and <c>HOOKED</c> receive the alignment offset.</para>
    /// </param>
    private static void AppendBindingHelpers(StringBuilder builder, string[] bindings, string stageMainName)
    {
        // 宏名按同一列宽对齐，宽度取最长 "<NAME>_size"，长名至少保留一个分隔空格。
        int nameWidth = 0;
        foreach (string binding in bindings) nameWidth = Math.Max(nameWidth, binding.Length + "_size".Length);

        for (int index = 0; index < bindings.Length; index++)
        {
            string name = bindings[index];
            string indexText = index.ToString();

            // //!OFFSET ALIGN 只修正当前阶段主槽的采样坐标；旁路命名纹理按自身坐标采样，
            // 否则同时绑定 HOOKED 与旁路纹理的 ALIGN Pass 会让旁路纹理发生二次错位。
            bool isCurrentSlot = name.Equals("HOOKED", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals(stageMainName, StringComparison.OrdinalIgnoreCase);

            string positionExpression = isCurrentSlot
                ? $"(vUv + (uHook.uFrameInfo.zw * {name}_pt))"
                : "vUv";

            AppendDefine(builder, name + "_size", nameWidth, $"(uHook.uTexInfo[{indexText}].xy)");
            AppendDefine(builder, name + "_pt", nameWidth, $"(uHook.uTexInfo[{indexText}].zw)");
            AppendDefine(builder, name + "_pos", nameWidth, positionExpression);
            AppendDefine(builder, name + "_mul", nameWidth, "(1.0)");
            AppendDefine(builder, name + "_rot", nameWidth, "mat2(1.0, 0.0, 0.0, 1.0)");

            builder.Append("vec4 ").Append(name).Append("_tex(vec2 pos) { return texture(uTex_")
                   .Append(index + 1).Append(", pos); }").Append('\n');
            builder.Append("vec4 ").Append(name)
                   .Append("_texOff(vec2 off) { return texture(uTex_").Append(index + 1).Append(", ")
                   .Append(name).Append("_pos + off * ").Append(name).Append("_pt); }").Append('\n');
            builder.Append("vec4 ").Append(name)
                   .Append("_texOff(float off) { return texture(uTex_").Append(index + 1).Append(", ")
                   .Append(name).Append("_pos + vec2(off) * ").Append(name).Append("_pt); }").Append('\n');

            if (index + 1 < bindings.Length) builder.Append('\n');
        }
    }

    /// <summary>
    ///     <para>追加一条按列宽对齐的 <c>#define</c> 指令。</para>
    ///     <para>Appends one <c>#define</c> directive aligned to a fixed column width.</para>
    /// </summary>
    /// <param name="builder">
    ///     <para>接收着色器源码的构建器。</para>
    ///     <para>Builder receiving the shader source.</para>
    /// </param>
    /// <param name="name">
    ///     <para>宏名称。</para>
    ///     <para>Macro name.</para>
    /// </param>
    /// <param name="width">
    ///     <para>宏名称列的目标宽度（含至少一个分隔空格）。</para>
    ///     <para>Target column width of the macro name, including at least one separating space.</para>
    /// </param>
    /// <param name="body">
    ///     <para>宏替换体。</para>
    ///     <para>Macro replacement body.</para>
    /// </param>
    private static void AppendDefine(StringBuilder builder, string name, int width, string body)
    {
        builder.Append("#define ").Append(name).Append(' ', Math.Max(1, width - name.Length + 1))
               .Append(body).Append('\n');
    }

    /// <summary>
    ///     <para>追加 Pass 原始代码体，逐行剥离任何 <c>#version</c> 声明，避免与固定头部冲突。</para>
    ///     <para>Appends the raw pass body, stripping any <c>#version</c> declaration per line so it cannot collide with the fixed header.</para>
    /// </summary>
    /// <param name="builder">
    ///     <para>接收着色器源码的构建器。</para>
    ///     <para>Builder receiving the shader source.</para>
    /// </param>
    /// <param name="sourceBody">
    ///     <para>Pass 的原始 GLSL 代码体。</para>
    ///     <para>Raw GLSL body of the pass.</para>
    /// </param>
    private static void AppendSourceBody(StringBuilder builder, string sourceBody)
    {
        // 只剥离整行 #version：前缀判断容忍前导空白，其余代码与相对行序保持原样。
        foreach (ReadOnlySpan<char> line in sourceBody.AsSpan().EnumerateLines())
        {
            if (line.TrimStart().StartsWith("#version", StringComparison.Ordinal)) continue;

            builder.Append(line.TrimEnd()).Append('\n');
        }
    }
}