using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using static Banned.Video.Tests.PlaybackTestWait;
using static Banned.Video.Tests.PlaybackTimingSamples;

namespace Banned.Video.Tests;

/// <summary>
///     <para>独立推进媒体时间与单调时间，验证视频调度和终态协调。</para>
///     <para>Advances media and monotonic time independently to test scheduling and completion coordination.</para>
/// </summary>
[TestFixture]
public sealed class PlaybackMediaClockTests
{
    /// <summary>
    ///     <para>可冻结或暂时失效的媒体位置。</para>
    ///     <para>Media position that can freeze or become unavailable.</para>
    /// </summary>
    private sealed class Position : IMediaClockSource
    {
        internal long Milliseconds;
        internal bool Valid = true;

        /// <inheritdoc />
        public bool TryGetMediaTicks(out long ticks)
        {
            ticks = Milliseconds * MsTicks;
            return Valid;
        }
    }

    /// <summary>
    ///     <para>创建单帧会话，交付期限为一百毫秒。</para>
    ///     <para>Creates a one-frame session with a 100 ms delivery deadline.</para>
    /// </summary>
    private static PlaybackCore<PlaybackTestFrame> Single(
        ManualPlaybackClock clock, IMediaClockSource media, long pts = 0, long? origin = null, bool autoEnd = true)
    {
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(), PlaybackSourceStep.Frame(Ms(pts, 40)),
                                            PlaybackSourceStep.End);
        var options = new PlaybackCoreOptions { DeliveryTimeoutTicks = 100 * MsTicks };
        return new PlaybackCore<PlaybackTestFrame>(source, new PlaybackSubmitterScript(), clock, options,
                                                   media, origin, autoEnd);
    }

    /// <summary>
    ///     <para>保留共同原点两侧的首帧时间及已经对齐的时间戳。</para>
    ///     <para>Preserves offsets on both sides of the shared origin and already aligned timestamps.</para>
    /// </summary>
    [TestCase(250, true)]
    [TestCase(-250, true)]
    [TestCase(250, false)]
    [TestCase(-250, false)]
    public void FirstFrameKeepsOffset(int offset, bool injectOrigin)
    {
        var clock = new ManualPlaybackClock();
        var media = new Position { Milliseconds = offset - 1 };
        long origin = injectOrigin ? 1000 : 0;
        var core = Single(clock, media, origin + offset, injectOrigin ? origin * MsTicks : null);
        using var cleanup = new PlaybackCleanup(core, "共同原点");
        WaitForProducer(core, 1);
        var early = TickAt(core, clock, 0, PlaybackTickKind.NoDueFrame, -1);
        Assert.That(early.NextDueTicks, Is.EqualTo(offset * MsTicks));
        media.Milliseconds = offset;
        TickAt(core, clock, 5000, PlaybackTickKind.FrameSubmitted, 0);
    }

    /// <summary>
    ///     <para>变帧率下保留暂忙帧，拒绝非末帧后跳至最新到期帧。</para>
    ///     <para>Retains a busy frame and skips to the latest due VFR frame after a nonfinal rejection.</para>
    /// </summary>
    [Test]
    public void ExternalClockControlsVfrAndBackpressure()
    {
        var clock = new ManualPlaybackClock();
        var media = new Position { Valid = false };
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(),
            PlaybackSourceStep.Frame(Ms(0, 10)), PlaybackSourceStep.Frame(Ms(10, 50)),
            PlaybackSourceStep.Frame(Ms(60, 15)), PlaybackSourceStep.Frame(Ms(75, 40)), PlaybackSourceStep.End);
        var submitter = new PlaybackSubmitterScript(FrameSubmitStatus.Busy, FrameSubmitStatus.Accepted, FrameSubmitStatus.Rejected);
        var core = new PlaybackCore<PlaybackTestFrame>(source, submitter, clock, new PlaybackCoreOptions { QueueCapacity = 4 }, media);
        using var cleanup = new PlaybackCleanup(core, "外部时钟变帧率");
        WaitForProducer(core, 4);
        TickAt(core, clock, 0, PlaybackTickKind.NoDueFrame, -1);
        media.Valid = true;
        TickAt(core, clock, 1, PlaybackTickKind.Busy, 0);
        media.Milliseconds = 9;
        TickAt(core, clock, 2, PlaybackTickKind.FrameSubmitted, 0);
        TickAt(core, clock, 1000, PlaybackTickKind.NoDueFrame, -1);
        media.Milliseconds = 10;
        TickAt(core, clock, 1001, PlaybackTickKind.NoDueFrame, -1);
        Assert.That(core.Statistics.RejectedFrames, Is.EqualTo(1));
        media.Milliseconds = 90;
        TickAt(core, clock, 1002, PlaybackTickKind.FrameSubmitted, 3);
        Assert.That(core.Statistics.LateSkippedFrames, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>冻结或失效的媒体时间不延长交付期限，暂停期间不计时。</para>
    ///     <para>Frozen or invalid media does not extend delivery deadlines and suspension excludes paused time.</para>
    /// </summary>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    public void DeliveryUsesActiveMonotonicTime(bool valid, bool lateConfirmation)
    {
        var clock = new ManualPlaybackClock();
        var media = new Position();
        var core = Single(clock, media);
        using var cleanup = new PlaybackCleanup(core, "单调交付超时");
        WaitForProducer(core, 1);
        TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
        media.Valid = valid;
        clock.Set(50 * MsTicks);
        core.Suspend();
        TickAt(core, clock, 5050, PlaybackTickKind.NoDueFrame, -1);
        core.Resume();
        TickAt(core, clock, 5100, PlaybackTickKind.NoDueFrame, -1);
        clock.Advance(MsTicks);
        if (lateConfirmation) Assert.That(core.NotifyPresented(core.SessionId, 0), Is.False);
        Assert.That(core.Tick().Kind, Is.EqualTo(PlaybackTickKind.Faulted));
    }

    /// <summary>
    ///     <para>确认后保持末帧满一个媒体时长，协调方放行前不结束会话。</para>
    ///     <para>Holds the confirmed final frame for a media duration and waits for coordinator permission.</para>
    /// </summary>
    [Test]
    public void VideoCompletionWaitsForCoordinator()
    {
        var clock = new ManualPlaybackClock();
        var media = new Position();
        var core = Single(clock, media, autoEnd: false);
        using var cleanup = new PlaybackCleanup(core, "双轨结束");
        WaitForProducer(core, 1);
        TickAt(core, clock, 0, PlaybackTickKind.FrameSubmitted, 0);
        Assert.That(core.NotifyPresented(core.SessionId, 0), Is.True);
        media.Milliseconds = 39;
        TickAt(core, clock, 5000, PlaybackTickKind.NoDueFrame, -1);
        Assert.That(core.VideoCompleted, Is.False);
        media.Milliseconds = 40;
        TickAt(core, clock, 5001, PlaybackTickKind.NoDueFrame, -1);
        Assert.That(core.VideoCompleted, Is.True);
        Assert.That(core.Completion.IsCompleted, Is.False);
        Assert.That(core.State, Is.EqualTo(PlaybackState.Draining));
        core.AllowEnd();
        core.AllowEnd();
        Assert.That(core.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(core.Completion.IsCompletedSuccessfully, Is.True);
    }

    /// <summary>
    ///     <para>异步延迟确认不能把尚未交付的时间计入末帧保持。</para>
    ///     <para>Delayed confirmation excludes time before delivery from the final frame hold.</para>
    /// </summary>
    [Test]
    public void LatePresentationStartsHoldAtNextValidSample()
    {
        var time = new ManualPlaybackClock();
        var media = new Position();
        var core = Single(time, media);
        using var cleanup = new PlaybackCleanup(core, "延迟确认");
        WaitForProducer(core, 1);
        TickAt(core, time, 0, PlaybackTickKind.FrameSubmitted, 0);
        time.Set(80 * MsTicks);
        media.Milliseconds = 80;
        Assert.That(core.NotifyPresented(core.SessionId, 0), Is.True);
        TickAt(core, time, 80, PlaybackTickKind.NoDueFrame, -1);
        media.Milliseconds = 119;
        TickAt(core, time, 119, PlaybackTickKind.NoDueFrame, -1);
        media.Milliseconds = 120;
        TickAt(core, time, 120, PlaybackTickKind.Ended, -1);
    }

    /// <summary>
    ///     <para>真实媒体时钟适配在未锚定和欠载时保持，恢复内容推进后提交。</para>
    ///     <para>The audio clock adapter holds before anchoring and through underrun and submits as content resumes.</para>
    /// </summary>
    [Test]
    public void AudioClockDrivesVideoAfterUnderrun()
    {
        var time = new ManualPlaybackClock();
        var audio = new AudioMediaClock(time, 1000 * MsTicks);
        var core = Single(time, audio, 1010, audio.OriginTicks);
        using var cleanup = new PlaybackCleanup(core, "音频时钟接入");
        WaitForProducer(core, 1);
        TickAt(core, time, 0, PlaybackTickKind.NoDueFrame, -1);
        audio.Reanchor(new(1, 48000, 0, 960, audio.OriginTicks, 0, true));
        audio.Append(new(1, 48000, 960, 4800, audio.OriginTicks, 100 * MsTicks));
        audio.Update(new(1, 0, 48000, 0, true, AudioClockReliability.DeviceTimestamp, "Test", default, true, 960), true);
        TickAt(core, time, 29, PlaybackTickKind.NoDueFrame, -1);
        TickAt(core, time, 30, PlaybackTickKind.FrameSubmitted, 0);
        Assert.That(core.NotifyPresented(core.SessionId, 0), Is.True);
        TickAt(core, time, 70, PlaybackTickKind.Ended, -1);
    }
}
