using Banned.Video.Avalonia.Presentation.Controls;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证收编后的 Android Skia 直采视觉对象默认值、诊断快照与无上下文排空行为。</para>
///     <para>Verifies defaults, diagnostic snapshots and context-free drain behavior of the integrated Android Skia visual.</para>
/// </summary>
[TestFixture]
public sealed class AndroidSkiaVisualTests
{
    /// <summary>
    ///     <para>默认在 Android EGL 宿主优先启用共享纹理直采，且默认走 Skia 直采而非独立 GLES 对照。</para>
    ///     <para>Enables Android EGL shared-texture direct sampling by default and prefers Skia direct sampling over the legacy GLES host.</para>
    /// </summary>
    [Test]
    public void VideoViewDefaultsPreferAndroidEglSkia()
    {
        var view = new VideoView();
        Assert.That(view.EnableAndroidSharedTexture, Is.True);
        Assert.That(view.UseAndroidLegacyComposition, Is.False);
        Assert.That(view.AndroidDiagnosticCallback, Is.Null);
        Assert.That(view.AndroidSkiaDiagnostics, Is.Null);
    }

    /// <summary>
    ///     <para>未完成首次上下文验证时，排空不应触达原生 EGL 库并应触发一次诊断回调。</para>
    ///     <para>Draining before any context initialization skips native EGL calls and invokes the diagnostic callback once.</para>
    /// </summary>
    [Test]
    public async Task DrainWithoutContextCompletesAndReportsSnapshot()
    {
        var messages = new List<string>();
        var visual = new AndroidSkiaVisual(messages.Add);

        Assert.That(visual.Diagnostics, Is.EqualTo(new AndroidSkiaDiagnostics(null, null, 0, 0, 0, 0, 0, 0)));

        visual.OnMessage(visual.Drained);
        await visual.Drained.Task;

        Assert.That(messages, Has.Count.EqualTo(1));
        Assert.That(messages[0], Does.StartWith("SkiaDrain slots=0,0,0 draws=0 drawCpuMs=0.00 managedBytes=0"));

        // 停止后重复发送消息不应再次触发释放或回调。
        visual.OnMessage(visual.Drained);
        Assert.That(messages, Has.Count.EqualTo(1));
    }

    /// <summary>
    ///     <para>未注册诊断回调时排空正常完成。</para>
    ///     <para>Draining succeeds cleanly when no diagnostic callback is registered.</para>
    /// </summary>
    [Test]
    public async Task DrainWithoutDiagnosticCallbackCompletes()
    {
        var visual = new AndroidSkiaVisual();
        visual.OnMessage(visual.Drained);
        await visual.Drained.Task;
        Assert.That(visual.Drained.Task.IsCompletedSuccessfully, Is.True);
    }
}
