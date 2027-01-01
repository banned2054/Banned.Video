using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>仅由测试推进的托管帧计数器，不创建音频端点或后台线程。</para>
///     <para>Managed frame counter driven only by tests, without audio endpoints or worker threads.</para>
/// </summary>
internal sealed class SimulatedAudioOutput : IAudioOutput
{
    private readonly Lock _gate = new();
    private readonly int _writeLimit;
    private TaskCompletionSource? _empty;
    private AudioFormat _format;
    private long _generation;
    private long _queued;
    private long _position;
    private long _underruns;
    private long _ticks;
    private long _remainder;
    private bool _open;
    private bool _running;
    private string? _fault;

    /// <summary>
    ///     <para>限制单次接收帧数，零模拟背压。</para>
    ///     <para>Limits frames per write, with zero simulating backpressure.</para>
    /// </summary>
    public SimulatedAudioOutput(int writeLimit = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(writeLimit);
        _writeLimit = writeLimit;
    }

    /// <summary>
    ///     <para>仅接受交错格式，重开时保留单调时间。</para>
    ///     <para>Accepts interleaved formats only and preserves monotonic time across opens.</para>
    /// </summary>
    public ValueTask<AudioFormat> OpenAsync(
        long generation, AudioFormat requested, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_open || generation <= _generation) throw new InvalidOperationException();
            if (!requested.IsInterleaved || requested.BytesPerFrame <= 0)
                throw new ArgumentException("Expected interleaved PCM.", nameof(requested));

            _format = requested;
            _generation = generation;
            _position = _underruns = _remainder = 0;
            _fault = null;
            _open = true;
            return ValueTask.FromResult(requested);
        }
    }

    /// <summary>
    ///     <para>仅累计接收的完整帧，不保留块引用。</para>
    ///     <para>Counts only accepted whole frames without retaining the block.</para>
    /// </summary>
    public AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0)
    {
        lock (_gate)
        {
            RequireOpen(block.Generation);
            if (block.Format != _format) throw new ArgumentException("Format mismatch.", nameof(block));
            int available = block.GetFrames(frameOffset).Length / _format.BytesPerFrame;
            int accepted = Math.Min(available, _writeLimit);
            _queued = checked(_queued + accepted);
            return new AudioWriteResult(accepted);
        }
    }

    /// <summary>
    ///     <para>启用手动消费。</para>
    ///     <para>Enables manual consumption.</para>
    /// </summary>
    public void Start(long generation)
    {
        lock (_gate)
        {
            RequireOpen(generation);
            _running = true;
        }
    }

    /// <summary>
    ///     <para>冻结播放头。</para>
    ///     <para>Freezes the playback head.</para>
    /// </summary>
    public void Pause(long generation)
    {
        lock (_gate)
        {
            RequireOpen(generation);
            _running = false;
        }
    }

    /// <summary>
    ///     <para>推进模拟时间，运行时消费排队帧并累计缺口。</para>
    ///     <para>Advances simulated time, consuming queued frames and counting shortages while running.</para>
    /// </summary>
    public void Advance(long generation, int frames)
    {
        lock (_gate)
        {
            RequireOpen(generation);
            ArgumentOutOfRangeException.ThrowIfNegative(frames);
            int played = _running ? frames : 0;
            long consumed = Math.Min(_queued, played);
            // 所有可能溢出的计算完成后再提交，保留失败前的队列与排空等待。
            checked
            {
                long elapsed = frames * TimeSpan.TicksPerSecond + _remainder;
                long ticks = _ticks + elapsed / _format.SampleRate;
                long remainder = elapsed % _format.SampleRate;
                long queued = _queued - consumed;
                long position = _position + played;
                long underruns = _underruns + (played - consumed);

                _ticks = ticks;
                _remainder = remainder;
                _queued = queued;
                _position = position;
                _underruns = underruns;
            }
            if (played == 0) return;

            _fault = null;
            if (_queued != 0) return;

            _empty?.TrySetResult();
            _empty = null;
        }
    }

    /// <summary>
    ///     <para>模拟设备提前填入欠载静音，播放头尚未经过。</para>
    ///     <para>Queues underrun silence ahead of the playback head.</para>
    /// </summary>
    internal void QueueUnderrun(long generation, int frames)
    {
        lock (_gate)
        {
            RequireOpen(generation);
            ArgumentOutOfRangeException.ThrowIfNegative(frames);
            (_queued, _underruns) = (checked(_queued + frames), checked(_underruns + frames));
        }
    }

    /// <summary>
    ///     <para>注入无效位置，直到下一次运行推进。</para>
    ///     <para>Injects an invalid position until the next running advance.</para>
    /// </summary>
    public void InjectPosition(long generation, long position)
    {
        lock (_gate)
        {
            RequireOpen(generation);
            ArgumentOutOfRangeException.ThrowIfNegative(position);
            if (position == _position) throw new ArgumentException("Expected a discontinuity.", nameof(position));
            _fault = position < _position ? "Simulated rollback" : "Simulated jump";
            _position = position;
        }
    }

    /// <summary>
    ///     <para>按帧报告模拟播放位置，无下游延迟。</para>
    ///     <para>Reports simulated position in frames with no downstream latency.</para>
    /// </summary>
    public AudioPositionSnapshot GetPositionSnapshot(long generation)
    {
        lock (_gate)
        {
            RequireOpen(generation);
            var reliability = _fault == null ? AudioClockReliability.DeviceTimestamp : AudioClockReliability.Unavailable;
            return new AudioPositionSnapshot(generation, _position, _format.SampleRate, _ticks,
                                             _fault == null, reliability, _fault ?? "Simulated frames",
                                             TimeSpan.Zero, true, _underruns);
        }
    }

    /// <summary>
    ///     <para>非空时等待手动推进，各等待者独立取消。</para>
    ///     <para>Waits for manual advancement when nonempty, with independent cancellation per waiter.</para>
    /// </summary>
    public Task DrainAsync(long generation, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            RequireOpen(generation);
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            if (_queued == 0) return Task.CompletedTask;

            _empty ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _empty.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    ///     <para>清空未播帧，不推进播放头。</para>
    ///     <para>Clears unplayed frames without moving the playback head.</para>
    /// </summary>
    public void Discard(long generation)
    {
        lock (_gate)
        {
            RequireOpen(generation);
            StopAndClear();
        }
    }

    /// <summary>
    ///     <para>仅关闭匹配的当前代次，无后台回调。</para>
    ///     <para>Closes only the matching current generation, with no background callbacks.</para>
    /// </summary>
    public ValueTask CloseAsync(long generation)
    {
        lock (_gate)
        {
            if (_open && generation == _generation)
            {
                StopAndClear();
                _open = false;
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    ///     <para>锁内停止消费并撤销等待。</para>
    ///     <para>Stops consumption and cancels waits under the lock.</para>
    /// </summary>
    private void StopAndClear()
    {
        _running = false;
        _queued = 0;
        _empty?.TrySetCanceled();
        _empty = null;
    }

    /// <summary>
    ///     <para>锁内验证活动代次。</para>
    ///     <para>Checks the active generation under the lock.</para>
    /// </summary>
    private void RequireOpen(long generation)
    {
        if (!_open || generation != _generation) throw new InvalidOperationException("Inactive device generation.");
    }
}
