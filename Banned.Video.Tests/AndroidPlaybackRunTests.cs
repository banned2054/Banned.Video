using Banned.Video.Sandbox.Android.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 Android 播放对照的参数隔离和交付统计。</para>
///     <para>Verifies Android comparison settings and delivery measurements.</para>
/// </summary>
[TestFixture]
public sealed class AndroidPlaybackRunTests
{
    /// <summary>
    ///     <para>仅显式选择 EGL 共享组时允许直采。</para>
    ///     <para>Allows direct sampling only for explicitly selected EGL sharing groups.</para>
    /// </summary>
    [TestCase(false, "C", false)]
    [TestCase(true, "B", false)]
    [TestCase(true, "C", true)]
    [TestCase(true, "D", true)]
    public void DirectSamplingRequiresSharedGroup(bool egl, string group, bool expected)
    {
        Assert.That(PlaybackRun.Select(egl, group, "ref", -1, false, true).Skia, Is.EqualTo(expected));
        Assert.That(PlaybackRun.Select(egl, group, "ref", -1, false).Skia, Is.False);
    }

    /// <summary>
    ///     <para>等待超时不能提前放行，也不能覆盖稍后的清理结果。</para>
    ///     <para>A warning cannot authorize early restart or override a late cleanup result.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task DelayedCleanupUsesFinalResult(bool clean)
    {
        var cleanup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int warnings = 0;
        var confirmation = PlaybackDrain.ConfirmAsync(cleanup.Task, TimeSpan.Zero, () => warnings++);
        Assert.That(confirmation.IsCompleted, Is.False);
        Assert.That(warnings, Is.EqualTo(1));
        cleanup.SetResult(clean);
        Assert.That(await confirmation, Is.EqualTo(clean));
    }

    /// <summary>
    ///     <para>只有显式选择的 EGL 共享组才允许故障注入。</para>
    ///     <para>Allows injection only for explicitly selected EGL sharing groups.</para>
    /// </summary>
    [TestCase(false, "D", 'A', false)]
    [TestCase(true, null, 'B', false)]
    [TestCase(true, "B", 'B', false)]
    [TestCase(true, "C", 'C', true)]
    [TestCase(true, "D", 'D', true)]
    public void SelectsMode(bool egl, string? group, char expected, bool share)
    {
        var run = PlaybackRun.Select(egl, group, "ref", 30, true);
        Assert.That(run, Is.EqualTo(new PlaybackRun(expected, 3008, 1743, share ? 30 : -1, true)));
        Assert.That(run.Share, Is.EqualTo(share));
    }

    /// <summary>
    ///     <para>默认随屏幕变化，高清组固定为物理像素。</para>
    ///     <para>Follows screen dimensions by default and pins HD to physical pixels.</para>
    /// </summary>
    [Test]
    public void SelectsSize()
    {
        Assert.That(PlaybackRun.Select(false, null, null, -1, false), Is.EqualTo(new PlaybackRun('A', 0, 0, -1, false)));
        Assert.That(PlaybackRun.Select(true, "C", "hd", -1, false), Is.EqualTo(new PlaybackRun('C', 1920, 1080, -1, false)));
    }

    /// <summary>
    ///     <para>重复和迟到帧不污染交付间隔及漏帧统计。</para>
    ///     <para>Excludes repeated and late frames from delivery intervals and gaps.</para>
    /// </summary>
    [Test]
    public void MeasuresUniqueFrames()
    {
        var series = new DeliverySeries();
        series.Record(0, 0);
        series.Record(1, 200000);
        series.Record(1, 210000);
        series.Record(0, 220000);
        series.Record(5, 1000000);
        series.Record(6, 1300000);
        Assert.That(series.Summarize(), Is.EqualTo((30d, 80d, 80d, 3L)));
    }
}
