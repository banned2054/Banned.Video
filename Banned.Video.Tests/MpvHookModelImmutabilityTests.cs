using Banned.Video.Core.Models;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="MpvHookShader" /> 与 <see cref="MpvHookPass" /> 在构造或初始化赋值时复制集合，
///         实例不保留调用方的可变集合，因此发布后修改原集合不会改变已发布快照。</para>
///     <para>Verifies that <see cref="MpvHookShader" /> and <see cref="MpvHookPass" /> copy their collections during construction
///         or init assignment, so an instance never retains a caller's mutable collection and mutating the source afterwards cannot
///         change a published snapshot.</para>
/// </summary>
[TestFixture]
public sealed class MpvHookModelImmutabilityTests
{
    private const string ZeroHash = "0000000000000000000000000000000000000000000000000000000000000000";

    private static MpvHookPass CreatePass(MpvHookStage stage = MpvHookStage.Main) =>
        new() { Stages = new[] { stage } };

    /// <summary>
    ///     <para>验证构造后向调用方的 Pass 列表追加元素不改变已发布着色器的 Pass 数量。</para>
    ///     <para>Verifies appending to the caller's pass list after construction does not change the published shader's pass count.</para>
    /// </summary>
    [Test]
    public void MpvHookShader_CopiesPassList()
    {
        List<MpvHookPass> passes = new() { CreatePass() };

        MpvHookShader shader = new("copy-passes.hook", ZeroHash, passes);
        passes.Add(CreatePass(MpvHookStage.Luma));

        Assert.That(shader.Passes, Has.Count.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证构造后向调用方的诊断列表追加元素不改变已发布着色器的诊断数量。</para>
    ///     <para>Verifies appending to the caller's diagnostics list after construction does not change the published shader's diagnostic count.</para>
    /// </summary>
    [Test]
    public void MpvHookShader_CopiesDiagnosticsList()
    {
        List<HookDiagnostic> diagnostics = new()
        {
            new(HookDiagnosticSeverity.Warning, "first", "copy-diagnostics.hook", 0, 1),
        };

        MpvHookShader shader = new("copy-diagnostics.hook", ZeroHash, Array.Empty<MpvHookPass>(), diagnostics);
        diagnostics.Add(new HookDiagnostic(HookDiagnosticSeverity.Error, "second", "copy-diagnostics.hook", 0, 2));

        Assert.That(shader.Diagnostics, Has.Count.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证对象初始化器赋值后修改调用方的阶段列表不改变 Pass 的阶段数量。</para>
    ///     <para>Verifies mutating the caller's stage list after init assignment does not change the pass's stage count.</para>
    /// </summary>
    [Test]
    public void MpvHookPass_CopiesStagesOnInit()
    {
        List<MpvHookStage> stages = new() { MpvHookStage.Main };

        MpvHookPass pass = new() { Stages = stages };
        stages.Add(MpvHookStage.Output);

        Assert.That(pass.Stages, Has.Count.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证对象初始化器赋值后修改调用方的绑定列表不改变 Pass 的绑定数量。</para>
    ///     <para>Verifies mutating the caller's binding list after init assignment does not change the pass's binding count.</para>
    /// </summary>
    [Test]
    public void MpvHookPass_CopiesBindingsOnInit()
    {
        List<string> bindings = new() { "HOOKED" };

        MpvHookPass pass = new()
        {
            Stages   = new[] { MpvHookStage.Main },
            Bindings = bindings,
        };
        bindings.Add("MAIN");

        Assert.That(pass.Bindings, Has.Count.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证对象初始化器赋值后修改调用方的阶段名列表不改变 Pass 的阶段名数量。</para>
    ///     <para>Verifies mutating the caller's stage-name list after init assignment does not change the pass's stage-name count.</para>
    /// </summary>
    [Test]
    public void MpvHookPass_CopiesStageNamesOnInit()
    {
        List<string> stageNames = new() { "MAIN" };

        MpvHookPass pass = new()
        {
            Stages     = new[] { MpvHookStage.Main },
            StageNames = stageNames,
        };
        stageNames.Add("OUTPUT");

        Assert.That(pass.StageNames, Has.Count.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证阶段集合赋 <see langword="null" /> 时得到空集合而不是 <see langword="null" />。</para>
    ///     <para>Verifies assigning <see langword="null" /> to the stage collection yields an empty collection rather than <see langword="null" />.</para>
    /// </summary>
    [Test]
    public void MpvHookPass_NullStagesBecomesEmpty()
    {
        MpvHookPass pass = new() { Stages = null! };

        Assert.That(pass.Stages, Is.Not.Null.And.Empty);
    }
}