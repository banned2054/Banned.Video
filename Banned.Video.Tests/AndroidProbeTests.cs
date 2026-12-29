using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Sandbox.Android.Services;
using Banned.Video.Vulkan.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证单槽探测的入口隔离与推进条件。</para>
///     <para>Verifies isolation and progression of the single-slot probe.</para>
/// </summary>
[TestFixture]
public sealed class AndroidProbeTests
{
    /// <summary>
    ///     <para>半透明白色只允许在裁剪内混合，区分未绘制、完全覆盖和裁剪泄漏。</para>
    ///     <para>Checks clipped translucent white and rejects missing, opaque or leaking overlays.</para>
    /// </summary>
    [TestCase(0, 128, 0, true)]
    [TestCase(128, 192, 127, true)]
    [TestCase(255, 255, 254, true)]
    [TestCase(32, 32, 32, false)]
    [TestCase(32, 255, 32, false)]
    [TestCase(32, 144, 144, false)]
    public void OverlayChecksBlendAndClipping(int source, int blended, int clipped, bool valid) =>
        Assert.That(AndroidProbeSession.MatchesOverlay(source, blended, clipped), Is.EqualTo(valid));

    /// <summary>
    ///     <para>内部单槽反复交接时不能覆盖在读帧，消费失败后隔离。</para>
    ///     <para>Prevents overwriting the single slot during reads and quarantines it on failure.</para>
    /// </summary>
    [Test]
    public void SingleSlotBlocksReuseUntilReturned()
    {
        var request = new SharedTextureTargetRequest(640, 360, SharedTexturePixelFormat.R8G8B8A8UNorm,
                                                     SharedTextureHandleKind.AHardwareBuffer, BufferCount: 1);
        Assert.That(Assert.Throws<ArgumentOutOfRangeException>(request.Validate)!.ParamName, Is.EqualTo("BufferCount"));

        var ring = new SharedTextureSlotRing(1);
        for (int i = 0; i < 300; i++)
        {
            Assert.That(ring.TryAcquireFreeSlot(out var token), Is.True);
            Assert.That(token.SlotIndex, Is.Zero);
            ring.MarkSubmitted(token);
            Assert.That(ring.InConsumerCount, Is.EqualTo(1));
            Assert.That(ring.TryAcquireFreeSlot(out _), Is.False);
            Assert.That(ring.Complete(token), Is.True);
            Assert.That(ring.InConsumerCount, Is.Zero);
        }

        Assert.That(ring.TryAcquireFreeSlot(out var failed), Is.True);
        ring.MarkSubmitted(failed);
        ring.Complete(failed, false);
        Assert.That(ring.GetState(0), Is.EqualTo(SharedTextureSlotState.ConsumerFailed));
        Assert.That(ring.TryAcquireFreeSlot(out _), Is.False);
    }

    /// <summary>
    ///     <para>触摸和渲染完成可按任意顺序到达，只能推进一次。</para>
    ///     <para>Allows touch and render completion in either order, advancing once.</para>
    /// </summary>
    [TestCase("TOUCH", "GL_DONE frames=300")]
    [TestCase("GL_DONE frames=300", "TOUCH")]
    public void GlRequiresTouchAndCompletion(string first, string second)
    {
        var run = new ProbeRun(false);
        Assert.That(run.Observe("GL_READY", out _), Is.False);
        Assert.That(run.Observe(first, out _), Is.False);
        Assert.That(run.Observe(second, out bool detach), Is.True);
        Assert.That(detach, Is.False);
        Assert.That(run.Observe(second, out _), Is.False);
    }

    /// <summary>
    ///     <para>共享轮只分离一次，并在排空完成后才推进。</para>
    ///     <para>Detaches the shared probe once and advances only after drain.</para>
    /// </summary>
    [Test]
    public void SharedWaitsForDrain()
    {
        var run = new ProbeRun(true);
        Assert.That(run.Observe("GL_READY", out _), Is.False);
        Assert.That(run.Observe("GL_DONE", out bool wrong), Is.False);
        Assert.That(wrong, Is.False);
        Assert.That(run.Observe("AHB_DONE frames=300", out bool detach), Is.False);
        Assert.That(detach, Is.True);
        Assert.That(run.Observe("AHB_DONE", out bool duplicate), Is.False);
        Assert.That(duplicate, Is.False);
        Assert.That(run.Observe("DRAINED", out _), Is.True);
        Assert.That(run.Observe("DRAINED", out _), Is.False);
    }

    /// <summary>
    ///     <para>提前排空或错误后迟到的成功消息失效。</para>
    ///     <para>Ignores late success after an early drain or error.</para>
    /// </summary>
    [TestCase("ERROR import")]
    [TestCase("DRAINED")]
    public void InterruptedProbeCannotAdvance(string stop)
    {
        var run = new ProbeRun(true);
        Assert.That(run.Observe("GL_READY", out _), Is.False);
        Assert.That(run.Observe(stop, out _), Is.False);
        Assert.That(run.Observe("AHB_DONE", out bool detach), Is.False);
        Assert.That(detach, Is.False);
        Assert.That(run.Observe("DRAINED", out _), Is.False);
    }

    /// <summary>
    ///     <para>非 Android 环境应拒绝探测且不启动 Vulkan。</para>
    ///     <para>Rejects probing outside Android without initializing Vulkan.</para>
    /// </summary>
    [Test]
    public void UnsupportedPlatformDoesNotInitialize()
    {
        if (OperatingSystem.IsAndroid()) Assert.Ignore("Requires a non-Android host.");
        using var engine = new VulkanRenderEngine();
        IAndroidSharedTextureEngine android = engine;
        Assert.That(android.ProbeAndroidSharedTexture(out string? error), Is.False);
        Assert.That(error, Is.Null);
        Assert.That(android.TryTakeAndroidFence(SharedTextureFrameToken.Invalid, out long serial, out int fd), Is.False);
        Assert.That(serial, Is.Zero);
        Assert.That(fd, Is.EqualTo(-1));
        Assert.Throws<PlatformNotSupportedException>(() => android.AttachAndroidSharedTarget(640, 360, 1));
        Assert.That(engine.IsInitialized, Is.False);
    }
}
