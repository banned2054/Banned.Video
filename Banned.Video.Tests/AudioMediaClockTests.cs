using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>纯托管设备位置与共同时间线验证。</para>
///     <para>Managed tests of device position and shared timeline mapping.</para>
/// </summary>
[TestFixture]
public sealed class AudioMediaClockTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const int Rate = 48000;

    /// <summary>
    ///     <para>提供带独立报告频率和非零延迟的播放头读数。</para>
    ///     <para>Creates a playback head reading with independent frequency and nonzero latency.</para>
    /// </summary>
    private static AudioPositionSnapshot Sample(long frame, long at, long frequency = Rate, long generation = 1) =>
        new(generation, frame, frequency, at, true, AudioClockReliability.DeviceTimestamp,
            "Test", TimeSpan.FromMilliseconds(80), true, 0);

    /// <summary>
    ///     <para>共同原点只减一次，保留两种起始差与频率变化。</para>
    ///     <para>Subtracts the shared origin once, preserving both offset signs and frequency changes.</para>
    /// </summary>
    [TestCase(-250)]
    [TestCase(250)]
    public void KeepsSignedOffset(int offset)
    {
        const long origin = -500 * Ms;
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, origin);
        clock.Reanchor(new(1, Rate, 0, Rate, origin + offset * Ms, 1000 * Ms));
        Assert.That(clock.Now, Is.EqualTo(offset * Ms));
        clock.Update(Sample(100, 0, 1000), true);
        Assert.That(clock.Now, Is.EqualTo((offset + 100) * Ms));
        time.Advance(10 * Ms);
        clock.Update(Sample(5280, time.Now) with { DownstreamLatencyDeducted = false }, true);
        Assert.That(clock.Now, Is.EqualTo((offset + 110) * Ms));
    }

    /// <summary>
    ///     <para>内容静音继续推进，欠载冻结，恢复段采用实际媒体时长。</para>
    ///     <para>Intentional silence advances, underruns freeze and resumed content uses actual segment duration.</para>
    /// </summary>
    [Test]
    public void CrossesUnderrunAndVariableRate()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, 0);
        clock.Reanchor(new(1, Rate, 0, 480, 0, 10 * Ms));
        clock.Append(new(1, Rate, 480, 960, 10 * Ms, 0, true));
        clock.Append(new(1, Rate, 1440, 480, 10 * Ms, 20 * Ms));
        clock.Update(Sample(0, 0), true);
        time.Set(5 * Ms);
        Assert.That(clock.Now, Is.EqualTo(5 * Ms));
        time.Set(15 * Ms);
        Assert.That(clock.Now, Is.EqualTo(10 * Ms));
        clock.Update(Sample(720, time.Now) with { UnderrunFrames = 960 }, true);
        time.Set(29 * Ms);
        Assert.That(clock.Now, Is.EqualTo(10 * Ms));
        time.Set(35 * Ms);
        Assert.That(clock.Now, Is.EqualTo(20 * Ms));
        time.Set(80 * Ms);
        Assert.That(clock.Now, Is.EqualTo(30 * Ms));
        Assert.Throws<InvalidOperationException>(() => clock.Handoff());
    }

    /// <summary>
    ///     <para>微小倒退保持单调，复位、跳变及切代后须重锚。</para>
    ///     <para>Filters minor rollback and requires explicit reanchoring after resets, jumps or generation changes.</para>
    /// </summary>
    [Test]
    public void DiscontinuitiesLatchUntilReanchored()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, 0);
        var segment = new AudioClockSegment(1, Rate, 0, Rate, 0, 1000 * Ms);
        clock.Reanchor(segment);
        clock.Update(Sample(4800, 0), true);
        Assert.That(clock.Update(Sample(4799, 0), true), Is.False);
        Assert.That(clock.Now, Is.EqualTo(100 * Ms));
        Assert.That(clock.NeedsReanchor, Is.False);
        clock.Update(Sample(0, 0), true);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.CounterReset));
        time.Advance(10 * Ms);
        Assert.That(clock.Update(Sample(5280, time.Now), true), Is.False);
        Assert.That(clock.Now, Is.EqualTo(100 * Ms));

        clock.Reanchor(segment);
        clock.Update(Sample(4800, time.Now), true);
        clock.Update(Sample(30000, time.Now), true);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.PositionJump));
        clock.Reanchor(segment);
        clock.Update(Sample(4800, time.Now), true);
        clock.Update(Sample(4000, time.Now), true);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.PositionJump));
        clock.Reanchor(segment);
        clock.Update(Sample(0, time.Now, generation: 2), true);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.GenerationChanged));
        Assert.Throws<ArgumentException>(() => clock.Reanchor(segment));
        clock.Reanchor(segment with { DeviceGeneration = 2, StartMediaTicks = 100 * Ms });
        Assert.That(clock.Update(Sample(0, time.Now, generation: 2), true), Is.True);
        Assert.That(clock.Update(Sample(200, time.Now), true), Is.False);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.Running));
        Assert.Throws<ArgumentException>(() => clock.Reanchor(segment));
    }

    /// <summary>
    ///     <para>同代重锚时隔离迟到的旧快照，新样本不可用时冻结。</para>
    ///     <para>Rejects delayed snapshots after same-generation reanchoring and freezes on unavailable samples.</para>
    /// </summary>
    [Test]
    public void ReanchorRejectsOldSamples()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, 0);
        var segment = new AudioClockSegment(1, Rate, 0, Rate, 0, 1000 * Ms);
        clock.Reanchor(segment);
        var delayed = Sample(1000, time.Now);
        time.Advance(Ms);
        clock.Reanchor(segment);
        Assert.That(clock.Update(delayed, true), Is.False);
        Assert.That(clock.Now, Is.Zero);
        Assert.That(clock.Update(Sample(48, time.Now), true), Is.True);
        var invalid = Sample(96, time.Now) with { Reliability = AudioClockReliability.Unavailable };
        Assert.That(clock.Update(invalid, true), Is.False);
        time.Advance(10 * Ms);
        Assert.That(clock.Now, Is.EqualTo(Ms));
    }

    /// <summary>
    ///     <para>同代迟到的无效快照早于上次已接受采样时仅忽略，不冻结新锚点。</para>
    ///     <para>Late invalid same-generation snapshots older than the last accepted sample are ignored without freezing the new anchor.</para>
    /// </summary>
    [Test]
    public void LateInvalidSnapshotDoesNotFreezeAnchor()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, 0);
        var segment = new AudioClockSegment(1, Rate, 0, Rate, 0, 1000 * Ms);
        time.Set(10 * Ms);
        clock.Reanchor(segment);
        var staleInvalid = Sample(48, 5 * Ms) with
        {
            IsValid = false, Reliability = AudioClockReliability.Unavailable
        };
        Assert.That(clock.Update(staleInvalid, true), Is.False);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.Waiting));
        Assert.That(clock.Update(Sample(48, 10 * Ms), true), Is.True);
        time.Advance(10 * Ms);
        Assert.That(clock.Update(staleInvalid, true), Is.False);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.Running));
        Assert.That(clock.NeedsReanchor, Is.False);
        Assert.That(clock.Update(Sample(144, time.Now), true), Is.True);
        Assert.That(clock.Now, Is.EqualTo(3 * Ms));
    }

    /// <summary>
    ///     <para>同时间戳的无效快照不是过期采样，必须冻结锚点而非被忽略。</para>
    ///     <para>An invalid snapshot at the same timestamp is not stale and must freeze the anchor instead of being ignored.</para>
    /// </summary>
    [Test]
    public void SameTimestampInvalidSnapshotFreezesAnchor()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, 0);
        var segment = new AudioClockSegment(1, Rate, 0, Rate, 0, 1000 * Ms);
        clock.Reanchor(segment);
        Assert.That(clock.Update(Sample(0, time.Now), true), Is.True);
        var invalid = Sample(0, time.Now) with
        {
            IsValid = false, Reliability = AudioClockReliability.Unavailable
        };
        Assert.That(clock.Update(invalid, true), Is.False);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.InvalidSample));
    }

    /// <summary>
    ///     <para>暂停和无效报告禁止外推，过期后锁定最后已返回值。</para>
    ///     <para>Pause and invalid reports disable interpolation and timeout holds the last reading.</para>
    /// </summary>
    [Test]
    public void InterpolationRequiresFreshRunningSamples()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, 0, 20 * Ms);
        var segment = new AudioClockSegment(1, Rate, 0, Rate, 0, 1000 * Ms);
        clock.Reanchor(segment);
        clock.Update(Sample(0, 0), false);
        time.Advance(100 * Ms);
        Assert.That(clock.Now, Is.Zero);
        clock.Update(Sample(0, time.Now), true);
        time.Advance(10 * Ms);
        Assert.That(clock.Now, Is.EqualTo(10 * Ms));
        Assert.That(clock.Update(Sample(480, time.Now, 0), true), Is.False);
        time.Advance(5 * Ms);
        Assert.That(clock.Now, Is.EqualTo(10 * Ms));
        Assert.That(clock.State, Is.EqualTo(AudioClockState.InvalidSample));
        clock.Update(Sample(720, time.Now), true);
        time.Advance(21 * Ms);
        Assert.That(clock.Now, Is.EqualTo(15 * Ms));
        Assert.That(clock.State, Is.EqualTo(AudioClockState.TimedOut));
        Assert.That(clock.Update(Sample(1728, time.Now), true), Is.False);
        clock.Reanchor(segment);
        time.Advance(21 * Ms);
        Assert.That(clock.Now, Is.Zero);
        Assert.That(clock.NeedsReanchor, Is.True);
    }

    /// <summary>
    ///     <para>实测尾端移交单调钟后不再受设备报告影响。</para>
    ///     <para>After confirmed tail handoff device readings no longer affect time.</para>
    /// </summary>
    [Test]
    public void HandoffContinuesFromMeasuredTail()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, 50 * Ms);
        clock.Reanchor(new(1, Rate, 24000, 4800, 300 * Ms, 100 * Ms));
        time.Advance(40 * Ms);
        clock.Update(Sample(28800, time.Now), false);
        long end = clock.Now;
        clock.Handoff();
        Assert.That(clock.Now, Is.EqualTo(end));
        time.Advance(1234 * Ms);
        Assert.That(clock.Update(Sample(0, time.Now), true), Is.False);
        Assert.That(clock.Now, Is.EqualTo(1584 * Ms));
    }

    /// <summary>
    ///     <para>长整数中间乘积不溢出，错误区段与越界读数被拒绝。</para>
    ///     <para>Large intermediate products remain exact and malformed segments or out-of-range samples are rejected.</para>
    /// </summary>
    [Test]
    public void ValidatesSegmentsAndScalesLargeCounters()
    {
        var clock = new AudioMediaClock(new ManualPlaybackClock(), 0);
        long first = long.MaxValue - Rate;
        var segment = new AudioClockSegment(1, Rate, first, Rate, 0, long.MaxValue);
        clock.Reanchor(segment);
        Assert.That(clock.Update(Sample(first + Rate / 2, 0), true), Is.True);
        Assert.That(clock.Now, Is.EqualTo(long.MaxValue / 2));
        Assert.Throws<OverflowException>(() => clock.Reanchor(segment with { StartFrame = first + 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Reanchor(segment with { IsUnderrun = true }));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Reanchor(segment with { FrameCount = 0 }));
        Assert.Throws<ArgumentException>(() => clock.Append(new(1, Rate, 0, 1, 0, 1)));
        clock.Update(Sample(long.MaxValue, 0, 1), true);
        Assert.That(clock.State, Is.EqualTo(AudioClockState.PositionJump));
    }

    /// <summary>
    ///     <para>三十分钟虚拟运行，采样间隔及送达延迟抖动，逐次核对独立绝对时基与已知尾端。</para>
    ///     <para>Runs thirty virtual minutes with irregular sampling and delivery jitter, checking absolute time and tail on every step.</para>
    /// </summary>
    [Test]
    public void ThirtyMinutesHaveNoAccumulatedDrift()
    {
        var time = new ManualPlaybackClock();
        var clock = new AudioMediaClock(time, -250 * Ms);
        var random = new Random(908);
        const int duration = 30 * 60 * 1000;
        const int block = 100;
        int tail = block;
        clock.Reanchor(new(1, Rate, 0, block * 48, -250 * Ms, block * Ms));
        int sample = 0;
        while (sample < duration)
        {
            sample = Math.Min(duration, sample + random.Next(11, 64));
            int delivered = Math.Min(duration, sample + random.Next(0, 10));
            time.Set(delivered * Ms);
            if (sample > tail)
            {
                clock.Append(new(1, Rate, tail * 48L, block * 48, (tail - 250) * Ms, block * Ms));
                tail += block;
            }
            if (!clock.Update(Sample(sample * 90L, sample * Ms, 90000), true))
                Assert.Fail($"Rejected {sample} ms: {clock.State}");
            long expected = Math.Min(delivered, tail) * Ms;
            if (clock.Now != expected) Assert.Fail($"At {sample} ms expected {expected}, got {clock.Now}.");
        }
        Assert.That(clock.Now, Is.EqualTo(TimeSpan.FromMinutes(30).Ticks));
        Assert.That(clock.State, Is.EqualTo(AudioClockState.Running));
    }
}
