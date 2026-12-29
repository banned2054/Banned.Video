using Banned.Video.Avalonia.Presentation.Controls;
using NUnit.Framework;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证合成超时及回退后的最终解绑。</para>
///     <para>Checks composition deadlines and final detach after fallback.</para>
/// </summary>
[TestFixture]
public sealed class AndroidCompositionTimeoutTests
{
    /// <summary>
    ///     <para>仅超时且仍挂起的任务触发回退。</para>
    ///     <para>Only overdue pending operations trigger fallback.</para>
    /// </summary>
    [Test]
    public void PendingDeadline()
    {
        var pending = new TaskCompletionSource();
        Assert.That(AndroidCompositionHost.CheckCompletion(pending.Task, 100, 2099, "test"), Is.False);
        Assert.Throws<TimeoutException>(() => AndroidCompositionHost.CheckCompletion(pending.Task, 100, 2100, "test"));
        pending.SetResult();
        Assert.That(AndroidCompositionHost.CheckCompletion(pending.Task, 100, 2101, "test"), Is.True);
    }

    /// <summary>
    ///     <para>解绑等待迟到的清理并传递异常。</para>
    ///     <para>Detach waits for delayed cleanup and propagates failures.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task DelayedCleanup(bool fail)
    {
        var view = new VideoView();
        var cleanup = new TaskCompletionSource();
        view.TrackAndroidCleanup(cleanup.Task);
        Task drain = view.DetachEngineAsync();
        Assert.That(drain.IsCompleted, Is.False);
        Assert.That(view.DetachEngineAsync(), Is.SameAs(drain));
        if (fail)
        {
            cleanup.SetException(new InvalidOperationException());
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await drain);
        }
        else
        {
            cleanup.SetResult();
            Assert.That(drain.IsCompletedSuccessfully, Is.True);
        }
    }
}
