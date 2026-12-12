using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="RpnEvaluator" />：算术/数学/比较/逻辑/栈操作、纹理尺寸变量解析、<c>//!WHEN</c> 真值约定、
///         非法表达式的诊断，以及求值路径零托管堆分配。期望值一律按公开数学定义或 GLSL 语义独立给出。</para>
///     <para>Verifies <see cref="RpnEvaluator" />: arithmetic/math/comparison/logic/stack operations, texture size variable
///         resolution, the <c>//!WHEN</c> truth convention, invalid-expression diagnostics, and the zero managed heap allocation
///         of the evaluation path. Expected values follow published definitions or GLSL semantics and are derived independently.</para>
/// </summary>
[TestFixture]
public sealed class RpnEvaluatorTests
{
    private const int OutputWidth   = 1920;
    private const int OutputHeight  = 1080;
    private const int NativeWidth   = 640;
    private const int NativeHeight  = 360;
    private const int HookedWidth   = 320;
    private const int HookedHeight  = 180;
    private const int LumaWidth     = 1024;
    private const int LumaHeight    = 576;
    private const int MainWidth     = 1280;
    private const int MainHeight    = 720;

    private static HookEvaluationContext CreateContext() => new(
        OutputWidth, OutputHeight, NativeWidth, NativeHeight, HookedWidth, HookedHeight, LumaWidth, LumaHeight, MainWidth, MainHeight);

    private static double Evaluate(string expression, HookEvaluationContext? context = null)
    {
        RpnToken[] tokens = RpnEvaluator.Compile(expression);

        return RpnEvaluator.Evaluate(tokens, context ?? CreateContext());
    }

    /// <summary>
    ///     <para>验证整数与浮点字面量的算术运算结果。</para>
    ///     <para>Verifies arithmetic results for integer and floating-point literals.</para>
    /// </summary>
    /// <param name="expression"><para>待求值表达式。</para><para>Expression to evaluate.</para></param>
    /// <param name="expected"><para>期望结果。</para><para>Expected result.</para></param>
    [TestCase("1 2 +", 3.0)]
    [TestCase("10 3 -", 7.0)]
    [TestCase("4 5 *", 20.0)]
    [TestCase("9 2 /", 4.5)]
    [TestCase("7 4 %", 3.0)]
    [TestCase("2 10 pow", 1024.0)]
    [TestCase("1.5 2.5 +", 4.0)]
    [TestCase("-3 2 *", -6.0)]
    [TestCase("1e3 2 /", 500.0)]
    public void Arithmetic_ReturnsExpectedValue(string expression, double expected) =>
        Assert.That(Evaluate(expression), Is.EqualTo(expected).Within(1e-9), expression);

    /// <summary>
    ///     <para>验证数学函数按公开定义求值。</para>
    ///     <para>Verifies math functions evaluate per published definitions.</para>
    /// </summary>
    /// <param name="expression"><para>待求值表达式。</para><para>Expression to evaluate.</para></param>
    /// <param name="expected"><para>期望结果。</para><para>Expected result.</para></param>
    [TestCase("16 sqrt", 4.0)]
    [TestCase("0 exp", 1.0)]
    [TestCase("1 log", 0.0)]
    [TestCase("-7 abs", 7.0)]
    [TestCase("2.7 floor", 2.0)]
    [TestCase("2.1 ceil", 3.0)]
    [TestCase("2.5 round", 2.0)]
    [TestCase("3 5 min", 3.0)]
    [TestCase("3 5 max", 5.0)]
    [TestCase("0 sin", 0.0)]
    [TestCase("0 cos", 1.0)]
    [TestCase("0 tan", 0.0)]
    public void MathFunctions_ReturnExpectedValue(string expression, double expected) =>
        Assert.That(Evaluate(expression), Is.EqualTo(expected).Within(1e-9), expression);

    /// <summary>
    ///     <para>验证 <c>round</c> 采用银行家舍入：<c>0.5</c> 舍入到最近的偶数，而非一律向上取整。</para>
    ///     <para>Verifies <c>round</c> uses banker's rounding: <c>0.5</c> rounds to the nearest even value instead of always rounding up.</para>
    /// </summary>
    [Test]
    public void Round_UsesBankersRounding()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Evaluate("2.5 round"), Is.EqualTo(2.0), "2.5");
            Assert.That(Evaluate("3.5 round"), Is.EqualTo(4.0), "3.5");
        });
    }

    /// <summary>
    ///     <para>验证 <c>clamp</c>、<c>mix</c>、<c>step</c>、<c>smoothstep</c> 按 GLSL 参数顺序求值。</para>
    ///     <para>Verifies that <c>clamp</c>, <c>mix</c>, <c>step</c>, and <c>smoothstep</c> evaluate in GLSL argument order.</para>
    /// </summary>
    /// <param name="expression"><para>待求值表达式。</para><para>Expression to evaluate.</para></param>
    /// <param name="expected"><para>期望结果。</para><para>Expected result.</para></param>
    [TestCase("5 0 3 clamp", 3.0)]
    [TestCase("-2 0 3 clamp", 0.0)]
    [TestCase("1 0 3 clamp", 1.0)]
    [TestCase("2 3 1 clamp", 1.0)]
    [TestCase("10 20 0.25 mix", 12.5)]
    [TestCase("3 5 step", 1.0)]
    [TestCase("7 5 step", 0.0)]
    [TestCase("0 1 0.5 smoothstep", 0.5)]
    [TestCase("0 1 2 smoothstep", 1.0)]
    [TestCase("3 3 3 smoothstep", 1.0)]
    [TestCase("3 3 2 smoothstep", 0.0)]
    [TestCase("100 4 sqrt 10 0.25 mix -", 96.0)]
    public void GlslFunctions_ReturnExpectedValue(string expression, double expected) =>
        Assert.That(Evaluate(expression), Is.EqualTo(expected).Within(1e-9), expression);

    /// <summary>
    ///     <para>验证比较运算：真为 <c>1</c>、假为 <c>0</c>，且 <c>=</c> 与 <c>==</c> 等价。</para>
    ///     <para>Verifies comparisons yield <c>1</c> for true and <c>0</c> for false, with <c>=</c> equivalent to <c>==</c>.</para>
    /// </summary>
    /// <param name="expression"><para>待求值表达式。</para><para>Expression to evaluate.</para></param>
    /// <param name="expected"><para>期望结果。</para><para>Expected result.</para></param>
    [TestCase("2 3 <", 1.0)]
    [TestCase("3 2 <", 0.0)]
    [TestCase("3 2 >", 1.0)]
    [TestCase("2 3 >", 0.0)]
    [TestCase("2 2 =", 1.0)]
    [TestCase("2 2 ==", 1.0)]
    [TestCase("2 3 !=", 1.0)]
    [TestCase("3 3 >=", 1.0)]
    [TestCase("2 3 >=", 0.0)]
    [TestCase("2 3 <=", 1.0)]
    public void Comparisons_ReturnOneOrZero(string expression, double expected) =>
        Assert.That(Evaluate(expression), Is.EqualTo(expected), expression);

    /// <summary>
    ///     <para>验证逻辑运算按"非零即真"求值，并支持符号与单词两种写法。</para>
    ///     <para>Verifies logical operations treat any non-zero value as true and accept both symbolic and word spellings.</para>
    /// </summary>
    /// <param name="expression"><para>待求值表达式。</para><para>Expression to evaluate.</para></param>
    /// <param name="expected"><para>期望结果。</para><para>Expected result.</para></param>
    [TestCase("1 1 and", 1.0)]
    [TestCase("1 0 and", 0.0)]
    [TestCase("1 1 &", 1.0)]
    [TestCase("0 0 or", 0.0)]
    [TestCase("1 0 or", 1.0)]
    [TestCase("0 1 |", 1.0)]
    [TestCase("1 1 xor", 0.0)]
    [TestCase("1 0 xor", 1.0)]
    [TestCase("0 not", 1.0)]
    [TestCase("5 not", 0.0)]
    [TestCase("0 !", 1.0)]
    public void LogicalOperations_TreatNonZeroAsTrue(string expression, double expected) =>
        Assert.That(Evaluate(expression), Is.EqualTo(expected), expression);

    /// <summary>
    ///     <para>验证 <c>dup</c>、<c>exch</c>、<c>pop</c> 的栈语义。</para>
    ///     <para>Verifies the stack semantics of <c>dup</c>, <c>exch</c>, and <c>pop</c>.</para>
    /// </summary>
    /// <param name="expression"><para>待求值表达式。</para><para>Expression to evaluate.</para></param>
    /// <param name="expected"><para>期望结果。</para><para>Expected result.</para></param>
    [TestCase("5 dup +", 10.0)]
    [TestCase("1 2 exch -", 1.0)]
    [TestCase("5 7 pop", 5.0)]
    public void StackOperations_BehaveAsDocumented(string expression, double expected) =>
        Assert.That(Evaluate(expression), Is.EqualTo(expected), expression);

    /// <summary>
    ///     <para>验证纹理尺寸变量解析到对应的建图上下文字段，<c>.w</c> 与 <c>.width</c>、<c>.h</c> 与 <c>.height</c> 等价。</para>
    ///     <para>Verifies texture size variables resolve to the matching context field, with <c>.w</c> equivalent to <c>.width</c> and <c>.h</c> to <c>.height</c>.</para>
    /// </summary>
    /// <param name="expression"><para>待求值表达式。</para><para>Expression to evaluate.</para></param>
    /// <param name="expected"><para>期望结果。</para><para>Expected result.</para></param>
    [TestCase("HOOKED.w", HookedWidth)]
    [TestCase("HOOKED.width", HookedWidth)]
    [TestCase("HOOKED.h", HookedHeight)]
    [TestCase("HOOKED.height", HookedHeight)]
    [TestCase("NATIVE.w", NativeWidth)]
    [TestCase("NATIVE.h", NativeHeight)]
    [TestCase("OUTPUT.w", OutputWidth)]
    [TestCase("OUTPUT.h", OutputHeight)]
    [TestCase("LUMA.w", LumaWidth)]
    [TestCase("MAIN.h", MainHeight)]
    [TestCase("HOOKED.w 2 *", HookedWidth * 2)]
    [TestCase("HOOKED.w 2 /", HookedWidth / 2)]
    public void TextureSizeVariables_ResolveFromContext(string expression, double expected) =>
        Assert.That(Evaluate(expression), Is.EqualTo((double)expected), expression);

    /// <summary>
    ///     <para>验证未定义的命名纹理尺寸求值为 <c>0.0</c>，而回调提供的命名纹理返回其真实尺寸。</para>
    ///     <para>Verifies undefined named texture sizes evaluate to <c>0.0</c> while names supplied by the callback return their real size.</para>
    /// </summary>
    [Test]
    public void NamedTextureSizes_UseCallbackAndFallBackToZero()
    {
        HookEvaluationContext withoutLookup = CreateContext();
        Assert.That(Evaluate("TMP.w", withoutLookup), Is.Zero, "missing callback");
        Assert.That(Evaluate("TMP.h", withoutLookup), Is.Zero, "missing callback");

        HookEvaluationContext withLookup = CreateContext() with { NamedTextureSizes = LookupTemp };
        Assert.That(Evaluate("TMP.w", withLookup), Is.EqualTo(100.0));
        Assert.That(Evaluate("TMP.height", withLookup), Is.EqualTo(50.0));
        Assert.That(Evaluate("MISSING.w", withLookup), Is.Zero, "unknown name");

        static bool LookupTemp(ReadOnlySpan<char> name, out int width, out int height)
        {
            if (!name.SequenceEqual("TMP"))
            {
                width  = 0;
                height = 0;
                return false;
            }

            width  = 100;
            height = 50;
            return true;
        }
    }

    /// <summary>
    ///     <para>验证 <c>pi</c> 常量与建图期不可解析的运行时变量求值为 <c>0.0</c>。</para>
    ///     <para>Verifies the <c>pi</c> constant and runtime variables that cannot be resolved at graph-build time evaluate to <c>0.0</c>.</para>
    /// </summary>
    [Test]
    public void PiConstantAndRuntimeVariables_EvaluateAsDocumented()
    {
        Assert.That(Evaluate("pi"), Is.EqualTo(Math.PI).Within(1e-12));
        Assert.That(Evaluate("frame"), Is.Zero);
        Assert.That(Evaluate("random"), Is.Zero);
        Assert.That(Evaluate("pos"), Is.Zero);
        Assert.That(Evaluate("time"), Is.Zero);
    }

    /// <summary>
    ///     <para>验证 <see cref="RpnEvaluator.IsTrue" /> 按本项目约定判定：非零且非 <see cref="double.NaN" /> 为真。</para>
    ///     <para>Verifies <see cref="RpnEvaluator.IsTrue" /> follows this project's convention: non-zero and not <see cref="double.NaN" /> is true.</para>
    /// </summary>
    [Test]
    public void IsTrue_FollowsMpvConvention()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RpnEvaluator.IsTrue(1.0),    Is.True,  "1.0");
            Assert.That(RpnEvaluator.IsTrue(-1.0),   Is.True,  "-1.0");
            Assert.That(RpnEvaluator.IsTrue(1e-12),  Is.True,  "1e-12");
            Assert.That(RpnEvaluator.IsTrue(0.0),    Is.False, "0.0");
            Assert.That(RpnEvaluator.IsTrue(-0.0),   Is.False, "-0.0");
            Assert.That(RpnEvaluator.IsTrue(double.NaN), Is.False, "NaN");
            Assert.That(RpnEvaluator.IsTrue(double.PositiveInfinity), Is.True, "+Infinity");
            Assert.That(RpnEvaluator.IsTrue(double.NegativeInfinity), Is.True, "-Infinity");
        });
    }

    /// <summary>
    ///     <para>验证 <c>//!WHEN</c> 条件判定：负数与正数为真，<c>0</c> 与 <c>NaN</c> 为假。</para>
    ///     <para>Verifies <c>//!WHEN</c> condition results: negative and positive values are true, while <c>0</c> and <c>NaN</c> are false.</para>
    /// </summary>
    [Test]
    public void EvaluateCondition_UsesNonZeroAndNonNaNRule()
    {
        HookEvaluationContext context = CreateContext();

        Assert.That(RpnEvaluator.EvaluateCondition(RpnEvaluator.Compile("-1"), in context), Is.True, "-1");
        Assert.That(RpnEvaluator.EvaluateCondition(RpnEvaluator.Compile("2 1 -"), in context), Is.True, "1");
        Assert.That(RpnEvaluator.EvaluateCondition(RpnEvaluator.Compile("0"), in context), Is.False, "0");
        Assert.That(RpnEvaluator.EvaluateCondition(RpnEvaluator.Compile("0 0 /"), in context), Is.False, "NaN");
        Assert.That(RpnEvaluator.EvaluateCondition(RpnEvaluator.Compile("1 0 /"), in context), Is.True, "+Infinity");
        Assert.That(RpnEvaluator.EvaluateCondition(RpnEvaluator.Compile("HOOKED.w OUTPUT.w ="), in context), Is.False, "false comparison");
    }

    /// <summary>
    ///     <para>验证非法表达式在编译期即抛出 <see cref="FormatException" />：空表达式、未知记号、操作数不足、栈深不为 1、非法尺寸后缀。</para>
    ///     <para>Verifies invalid expressions throw <see cref="FormatException" /> at compile time: empty input, unknown tokens, missing operands, stack depth other than 1, and invalid size suffixes.</para>
    /// </summary>
    /// <param name="expression"><para>非法表达式。</para><para>The invalid expression.</para></param>
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("foo")]
    [TestCase("1 +")]
    [TestCase("1 2")]
    [TestCase("1 2 3")]
    [TestCase("TMP.size")]
    [TestCase("clamp 1 2")]
    [TestCase("1 2 exch")]
    public void Compile_RejectsInvalidExpressions(string expression) =>
        Assert.Throws<FormatException>(() => RpnEvaluator.Compile(expression), expression);

    /// <summary>
    ///     <para>验证空记号序列求值被拒绝。</para>
    ///     <para>Verifies evaluating an empty token sequence is rejected.</para>
    /// </summary>
    [Test]
    public void Evaluate_RejectsEmptyTokenSequence()
    {
        HookEvaluationContext context = CreateContext();

        Assert.Throws<FormatException>(() => RpnEvaluator.Evaluate(default, in context));
    }

    /// <summary>
    ///     <para>手工记号绕过编译时，求值器仍须在读取操作数前拒绝栈下溢。</para>
    ///     <para>Evaluation must reject stack underflow before reading operands even when tokens bypass compilation.</para>
    /// </summary>
    [TestCase(RpnOperator.Sqrt, 0)]
    [TestCase(RpnOperator.Step, 1)]
    [TestCase(RpnOperator.Mix, 2)]
    [TestCase(RpnOperator.Duplicate, 0)]
    [TestCase(RpnOperator.Exchange, 1)]
    [TestCase(RpnOperator.Pop, 0)]
    public void Evaluate_RejectsMissingOperands(RpnOperator op, int depth)
    {
        RpnToken[] tokens = new RpnToken[depth + 1];
        Array.Fill(tokens, RpnToken.CreateNumber(1));
        tokens[^1] = RpnToken.CreateOperator(op);

        FormatException error = Assert.Throws<FormatException>(() => RpnEvaluator.Evaluate(tokens, default))!;
        Assert.That(error.Message, Does.Contain(op.ToString()));
    }

    /// <summary>
    ///     <para>验证满栈时可原位计算，但手工追加的数字或复制操作必须被拒绝。</para>
    ///     <para>A full stack allows in-place evaluation but must reject a manually appended number or duplicate.</para>
    /// </summary>
    [Test]
    public void Evaluate_EnforcesStackCapacityForManualTokens()
    {
        int limit = RpnEvaluator.MaxStackDepth;
        RpnToken[] tokens = new RpnToken[limit * 2 + 1];
        Array.Fill(tokens, RpnToken.CreateNumber(4), 0, limit);
        tokens[limit] = RpnToken.CreateOperator(RpnOperator.Sqrt);
        Array.Fill(tokens, RpnToken.CreateOperator(RpnOperator.Add), limit + 1, limit);
        Assert.That(RpnEvaluator.Evaluate(tokens.AsSpan(0, limit * 2), default), Is.EqualTo((limit - 1) * 4 + 2));

        tokens[limit] = RpnToken.CreateOperator(RpnOperator.Duplicate);
        Assert.Throws<FormatException>(() => RpnEvaluator.Evaluate(tokens, default));
        tokens[limit] = RpnToken.CreateNumber(1);
        Assert.Throws<FormatException>(() => RpnEvaluator.Evaluate(tokens, default));
    }

    /// <summary>
    ///     <para>验证求值热路径在 1000 次调用中零托管堆分配。</para>
    ///     <para>Verifies the evaluation hot path allocates zero managed heap bytes across 1000 calls.</para>
    /// </summary>
    [Test]
    public void Evaluate_PerformsNoManagedHeapAllocation()
    {
        RpnToken[] tokens = RpnEvaluator.Compile("HOOKED.w 2 * OUTPUT.h + NATIVE.w min 3 / 4 sqrt dup 10 0.25 mix exch pop *");
        HookEvaluationContext context = CreateContext();

        // 预热以排除首次调用的 JIT 与静态初始化开销。
        for (int i = 0; i < 64; i++) _ = RpnEvaluator.Evaluate(tokens, in context);

        long before = GC.GetAllocatedBytesForCurrentThread();
        double total = 0.0;
        for (int i = 0; i < 1000; i++) total += RpnEvaluator.Evaluate(tokens, in context);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.Zero, "allocated bytes across 1000 evaluations");
        Assert.That(total, Is.GreaterThan(0.0), "accumulated result");
    }
}
