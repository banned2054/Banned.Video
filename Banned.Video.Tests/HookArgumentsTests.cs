using Banned.Video.Sandbox.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证沙盒外部着色器参数与仅合成自检的互斥规则。</para>
///     <para>Checks mutual exclusion of sandbox external shader arguments and composition-only self-tests.</para>
/// </summary>
[TestFixture]
public sealed class HookArgumentsTests
{
    /// <summary>
    ///     <para>仅合成自检在读取文件和创建窗口之前拒绝所有脚本请求。</para>
    ///     <para>Composition-only tests reject all script requests before file access and window creation.</para>
    /// </summary>
    [TestCase("--hook")]
    [TestCase("--hook=")]
    [TestCase("--hook=missing.glsl")]
    [TestCase("--HOOK=broken.hook")]
    [TestCase("--hook", "valid.hook")]
    public void CompositionOnly_RejectsAnyHook(params string[] args)
    {
        Assert.That(HookArguments.TryParse(args, true, out var hook), Is.False);
        Assert.That(hook.Error, Does.Contain("--hook"));
    }

    /// <summary>
    ///     <para>普通自检继续处理脚本和缺参，未指定脚本的仅合成自检仍可执行。</para>
    ///     <para>Full tests keep script and missing-argument handling, and composition-only tests still run without scripts.</para>
    /// </summary>
    [Test]
    public void OtherCombinations_PreserveExistingHandling()
    {
        Assert.That(HookArguments.TryParse(["--selftest-m7-only"], true, out var hook), Is.True);
        Assert.That(hook.Path, Is.Null);
        Assert.That(hook.Error, Is.Null);
        Assert.That(HookArguments.TryParse(["--hook"], false, out hook), Is.True);
        Assert.That(hook.Error, Does.Contain("missing"));
        Assert.That(HookArguments.TryParse(["--hook", "a.glsl"], false, out hook), Is.True);
        Assert.That(hook.Path, Is.EqualTo("a.glsl"));
        Assert.That(HookArguments.TryParse(["--hook=b.glsl"], false, out hook), Is.True);
        Assert.That(hook.Path, Is.EqualTo("b.glsl"));
    }
}
