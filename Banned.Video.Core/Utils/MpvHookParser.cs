using Banned.Video.Core.Models;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>mpv <c>.hook</c> 文件解析器：按 <c>//!</c> 指令切分 Pass，编译尺寸与条件表达式，并保留每个 Pass 的原始 GLSL 代码体。</para>
///     <para>mpv <c>.hook</c> file parser: splits passes by <c>//!</c> directives, compiles size and condition expressions, and keeps the raw GLSL body of every pass.</para>
/// </summary>
/// <remarks>
///     <para>
///         解析全程使用 <see cref="ReadOnlySpan{T}" /> 切片与源生成正则，不调用 <c>string.Split</c> 或 <c>Substring</c>。
///         支持 <c>//!DESC</c>、<c>//!HOOK</c>、<c>//!BIND</c>、<c>//!SAVE</c>、<c>//!WIDTH</c>、<c>//!HEIGHT</c>、<c>//!WHEN</c>、
///         <c>//!COMPONENTS</c> 与 <c>//!OFFSET</c>；<c>//!COMPUTE</c>、<c>//!TEXTURE</c>、<c>//!PARAM</c> 显式报错而不是静默忽略，
///         未知 <c>//!</c> 指令与缺失 <c>//!HOOK</c> 的输入同样报错并附带行号。
///     </para>
///     <para>
///         Parsing uses <see cref="ReadOnlySpan{T}" /> slicing and source-generated regular expressions without
///         <c>string.Split</c> or <c>Substring</c>. It supports <c>//!DESC</c>, <c>//!HOOK</c>, <c>//!BIND</c>, <c>//!SAVE</c>,
///         <c>//!WIDTH</c>, <c>//!HEIGHT</c>, <c>//!WHEN</c>, <c>//!COMPONENTS</c>, and <c>//!OFFSET</c>; <c>//!COMPUTE</c>,
///         <c>//!TEXTURE</c>, and <c>//!PARAM</c> are reported explicitly instead of being silently ignored, and unknown
///         <c>//!</c> directives as well as input without any <c>//!HOOK</c> fail with the offending line number.
///     </para>
///     <para>
///         开头的 UTF-8 BOM 只在解析时剥离，源码摘要仍按包含 BOM 的原始文本计算；首个 <c>//!HOOK</c> 之前的普通
///         <c>//</c> 注释（如许可证头）被静默跳过，其他内容仍然报错。每个 <c>//!HOOK</c> 只贡献一个阶段（整行去注释后的
///         剩余文本即阶段名），连续多行 <c>//!HOOK</c> 在尚未出现代码体时合并进同一个 Pass。指令参数允许行尾 <c>//</c>
///         注释（<c>//!DESC</c> 除外，其文本原样保留）。头部指令出现在代码体之后属于格式错误。
///     </para>
///     <para>
///         A leading UTF-8 BOM is stripped for parsing only, while the source digest still covers the original text including
///         the BOM. Plain <c>//</c> comment lines before the first <c>//!HOOK</c> (such as license headers) are skipped
///         silently, whereas any other content there remains an error. Each <c>//!HOOK</c> line contributes exactly one stage
///         (the whole remainder after comment stripping is the stage name), and consecutive <c>//!HOOK</c> lines merge into one
///         pass as long as no body line has been appended yet. Directive arguments may carry a trailing <c>//</c> comment
///         (except <c>//!DESC</c>, whose text is kept verbatim). A header directive appearing after the pass body is malformed.
///     </para>
/// </remarks>
public static partial class MpvHookParser
{
    /// <summary>
    ///     <para>解析一个 mpv <c>.hook</c> 文件并返回不可变模型。</para>
    ///     <para>Parses one mpv <c>.hook</c> file and returns the immutable model.</para>
    /// </summary>
    /// <param name="name">
    ///     <para>着色器逻辑名，通常为文件名，用于诊断。</para>
    ///     <para>Shader logical name, usually the file name, used for diagnostics.</para>
    /// </param>
    /// <param name="source">
    ///     <para>完整的 <c>.hook</c> 源文本；允许带 UTF-8 BOM 前缀。</para>
    ///     <para>The complete <c>.hook</c> source text; a leading UTF-8 BOM is allowed.</para>
    /// </param>
    /// <returns>
    ///     <para>包含全部 Pass、加载期诊断与源码 SHA-256 摘要的解析结果。</para>
    ///     <para>The parse result with every pass, load-time diagnostics, and the SHA-256 digest of the source.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="name" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="name" /> is <see langword="null" />.</para>
    /// </exception>
    /// <exception cref="FormatException">
    ///     <para>输入没有 <c>//!HOOK</c>、Pass 缺少 GLSL 代码体、出现未知 <c>//!</c> 指令、头部指令出现在代码体之后，或表达式非法。</para>
    ///     <para>The input has no <c>//!HOOK</c>, a pass lacks a GLSL body, an unknown <c>//!</c> directive appears, a header directive follows the body, or an expression is invalid.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>输入包含 <c>//!COMPUTE</c>、<c>//!TEXTURE</c>、<c>//!PARAM</c> 或 <c>//!BIND NATIVE</c>，或尺寸与条件表达式引用运行时变量。</para>
    ///     <para>The input contains <c>//!COMPUTE</c>, <c>//!TEXTURE</c>, <c>//!PARAM</c>, or <c>//!BIND NATIVE</c>, or a size or condition expression references a runtime variable.</para>
    /// </exception>
    public static MpvHookShader Parse(string name, ReadOnlySpan<char> source)
    {
        ArgumentNullException.ThrowIfNull(name);

        ParserState state = new(name);
        state.ParseSource(source);

        return state.Build();
    }

    [GeneratedRegex(@"^//!\s*[A-Za-z_]+")]
    private static partial Regex DirectivePrefixPattern();

    [GeneratedRegex(@"[^\s]+")]
    private static partial Regex ArgumentTokenPattern();

    [GeneratedRegex(@"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$")]
    private static partial Regex NumericArgumentPattern();

    private static MpvHookStage MapStage(ReadOnlySpan<char> name)
    {
        if (name.Equals("LUMA", StringComparison.OrdinalIgnoreCase)) return MpvHookStage.Luma;
        if (name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)) return MpvHookStage.Main;
        if (name.Equals("MAINPRESUB", StringComparison.OrdinalIgnoreCase)) return MpvHookStage.Main;
        if (name.Equals("CHROMA", StringComparison.OrdinalIgnoreCase)) return MpvHookStage.Chroma;
        if (name.Equals("NATIVE", StringComparison.OrdinalIgnoreCase)) return MpvHookStage.Native;
        if (name.Equals("OUTPUT", StringComparison.OrdinalIgnoreCase)) return MpvHookStage.Output;

        return MpvHookStage.Unknown;
    }

    private sealed class ParserState
    {
        private readonly string _name;
        private readonly List<MpvHookPass> _passes = new();
        private PassBuilder? _builder;
        private string? _pendingDescription;
        private string _sourceHash = string.Empty;
        private int _lineCount;

        internal ParserState(string name) => _name = name;

        internal void ParseSource(ReadOnlySpan<char> source)
        {
            // 摘要必须覆盖原始文本（含 BOM），BOM 只在解析时剥离，避免同一文件出现两个缓存键。
            _sourceHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToString())));

            if (!source.IsEmpty && source[0] == '\uFEFF') source = source[1..];

            int lineNumber = 0;
            int index = 0;

            while (index < source.Length)
            {
                int lineEnd = index;
                while (lineEnd < source.Length && source[lineEnd] is not ('\n' or '\r')) lineEnd++;

                lineNumber++;
                ProcessLine(source[index..lineEnd], lineNumber);

                // 每轮只消费一个行终止符（'\r\n' 视为一个整体），下一轮才能以空切片看到空行，
                // 使空行同时体现在行号计数与代码体中；不能把连续换行一次性跳过。
                if (lineEnd >= source.Length)
                {
                    index = lineEnd;
                }
                else if (source[lineEnd] is '\r' && lineEnd + 1 < source.Length && source[lineEnd + 1] is '\n')
                {
                    index = lineEnd + 2;
                }
                else
                {
                    index = lineEnd + 1;
                }
            }

            _lineCount = lineNumber;

            FinalizeCurrentPass();
        }

        internal MpvHookShader Build()
        {
            if (_passes.Count == 0)
            {
                throw new FormatException($"着色器 \"{_name}\" 中没有任何 //!HOOK 指令（文件共 {_lineCount} 行）。");
            }

            List<HookDiagnostic> diagnostics = new();

            for (int passIndex = 0; passIndex < _passes.Count; passIndex++)
            {
                MpvHookPass pass = _passes[passIndex];
                for (int stageIndex = 0; stageIndex < pass.Stages.Count; stageIndex++)
                {
                    MpvHookStage stage = pass.Stages[stageIndex];

                    // 仅 LUMA 与 MAIN 在管线中执行，其余阶段加载期给出诊断而不是静默丢弃。
                    if (stage is MpvHookStage.Luma or MpvHookStage.Main) continue;

                    string rawName = stageIndex < pass.StageNames.Count ? pass.StageNames[stageIndex] : "?";

                    if (stage == MpvHookStage.Unknown)
                    {
                        diagnostics.Add(new HookDiagnostic(HookDiagnosticSeverity.Warning,
                                                           $"未知挂接阶段 \"{rawName}\"，该 Pass 在管线中不执行",
                                                           _name, passIndex, pass.LineNumber));
                    }
                    else
                    {
                        diagnostics.Add(new HookDiagnostic(HookDiagnosticSeverity.Info,
                                                           $"阶段 \"{rawName}\" 在管线中不执行，Pass 将在该阶段跳过",
                                                           _name, passIndex, pass.LineNumber));
                    }
                }
            }

            return new MpvHookShader(_name, _sourceHash, _passes.ToArray(), diagnostics);
        }

        private void ProcessLine(ReadOnlySpan<char> line, int lineNumber)
        {
            ReadOnlySpan<char> trimmed = line.Trim();

            if (trimmed.StartsWith("//!", StringComparison.Ordinal))
            {
                HandleDirective(trimmed, lineNumber);
                return;
            }

            if (_builder is null)
            {
                // 首个 //!HOOK 之前的普通注释行多为许可证头，按 mpv 的宽容行为跳过；空行同样忽略。
                if (trimmed.IsEmpty || trimmed.StartsWith("//", StringComparison.Ordinal)) return;

                throw new FormatException(
                    $"第 {lineNumber} 行出现 GLSL 代码，但此前没有任何 //!HOOK 指令。");
            }

            // 代码体保留原始缩进与空行，仅裁掉行尾空白。
            _builder.AppendBody(line.TrimEnd());
        }

        private void HandleDirective(ReadOnlySpan<char> line, int lineNumber)
        {
            ValueMatch match = default;
            bool matched = false;
            foreach (ValueMatch candidate in DirectivePrefixPattern().EnumerateMatches(line))
            {
                match   = candidate;
                matched = true;
                break;
            }

            if (!matched) throw new FormatException($"第 {lineNumber} 行的 //! 指令缺少指令名。");

            ReadOnlySpan<char> head = line.Slice(match.Index, match.Length);
            int nameStart = 3;
            while (nameStart < head.Length && char.IsWhiteSpace(head[nameStart])) nameStart++;

            ReadOnlySpan<char> directive = head[nameStart..];
            ReadOnlySpan<char> arguments = line[(match.Index + match.Length)..].Trim();

            if (directive.Equals("DESC", StringComparison.OrdinalIgnoreCase))
            {
                HandleDescription(arguments);
                return;
            }

            if (directive.Equals("HOOK", StringComparison.OrdinalIgnoreCase))
            {
                HandleHook(arguments, lineNumber);
                return;
            }

            if (directive.Equals("COMPUTE", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    $"第 {lineNumber} 行：不支持 //!COMPUTE 计算着色器 Pass（{DescribeBuilder()}）。");
            }

            if (directive.Equals("TEXTURE", StringComparison.OrdinalIgnoreCase) ||
                directive.Equals("PARAM", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    $"第 {lineNumber} 行：不支持 //!{directive.ToString()} 指令（{DescribeBuilder()}）。");
            }

            PassBuilder builder = RequireBuilder(directive, lineNumber);

            if (directive.Equals("BIND", StringComparison.OrdinalIgnoreCase))
            {
                EnsureHeaderBeforeBody(builder, directive, lineNumber);
                HandleBind(builder, CutTrailingComment(arguments), lineNumber);
                return;
            }

            if (directive.Equals("SAVE", StringComparison.OrdinalIgnoreCase))
            {
                EnsureHeaderBeforeBody(builder, directive, lineNumber);
                HandleSave(builder, CutTrailingComment(arguments), lineNumber);
                return;
            }

            if (directive.Equals("WIDTH", StringComparison.OrdinalIgnoreCase))
            {
                EnsureHeaderBeforeBody(builder, directive, lineNumber);
                ReadOnlySpan<char> expression = CutTrailingComment(arguments);
                builder.SetWidth(expression, CompileExpression(expression, directive, lineNumber));
                return;
            }

            if (directive.Equals("HEIGHT", StringComparison.OrdinalIgnoreCase))
            {
                EnsureHeaderBeforeBody(builder, directive, lineNumber);
                ReadOnlySpan<char> expression = CutTrailingComment(arguments);
                builder.SetHeight(expression, CompileExpression(expression, directive, lineNumber));
                return;
            }

            if (directive.Equals("WHEN", StringComparison.OrdinalIgnoreCase))
            {
                EnsureHeaderBeforeBody(builder, directive, lineNumber);
                ReadOnlySpan<char> expression = CutTrailingComment(arguments);
                builder.SetWhen(expression, CompileExpression(expression, directive, lineNumber));
                return;
            }

            if (directive.Equals("COMPONENTS", StringComparison.OrdinalIgnoreCase))
            {
                EnsureHeaderBeforeBody(builder, directive, lineNumber);
                HandleComponents(builder, CutTrailingComment(arguments), lineNumber);
                return;
            }

            if (directive.Equals("OFFSET", StringComparison.OrdinalIgnoreCase))
            {
                EnsureHeaderBeforeBody(builder, directive, lineNumber);
                HandleOffset(builder, CutTrailingComment(arguments), lineNumber);
                return;
            }

            throw new FormatException($"第 {lineNumber} 行：未知的 //! 指令 //!{directive.ToString()}。");
        }

        private void HandleDescription(ReadOnlySpan<char> arguments)
        {
            string text = new(arguments);

            if (_builder is null || _builder.HasBody) _pendingDescription = text;
            else _builder.Description = text;
        }

        private void HandleHook(ReadOnlySpan<char> arguments, int lineNumber)
        {
            ReadOnlySpan<char> stageName = CutTrailingComment(arguments);
            if (stageName.IsEmpty) throw new FormatException($"第 {lineNumber} 行的 //!HOOK 缺少阶段名。");

            PassBuilder? builder = _builder;

            // mpv 语义：尚未出现代码体的连续 //!HOOK 行共享同一个 Pass，每行只贡献一个阶段。
            if (builder is null || builder.HasBody)
            {
                FinalizeCurrentPass();

                builder = new PassBuilder(lineNumber, _pendingDescription ?? string.Empty);
                _pendingDescription = null;
                _builder            = builder;
            }

            builder.AddStage(MapStage(stageName), stageName);
        }

        private void HandleBind(PassBuilder builder, ReadOnlySpan<char> arguments, int lineNumber)
        {
            int added = 0;
            foreach (ValueMatch token in ArgumentTokenPattern().EnumerateMatches(arguments))
            {
                ReadOnlySpan<char> name = arguments.Slice(token.Index, token.Length);
                // 与阶段名匹配保持一致：NATIVE 绑定名不区分大小写，避免小写写法绕过解析期拒绝。
                if (name.Equals("NATIVE", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NotSupportedException(
                        $"第 {lineNumber} 行的 //!BIND NATIVE 暂不支持；RPN 表达式中的 NATIVE.w / NATIVE.h 仍可正常查询。");
                }

                builder.AddBinding(name);
                added++;
            }

            if (added == 0) throw new FormatException($"第 {lineNumber} 行的 //!BIND 缺少纹理名。");
        }

        private void HandleSave(PassBuilder builder, ReadOnlySpan<char> arguments, int lineNumber)
        {
            int count = 0;
            ReadOnlySpan<char> target = default;
            foreach (ValueMatch token in ArgumentTokenPattern().EnumerateMatches(arguments))
            {
                if (count == 0) target = arguments.Slice(token.Index, token.Length);
                count++;
            }

            if (count != 1) throw new FormatException($"第 {lineNumber} 行的 //!SAVE 需要且只能有一个纹理名。");

            builder.SaveTarget = new string(target);
        }

        // 参数到此为止，允许行尾 // 注释，避免把注释文本当成额外记号。
        private static ReadOnlySpan<char> CutTrailingComment(ReadOnlySpan<char> arguments)
        {
            int comment = arguments.IndexOf("//", StringComparison.Ordinal);
            if (comment >= 0) arguments = arguments[..comment];

            return arguments.TrimEnd();
        }

        // 头部指令必须位于 //!HOOK 与代码体之间，否则 GLSL 代码体边界会产生歧义。
        private static void EnsureHeaderBeforeBody(PassBuilder builder, ReadOnlySpan<char> directive, int lineNumber)
        {
            if (!builder.HasBody) return;

            throw new FormatException(
                $"第 {lineNumber} 行的 //!{directive.ToString()} 出现在 Pass 代码体之后；头部指令必须位于 //!HOOK 与代码体之间。");
        }

        private PassBuilder RequireBuilder(ReadOnlySpan<char> directive, int lineNumber) =>
            _builder ?? throw new FormatException(
                $"第 {lineNumber} 行的 //!{directive.ToString()} 出现在任何 //!HOOK 指令之前。");

        private string DescribeBuilder() =>
            _builder is null ? "尚未开始任何 Pass" : $"Pass \"{_builder.Describe()}\"（第 {_builder.LineNumber} 行）";

        private static RpnToken[] CompileExpression(
            ReadOnlySpan<char> arguments, ReadOnlySpan<char> directive, int lineNumber)
        {
            if (arguments.IsEmpty)
            {
                throw new FormatException($"第 {lineNumber} 行的 //!{directive.ToString()} 缺少表达式。");
            }

            RpnToken[] tokens;

            try
            {
                tokens = RpnEvaluator.Compile(arguments);
            }
            catch (FormatException exception)
            {
                throw new FormatException(
                    $"第 {lineNumber} 行的 //!{directive.ToString()} 表达式无效：{exception.Message}", exception);
            }

            // 建图期必须确定尺寸与条件，运行时变量（frame/random/pos/time）无法在此求值。
            foreach (RpnToken token in tokens)
            {
                if (token.Kind == RpnTokenKind.Variable && token.Variable == HookSizeVariable.Undefined)
                {
                    throw new NotSupportedException(
                        $"第 {lineNumber} 行的 //!{directive.ToString()} 表达式包含建图期无法确定的运行时变量（frame/random/pos/time）。");
                }
            }

            return tokens;
        }

        private static void HandleComponents(PassBuilder builder, ReadOnlySpan<char> arguments, int lineNumber)
        {
            if (!int.TryParse(arguments, NumberStyles.Integer, CultureInfo.InvariantCulture, out int components) ||
                components is < 0 or > 4)
            {
                throw new FormatException(
                    $"第 {lineNumber} 行的 //!COMPONENTS 需要 0 到 4 之间的整数（0 表示跟随 HOOKED），实际为 \"{arguments.ToString()}\"。");
            }

            builder.Components = components;
        }

        private static void HandleOffset(PassBuilder builder, ReadOnlySpan<char> arguments, int lineNumber)
        {
            if (arguments.Equals("ALIGN", StringComparison.OrdinalIgnoreCase))
            {
                builder.SetOffsetAlign();
                return;
            }

            int count = 0;
            double x = 0.0;
            double y = 0.0;

            foreach (ValueMatch token in ArgumentTokenPattern().EnumerateMatches(arguments))
            {
                ReadOnlySpan<char> text = arguments.Slice(token.Index, token.Length);
                if (!NumericArgumentPattern().IsMatch(text))
                {
                    throw new FormatException(
                        $"第 {lineNumber} 行的 //!OFFSET 只接受数值像素偏移或 ALIGN，实际为 \"{text.ToString()}\"。");
                }

                double value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (count == 0) x = value;
                else if (count == 1) y = value;

                count++;
            }

            if (count != 2) throw new FormatException($"第 {lineNumber} 行的 //!OFFSET 需要两个数值分量或 ALIGN。");

            builder.SetOffset((float)x, (float)y);
        }

        private void FinalizeCurrentPass()
        {
            PassBuilder? builder = _builder;
            if (builder is null) return;

            _builder = null;

            if (!builder.HasBody)
            {
                throw new FormatException(
                    $"第 {builder.LineNumber} 行的 Pass（{builder.Describe()}）缺少 GLSL 代码体。");
            }

            _passes.Add(builder.Build());
        }
    }

    private sealed class PassBuilder
    {
        private readonly List<MpvHookStage> _stages     = new();
        private readonly List<string>       _stageNames = new();
        private readonly List<string>       _bindings   = new();
        private readonly StringBuilder      _body       = new();
        private bool _hasCode;

        internal PassBuilder(int lineNumber, string description)
        {
            LineNumber  = lineNumber;
            Description = description;
        }

        internal int LineNumber { get; }

        internal string Description { get; set; }

        internal string SaveTarget { get; set; } = "HOOKED";

        internal int Components { get; set; }

        internal bool OffsetAlign { get; private set; }

        // 只有含实际代码的行才算代码体，纯注释或空行不能构成可编译的 GLSL。
        internal bool HasBody => _hasCode;

        internal string? WidthExpression { get; private set; }

        internal RpnToken[] WidthTokens { get; private set; } = [];

        internal string? HeightExpression { get; private set; }

        internal RpnToken[] HeightTokens { get; private set; } = [];

        internal string? WhenExpression { get; private set; }

        internal RpnToken[] WhenTokens { get; private set; } = [];

        internal float OffsetX { get; private set; }

        internal float OffsetY { get; private set; }

        internal bool HasOffset { get; private set; }

        // 阶段名与枚举一一对应地累加，未知名称保留原文，诊断才能指出具体拼写而不是只报"未知"。
        internal void AddStage(MpvHookStage stage, ReadOnlySpan<char> name)
        {
            _stages.Add(stage);
            _stageNames.Add(new string(name));
        }

        internal void AddBinding(ReadOnlySpan<char> name)
        {
            foreach (string existing in _bindings)
            {
                if (existing.AsSpan().SequenceEqual(name)) return;
            }

            _bindings.Add(new string(name));
        }

        internal void SetWidth(ReadOnlySpan<char> expression, RpnToken[] tokens)
        {
            WidthExpression = new string(expression);
            WidthTokens     = tokens;
        }

        internal void SetHeight(ReadOnlySpan<char> expression, RpnToken[] tokens)
        {
            HeightExpression = new string(expression);
            HeightTokens     = tokens;
        }

        internal void SetWhen(ReadOnlySpan<char> expression, RpnToken[] tokens)
        {
            WhenExpression = new string(expression);
            WhenTokens     = tokens;
        }

        internal void SetOffset(float x, float y)
        {
            OffsetX     = x;
            OffsetY     = y;
            HasOffset   = true;
            OffsetAlign = false;
        }

        // ALIGN 与数值偏移互斥：后出现的指令覆盖先出现的语义，避免两个标志同时生效产生歧义。
        internal void SetOffsetAlign()
        {
            OffsetX     = 0.0f;
            OffsetY     = 0.0f;
            HasOffset   = false;
            OffsetAlign = true;
        }

        // 代码体保留原始行序与缩进；空行同样写入，以维持行号与代码结构对应。
        internal void AppendBody(ReadOnlySpan<char> line)
        {
            if (_body.Length > 0) _body.Append('\n');

            _body.Append(line);

            ReadOnlySpan<char> trimmed = line.Trim();
            if (!trimmed.IsEmpty && !trimmed.StartsWith("//", StringComparison.Ordinal)) _hasCode = true;
        }

        internal string Describe() => Description.Length == 0 ? "无描述" : Description;

        internal MpvHookPass Build() => new()
        {
            Description      = Description,
            LineNumber       = LineNumber,
            Stages           = _stages.ToArray(),
            StageNames       = _stageNames.ToArray(),
            Bindings         = _bindings.Count > 0 ? _bindings.ToArray() : new[] { "HOOKED" },
            SaveTarget       = SaveTarget,
            WidthExpression  = WidthExpression,
            WidthTokens      = WidthTokens,
            HeightExpression = HeightExpression,
            HeightTokens     = HeightTokens,
            WhenExpression   = WhenExpression,
            WhenTokens       = WhenTokens,
            Components       = Components,
            HasOffset        = HasOffset,
            OffsetX          = OffsetX,
            OffsetY          = OffsetY,
            OffsetAlign      = OffsetAlign,
            SourceBody       = _body.ToString(),
        };
    }
}