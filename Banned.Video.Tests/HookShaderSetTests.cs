using Banned.Video.Core.Models;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="HookShaderSet" />：空快照、内容变化的世代递增、相同引用序列复用实例、
///         构造时复制引用不保留调用方集合，以及 <see langword="null" /> 输入的拒绝。</para>
///     <para>Verifies <see cref="HookShaderSet" />: the empty snapshot, generation increments on content change, instance reuse for
///         an identical reference sequence, reference copying so the caller's collection is never retained, and rejection of
///         <see langword="null" /> input.</para>
/// </summary>
[TestFixture]
public sealed class HookShaderSetTests
{
    private static MpvHookShader CreateShader(string name) =>
        new(name, "0000000000000000000000000000000000000000000000000000000000000000", Array.Empty<MpvHookPass>());

    /// <summary>
    ///     <para>验证空快照不含着色器且世代号为 <c>0</c>。</para>
    ///     <para>Verifies the empty snapshot has no shaders and generation <c>0</c>.</para>
    /// </summary>
    [Test]
    public void Empty_HasNoShadersAndZeroGeneration()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HookShaderSet.Empty.Shaders, Is.Empty);
            Assert.That(HookShaderSet.Empty.Generation, Is.Zero);
        });
    }

    /// <summary>
    ///     <para>验证快照内容变化时世代号递增，同序同引用的重复设置返回同一实例且不改变世代号。</para>
    ///     <para>Verifies the generation increments when the content changes, while re-applying the same references in the same order returns the same instance and keeps the generation.</para>
    /// </summary>
    [Test]
    public void With_IncrementsGenerationOnlyOnContentChange()
    {
        MpvHookShader first  = CreateShader("first.hook");
        MpvHookShader second = CreateShader("second.hook");

        HookShaderSet one = HookShaderSet.Empty.With(new[] { first });
        Assert.Multiple(() =>
        {
            Assert.That(one.Generation, Is.EqualTo(1));
            Assert.That(one.Shaders, Is.EqualTo(new[] { first }));
        });

        HookShaderSet again = one.With(new[] { first });
        Assert.That(again, Is.SameAs(one), "identical reference sequence");

        HookShaderSet two = one.With(new[] { first, second });
        Assert.Multiple(() =>
        {
            Assert.That(two.Generation, Is.EqualTo(2));
            Assert.That(two.Shaders, Is.EqualTo(new[] { first, second }));
        });

        HookShaderSet reordered = two.With(new[] { second, first });
        Assert.That(reordered.Generation, Is.EqualTo(3), "order is part of the content");

        HookShaderSet cleared = reordered.With(Array.Empty<MpvHookShader>());
        Assert.Multiple(() =>
        {
            Assert.That(cleared.Generation, Is.EqualTo(4));
            Assert.That(cleared.Shaders, Is.Empty);
        });
    }

    /// <summary>
    ///     <para>验证快照复制传入序列：构造后修改调用方的可变列表不影响已有快照。</para>
    ///     <para>Verifies the snapshot copies the incoming sequence: mutating the caller's mutable list after construction does not affect the existing snapshot.</para>
    /// </summary>
    [Test]
    public void With_CopiesCallerCollection()
    {
        MpvHookShader first  = CreateShader("first.hook");
        MpvHookShader second = CreateShader("second.hook");
        List<MpvHookShader> mutable = new() { first };

        HookShaderSet snapshot = HookShaderSet.Empty.With(mutable);
        mutable.Add(second);

        Assert.That(snapshot.Shaders, Is.EqualTo(new[] { first }));
    }

    /// <summary>
    ///     <para>验证 <see langword="null" /> 序列与含 <see langword="null" /> 元素的序列都被拒绝。</para>
    ///     <para>Verifies both a <see langword="null" /> sequence and a sequence containing a <see langword="null" /> element are rejected.</para>
    /// </summary>
    [Test]
    public void With_RejectsNullInput()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(() => HookShaderSet.Empty.With(null!));
            Assert.Throws<ArgumentNullException>(() => HookShaderSet.Empty.With(new MpvHookShader[] { null! }));
        });
    }
}