using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M9.Windows;
using System.Buffers.Binary;

namespace Banned.Video.Tests;

/// <summary><para>纯托管验证格式、设备时间与输出线程，不打开声卡。</para>
/// <para>Verifies formats, device time and output worker entirely in managed code without audio hardware.</para></summary>
[TestFixture]
public sealed class AudioPositionTests
{
    /// <summary><para>换算使用每次报告的频率与同次采样时间。</para>
    /// <para>Uses each reported frequency and its associated sample time.</para></summary>
    [Test]
    public void ScalesWithoutIntermediateOverflow()
    {
        Assert.That(AudioPositionMath.Scale(long.MaxValue, long.MaxValue), Is.EqualTo(TimeSpan.TicksPerSecond));
        Assert.That(AudioPositionMath.Scale(48000, 48000), Is.EqualTo(10000000));
        Assert.That(AudioPositionMath.Scale(48000, 96000), Is.EqualTo(5000000));
        Assert.That(AudioPositionMath.SampleTime(900, 1000, 250), Is.EqualTo(150));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioPositionMath.Scale(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioPositionMath.Scale(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioPositionMath.SampleTime(2, 1, 1));
        Assert.Throws<OverflowException>(() => AudioPositionMath.Scale(long.MaxValue, 1));
    }

    /// <summary><para>核对扩展格式掩码及无效帧对齐、位数和长度。</para>
    /// <para>Checks extended masks and invalid alignment, bit depth and size.</para></summary>
    [TestCase(1, 4, "Mono")]
    [TestCase(2, 3, "Stereo")]
    [TestCase(6, 0x60f, "Surround51Side")]
    [TestCase(6, 0x3f, "Surround51Back")]
    public void ParsesMixLayout(int channels, int mask, string layout)
    {
        byte[] wave = new byte[40];
        BinaryPrimitives.WriteUInt16LittleEndian(wave, 0xfffe);
        wave[2] = (byte)channels;
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(4), 48000);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(8), 48000 * channels * 4);
        wave[12] = (byte)(channels * 4);
        wave[14] = wave[18] = 32;
        wave[16] = 22;
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(20), mask);
        new Guid("00000003-0000-0010-8000-00aa00389b71").TryWriteBytes(wave.AsSpan(24));
        Assert.That(WasapiInterop.Parse(wave).ChannelLayout.ToString(), Is.EqualTo(layout));
        Assert.Throws<FormatException>(() => WasapiInterop.Parse(wave.AsSpan(0, 39)));
        wave[12]++;
        Assert.Throws<FormatException>(() => WasapiInterop.Parse(wave));
        wave[12]--;
        wave[18] = 24;
        Assert.Throws<FormatException>(() => WasapiInterop.Parse(wave));
        wave[18] = 32;
        wave[20] = 255;
        Assert.Throws<NotSupportedException>(() => WasapiInterop.Parse(wave));
    }

    /// <summary><para>仅播放头到达内容尾端时自然完成，清空或关闭取消等待。</para>
    /// <para>Only reaching the content tail completes naturally, while discard or close cancels pending waits.</para></summary>
    [Test]
    public async Task WorkerUsesOnlyInjectedEndpoint()
    {
        var fake = new Endpoint();
        var output = new WasapiAudioOutput(new SystemPlaybackClock(), true, () => fake);
        var format = await output.OpenAsync(1, Endpoint.Format);
        using var block = new AudioBlock(1, default, format, new byte[] { 1, 2, 3, 4 });
        try
        {
            Assert.That(output.TryWrite(block).AcceptedFrames, Is.EqualTo(1));
            output.Start(1);
            Assert.That(fake.Bytes, Is.All.Zero);
            output.Pause(1);
            Task drain = output.DrainAsync(1);
            using var cancel = new CancellationTokenSource();
            Task waiter = output.DrainAsync(1, cancel.Token);
            cancel.Cancel();
            Assert.That(waiter.IsCanceled, Is.True);
            Assert.That(drain.IsCompleted, Is.False);
            output.Start(1);
            fake.Played = 1;
            fake.Wake();
            await drain.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.That(output.GetPositionSnapshot(1).Position, Is.EqualTo(1));
            output.TryWrite(block);
            Task discarded = output.DrainAsync(1);
            output.Discard(1);
            Assert.That(discarded.IsCanceled, Is.True);
            output.TryWrite(block);
            Task closed = output.DrainAsync(1);
            await output.CloseAsync(1);
            Assert.That(closed.IsCanceled, Is.True);
            Assert.Throws<InvalidOperationException>(() => output.TryWrite(block));
        }
        finally
        {
            await output.CloseAsync(1);
        }
    }

    /// <summary>
    ///     <para>每次采样同时释放一个设备槽，下一条命令前必须补齐。</para>
    ///     <para>Each sample frees a device slot which must be refilled before the next command.</para>
    /// </summary>
    [Test]
    public async Task SamplingDoesNotStarveRender()
    {
        var fake = new Endpoint { ConsumeOnSample = true };
        var output = new WasapiAudioOutput(new SystemPlaybackClock(), create: () => fake);
        await output.OpenAsync(1, Endpoint.Format);
        try
        {
            using var block = new AudioBlock(1, default, Endpoint.Format, new byte[40]);
            output.TryWrite(block);
            output.Start(1);
            for (int i = 0; i < 8; i++) output.GetPositionSnapshot(1);
            output.Pause(1);
            Assert.That(fake.Submitted, Is.EqualTo(10));
        }
        finally { await output.CloseAsync(1); }
    }

    /// <summary>
    ///     <para>阻塞提交时命令与关闭均有界，退出前不释放资源。</para>
    ///     <para>Blocked submission bounds commands and close without early resource release.</para>
    /// </summary>
    [Test]
    public async Task TimeoutRetainsLiveWorker()
    {
        using var resume = new ManualResetEventSlim();
        var fake = new Endpoint { Resume = resume };
        var output = new WasapiAudioOutput(new SystemPlaybackClock(), create: () => fake);
        await output.OpenAsync(1, Endpoint.Format);
        try
        {
            Assert.Throws<TimeoutException>(() => output.Start(1));
            Assert.Throws<InvalidOperationException>(() => output.Pause(1));
            await Assert.ThrowsAsync<TimeoutException>(async () => await output.CloseAsync(1));
            Assert.That(fake.Released || fake.Closed, Is.False);
        }
        finally
        {
            resume.Set();
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await output.CloseAsync(1));
        }
        Assert.That(fake.Released && fake.Closed, Is.True);
    }

    /// <summary>
    ///     <para>打开与提交失败均可回收，重开后隔离旧代。</para>
    ///     <para>Open and submit failures clean up and stale generations stay isolated after reopen.</para>
    /// </summary>
    [Test]
    public async Task FailedEndpointsCanBeReplaced()
    {
        var fake = new Endpoint { FailOpen = true };
        var output = new WasapiAudioOutput(new SystemPlaybackClock(), create: () => fake);
        await Assert.ThrowsAsync<IOException>(async () => await output.OpenAsync(1, Endpoint.Format));
        Assert.That(fake.Released && fake.Closed, Is.True);
        fake = new Endpoint { FailSubmit = true };
        await output.OpenAsync(2, Endpoint.Format);
        Assert.Throws<InvalidOperationException>(() => output.Start(2));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await output.CloseAsync(2));
        Assert.That(fake.Released && fake.Closed, Is.True);
        fake = new Endpoint();
        await output.OpenAsync(3, Endpoint.Format);
        await output.CloseAsync(2);
        using var old = new AudioBlock(2, default, Endpoint.Format, new byte[4]);
        Assert.Throws<InvalidOperationException>(() => output.TryWrite(old));
        Assert.That(output.GetPositionSnapshot(3).DeviceGeneration, Is.EqualTo(3));
        await output.CloseAsync(3);
    }

    /// <summary><para>手动推进的纯托管端点。</para>
    /// <para>Manually advanced managed endpoint.</para></summary>
    private sealed class Endpoint : ISharedEndpoint
    {
        internal static readonly AudioFormat Format = new(48000, 2, AudioSampleFormat.Int16);
        internal readonly byte[] Bytes = new byte[8];
        internal volatile int Played;
        private readonly AutoResetEvent _event = new(false);
        internal bool FailOpen, FailSubmit, ConsumeOnSample, Released, Closed;
        internal ManualResetEventSlim? Resume;
        internal int Submitted;
        private int _padding;

        /// <inheritdoc />
        public (AudioFormat Format, int Frames) Open() => FailOpen ? throw new IOException() : (Format, 2);
        /// <inheritdoc />
        public void Wait() => _event.WaitOne();
        /// <inheritdoc />
        public void Wake() => _event.Set();
        /// <inheritdoc />
        public void Start() { }
        /// <inheritdoc />
        public void Stop() { }
        /// <inheritdoc />
        public void Reset() => _padding = Played = 0;
        /// <inheritdoc />
        public int Padding() => _padding;
        /// <inheritdoc />
        public void Submit(byte[] bytes, int frames)
        {
            Resume?.Wait(TimeSpan.FromSeconds(15));
            if (FailSubmit) throw new IOException();
            Submitted += frames;
            bytes.CopyTo(Bytes, 0);
            _padding += frames;
        }
        /// <inheritdoc />
        public AudioPositionSnapshot Position(long generation, long underruns)
        {
            if (ConsumeOnSample) _padding--;
            return new(generation, Played, 48000, 0, true, AudioClockReliability.DeviceTimestamp, "Fake", default, true, underruns);
        }
        /// <inheritdoc />
        public void Release() => Released = true;
        /// <inheritdoc />
        public void CloseEvent()
        {
            Closed = true;
            _event.Dispose();
        }
    }
}
