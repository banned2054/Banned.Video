using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using static Banned.Video.Tests.PlaybackTestWait;
using static Banned.Video.Tests.PlaybackTimingSamples;
using Session = Banned.Video.Playback.Services.AudioPlaybackCoordinator<Banned.Video.Tests.PlaybackTestFrame>;

namespace Banned.Video.Tests;

/// <summary>
///     <para>以模拟设备验证双轨会话。</para>
///     <para>Tests dual-track sessions with a simulated device.</para>
/// </summary>
[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class AudioSessionTests
{
    private static readonly AudioFormat Format = new(48000, 1, AudioSampleFormat.Int16);
    private readonly ManualPlaybackClock _time = new();
    private readonly SimulatedAudioOutput _output = new();

    /// <summary>
    ///     <para>创建四十毫秒单帧视频并等待就绪。</para>
    ///     <para>Creates a forty-millisecond single-frame video and waits for readiness.</para>
    /// </summary>
    private async Task<Session> Open()
    {
        await _output.OpenAsync(1, Format);
        var source = new PlaybackFakeSource(new PlaybackFrameTracker(), PlaybackSourceStep.Frame(Ms(0, 40)),
                                            PlaybackSourceStep.End);
        var session = new Session(_output, 1, Format, source, new PlaybackSubmitterScript(), _time, 0, new());
        WaitForProducer(session.Video, 1);
        return session;
    }

    /// <summary>
    ///     <para>提交指定毫秒数的内容静音。</para>
    ///     <para>Submits silent content of the specified duration in milliseconds.</para>
    /// </summary>
    private static void Write(Session session, int ms, int start = 0)
    {
        using var block = new AudioBlock(1, TimeSpan.FromMilliseconds(start), Format, new byte[ms * 96]);
        Assert.That(session.TryWrite(block), Is.EqualTo(ms * 48));
    }

    /// <summary>
    ///     <para>同步推进设备与单调钟。</para>
    ///     <para>Advances the device and monotonic clock together.</para>
    /// </summary>
    private void Advance(Session session, int ms, long generation = 1)
    {
        _time.Advance(ms * MsTicks);
        _output.Advance(generation, ms * 48);
        session.Tick();
    }

    /// <summary>
    ///     <para>启动并确认首帧。</para>
    ///     <para>Starts and confirms the first frame.</para>
    /// </summary>
    private static void Present(Session session)
    {
        session.Tick();
        Assert.That(session.Video.NotifyPresented(session.Video.SessionId, 0), Is.True);
    }

    /// <summary>
    ///     <para>两种尾长均只在两轨完成后结束一次。</para>
    ///     <para>Both tail orders finish once after both tracks complete.</para>
    /// </summary>
    [TestCase(0)]
    [TestCase(20)]
    [TestCase(90)]
    public async Task BothTails(int ms)
    {
        await using var session = await Open();
        if (ms > 0) Write(session, ms);
        session.FinishAudio(1);
        Present(session);
        Advance(session, Math.Min(ms, 40));
        Assert.That(session.Video.VideoCompleted, Is.EqualTo(ms > 40));
        Assert.That(session.Video.Completion.IsCompleted, Is.False);
        session.SetPaused(true);
        Advance(session, 500);
        session.SetPaused(false);
        session.Tick();
        Advance(session, Math.Abs(ms - 40) - 1);
        Assert.That(session.Video.Completion.IsCompleted, Is.False);
        Advance(session, 1);
        session.Tick();
        Assert.That(session.Video.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(session.Video.Statistics.TerminalNotifications, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>预缓冲和欠载恢复都等待八十毫秒内容。</para>
    ///     <para>Startup and underrun recovery both wait for eighty milliseconds of content.</para>
    /// </summary>
    [Test]
    public async Task Rebuffer()
    {
        await using var session = await Open();
        Write(session, 79);
        Advance(session, 20);
        Assert.That(_output.GetPositionSnapshot(1).Position, Is.Zero);
        Write(session, 1, 79);
        Present(session);
        Advance(session, 85);
        Write(session, 79, 80);
        session.Tick();
        Advance(session, 30);
        Assert.That(_output.GetPositionSnapshot(1).Position, Is.EqualTo(85 * 48));
        Write(session, 1, 159);
        session.Tick();
        Advance(session, 80);
        Assert.That(_output.GetPositionSnapshot(1).Position, Is.EqualTo(165 * 48));
        session.FinishAudio(1);
        session.Tick();
        Assert.That(session.Video.State, Is.EqualTo(PlaybackState.Ended));
    }

    /// <summary>
    ///     <para>恢复只重放未播后缀，隔离旧代并保留独立暂停意图。</para>
    ///     <para>Recovery replays only the unplayed suffix, isolates stale events and preserves independent pause intent.</para>
    /// </summary>
    [Test]
    public async Task Recovery()
    {
        await using var session = await Open();
        Write(session, 90);
        session.FinishAudio(1);
        Present(session);
        Advance(session, 30);
        session.DeviceLost(1);
        session.SetPaused(true);
        session.SetBlocked(true);
        await session.RecoverAsync(2);
        session.DeviceLost(1);
        using var stale = new AudioBlock(1, default, Format, new byte[2]);
        Assert.That(session.TryWrite(stale), Is.Zero);
        session.SetBlocked(false);
        Advance(session, 20, 2);
        session.SetBlocked(true);
        session.SetPaused(false);
        Advance(session, 20, 2);
        Assert.That(_output.GetPositionSnapshot(2).Position, Is.Zero);
        session.SetBlocked(false);
        session.Tick();
        Advance(session, 59, 2);
        Assert.That(session.Video.Completion.IsCompleted, Is.False);
        Advance(session, 1, 2);
        Assert.That(session.Video.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(_output.GetPositionSnapshot(2).UnderrunFrames, Is.Zero);
    }

    /// <summary>
    ///     <para>重放超窗必须显式失败。</para>
    ///     <para>Replay outside the window must fail explicitly.</para>
    /// </summary>
    [Test]
    public async Task Expired()
    {
        await using var session = await Open();
        Write(session, 2001);
        session.DeviceLost(1);
        Assert.That(() => { _ = session.RecoverAsync(2); },
                    Throws.InvalidOperationException.With.Message.Contains("Unrecoverable"));
    }

    /// <summary>
    ///     <para>取消与排空竞争时共享清理结果。</para>
    ///     <para>Shares cleanup when cancellation races drain.</para>
    /// </summary>
    [Test]
    public async Task CancelDuringDrain()
    {
        var session = await Open();
        Write(session, 100);
        session.FinishAudio(1);
        Present(session);
        await Task.WhenAll(Task.Run(async () => await session.DisposeAsync()), session.DisposeAsync().AsTask());
        await session.DisposeAsync();
        Assert.That(session.Video.Completion.IsCanceled, Is.True);
        Assert.That(session.Video.Statistics.TerminalNotifications, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>晚起播与中途缺口补静音，重复和部分重叠仅消费一次。</para>
    ///     <para>Fills late starts and gaps with silence and consumes duplicate and overlapping samples once.</para>
    /// </summary>
    [Test]
    public async Task TimestampAlignment()
    {
        await using var session = await Open();
        using var late = new AudioBlock(1, TimeSpan.FromMilliseconds(250), Format, new byte[20 * 96]);
        for (int i = 0; i < 3; i++) Assert.That(session.TryWrite(late), Is.Zero);
        Assert.That(session.TryWrite(late), Is.EqualTo(20 * 48));
        Write(session, 20, 290);
        Write(session, 20, 290);
        Write(session, 30, 300);
        session.FinishAudio(1);
        Present(session);
        for (int i = 0; i < 4; i++) Advance(session, 80);
        Advance(session, 9);
        Assert.That(session.Video.Completion.IsCompleted, Is.False);
        Advance(session, 1);
        Assert.That(session.Video.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(_output.GetPositionSnapshot(1).UnderrunFrames, Is.Zero);
    }

    /// <summary>
    ///     <para>恢复按实际经过的内容定位，不扣除尚在设备缓冲中的补零。</para>
    ///     <para>Recovery counts played content without deducting silence still buffered by the device.</para>
    /// </summary>
    [TestCase(60)]
    [TestCase(90)]
    [TestCase(110)]
    public async Task BufferedUnderrun(int position)
    {
        await using var session = await Open();
        Write(session, 80);
        Present(session);
        _output.QueueUnderrun(1, 20 * 48);
        Advance(session, 40);
        Write(session, 80, 80);
        session.FinishAudio(1);
        session.Tick();
        Advance(session, position - 40);
        session.DeviceLost(1);
        await session.RecoverAsync(2);
        session.Tick();
        int remaining = 160 - Math.Min(position, 80) - Math.Max(0, position - 100);
        Advance(session, remaining - 1, 2);
        Assert.That(session.Video.Completion.IsCompleted, Is.False);
        Advance(session, 1, 2);
        Assert.That(session.Video.State, Is.EqualTo(PlaybackState.Ended));
        Assert.That(_output.GetPositionSnapshot(2).UnderrunFrames, Is.Zero);
    }
}
