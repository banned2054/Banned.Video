using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证无声卡模拟输出的所有权、时序与代次。</para>
///     <para>Checks ownership, timing and generations of device-free simulated output.</para>
/// </summary>
[TestFixture]
public sealed class SimulatedAudioOutputTests
{
    private static readonly AudioFormat Format = new(48000, 2, AudioSampleFormat.Int16);

    /// <summary>
    ///     <para>拒绝非法格式、帧大小溢出和残帧。</para>
    ///     <para>Rejects invalid formats, frame size overflow and incomplete frames.</para>
    /// </summary>
    [Test]
    public void FormatValidatesWholeFrames()
    {
        Assert.That(Format.BytesPerFrame, Is.EqualTo(4));
        Assert.That(new AudioFormat(44100, 2, AudioSampleFormat.Float32).BytesPerFrame, Is.EqualTo(8));
        Assert.That(new AudioFormat(44100, 1, AudioSampleFormat.Int32).BytesPerFrame, Is.EqualTo(4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioFormat(0, 1, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioFormat(1, -1, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioFormat(1, 1, (AudioSampleFormat)99));
        Assert.Throws<OverflowException>(() => new AudioFormat(1, int.MaxValue, default));
        Assert.Throws<ArgumentException>(() => new AudioBlock(1, default, Format, new byte[3]));
        Assert.Throws<ArgumentException>(() => new AudioBlock(1, default, default, new byte[4]));
    }

    /// <summary>
    ///     <para>部分写入保留独占尾部，释放和取消均阻止再次借用。</para>
    ///     <para>Partial writes preserve a private tail and disposal or cancellation prevents further loans.</para>
    /// </summary>
    [Test]
    public async Task PartialWriteLeavesTailWithCaller()
    {
        IAudioOutput output = new SimulatedAudioOutput(2);
        Assert.That(await output.OpenAsync(1, Format), Is.EqualTo(Format));
        byte[] source = new byte[12];
        source[8] = 42;
        using var block = new AudioBlock(1, TimeSpan.FromSeconds(1), Format, source);
        source[8] = 0;
        int offset = output.TryWrite(block).AcceptedFrames;
        Assert.That(offset, Is.EqualTo(2));
        Assert.That(block.FrameCount, Is.EqualTo(3));
        Assert.That(block.GetFrames(offset)[0], Is.EqualTo(42));
        Assert.That(output.TryWrite(block, offset).AcceptedFrames, Is.EqualTo(1));
        Assert.That(output.TryWrite(block, 3).AcceptedFrames, Is.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => output.TryWrite(block, 4));
        block.Dispose();
        Assert.Throws<ObjectDisposedException>(() => output.TryWrite(block));

        using var lifetime = new CancellationTokenSource();
        using var cancelled = new AudioBlock(1, default, Format, source, lifetime.Token);
        lifetime.Cancel();
        Assert.Throws<OperationCanceledException>(() => output.TryWrite(cancelled));
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>仅手动推进模拟时间，暂停冻结位置，欠载累计。</para>
    ///     <para>Only manual steps advance simulated time, pause freezes position and underruns accumulate.</para>
    /// </summary>
    [Test]
    public async Task ManagedClockCountsOnlyRunningFrames()
    {
        var output = new SimulatedAudioOutput();
        await output.OpenAsync(1, Format);
        using var block = new AudioBlock(1, default, Format, new byte[8]);
        output.TryWrite(block);
        output.Start(1);
        Assert.That(output.GetPositionSnapshot(1).Position, Is.Zero);
        output.Advance(1, 3);
        output.Pause(1);
        output.Advance(1, 40);
        Assert.That(output.GetPositionSnapshot(1).Position, Is.EqualTo(3));
        output.Start(1);
        output.Advance(1, 5);
        var snapshot = output.GetPositionSnapshot(1);
        Assert.That(snapshot, Is.EqualTo(new AudioPositionSnapshot(1, 8, 48000, 10000, true,
                                                                  AudioClockReliability.DeviceTimestamp,
                                                                  "Simulated frames", TimeSpan.Zero, true, 6)));
        output.InjectPosition(1, 1);
        Assert.That(output.GetPositionSnapshot(1).IsValid, Is.False);
        Assert.That(output.GetPositionSnapshot(1).Source, Does.Contain("rollback"));
        output.InjectPosition(1, 100);
        Assert.That(output.GetPositionSnapshot(1).Source, Does.Contain("jump"));
        Assert.That(output.GetPositionSnapshot(1).Reliability, Is.EqualTo(AudioClockReliability.Unavailable));
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>取消单个等待者不影响其他等待者或尾帧。</para>
    ///     <para>Cancelling one waiter preserves other waiters and the last frame.</para>
    /// </summary>
    [Test]
    public async Task DrainWaitsForLastFrame()
    {
        var output = new SimulatedAudioOutput();
        await output.OpenAsync(1, Format);
        using var block = new AudioBlock(1, default, Format, new byte[8]);
        output.TryWrite(block);
        output.Start(1);
        using var cancellation = new CancellationTokenSource();
        Task cancelled = output.DrainAsync(1, cancellation.Token);
        Task natural = output.DrainAsync(1);
        cancellation.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(2)));
        output.Advance(1, 1);
        Assert.That(natural.IsCompleted, Is.False);
        output.Advance(1, 1);
        await natural.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(output.GetPositionSnapshot(1).Position, Is.EqualTo(2));
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>丢弃停止消费且不伪造自然完成。</para>
    ///     <para>Discard stops consumption without claiming natural completion.</para>
    /// </summary>
    [Test]
    public async Task DiscardCancelsPendingDrain()
    {
        var output = new SimulatedAudioOutput();
        await output.OpenAsync(1, Format);
        using var block = new AudioBlock(1, default, Format, new byte[4]);
        output.TryWrite(block);
        output.Start(1);
        Task pending = output.DrainAsync(1);
        output.Discard(1);
        Assert.That(pending.IsCanceled, Is.True);
        Assert.That(output.DrainAsync(1).IsCompletedSuccessfully, Is.True);
        output.Advance(1, 1);
        Assert.That(output.GetPositionSnapshot(1).Position, Is.Zero);
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>重开后旧代关闭、写入、读取与等待均不能触碰新队列。</para>
    ///     <para>Stale closes, writes, reads and waits cannot affect the reopened queue.</para>
    /// </summary>
    [Test]
    public async Task ReopenIsolatesOldGeneration()
    {
        var output = new SimulatedAudioOutput();
        await output.OpenAsync(1, Format);
        using var old = new AudioBlock(1, default, Format, new byte[8]);
        output.TryWrite(old);
        Task pending = output.DrainAsync(1);
        await output.CloseAsync(1);
        await output.CloseAsync(1);
        Assert.That(pending.IsCanceled, Is.True);
        Assert.Throws<InvalidOperationException>(() => output.GetPositionSnapshot(1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await output.OpenAsync(1, Format));

        await output.OpenAsync(2, Format);
        using var current = new AudioBlock(2, default, Format, new byte[4]);
        output.TryWrite(current);
        output.Start(2);
        Task drain = output.DrainAsync(2);
        await output.CloseAsync(1);
        Assert.Throws<InvalidOperationException>(() => output.TryWrite(old));
        Assert.Throws<InvalidOperationException>(() => output.GetPositionSnapshot(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => output.DrainAsync(1));
        Assert.Throws<InvalidOperationException>(() => output.Advance(1, 1));
        Assert.Throws<InvalidOperationException>(() => output.Discard(1));
        Assert.That(drain.IsCompleted, Is.False);
        output.Advance(2, 1);
        await drain.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(output.GetPositionSnapshot(2).Position, Is.EqualTo(1));
        await output.CloseAsync(2);
    }

    /// <summary>
    ///     <para>相同声道数不能替代布局匹配。</para>
    ///     <para>Equal channel counts do not imply matching layouts.</para>
    /// </summary>
    [Test]
    public async Task RejectsMismatchedLayouts()
    {
        Assert.Throws<ArgumentException>(() => new AudioFormat(48000, 6, default));
        Assert.Throws<ArgumentException>(() => new AudioFormat(48000, 2, default, channelLayout: AudioChannelLayout.Mono));
        var side = new AudioFormat(48000, 6, default, channelLayout: AudioChannelLayout.Surround51Side);
        var back = new AudioFormat(48000, 6, default, channelLayout: AudioChannelLayout.Surround51Back);
        Assert.That(side, Is.Not.EqualTo(back));
        var output = new SimulatedAudioOutput();
        await output.OpenAsync(1, side);
        using var wrong = new AudioBlock(1, default, back, new byte[back.BytesPerFrame]);
        Assert.Throws<ArgumentException>(() => output.TryWrite(wrong));
        Assert.That(output.DrainAsync(1).IsCompletedSuccessfully, Is.True);
        using var matching = new AudioBlock(1, default, side, new byte[side.BytesPerFrame]);
        Assert.That(output.TryWrite(matching).AcceptedFrames, Is.EqualTo(1));
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>预取消不占用代次，零接收不占用队列。</para>
    ///     <para>Pre-cancellation preserves the generation and zero acceptance leaves the queue empty.</para>
    /// </summary>
    [Test]
    public async Task CancelledOpenAndZeroCapacityPreserveState()
    {
        var output = new SimulatedAudioOutput(0);
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await output.OpenAsync(1, Format, cancelled));
        await output.OpenAsync(1, Format);
        using var block = new AudioBlock(1, default, Format, new byte[4]);
        Assert.That(output.TryWrite(block).AcceptedFrames, Is.Zero);
        Assert.That(block.GetFrames(0).Length, Is.EqualTo(4));
        Assert.That(output.DrainAsync(1).IsCompletedSuccessfully, Is.True);
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>推进溢出时保留时钟、队列和原排空等待。</para>
    ///     <para>Overflow preserves the clock, queue and original drain waiter.</para>
    /// </summary>
    [Test]
    public async Task OverflowDoesNotConsumeFrames()
    {
        var output = new SimulatedAudioOutput();
        await output.OpenAsync(1, Format);
        using var block = new AudioBlock(1, default, Format, new byte[8]);
        output.TryWrite(block);
        output.Start(1);
        output.InjectPosition(1, long.MaxValue);
        var before = output.GetPositionSnapshot(1);
        Task drain = output.DrainAsync(1);
        Assert.Throws<OverflowException>(() => output.Advance(1, 2));
        Assert.That(output.GetPositionSnapshot(1), Is.EqualTo(before));
        output.InjectPosition(1, 0);
        output.Advance(1, 1);
        Assert.That(drain.IsCompleted, Is.False);
        output.Advance(1, 1);
        await drain.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(output.GetPositionSnapshot(1).UnderrunFrames, Is.Zero);
        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>同步放行推进、丢弃及关闭，任何顺序都必须撤销未播完的等待。</para>
    ///     <para>Releases advance, discard and close together, requiring cancellation of the incomplete drain in any order.</para>
    /// </summary>
    [Test]
    public async Task ConcurrentAdvanceDiscardAndCloseSettleDrain()
    {
        var output = new SimulatedAudioOutput();
        await output.OpenAsync(1, Format);
        using var block = new AudioBlock(1, default, Format, new byte[8]);
        output.TryWrite(block);
        output.Start(1);
        Task drain = output.DrainAsync(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task advance = gate.Task.ContinueWith(_ => output.Advance(1, 1), TaskScheduler.Default);
        Task discard = gate.Task.ContinueWith(_ => output.Discard(1), TaskScheduler.Default);
        Task close = gate.Task.ContinueWith(async _ => await output.CloseAsync(1), TaskScheduler.Default).Unwrap();
        gate.SetResult();
        await close.WaitAsync(TimeSpan.FromSeconds(2));
        foreach (Task operation in new[] { advance, discard })
        {
            try
            {
                await operation.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (InvalidOperationException error) when (error.Message == "Inactive device generation.")
            {
                // 关闭先取得锁时，迟到的操作必须被拒绝。
            }
        }

        Assert.That(drain.IsCanceled, Is.True);
        await output.OpenAsync(2, Format);
        Assert.That(output.GetPositionSnapshot(2).Position, Is.Zero);
        Assert.That(output.DrainAsync(2).IsCompletedSuccessfully, Is.True);
        await output.CloseAsync(2);
    }
}
