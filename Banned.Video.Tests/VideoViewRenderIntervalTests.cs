using Avalonia.Threading;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Sandbox.Services.M9;
using System.Runtime.CompilerServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 VideoView 实例级渲染节拍设置、单定时器复用、原始定时器间隔基准重置与 M9Diagnostics 独立统计。</para>
///     <para>Verifies per-instance VideoView render interval configuration, single-timer reuse, raw timer gap baseline resets and independent M9Diagnostics tracking.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class VideoViewRenderIntervalTests
{
    /// <summary>
    ///     <para>读取内部渲染定时器引用以验证不创建第二个定时器。</para>
    ///     <para>Accesses the internal render timer reference to verify no second timer is created.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_renderTimer")]
    private static extern ref DispatcherTimer RenderTimerField(VideoView view);

    /// <summary>
    ///     <para>直接触发内部自动渲染节拍回调以离线模拟定时器触发。</para>
    ///     <para>Invokes the internal render tick handler directly to simulate timer callbacks offline.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnRenderTick")]
    private static extern void InvokeRenderTick(VideoView view, object? sender, EventArgs e);

    /// <summary>
    ///     <para>验证默认间隔保持 16 ms、实例级可设为 8 ms 且不同实例互不污染、不新建定时器，同时拒绝零与负间隔。</para>
    ///     <para>Verifies default 16 ms interval, isolated 8 ms per-instance override without creating a second timer, and rejection of non-positive intervals.</para>
    /// </summary>
    [Test]
    public void SetRenderInterval_IsolatesInstancesReusesSingleTimerAndRejectsNonPositive()
    {
        Dispatcher.UIThread.VerifyAccess();
        var defaultView = new VideoView();
        var m9View = new VideoView();
        DispatcherTimer originalTimer = RenderTimerField(m9View);

        Assert.That(defaultView.RenderIntervalSetting, Is.EqualTo(TimeSpan.FromMilliseconds(16)));
        Assert.That(m9View.RenderIntervalSetting, Is.EqualTo(TimeSpan.FromMilliseconds(16)));

        m9View.SetRenderInterval(TimeSpan.FromMilliseconds(8));
        Assert.That(m9View.RenderIntervalSetting, Is.EqualTo(TimeSpan.FromMilliseconds(8)));
        Assert.That(defaultView.RenderIntervalSetting, Is.EqualTo(TimeSpan.FromMilliseconds(16)));
        Assert.That(RenderTimerField(m9View), Is.SameAs(originalTimer));

        Assert.Throws<ArgumentOutOfRangeException>(() => m9View.SetRenderInterval(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => m9View.SetRenderInterval(TimeSpan.FromMilliseconds(-1)));
        Assert.That(m9View.RenderIntervalSetting, Is.EqualTo(TimeSpan.FromMilliseconds(8)));
    }

    /// <summary>
    ///     <para>验证手动 RenderSingleFrame() 不计入原始定时器间隔，且暂停/恢复与变更间隔均重置采样基准。</para>
    ///     <para>Verifies manual RenderSingleFrame() is excluded from raw timer gaps and pause/resume/interval updates reset the sampling baseline.</para>
    /// </summary>
    [Test]
    public void RenderTimerGap_ExcludesManualSingleFrameAndResetsOnPauseResume()
    {
        Dispatcher.UIThread.VerifyAccess();
        var view = new VideoView();
        DispatcherTimer timer = RenderTimerField(view);

        // 手动单步渲染不计入原始定时器间隔
        view.RenderSingleFrame();
        view.RenderSingleFrame();
        Assert.That(view.TryConsumeRenderTimerGapMs(out _), Is.False);

        // 首次自动定时器回调仅建立基准，第二次产生可消费间隔，消费后归位
        InvokeRenderTick(view, timer, EventArgs.Empty);
        Assert.That(view.TryConsumeRenderTimerGapMs(out _), Is.False);
        Thread.Sleep(15);
        InvokeRenderTick(view, timer, EventArgs.Empty);
        Assert.That(view.TryConsumeRenderTimerGapMs(out double firstGapMs), Is.True);
        Assert.That(firstGapMs, Is.GreaterThanOrEqualTo(5.0));
        Assert.That(view.TryConsumeRenderTimerGapMs(out _), Is.False);

        // 暂停与恢复重置基准：恢复后的首拍不把暂停时长当作间隔
        view.SetRenderPaused(true);
        Thread.Sleep(30);
        view.SetRenderPaused(false);
        InvokeRenderTick(view, timer, EventArgs.Empty);
        Assert.That(view.TryConsumeRenderTimerGapMs(out _), Is.False);

        // 重新设置间隔同样重置基准
        view.SetRenderInterval(TimeSpan.FromMilliseconds(8));
        InvokeRenderTick(view, timer, EventArgs.Empty);
        Assert.That(view.TryConsumeRenderTimerGapMs(out _), Is.False);
    }

    /// <summary>
    ///     <para>验证 M9DiagnosticRing 将 renderTimerGap 与 tickGap 独立统计并保持固定容量汇总准确。</para>
    ///     <para>Verifies M9DiagnosticRing tracks renderTimerGap independently from tickGap with accurate bounded summaries.</para>
    /// </summary>
    [Test]
    public void DiagnosticRing_TracksRenderTimerGapSeparatelyFromTickGap()
    {
        var ring = new M9DiagnosticRing();
        for (int i = 0; i < 100; i++)
        {
            double tickGap = i == 50 ? 32.0 : 16.0;
            double timerGap = i == 50 ? 15.0 : 8.0;
            ring.RecordTick(tickGap, audioQueryMs: 1.0, renderTimerGapMs: timerGap);
        }
        // NaN 样本（如手动单步或暂停恢复首拍）不应计入 renderTimerGap
        ring.RecordTick(16.0, audioQueryMs: double.NaN, renderTimerGapMs: double.NaN);

        M9DiagnosticsSummary summary = ring.Summarize();
        Assert.That(summary.TickGap.Count, Is.EqualTo(101));
        Assert.That(summary.TickGap.MedianMs, Is.EqualTo(16.0).Within(1.0));
        Assert.That(summary.TickGap.MaxMs, Is.EqualTo(32.0).Within(1e-6));

        Assert.That(summary.RenderTimerGap.Count, Is.EqualTo(100));
        Assert.That(summary.RenderTimerGap.MedianMs, Is.EqualTo(8.0).Within(1.0));
        Assert.That(summary.RenderTimerGap.MaxMs, Is.EqualTo(15.0).Within(1e-6));
    }
}
