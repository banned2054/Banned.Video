using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="HookTextureSlots" /> 与 <see cref="HookTextureEnvironment" />：<c>//!SAVE</c> 目标按槽而非字符串判定覆盖、
///         主槽尺寸随覆盖更新、命名旁路纹理登记与同名更新、以及 <see cref="HookEvaluationContext" /> 的尺寸解析。</para>
///     <para>Verifies <see cref="HookTextureSlots" /> and <see cref="HookTextureEnvironment" />: slot-based rather than string-based
///         <c>//!SAVE</c> overwrite detection, main-slot size updates on overwrite, side-texture registration and same-name updates, and
///         size resolution through <see cref="HookEvaluationContext" />.</para>
/// </summary>
[TestFixture]
public sealed class HookTextureEnvironmentTests
{
    /// <summary>
    ///     <para>验证覆盖判定按阶段区分：<c>HOOKED</c> 在两阶段都覆盖主槽，<c>LUMA</c> 只在亮度阶段、<c>MAIN</c> 只在主图阶段覆盖主槽。</para>
    ///     <para>Verifies overwrite detection is stage-specific: <c>HOOKED</c> covers the main slot in both stages, while <c>LUMA</c> does so
    ///         only in the luma stage and <c>MAIN</c> only in the main stage.</para>
    /// </summary>
    [Test]
    public void OverwritesCurrentStage_IsStageSpecific()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HookTextureSlots.OverwritesCurrentStage("HOOKED", MpvHookStage.Luma), Is.True);
            Assert.That(HookTextureSlots.OverwritesCurrentStage("HOOKED", MpvHookStage.Main), Is.True);
            Assert.That(HookTextureSlots.OverwritesCurrentStage("hooked", MpvHookStage.Main), Is.True, "case-insensitive");

            Assert.That(HookTextureSlots.OverwritesCurrentStage("LUMA", MpvHookStage.Luma), Is.True);
            Assert.That(HookTextureSlots.OverwritesCurrentStage("LUMA", MpvHookStage.Main), Is.False, "LUMA is a side texture in MAIN");

            Assert.That(HookTextureSlots.OverwritesCurrentStage("MAIN", MpvHookStage.Main), Is.True);
            Assert.That(HookTextureSlots.OverwritesCurrentStage("MAIN", MpvHookStage.Luma), Is.False, "MAIN is a side texture in LUMA");

            Assert.That(HookTextureSlots.OverwritesCurrentStage("TMP", MpvHookStage.Main), Is.False);
        });
    }

    /// <summary>
    ///     <para>验证覆盖主槽时更新主槽尺寸，写入旁路名称时主槽保持不变并登记该名称。</para>
    ///     <para>Verifies overwriting the main slot updates its size, while writing a side name leaves the main slot untouched and registers that name.</para>
    /// </summary>
    [Test]
    public void SetSlot_OverwriteUpdatesMainSlotWhileSideNameRegisters()
    {
        HookTextureEnvironment environment = new(MpvHookStage.Main, 640, 360);

        environment.SetSlot("TMP", 320, 180);
        Assert.Multiple(() =>
        {
            Assert.That(environment.CurrentWidth, Is.EqualTo(640), "main slot untouched by side save");
            Assert.That(environment.CurrentHeight, Is.EqualTo(360));
            Assert.That(environment.NamedTextureCount, Is.EqualTo(1));
        });

        environment.SetSlot("MAIN", 1280, 720);
        Assert.Multiple(() =>
        {
            Assert.That(environment.CurrentWidth, Is.EqualTo(1280));
            Assert.That(environment.CurrentHeight, Is.EqualTo(720));
            Assert.That(environment.NamedTextureCount, Is.EqualTo(1), "MAIN is the main slot, not a side texture");
        });
    }

    /// <summary>
    ///     <para>验证同名旁路纹理再次保存时按大小写不敏感更新尺寸而不是新增条目。</para>
    ///     <para>Verifies saving to the same side name again updates its size case-insensitively instead of adding an entry.</para>
    /// </summary>
    [Test]
    public void SetSlot_UpdatesSameSideTextureInPlace()
    {
        HookTextureEnvironment environment = new(MpvHookStage.Main, 640, 360);

        environment.SetSlot("TMP", 320, 180);
        environment.SetSlot("tmp", 160, 90);

        Assert.That(environment.NamedTextureCount, Is.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(environment.TryGetSize("TMP", out int width, out int height), Is.True);
            Assert.That(width, Is.EqualTo(160));
            Assert.That(height, Is.EqualTo(90));
        });
    }

    /// <summary>
    ///     <para>验证尺寸查询：主槽名与 <c>HOOKED</c> 返回主槽尺寸，未定义名称返回 <see langword="false" />。</para>
    ///     <para>Verifies size lookup: the main-slot name and <c>HOOKED</c> return the main-slot size, and undefined names return <see langword="false" />.</para>
    /// </summary>
    [Test]
    public void TryGetSize_ResolvesMainSlotAndRejectsUnknownNames()
    {
        HookTextureEnvironment environment = new(MpvHookStage.Luma, 1920, 1080);

        Assert.Multiple(() =>
        {
            Assert.That(environment.TryGetSize("HOOKED", out int hookedWidth, out int hookedHeight), Is.True);
            Assert.That(hookedWidth, Is.EqualTo(1920));
            Assert.That(hookedHeight, Is.EqualTo(1080));

            Assert.That(environment.TryGetSize("LUMA", out int lumaWidth, out _), Is.True);
            Assert.That(lumaWidth, Is.EqualTo(1920));

            Assert.That(environment.TryGetSize("MAIN", out _, out _), Is.False, "MAIN is not a luma-stage slot");
            Assert.That(environment.TryGetSize("MISSING", out _, out _), Is.False);
        });
    }

    /// <summary>
    ///     <para>验证由环境构造的求值上下文能通过 <see cref="RpnEvaluator" /> 解析主槽与命名纹理尺寸，未定义名称求值为 <c>0.0</c>。</para>
    ///     <para>Verifies the evaluation context built from the environment resolves main-slot and named-texture sizes through
    ///         <see cref="RpnEvaluator" />, with undefined names evaluating to <c>0.0</c>.</para>
    /// </summary>
    [Test]
    public void CreateEvaluationContext_ResolvesSizesThroughRpn()
    {
        HookTextureEnvironment environment = new(MpvHookStage.Main, 1000, 500);
        environment.SetSlot("TMP", 250, 125);

        HookEvaluationContext context = environment.CreateEvaluationContext(
            3840, 2160, 1000, 500, 1000, 500, 1000, 500);

        Assert.Multiple(() =>
        {
            Assert.That(RpnEvaluator.Evaluate(RpnEvaluator.Compile("HOOKED.w"), in context), Is.EqualTo(1000.0));
            Assert.That(RpnEvaluator.Evaluate(RpnEvaluator.Compile("MAIN.h"), in context), Is.EqualTo(500.0));
            Assert.That(RpnEvaluator.Evaluate(RpnEvaluator.Compile("TMP.w 2 *"), in context), Is.EqualTo(500.0));
            Assert.That(RpnEvaluator.Evaluate(RpnEvaluator.Compile("OUTPUT.w"), in context), Is.EqualTo(3840.0));
            Assert.That(RpnEvaluator.Evaluate(RpnEvaluator.Compile("NATIVE.w"), in context), Is.EqualTo(1000.0));
            Assert.That(RpnEvaluator.Evaluate(RpnEvaluator.Compile("MISSING.w"), in context), Is.Zero);
        });
    }

    /// <summary>
    ///     <para>验证构造与写入非法尺寸时抛出 <see cref="ArgumentOutOfRangeException" />，避免建图期把 0 宽高带入 <c>VkImage</c> 创建。</para>
    ///     <para>Verifies non-positive sizes throw <see cref="ArgumentOutOfRangeException" /> so zero extents never reach <c>VkImage</c> creation.</para>
    /// </summary>
    [Test]
    public void NonPositiveSizes_AreRejected()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new HookTextureEnvironment(MpvHookStage.Main, 0, 360));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new HookTextureEnvironment(MpvHookStage.Main, 640, 0));

            HookTextureEnvironment environment = new(MpvHookStage.Main, 640, 360);
            Assert.Throws<ArgumentOutOfRangeException>(() => environment.SetSlot("TMP", 0, 180));
            Assert.Throws<ArgumentOutOfRangeException>(() => environment.SetSlot("MAIN", 1280, -1));
        });
    }
}