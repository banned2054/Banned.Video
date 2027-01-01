using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>接管已打开的输出和连续 PCM 时间线，由调度端推进双轨会话。</para>
///     <para>Owns an open output and a continuous PCM timeline for scheduler-driven dual-track playback.</para>
/// </summary>
internal sealed class AudioPlaybackCoordinator<TFrame> : IAsyncDisposable where TFrame : class, IDisposable
{
    private readonly object _gate = new();
    private readonly IAudioOutput _output;
    private readonly AudioFormat _format;
    private readonly byte[] _window;
    private readonly CancellationTokenSource _stop = new();
    private readonly AudioMediaClock _clock;
    private long _generation, _written, _confirmed, _deviceBase, _sent, _zeros;
    private bool _paused, _blocked, _lost, _running, _mapped, _eof, _done;
    private bool _buffering = true;
    private Task? _drain, _cleanup;
    private Task _opening = Task.CompletedTask;
    private AudioBlock? _replay;
    private int _offset;

    /// <summary>
    ///     <para>使用同一原点创建调度器，音频排空后才允许自然结束。</para>
    ///     <para>Creates a scheduler with a shared origin and gates natural completion on audio drain.</para>
    /// </summary>
    internal AudioPlaybackCoordinator(
        IAudioOutput output, long generation, AudioFormat format, IFrameSource<TFrame> source,
        IFrameSubmitter<TFrame> submitter, IPlaybackClock time, long originTicks, PlaybackCoreOptions options)
    {
        if (!format.IsInterleaved || format.BytesPerFrame <= 0) throw new ArgumentException(nameof(format));
        _output = output;
        _generation = generation;
        _format = format;
        _window = new byte[checked(2 * format.SampleRate * format.BytesPerFrame)];
        _clock = new AudioMediaClock(time, originTicks);
        Video = new PlaybackCore<TFrame>(source, submitter, time, options, _clock, originTicks, false);
    }

    /// <summary>
    ///     <para>视频提交、呈现确认和唯一终态来源。</para>
    ///     <para>Video submission, presentation confirmation and sole terminal state source.</para>
    /// </summary>
    internal PlaybackCore<TFrame> Video { get; }

    /// <summary>
    ///     <para>按累计帧数计算绝对媒体时间。</para>
    ///     <para>Computes absolute media time from cumulative frames.</para>
    /// </summary>
    private long Pts(long frames) =>
        checked(_clock.OriginTicks + (long)((Int128)frames * TimeSpan.TicksPerSecond / _format.SampleRate));

    /// <summary>
    ///     <para>按时间戳补静音或裁重，返回已消耗输入帧数，剩余由调用方重试。</para>
    ///     <para>Fills gaps or trims overlaps by timestamp and returns consumed input frames. Retry the remainder.</para>
    /// </summary>
    internal int TryWrite(AudioBlock block, int offset = 0)
    {
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (_lost || block.Generation != _generation || _replay != null) return 0;
            if (_eof || block.Format != _format) throw new InvalidOperationException();
            if (_running) Sample();
            if (block.GetFrames(offset).IsEmpty) return 0;
            // 绝对时间就近对齐样本，偏移只加一次。返回值只计消耗的输入帧。
            Int128 scaled = ((Int128)block.StartMediaTime.Ticks - _clock.OriginTicks) * _format.SampleRate;
            const long second = TimeSpan.TicksPerSecond;
            Int128 gap = (scaled + Int128.Sign(scaled) * (second / 2)) / second + offset - _written;
            if (gap > 0)
            {
                // 每次最多补一个预缓冲周期，设备背压时调用方保留整块重试。
                int frames = (int)Int128.Min(gap, Math.Max(1, _format.SampleRate * 80L / 1000));
                using var silence = new AudioBlock(_generation, TimeSpan.FromTicks(Pts(_written)), _format,
                                                   new byte[checked(frames * _format.BytesPerFrame)]);
                if (Submit(silence, 0) < gap) return 0;
                gap = 0;
            }
            int skip = (int)Int128.Min(-gap, block.FrameCount - offset);
            return offset + skip == block.FrameCount ? skip : skip + Submit(block, offset + skip);
        }
    }

    /// <summary>
    ///     <para>把设备接收的内容及预期静音一并纳入重放窗口。</para>
    ///     <para>Retains accepted content and intentional silence in the replay window.</para>
    /// </summary>
    private int Submit(AudioBlock block, int offset)
    {
        ReadOnlySpan<byte> data = block.GetFrames(offset);
        int count = _output.TryWrite(block, offset).AcceptedFrames;
        if (count == 0) return 0;
        int bytes = _format.BytesPerFrame;
        int keep = Math.Min(count, _window.Length / bytes);
        data = data.Slice((count - keep) * bytes, keep * bytes);
        _written += count;
        int start = WindowIndex(_written - keep);
        int split = Math.Min(data.Length, _window.Length - start);
        data[..split].CopyTo(_window.AsSpan(start));
        data[split..].CopyTo(_window);
        Commit(count);
        return count;
    }

    /// <summary>
    ///     <para>计算环形重放窗口的字节偏移。</para>
    ///     <para>Computes a byte offset in the circular replay window.</para>
    /// </summary>
    private int WindowIndex(long frame) =>
        (int)(frame % (_window.Length / _format.BytesPerFrame)) * _format.BytesPerFrame;

    /// <summary>
    ///     <para>记录当前设备实际接收的内容。</para>
    ///     <para>Records content actually accepted by this device.</para>
    /// </summary>
    private void Commit(int count)
    {
        if (_mapped && count > 0)
            _clock.Append(new(_generation, _format.SampleRate, _sent - _deviceBase + _zeros,
                              count, Pts(_sent), Pts(_sent + count) - Pts(_sent)));
        _sent += count;
    }

    /// <summary>
    ///     <para>标记本代音频输入结束。</para>
    ///     <para>Marks the end of audio input for this generation.</para>
    /// </summary>
    internal void FinishAudio(long generation)
    {
        lock (_gate)
            if (!_lost && generation == _generation) _eof = true;
    }

    /// <summary>
    ///     <para>设置用户暂停意图。</para>
    ///     <para>Sets user pause intent.</para>
    /// </summary>
    internal void SetPaused(bool paused)
    {
        lock (_gate)
        {
            _paused = paused;
            ApplyPause();
        }
    }

    /// <summary>
    ///     <para>设置系统阻塞状态。</para>
    ///     <para>Sets system blocking state.</para>
    /// </summary>
    internal void SetBlocked(bool blocked)
    {
        lock (_gate)
        {
            _blocked = blocked;
            ApplyPause();
        }
    }

    /// <summary>
    ///     <para>所有阻塞解除后才允许调度恢复。</para>
    ///     <para>Allows scheduling to resume only after all blockers clear.</para>
    /// </summary>
    private void ApplyPause()
    {
        if (_stop.IsCancellationRequested) return;
        bool pause = _paused || _blocked || _lost;
        _clock.PauseHandoff(pause);
        if (pause) Video.Suspend();
        else Video.Resume();
        if (pause && _running)
        {
            _output.Pause(_generation);
            _running = false;
            Sample();
        }
    }

    /// <summary>
    ///     <para>仅采信本代实测位置，欠载补零不计入内容。</para>
    ///     <para>Trusts measured positions of this generation only and excludes underrun silence.</para>
    /// </summary>
    private void Sample()
    {
        var sample = _output.GetPositionSnapshot(_generation);
        if (sample.DeviceGeneration != _generation) return;
        if (sample.UnderrunFrames > _zeros)
        {
            _clock.Append(new(_generation, _format.SampleRate, _sent - _deviceBase + _zeros,
                              sample.UnderrunFrames - _zeros, Pts(_sent), 0, true));
            _zeros = sample.UnderrunFrames;
            if (_running && !_eof)
            {
                _buffering = true;
                _output.Pause(_generation);
                _running = false;
            }
        }
        if (!_clock.Update(sample, _running))
        {
            if (_clock.NeedsReanchor) throw new InvalidOperationException($"Audio clock: {_clock.State}");
            return;
        }

        _confirmed = _deviceBase + _clock.MeasuredContentFrames;
        if (_drain?.IsCompletedSuccessfully == true && _confirmed == _written)
        {
            _clock.Handoff();
            _running = false;
            _done = true;
            _clock.PauseHandoff(_paused || _blocked);
            Video.AllowEnd();
        }
    }

    /// <summary>
    ///     <para>推进重放、预缓冲、自然排空和视频调度。</para>
    ///     <para>Advances replay, prebuffering, natural drain and video scheduling.</para>
    /// </summary>
    internal PlaybackTickResult Tick()
    {
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (!_lost && !_done && !_paused && !_blocked)
            {
                if (_running) Sample();
                if (!_done) Pump();
            }
            return Video.Tick();
        }
    }

    /// <summary>
    ///     <para>首帧就绪且已缓存八十毫秒或到达短尾时启动。</para>
    ///     <para>Starts with video ready and eighty milliseconds buffered or a short tail.</para>
    /// </summary>
    private void Pump()
    {
        if (_replay != null)
        {
            int accepted = _output.TryWrite(_replay, _offset).AcceptedFrames;
            Commit(accepted);
            _offset += accepted;
            if (_offset == _replay.FrameCount)
            {
                _replay.Dispose();
                _replay = null;
            }
        }
        bool tail = _eof && _replay == null;
        if (!_running)
        {
            if (Video.Statistics.FramesEnqueued == 0 && !Video.ProducerDone) return;
            if (_buffering && !tail && (_sent - _confirmed) * 1000 < 80L * _format.SampleRate) return;
            if (!_mapped)
            {
                long count = _sent - _deviceBase;
                if (count == 0)
                {
                    _clock.StartMonotonic(_written == 0 ? 0 : Pts(_confirmed) - _clock.OriginTicks);
                    _done = true;
                    Video.AllowEnd();
                    return;
                }
                _clock.Reanchor(new(_generation, _format.SampleRate, 0, count, Pts(_deviceBase),
                                    Pts(_sent) - Pts(_deviceBase)));
                _mapped = true;
            }
            _output.Start(_generation);
            _buffering = false;
            _running = true;
            Sample();
        }
        if (tail && !_done)
        {
            // 由关闭设备取消排空，直接观察设备任务，避免取消包装任务滞后一拍。
            _drain ??= _output.DrainAsync(_generation);
            if (_drain.IsCompleted)
            {
                _drain.GetAwaiter().GetResult();
                Sample();
            }
        }
    }

    /// <summary>
    ///     <para>隔离失效设备，忽略旧代通知。</para>
    ///     <para>Isolates a failed device and ignores stale notifications.</para>
    /// </summary>
    internal void DeviceLost(long generation)
    {
        lock (_gate)
        {
            if (_done || _lost || generation != _generation) return;
            _lost = true;
            _running = false;
            _clock.Invalidate();
            ApplyPause();
        }
    }

    /// <summary>
    ///     <para>从最后可信位置恢复，超窗时明确拒绝跳过内容。</para>
    ///     <para>Recovers from the last trusted position and explicitly refuses to skip expired content.</para>
    /// </summary>
    internal Task RecoverAsync(long generation)
    {
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (!_lost || generation <= _generation || !_opening.IsCompleted) throw new InvalidOperationException();
            if (_written - _confirmed > _window.Length / _format.BytesPerFrame)
                throw new InvalidOperationException("Unrecoverable: PCM replay window exceeded.");
            return _opening = ReopenAsync(generation);
        }
    }

    /// <summary>
    ///     <para>关闭旧代并在相同格式下重建未播放后缀。</para>
    ///     <para>Closes the old generation and rebuilds the unplayed suffix in the same format.</para>
    /// </summary>
    private async Task ReopenAsync(long generation)
    {
        await _output.CloseAsync(_generation).ConfigureAwait(false);
        lock (_gate) _generation = generation;
        var format = await _output.OpenAsync(generation, _format, _stop.Token).ConfigureAwait(false);
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (format != _format) throw new InvalidOperationException("Replay requires the original format.");
            _drain = null;
            _replay?.Dispose();
            _replay = null;
            _offset = 0;
            _sent = _deviceBase = _confirmed;
            _zeros = 0;
            _mapped = false;
            _buffering = true;
            int length = checked((int)(_written - _confirmed) * _format.BytesPerFrame);
            if (length > 0)
            {
                int start = WindowIndex(_confirmed);
                int split = Math.Min(length, _window.Length - start);
                byte[] data = new byte[length];
                _window.AsSpan(start, split).CopyTo(data);
                _window.AsSpan(0, length - split).CopyTo(data.AsSpan(split));
                _replay = new AudioBlock(generation, TimeSpan.FromTicks(Pts(_confirmed)), format, data);
            }
            _lost = false;
            ApplyPause();
        }
    }

    /// <summary>
    ///     <para>取消并等待同一次清理。</para>
    ///     <para>Cancels and awaits the same cleanup operation.</para>
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_cleanup ??= CloseAsync());
    }

    /// <summary>
    ///     <para>先取消两轨，再等待重开退出并关闭设备。</para>
    ///     <para>Cancels both tracks before awaiting reopen and closing the device.</para>
    /// </summary>
    private async Task CloseAsync()
    {
        _stop.Cancel();
        Video.Cancel();
        try
        {
            await _opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _replay?.Dispose();
            await _output.CloseAsync(_generation).ConfigureAwait(false);
        }
        finally
        {
            await Video.DisposeAsync().ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
