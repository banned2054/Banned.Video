using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>设备时钟的运行状态或冻结原因。</para>
///     <para>Device clock state or freeze reason.</para>
/// </summary>
internal enum AudioClockState
{
    /// <summary>
    ///     <para>等待首个位置。</para>
    ///     <para>Awaiting first position.</para>
    /// </summary>
    Waiting,
    /// <summary>
    ///     <para>按有效设备位置推进。</para>
    ///     <para>Following valid device positions.</para>
    /// </summary>
    Running,
    /// <summary>
    ///     <para>设备暂停。</para>
    ///     <para>Device paused.</para>
    /// </summary>
    Paused,
    /// <summary>
    ///     <para>本次位置不可用。</para>
    ///     <para>Current position unavailable.</para>
    /// </summary>
    InvalidSample,
    /// <summary>
    ///     <para>采样超时。</para>
    ///     <para>Sample timeout.</para>
    /// </summary>
    TimedOut,
    /// <summary>
    ///     <para>设备代次变化。</para>
    ///     <para>Device generation changed.</para>
    /// </summary>
    GenerationChanged,
    /// <summary>
    ///     <para>设备位置复位。</para>
    ///     <para>Device counter reset.</para>
    /// </summary>
    CounterReset,
    /// <summary>
    ///     <para>位置不连续或超出映射。</para>
    ///     <para>Discontinuity or unmapped position.</para>
    /// </summary>
    PositionJump,
    /// <summary>
    ///     <para>尾帧确认后移交单调钟。</para>
    ///     <para>Monotonic handoff after confirmed tail.</para>
    /// </summary>
    Monotonic
}

/// <summary>
///     <para>由调度线程串行使用，按设备实际播放位置映射共同时间线。所有媒体输入均为未归零的百纳秒刻度。</para>
///     <para>Serialized by the scheduler, mapping actual playback to the shared timeline. All media inputs use raw 100 ns ticks.</para>
/// </summary>
internal sealed class AudioMediaClock : IMediaClockSource
{
    private const long Second = TimeSpan.TicksPerSecond;
    private readonly IPlaybackClock _clock;
    private readonly long _timeout;
    private readonly Queue<AudioClockSegment> _segments = new();
    private AudioClockSegment _tail;
    private long _generationFloor;
    private long _sampleFrame, _sampleTime, _sampleLimit, _media;
    private bool _sampled;

    /// <summary>
    ///     <para>注入共同原点与单调时钟，默认允许一百毫秒采样间隔。</para>
    ///     <para>Injects a shared origin and monotonic clock with a default sampling window of 100 milliseconds.</para>
    /// </summary>
    internal AudioMediaClock(IPlaybackClock clock, long originTicks, long timeoutTicks = Second / 10)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutTicks);
        _clock = clock;
        OriginTicks = originTicks;
        _timeout = timeoutTicks;
    }

    /// <summary>
    ///     <para>两轨共用的原始时间起点。</para>
    ///     <para>Raw time origin shared by both tracks.</para>
    /// </summary>
    internal long OriginTicks { get; }

    /// <summary>
    ///     <para>最后观察到的状态。</para>
    ///     <para>Last observed state.</para>
    /// </summary>
    internal AudioClockState State { get; private set; }

    /// <inheritdoc />
    public bool TryGetMediaTicks(out long ticks)
    {
        ticks = _segments.Count == 0 ? 0 : Now;
        return State is AudioClockState.Running or AudioClockState.Paused or AudioClockState.Monotonic;
    }

    /// <summary>
    ///     <para>不连续后须显式建立新映射。</para>
    ///     <para>A discontinuity requires an explicit new mapping.</para>
    /// </summary>
    internal bool NeedsReanchor => State is AudioClockState.CounterReset or AudioClockState.PositionJump
        or AudioClockState.GenerationChanged or AudioClockState.TimedOut;

    /// <summary>
    ///     <para>读取相对共同原点的媒体时间，采样失效时保持最后一次返回的位置。</para>
    ///     <para>Reads media time relative to the shared origin, holding the last reading when sampling expires.</para>
    /// </summary>
    internal long Now
    {
        get
        {
            if (_segments.Count == 0) throw new InvalidOperationException("Missing audio anchor.");
            Int128 age = (Int128)_clock.Now - _sampleTime;
            if (State == AudioClockState.Monotonic) return checked((long)(_media + age));
            if (State is not (AudioClockState.Running or AudioClockState.InvalidSample or AudioClockState.Waiting)) return _media;
            if (age < 0 || age > _timeout)
            {
                State = AudioClockState.TimedOut;
                return _media;
            }
            if (State != AudioClockState.Running) return _media;

            // 快照已经是播放头位置，队列和下游延迟不得再扣一次。
            long frame = (long)Int128.Min(_sampleLimit, _sampleFrame + age * _tail.SampleRate / Second);
            _media = Math.Max(_media, Map(frame));
            return _media;
        }
    }

    /// <summary>
    ///     <para>以新段重建锚点，清空旧映射并等待首个可信位置。</para>
    ///     <para>Reanchors at a new segment, removing old mappings and awaiting a trustworthy position.</para>
    /// </summary>
    internal void Reanchor(AudioClockSegment first)
    {
        first.Validate(OriginTicks);
        if (first.DeviceGeneration < _generationFloor)
            throw new ArgumentException("Stale generation.", nameof(first));
        _generationFloor = first.DeviceGeneration;
        _segments.Clear();
        _segments.Enqueue(first);
        _tail = first;
        _sampled = false;
        _sampleTime = _clock.Now;
        _sampleFrame = first.StartFrame;
        _media = first.Map(first.StartFrame, OriginTicks);
        State = AudioClockState.Waiting;
    }

    /// <summary>
    ///     <para>追加已提交的连续区段，间隙须显式建模或重新锚定。</para>
    ///     <para>Appends contiguous submitted ranges, requiring explicit gap segments or reanchoring.</para>
    /// </summary>
    internal void Append(AudioClockSegment segment)
    {
        segment.Validate(OriginTicks);
        if (State == AudioClockState.Monotonic || NeedsReanchor || _segments.Count == 0)
            throw new InvalidOperationException("Reanchor before appending.");
        if (segment.DeviceGeneration != _tail.DeviceGeneration ||
            segment.SampleRate != _tail.SampleRate ||
            segment.StartFrame != _tail.EndFrame ||
            segment.StartMediaTicks != _tail.EndMediaTicks)
            throw new ArgumentException("Noncontiguous audio mapping.", nameof(segment));
        _segments.Enqueue(segment);
        _tail = segment;
    }

    /// <summary>
    ///     <para>采纳同代快照。旧代和乱序报告被忽略，复位、跳变与超时锁定至重锚。</para>
    ///     <para>Accepts same-generation samples. Stale and reordered reports are ignored, while resets, jumps and timeouts latch until reanchored.</para>
    /// </summary>
    internal bool Update(AudioPositionSnapshot sample, bool running)
    {
        if (_segments.Count == 0 || State == AudioClockState.Monotonic ||
            sample.DeviceGeneration < _generationFloor) return false;
        if (sample.DeviceGeneration > _generationFloor)
        {
            _generationFloor = sample.DeviceGeneration;
            return Freeze(AudioClockState.GenerationChanged);
        }
        if (NeedsReanchor) return false;

        long now = _clock.Now;
        if (State is AudioClockState.Running or AudioClockState.InvalidSample or AudioClockState.Waiting &&
            (Int128)now - _sampleTime > _timeout) return Freeze(AudioClockState.TimedOut);
        if (!sample.IsValid ||
            sample.Reliability == AudioClockReliability.Unavailable ||
            sample.Position < 0 ||
            sample.Frequency <= 0 ||
            sample.SampledAtClockTicks > now) return Freeze(AudioClockState.InvalidSample);
        // 同代重锚也要隔离在新锚点之前采集的旧位置。
        if (sample.SampledAtClockTicks < _sampleTime) return false;
        if ((Int128)now - sample.SampledAtClockTicks > _timeout) return Freeze(AudioClockState.TimedOut);

        int rate = _tail.SampleRate;
        Int128 position = (Int128)sample.Position * rate / sample.Frequency;
        if (position > _tail.EndFrame) return Freeze(AudioClockState.PositionJump);
        long frame = (long)position;
        if (_sampled)
        {
            if (frame == 0 && _sampleFrame > 0) return Freeze(AudioClockState.CounterReset);
            // 允许一毫秒回退及五十毫秒上报抖动。过滤回退时不移动采样基准。
            if (frame < _sampleFrame)
            {
                if (_sampleFrame - frame > Math.Max(1, rate / 1000)) return Freeze(AudioClockState.PositionJump);
                if (!running) State = AudioClockState.Paused;
                return false;
            }
            Int128 elapsed = (Int128)sample.SampledAtClockTicks - _sampleTime;
            if (frame - _sampleFrame > elapsed * rate / Second + Math.Max(1, rate / 20))
                return Freeze(AudioClockState.PositionJump);
        }
        if (frame < _segments.Peek().StartFrame) return Freeze(AudioClockState.PositionJump);

        // 只有实测位置可以淘汰旧段，插值不能改变可校正范围。
        while (_segments.Count > 1 && _segments.Peek().EndFrame <= frame) _segments.Dequeue();
        _sampled = true;
        _sampleFrame = frame;
        _sampleTime = sample.SampledAtClockTicks;
        _sampleLimit = _tail.EndFrame;
        _media = Math.Max(_media, Map(frame));
        State = running ? AudioClockState.Running : AudioClockState.Paused;
        return true;
    }

    /// <summary>
    ///     <para>仅在实际播放头确认尾端后，从同一媒体位置继续按单调时间推进。</para>
    ///     <para>Continues from the same media position on monotonic time only after the measured head confirms the tail.</para>
    /// </summary>
    internal void Handoff()
    {
        if (State is not (AudioClockState.Running or AudioClockState.Paused) || _sampleFrame != _tail.EndFrame)
            throw new InvalidOperationException("Audio tail not confirmed.");
        _sampleTime = _clock.Now;
        State = AudioClockState.Monotonic;
    }

    /// <summary>
    ///     <para>保持媒体读数并记录原因。</para>
    ///     <para>Holds the media reading and records the reason.</para>
    /// </summary>
    private bool Freeze(AudioClockState reason)
    {
        State = reason;
        return false;
    }

    /// <summary>
    ///     <para>依设备帧坐标查找区段，补零段时长为零。</para>
    ///     <para>Locates the segment by device frame, with zero duration for underrun silence.</para>
    /// </summary>
    private long Map(long frame)
    {
        foreach (var segment in _segments)
            if (frame <= segment.EndFrame) return segment.Map(frame, OriginTicks);
        throw new InvalidOperationException("Unmapped audio position.");
    }
}
