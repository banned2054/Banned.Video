using Banned.Video.Sandbox.Services.M8;
using Banned.Video.Sandbox.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>不启动桌面生命周期，验证窗口选项及入口路由。</para>
///     <para>Checks window options and routing without starting the desktop lifetime.</para>
/// </summary>
[TestFixture]
public sealed class M8WindowArgumentsTests
{
    private static readonly string[] Required = ["--m8-mode=window", "--m8-input=x", "--m8-report=y"];

    /// <summary>
    ///     <para>默认不指定屏幕，也不强制回读。</para>
    ///     <para>Defaults to no screen constraint and no forced readback.</para>
    /// </summary>
    [Test]
    public void DefaultsToAutomaticComposition()
    {
        M8ArgumentResult result = M8Arguments.Parse(Required);
        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Arguments!.ScreenSelector, Is.Null);
        Assert.That(result.Arguments.ForceReadback, Is.False);
        Assert.That(result.Arguments.ExpectShared, Is.False);
        Assert.That(result.Arguments.PixelEvidence, Is.False);
    }

    /// <summary>
    ///     <para>保留缩放百分比，无值开关不吞掉后续参数。</para>
    ///     <para>Preserves scale percentages and leaves the next argument after a flag intact.</para>
    /// </summary>
    [Test]
    public void ParsesWindowOptions()
    {
        M8ArgumentResult result = M8Arguments.Parse([.. Required, "--M8-FORCE-READBACK", "--m8-screen=2560x1600@150%", "--m8-timeout=1000"]);
        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Arguments!.ScreenSelector, Is.EqualTo("2560x1600@150%"));
        Assert.That(result.Arguments.ForceReadback, Is.True);
        Assert.That(result.Arguments.TimeoutMilliseconds, Is.EqualTo(1000));
    }

    /// <summary>
    ///     <para>后台模式拒绝窗口专用开关。</para>
    ///     <para>Rejects window-only switches in background modes.</para>
    /// </summary>
    [TestCase("decode", "--m8-screen=primary")]
    [TestCase("readback", "--m8-screen=primary")]
    [TestCase("decode", "--m8-force-readback")]
    [TestCase("readback", "--m8-force-readback")]
    [TestCase("decode", "--m8-expect-shared")]
    [TestCase("readback", "--m8-expect-shared")]
    [TestCase("decode", "--m8-pixel-evidence")]
    [TestCase("readback", "--m8-pixel-evidence")]
    public void RejectsWindowOptionsInBackground(string mode, string option)
    {
        M8ArgumentResult result = M8Arguments.Parse([$"--m8-mode={mode}", "--m8-input=x", "--m8-report=y", option]);
        Assert.That(result.Error.Kind, Is.EqualTo(M8ArgumentErrorKind.SwitchNotAllowedForMode));
    }

    /// <summary>
    ///     <para>拒绝重复开关、屏幕缺值和为标志赋值。</para>
    ///     <para>Rejects duplicate switches, missing selectors and values assigned to flags.</para>
    /// </summary>
    [TestCase("--m8-screen=")]
    [TestCase("--m8-screen", "--m8-force-readback")]
    [TestCase("--m8-force-readback=false")]
    [TestCase("--m8-force-readback", "--M8-FORCE-READBACK")]
    [TestCase("--m8-screen=primary", "--m8-screen=primary")]
    [TestCase("--m8-expect-shared=true")]
    [TestCase("--m8-expect-shared", "--M8-EXPECT-SHARED")]
    [TestCase("--m8-force-readback", "--m8-expect-shared")]
    [TestCase("--m8-expect-shared", "--m8-force-readback")]
    [TestCase("--m8-pixel-evidence=true")]
    [TestCase("--m8-pixel-evidence", "--M8-PIXEL-EVIDENCE")]
    public void RejectsInvalidOptions(params string[] options)
    {
        M8ArgumentResult result = M8Arguments.Parse([.. Required, .. options]);
        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Arguments, Is.Null);
    }

    /// <summary>
    ///     <para>严格验收只接受实际交付的共享帧，自动模式允许回读。</para>
    ///     <para>Strict acceptance requires actual shared deliveries, while auto permits readback.</para>
    /// </summary>
    [TestCase(0, 0, false)]
    [TestCase(0, 50, false)]
    [TestCase(49, 1, false)]
    [TestCase(50, 0, true)]
    public void ChecksActualSharedDeliveries(int shared, int readback, bool accepted)
    {
        M8ArgumentResult result = M8Arguments.Parse([.. Required, "--M8-EXPECT-SHARED", "--m8-screen", "primary"]);
        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Arguments!.ScreenSelector, Is.EqualTo("primary"));
        Assert.That(result.Arguments.ExpectShared, Is.True);
        Assert.That(result.Arguments.MeetsSharedExpectation(shared, readback), Is.EqualTo(accepted));
        Assert.That(M8Arguments.Parse(Required).Arguments!.MeetsSharedExpectation(shared, readback), Is.True);
    }

    /// <summary>
    ///     <para>显式前台取证支持共享与强制回读两种呈现路径。</para>
    ///     <para>Explicit foreground evidence supports both shared and forced readback presentation paths.</para>
    /// </summary>
    [TestCase("--m8-expect-shared")]
    [TestCase("--m8-force-readback")]
    public void ParsesExplicitForegroundEvidence(string presentation)
    {
        M8ArgumentResult result = M8Arguments.Parse([.. Required, "--M8-PIXEL-EVIDENCE", presentation]);
        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Arguments!.PixelEvidence, Is.True);
    }

    /// <summary>
    ///     <para>有效参数透传宿主退出码，已有报告阻止调用宿主。</para>
    ///     <para>Propagates the host exit code and prevents dispatch when the report already exists.</para>
    /// </summary>
    [Test]
    public void DispatchesOnlyValidatedWindowRequests()
    {
        string input = Path.GetTempFileName();
        string report = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            string[] args = ["--m8-mode=window", $"--m8-input={input}", $"--m8-report={report}", "--m8-screen", "primary"];
            Assert.That(M8EntryPoint.Run(args, options => options.ScreenSelector == "primary" ? 7 : 8), Is.EqualTo(7));
            using var existing = new FileStream(report, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
            Assert.That(M8EntryPoint.Run(args, _ => 7), Is.EqualTo(M8EntryPoint.ArgumentsRejectedExitCode));
        }
        finally
        {
            File.Delete(input);
        }
    }
}
