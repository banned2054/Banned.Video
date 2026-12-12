using Banned.Video.Core.Models;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Banned.Video.Core.Utils;

/// <summary>
///     <para>mpv <c>.hook</c> 指令参数的逆波兰表达式求值器：加载期把表达式预编译为记号序列，建图期用栈上缓冲区零托管堆分配求值。</para>
///     <para>Reverse Polish notation evaluator for mpv <c>.hook</c> directive arguments: expressions are precompiled into tokens at load time and evaluated at graph-build time with zero managed heap allocation.</para>
/// </summary>
/// <remarks>
///     <para>
///         支持的记号包括数值字面量、<c>pi</c> 常量、纹理尺寸变量（<c>&lt;NAME&gt;.w</c>、<c>.width</c>、<c>.h</c>、<c>.height</c>）、
///         算术与数学函数、比较、逻辑运算以及 <c>dup</c> / <c>exch</c> / <c>pop</c> 栈操作。建图期无法确定的运行时变量
///         （<c>frame</c>、<c>random</c>、<c>pos</c>、<c>time</c>）求值为 <c>0.0</c>，引用未定义纹理时尺寸变量同样求值为 <c>0.0</c>，
///         因此这些情况都不抛异常，只影响 <c>//!WHEN</c> 的真假判定与 <c>//!WIDTH</c> / <c>//!HEIGHT</c> 的取值。
///     </para>
///     <para>
///         <c>round</c> 采用银行家舍入（<c>MidpointRounding.ToEven</c>），即 0.5 舍入到最近的偶数。非有限结果按本项目的
///         <c>//!WHEN</c> 判定约定处理：<c>+Inf</c> / <c>-Inf</c> 判真，<c>NaN</c> 判假。该约定与 mpv / libplacebo 在 RPN
///         求值中把非有限中间结果直接判为非法运算的做法不同，属于本项目为建图期确定性所做的选择。
///     </para>
///     <para>
///         Supported tokens are numeric literals, the <c>pi</c> constant, texture size variables (<c>&lt;NAME&gt;.w</c>, <c>.width</c>,
///         <c>.h</c>, <c>.height</c>), arithmetic and math functions, comparisons, logical operations, and the <c>dup</c> / <c>exch</c> /
///         <c>pop</c> stack operations. Runtime variables that cannot be resolved at graph-build time (<c>frame</c>, <c>random</c>,
///         <c>pos</c>, <c>time</c>) evaluate to <c>0.0</c>, and size variables of undefined textures evaluate to <c>0.0</c> as well, so
///         neither case throws; both only affect <c>//!WHEN</c> truthiness and the values of <c>//!WIDTH</c> / <c>//!HEIGHT</c>.
///     </para>
///     <para>
///         <c>round</c> uses banker's rounding (<c>MidpointRounding.ToEven</c>), i.e. 0.5 rounds to the nearest even value.
///         Non-finite results follow this project's <c>//!WHEN</c> convention: <c>+Inf</c> / <c>-Inf</c> are true and <c>NaN</c> is
///         false. That convention differs from mpv / libplacebo, which treat non-finite intermediates as illegal RPN operations,
///         and is a deliberate choice for graph-build determinism.
///     </para>
/// </remarks>
public static partial class RpnEvaluator
{
    /// <summary>
    ///     <para>求值期栈容量上限；编译期即按此上限校验表达式的最大栈深度。</para>
    ///     <para>Evaluation stack capacity limit; compilation validates an expression's maximum stack depth against it.</para>
    /// </summary>
    public const int MaxStackDepth = 64;

    // 运算符名称表按声明顺序线性匹配，避免为每次求值构造字典键字符串。
    private static readonly (string Name, RpnOperator Operator)[] s_operators =
    [
        ("+",          RpnOperator.Add),
        ("-",          RpnOperator.Subtract),
        ("*",          RpnOperator.Multiply),
        ("/",          RpnOperator.Divide),
        ("%",          RpnOperator.Modulo),
        ("pow",        RpnOperator.Pow),
        ("sqrt",       RpnOperator.Sqrt),
        ("exp",        RpnOperator.Exp),
        ("log",        RpnOperator.Log),
        ("abs",        RpnOperator.Abs),
        ("floor",      RpnOperator.Floor),
        ("ceil",       RpnOperator.Ceil),
        ("round",      RpnOperator.Round),
        ("min",        RpnOperator.Min),
        ("max",        RpnOperator.Max),
        ("clamp",      RpnOperator.Clamp),
        ("mix",        RpnOperator.Mix),
        ("step",       RpnOperator.Step),
        ("smoothstep", RpnOperator.SmoothStep),
        ("sin",        RpnOperator.Sin),
        ("cos",        RpnOperator.Cos),
        ("tan",        RpnOperator.Tan),
        (">",          RpnOperator.Greater),
        ("<",          RpnOperator.Less),
        (">=",         RpnOperator.GreaterOrEqual),
        ("<=",         RpnOperator.LessOrEqual),
        ("=",          RpnOperator.Equal),
        ("==",         RpnOperator.Equal),
        ("!=",         RpnOperator.NotEqual),
        ("!",          RpnOperator.Not),
        ("not",        RpnOperator.Not),
        ("and",        RpnOperator.And),
        ("&",          RpnOperator.And),
        ("or",         RpnOperator.Or),
        ("|",          RpnOperator.Or),
        ("xor",        RpnOperator.Xor),
        ("dup",        RpnOperator.Duplicate),
        ("exch",       RpnOperator.Exchange),
        ("pop",        RpnOperator.Pop),
    ];

    /// <summary>
    ///     <para>把空白分隔的逆波兰表达式编译为记号序列，并在编译期校验栈深度与记号合法性。</para>
    ///     <para>Compiles a whitespace-separated reverse Polish expression into tokens, validating stack depth and token validity at compile time.</para>
    /// </summary>
    /// <param name="expression">
    ///     <para>待编译的表达式文本，例如 <c>HOOKED.w 2 *</c>。</para>
    ///     <para>Expression text to compile, such as <c>HOOKED.w 2 *</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>按求值顺序排列的记号数组。</para>
    ///     <para>Tokens in evaluation order.</para>
    /// </returns>
    /// <exception cref="FormatException">
    ///     <para>表达式为空、包含无法识别的记号、操作数不足、栈深度超过 <see cref="MaxStackDepth" />，或最终栈深度不是 1。</para>
    ///     <para>The expression is empty, contains an unrecognized token, lacks operands, exceeds <see cref="MaxStackDepth" />, or does not end with a stack depth of 1.</para>
    /// </exception>
    public static RpnToken[] Compile(ReadOnlySpan<char> expression)
    {
        if (expression.IsWhiteSpace())
            throw new FormatException("逆波兰表达式为空。");

        List<RpnToken> tokens = new();
        int depth = 0;

        foreach (ValueMatch match in ExpressionTokenPattern().EnumerateMatches(expression))
        {
            ReadOnlySpan<char> text = expression.Slice(match.Index, match.Length);
            RpnToken token = ParseToken(text);

            tokens.Add(token);
            depth = token.Kind == RpnTokenKind.Operator
                ? ValidateStackEffect(token.Operator, depth, text).NextDepth
                : CheckedDepth(depth + 1, text);
        }

        if (depth != 1)
        {
            throw new FormatException(
                $"逆波兰表达式求值后栈深度为 {depth}，应恰好为 1：\"{expression.ToString()}\"。");
        }

        return tokens.ToArray();
    }

    /// <summary>
    ///     <para>在给定建图上下文下求值逆波兰记号序列，全程只使用栈上缓冲区。</para>
    ///     <para>Evaluates a reverse Polish token sequence against the graph-build context using only a stack buffer.</para>
    /// </summary>
    /// <param name="tokens">
    ///     <para><see cref="Compile" /> 产生的记号序列。</para>
    ///     <para>Tokens produced by <see cref="Compile" />.</para>
    /// </param>
    /// <param name="context">
    ///     <para>提供 <c>OUTPUT</c>、<c>NATIVE</c>、<c>HOOKED</c>、<c>LUMA</c>、<c>MAIN</c> 与命名纹理尺寸的建图上下文。</para>
    ///     <para>Graph-build context providing <c>OUTPUT</c>, <c>NATIVE</c>, <c>HOOKED</c>, <c>LUMA</c>, <c>MAIN</c>, and named texture sizes.</para>
    /// </param>
    /// <returns>
    ///     <para>表达式的求值结果。</para>
    ///     <para>The expression result.</para>
    /// </returns>
    /// <exception cref="FormatException">
    ///     <para>记号序列为空、操作数不足、栈深度超过 <see cref="MaxStackDepth" />，或最终栈深度不是 1。</para>
    ///     <para>The token sequence is empty, lacks operands, exceeds <see cref="MaxStackDepth" />, or does not end with a stack depth of 1.</para>
    /// </exception>
    public static double Evaluate(ReadOnlySpan<RpnToken> tokens, in HookEvaluationContext context)
    {
        if (tokens.IsEmpty) throw new FormatException("逆波兰表达式记号为空的序列无法求值。");

        Span<double> stack = stackalloc double[MaxStackDepth];
        int depth = 0;

        for (int i = 0; i < tokens.Length; i++)
        {
            RpnToken token = tokens[i];
            switch (token.Kind)
            {
                case RpnTokenKind.Number:
                    Push(stack, ref depth, token.Number);
                    break;

                case RpnTokenKind.Variable:
                    Push(stack, ref depth, ResolveVariable(token, in context));
                    break;

                default:
                    ApplyOperator(token.Operator, stack, ref depth);
                    break;
            }
        }

        if (depth != 1)
            throw new FormatException($"逆波兰表达式求值后栈深度为 {depth}，应恰好为 1。");

        return stack[0];
    }

    /// <summary>
    ///     <para>求值 <c>//!WHEN</c> 条件：结果非零且非 <see cref="double.NaN" /> 时为真。</para>
    ///     <para>Evaluates a <c>//!WHEN</c> condition: true when the result is non-zero and not <see cref="double.NaN" />.</para>
    /// </summary>
    /// <param name="tokens">
    ///     <para><see cref="Compile" /> 产生的记号序列。</para>
    ///     <para>Tokens produced by <see cref="Compile" />.</para>
    /// </param>
    /// <param name="context">
    ///     <para>提供纹理尺寸的建图上下文。</para>
    ///     <para>Graph-build context providing texture sizes.</para>
    /// </param>
    /// <returns>
    ///     <para>条件为真时返回 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the condition holds.</para>
    /// </returns>
    /// <exception cref="FormatException">
    ///     <para>记号序列无法求值，原因同 <see cref="Evaluate" />。</para>
    ///     <para>The token sequence cannot be evaluated for the same reasons as <see cref="Evaluate" />.</para>
    /// </exception>
    public static bool EvaluateCondition(ReadOnlySpan<RpnToken> tokens, in HookEvaluationContext context) =>
        IsTrue(Evaluate(tokens, in context));

    /// <summary>
    ///     <para>判定数值的真假：非零且非 <see cref="double.NaN" /> 为真。</para>
    ///     <para>Judges numeric truthiness: non-zero and not <see cref="double.NaN" /> is true.</para>
    /// </summary>
    /// <param name="value">
    ///     <para>待判定的数值。</para>
    ///     <para>Value to judge.</para>
    /// </param>
    /// <returns>
    ///     <para>为真时返回 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the value counts as true.</para>
    /// </returns>
    public static bool IsTrue(double value) => value != 0.0 && !double.IsNaN(value);

    [GeneratedRegex(@"[^\s]+")]
    private static partial Regex ExpressionTokenPattern();

    [GeneratedRegex(@"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$")]
    private static partial Regex NumericLiteralPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z]+$")]
    private static partial Regex TextureSizeVariablePattern();

    private static RpnToken ParseToken(ReadOnlySpan<char> text)
    {
        if (NumericLiteralPattern().IsMatch(text))
            return RpnToken.CreateNumber(double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));

        if (TryParseOperator(text, out RpnOperator op)) return RpnToken.CreateOperator(op);

        if (text.Equals("pi", StringComparison.OrdinalIgnoreCase)) return RpnToken.CreateNumber(Math.PI);

        if (TextureSizeVariablePattern().IsMatch(text)) return ParseVariable(text);

        // frame / random / pos / time 只存在于 GLSL 运行时，建图期按 0.0 处理。
        if (IsRuntimeVariable(text)) return RpnToken.CreateVariable(HookSizeVariable.Undefined, false);

        throw new FormatException($"无法识别的逆波兰表达式记号 \"{text.ToString()}\"。");
    }

    private static RpnToken ParseVariable(ReadOnlySpan<char> text)
    {
        int dot = text.LastIndexOf('.');
        ReadOnlySpan<char> name = text[..dot];
        ReadOnlySpan<char> suffix = text[(dot + 1)..];

        bool isHeight;
        if (suffix.Equals("w", StringComparison.OrdinalIgnoreCase) ||
            suffix.Equals("width", StringComparison.OrdinalIgnoreCase))
        {
            isHeight = false;
        }
        else if (suffix.Equals("h", StringComparison.OrdinalIgnoreCase) ||
                 suffix.Equals("height", StringComparison.OrdinalIgnoreCase))
        {
            isHeight = true;
        }
        else
        {
            throw new FormatException(
                $"纹理尺寸变量的后缀必须是 w / width / h / height，实际为 \"{text.ToString()}\"。");
        }

        if (name.Equals("OUTPUT", StringComparison.Ordinal)) return RpnToken.CreateVariable(HookSizeVariable.Output, isHeight);
        if (name.Equals("NATIVE", StringComparison.Ordinal)) return RpnToken.CreateVariable(HookSizeVariable.Native, isHeight);
        if (name.Equals("HOOKED", StringComparison.Ordinal)) return RpnToken.CreateVariable(HookSizeVariable.Hooked, isHeight);
        if (name.Equals("LUMA", StringComparison.Ordinal)) return RpnToken.CreateVariable(HookSizeVariable.Luma, isHeight);
        if (name.Equals("MAIN", StringComparison.Ordinal)) return RpnToken.CreateVariable(HookSizeVariable.Main, isHeight);

        return RpnToken.CreateVariable(HookSizeVariable.Named, isHeight, new string(name));
    }

    private static bool TryParseOperator(ReadOnlySpan<char> text, out RpnOperator op)
    {
        foreach ((string name, RpnOperator candidate) in s_operators)
        {
            if (!text.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;

            op = candidate;
            return true;
        }

        op = default;
        return false;
    }

    private static bool IsRuntimeVariable(ReadOnlySpan<char> text) =>
        text.Equals("frame", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("random", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("pos", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("time", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     <para>编译与求值共用的操作数和容量检查，编译错误保留原始记号。</para>
    ///     <para>Checks operands and capacity for both compilation and evaluation, retaining the original token in compile errors.</para>
    /// </summary>
    private static (int Required, int NextDepth) ValidateStackEffect(RpnOperator op, int depth, ReadOnlySpan<char> text = default)
    {
        (int required, int net) = StackEffect(op);
        if (depth < required)
        {
            string name = text.IsEmpty ? op.ToString() : $"\"{text.ToString()}\"";
            throw new FormatException($"逆波兰表达式运算符 {name} 需要 {required} 个操作数，当前栈深度仅为 {depth}。");
        }

        return (required, CheckedDepth(depth + net, text));
    }

    /// <summary>
    ///     <para>在入栈前检查栈容量。</para>
    ///     <para>Checks stack capacity before a push.</para>
    /// </summary>
    private static int CheckedDepth(int depth, ReadOnlySpan<char> text = default)
    {
        if (depth <= MaxStackDepth) return depth;
        if (text.IsEmpty) throw new FormatException($"逆波兰表达式求值栈深度超过上限 {MaxStackDepth}。");
        throw new FormatException($"逆波兰表达式 \"{text.ToString()}\" 附近的栈深度超过上限 {MaxStackDepth}。");
    }

    private static (int Required, int Net) StackEffect(RpnOperator op) => op switch
    {
        RpnOperator.Duplicate                                                     => (1, 1),
        RpnOperator.Exchange                                                      => (2, 0),
        RpnOperator.Pop                                                           => (1, -1),
        RpnOperator.Clamp or RpnOperator.Mix or RpnOperator.SmoothStep            => (3, -2),
        RpnOperator.Sqrt or RpnOperator.Exp or RpnOperator.Log or RpnOperator.Abs => (1, 0),
        RpnOperator.Floor or RpnOperator.Ceil or RpnOperator.Round                => (1, 0),
        RpnOperator.Sin or RpnOperator.Cos or RpnOperator.Tan or RpnOperator.Not  => (1, 0),
        _                                                                         => (2, -1),
    };

    private static double ResolveVariable(in RpnToken token, in HookEvaluationContext context) => token.Variable switch
    {
        HookSizeVariable.Output => token.IsHeight ? context.OutputHeight : context.OutputWidth,
        HookSizeVariable.Native => token.IsHeight ? context.NativeHeight : context.NativeWidth,
        HookSizeVariable.Hooked => token.IsHeight ? context.HookedHeight : context.HookedWidth,
        HookSizeVariable.Luma   => token.IsHeight ? context.LumaHeight : context.LumaWidth,
        HookSizeVariable.Main   => token.IsHeight ? context.MainHeight : context.MainWidth,
        HookSizeVariable.Named  => ResolveNamedSize(token.TextureName, token.IsHeight, in context),
        _                       => 0.0,
    };

    private static double ResolveNamedSize(string? name, bool isHeight, in HookEvaluationContext context)
    {
        HookTextureSizeLookup? lookup = context.NamedTextureSizes;
        if (name is null || lookup is null) return 0.0;
        if (!lookup(name, out int width, out int height)) return 0.0;

        return isHeight ? height : width;
    }

    /// <summary>
    ///     <para>检查容量后压入数字或变量值。</para>
    ///     <para>Pushes a number or variable value after checking capacity.</para>
    /// </summary>
    private static void Push(Span<double> stack, ref int depth, double value)
    {
        depth = CheckedDepth(depth + 1);
        stack[depth - 1] = value;
    }

    /// <summary>
    ///     <para>按元数访问栈顶操作数，普通运算的结果覆盖第一个操作数。</para>
    ///     <para>Reads the top operands by arity and stores ordinary operation results in the first operand slot.</para>
    /// </summary>
    private static void ApplyOperator(RpnOperator op, Span<double> stack, ref int depth)
    {
        (int required, int nextDepth) = ValidateStackEffect(op, depth);
        int first = depth - required;
        depth = nextDepth;

        switch (op)
        {
            case RpnOperator.Duplicate:
                stack[first + 1] = stack[first];
                return;
            case RpnOperator.Exchange:
                (stack[first], stack[first + 1]) = (stack[first + 1], stack[first]);
                return;
            case RpnOperator.Pop:
                return;
        }

        double a = stack[first];
        if (required == 1)
        {
            stack[first] = op switch
            {
                RpnOperator.Sqrt  => Math.Sqrt(a),
                RpnOperator.Exp   => Math.Exp(a),
                RpnOperator.Log   => Math.Log(a),
                RpnOperator.Abs   => Math.Abs(a),
                RpnOperator.Floor => Math.Floor(a),
                RpnOperator.Ceil  => Math.Ceiling(a),
                RpnOperator.Round => Math.Round(a, MidpointRounding.ToEven),
                RpnOperator.Sin   => Math.Sin(a),
                RpnOperator.Cos   => Math.Cos(a),
                RpnOperator.Tan   => Math.Tan(a),
                RpnOperator.Not   => IsTrue(a) ? 0.0 : 1.0,
                _                 => throw new FormatException($"逆波兰表达式运算符 {op} 未实现。"),
            };
            return;
        }

        double b = stack[first + 1];
        if (required == 3)
        {
            double c = stack[first + 2];
            stack[first] = op switch
            {
                // GLSL clamp 在上下界反向时也不抛异常。
                RpnOperator.Clamp      => Math.Min(Math.Max(a, b), c),
                RpnOperator.Mix        => a * (1.0 - c) + b * c,
                RpnOperator.SmoothStep => SmoothStepValue(a, b, c),
                _                      => throw new FormatException($"逆波兰表达式运算符 {op} 未实现。"),
            };
            return;
        }

        stack[first] = op switch
        {
            RpnOperator.Add            => a + b,
            RpnOperator.Subtract       => a - b,
            RpnOperator.Multiply       => a * b,
            RpnOperator.Divide         => a / b,
            RpnOperator.Modulo         => a % b,
            RpnOperator.Pow            => Math.Pow(a, b),
            RpnOperator.Min            => Math.Min(a, b),
            RpnOperator.Max            => Math.Max(a, b),
            RpnOperator.Step           => b < a ? 0.0 : 1.0,
            RpnOperator.Greater        => a > b ? 1.0 : 0.0,
            RpnOperator.Less           => a < b ? 1.0 : 0.0,
            RpnOperator.GreaterOrEqual => a >= b ? 1.0 : 0.0,
            RpnOperator.LessOrEqual    => a <= b ? 1.0 : 0.0,
            RpnOperator.Equal          => a == b ? 1.0 : 0.0,
            RpnOperator.NotEqual       => a != b ? 1.0 : 0.0,
            RpnOperator.And            => IsTrue(a) && IsTrue(b) ? 1.0 : 0.0,
            RpnOperator.Or             => IsTrue(a) || IsTrue(b) ? 1.0 : 0.0,
            RpnOperator.Xor            => IsTrue(a) != IsTrue(b) ? 1.0 : 0.0,
            _                          => throw new FormatException($"逆波兰表达式运算符 {op} 未实现。"),
        };
    }

    private static double SmoothStepValue(double edge0, double edge1, double value)
    {
        if (edge0 == edge1) return value < edge0 ? 0.0 : 1.0;

        double t = (value - edge0) / (edge1 - edge0);
        t = t < 0.0 ? 0.0 : (t > 1.0 ? 1.0 : t);

        return t * t * (3.0 - 2.0 * t);
    }
}
