using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using System.Runtime.ExceptionServices;

namespace Banned.Video.FFmpeg.Services;

/// <summary>
///     <para>首个实际解码音频帧的源音频格式信息（未知字段保留为空）。</para>
///     <para>Source audio format metadata observed on the first decoded audio frame, leaving unknown fields null.</para>
/// </summary>
internal readonly record struct AudioSourceInfo(
    int? SampleRate,
    int? Channels,
    string? ChannelLayout,
    string? SampleFormat,
    string? NormalizedEncoding,
    bool? IsPlanar);

/// <summary>
///     <para>双流打开并完成选轨后的轨道、有效起始时间与音轨拒绝原因快照。</para>
///     <para>Snapshot of tracks, valid start times and rejected audio candidates after dual-stream open.</para>
/// </summary>
internal readonly record struct MediaAvOpenInfo(
    MediaTrackSnapshot Tracks,
    int SelectedAudioIndex,
    long? ContainerStartTicks,
    long? VideoStartTicks,
    long? AudioStartTicks,
    IReadOnlyList<MediaTrackRejection>? RejectedAudioCandidates = null);

/// <summary>
///     <para>一次性双轨生产会话，调用线程独占解复用器，每个解码器由一个独立消费者驱动。</para>
///     <para>Single-use dual-stream session with caller-owned demuxing and one independent consumer per decoder.</para>
/// </summary>
internal sealed class MediaAvReader : IDisposable
{
    private readonly PacketLimits _limits;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private bool _disposed, _started, _paused;
    private int _producer, _videoWorker, _audioWorker;
    private MediaPacketQueue? _pictures, _sounds;
    private volatile MediaAudioDecoder? _activeAudioDecoder;
    private AudioSourceInfo? _finalAudioSource;
    private long _finalAudioFormatChangeCount;
    private long _finalAudioTimestampReanchorCount;
    private long _finalAudioMaxTimestampResidualTicks;
    private ExceptionDispatchInfo? _fault;
    private long _audioPackets;

    /// <summary>
    ///     <para>指定每轨上限，默认每轨最多二百五十六包、十六兆字节和两秒。</para>
    ///     <para>Sets per-track limits defaulting to 256 packets, 16 MiB and two seconds.</para>
    /// </summary>
    internal MediaAvReader(PacketLimits? limits = null)
    {
        _limits = limits ?? new PacketLimits();
        if (_limits.Packets is <= 0 or > 256 ||
            _limits.Bytes is <= 0 or > 16777216 ||
            _limits.Milliseconds is <= 0 or > 2000 ||
            _limits.TimeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits));
    }

    /// <summary>
    ///     <para>成功建立的音频解码器数量。</para>
    ///     <para>Number of audio decoders successfully opened.</para>
    /// </summary>
    internal int AudioDecoderCount { get; private set; }

    /// <summary>
    ///     <para>已移交音频队列的包数，不含等待入队的包。</para>
    ///     <para>Packets handed to the audio queue, excluding the pending packet.</para>
    /// </summary>
    internal long AudioPackets => Interlocked.Read(ref _audioPackets);

    /// <summary>
    ///     <para>解码器报告的损坏包与损坏帧总数。</para>
    ///     <para>Combined corrupt packet and frame count reported by the decoder.</para>
    /// </summary>
    internal long AudioCorruptionCount { get; private set; }

    /// <summary>
    ///     <para>无音轨时为空，无法解码时保留选流错误。</para>
    ///     <para>None for absent audio, otherwise retains any audio selection failure.</para>
    /// </summary>
    internal MediaErrorKind AudioFailure { get; private set; }

    /// <summary>
    ///     <para>打开失败时保留结构化媒体错误。</para>
    ///     <para>Retains the structured media error when opening fails.</para>
    /// </summary>
    internal MediaError OpenError { get; private set; }

    /// <summary>
    ///     <para>首个实际解码音频帧的源格式信息；尚无解码帧时为空。</para>
    ///     <para>Source format metadata of the first actually decoded audio frame, or null if none decoded.</para>
    /// </summary>
    internal AudioSourceInfo? AudioDecodedSourceInfo
    {
        get
        {
            MediaAudioDecoder? active = _activeAudioDecoder;
            if (active is not null) return active.FirstDecodedSourceInfo;
            lock (_gate) return _finalAudioSource;
        }
    }

    /// <summary>
    ///     <para>音频解码过程中观察到的动态源格式变化次数。</para>
    ///     <para>Count of dynamic source audio format changes observed during decoding.</para>
    /// </summary>
    internal long AudioFormatChangeCount
    {
        get
        {
            MediaAudioDecoder? active = _activeAudioDecoder;
            if (active is not null) return active.FormatChangeCount;
            lock (_gate) return _finalAudioFormatChangeCount;
        }
    }

    /// <summary>
    ///     <para>排除首次建锚与格式变化后的纯时间戳重锚次数。</para>
    ///     <para>Count of pure timestamp discontinuity reanchors excluding initial anchoring and format changes.</para>
    /// </summary>
    internal long AudioTimestampReanchorCount
    {
        get
        {
            MediaAudioDecoder? active = _activeAudioDecoder;
            if (active is not null) return active.TimestampReanchorCount;
            lock (_gate) return _finalAudioTimestampReanchorCount;
        }
    }

    /// <summary>
    ///     <para>有效输入时间戳相对累计样本期望时间的最大绝对残差（百纳秒刻度）。</para>
    ///     <para>Maximum absolute residual in 100 ns ticks between valid input timestamps and expected sample time.</para>
    /// </summary>
    internal long AudioMaxTimestampResidualTicks
    {
        get
        {
            MediaAudioDecoder? active = _activeAudioDecoder;
            if (active is not null) return active.MaxTimestampResidualTicks;
            lock (_gate) return _finalAudioMaxTimestampResidualTicks;
        }
    }

    /// <summary>
    ///     <para>解复用生产端当前是否阻塞在任意满包队列的等待空间分支。</para>
    ///     <para>Whether the demux producer is currently blocked waiting for space in either packet queue.</para>
    /// </summary>
    internal bool IsProducerWaitingForSpace
    {
        get
        {
            lock (_gate) return (_pictures?.IsWaitingToPut ?? false) || (_sounds?.IsWaitingToPut ?? false);
        }
    }

    /// <summary>
    ///     <para>在会话锁内串行向双轨包队列透传主动暂停状态，确保初始化与恢复顺序一致。</para>
    ///     <para>Serializes explicit pause state propagation to both packet queues under the session lock to keep initialization and resume ordered.</para>
    /// </summary>
    internal void SetPaused(bool paused)
    {
        lock (_gate)
        {
            _paused = paused;
            _pictures?.SetPaused(paused);
            _sounds?.SetPaused(paused);
        }
    }

    /// <summary>
    ///     <para>成功返回的视频回调接管帧，两个回调并行且阻塞时必须响应令牌。仅测试允许跳过不可解码音轨。</para>
    ///     <para>Successful video callbacks take ownership. Concurrent callbacks must honor cancellation when blocking. Only tests may ignore undecodable audio.</para>
    /// </summary>
    internal void Run(
        string path, PcmFormat target, Action<DecodedVideoFrame, CancellationToken> video,
        Action<DecodedAudioBlock, CancellationToken> audio, CancellationToken cancellationToken,
        bool allowSilentFallback = false) =>
        Run(path, (_, _) => target, null, video, audio, null, null, cancellationToken, allowSilentFallback);

    /// <summary>
    ///     <para>在单次解复用内先协商音频格式再开解码器，并携带内部链接取消令牌独立通知各轨正常结束。</para>
    ///     <para>Negotiates audio format before opening the decoder in a single demux pass and reports per-track normal EOF with the internal linked cancellation token.</para>
    /// </summary>
    internal void Run(
        string path,
        Func<MediaTrackSnapshot, CancellationToken, PcmFormat> negotiateAudio,
        Action<MediaAvOpenInfo, CancellationToken>? onPrepared,
        Action<DecodedVideoFrame, CancellationToken> video,
        Action<DecodedAudioBlock, CancellationToken> audio,
        Action<CancellationToken>? onVideoEof,
        Action<CancellationToken>? onAudioEof,
        CancellationToken cancellationToken,
        bool allowSilentFallback = false)
    {
        ArgumentNullException.ThrowIfNull(negotiateAudio);
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(audio);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new InvalidOperationException("Session already started.");
            _started = true;
            _producer = Environment.CurrentManagedThreadId;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            using var demux = new MediaDemuxer();
            using var pictures = new MediaPacketQueue(_limits, token);
            using var sounds = new MediaPacketQueue(_limits, token);
            lock (_gate)
            {
                _pictures = pictures;
                _sounds = sounds;
                // 在锁内同步应用初始暂停状态，防止解锁后覆盖并发恢复调用。
                if (_paused)
                {
                    pictures.SetPaused(true);
                    sounds.SetPaused(true);
                }
            }
            using var reader = new MediaVideoReader();
            var opened = reader.OpenCore(path, token, demux, pictures.Take);
            token.ThrowIfCancellationRequested();
            if (!opened.Succeeded)
            {
                OpenError = opened.Error;
                throw new InvalidDataException($"{opened.Error.Kind}: {opened.Error.Message}");
            }
            var tracks = opened.Tracks!;
            bool hasAudioTrack = HasAudioTrack(tracks);
            MediaAudioDecoder? decoder = null;
            MediaTrackSelectionResult selection = new(-1, [], MediaErrorKind.None);
            if (hasAudioTrack)
            {
                PcmFormat target = negotiateAudio(tracks, token);
                token.ThrowIfCancellationRequested();
                decoder = demux.OpenAudio(target, out selection);
            }
            using var ownedDecoder = decoder;
            _activeAudioDecoder = decoder;
            AudioFailure = selection.Failure;
            if (decoder != null) AudioDecoderCount++;
            else if (AudioFailure != MediaErrorKind.None && !allowSilentFallback)
                throw new InvalidDataException($"Audio selection failed: {AudioFailure}. {string.Join(", ", selection.Rejected)}");

            onPrepared?.Invoke(new MediaAvOpenInfo(
                tracks, decoder != null ? selection.SelectedIndex : -1,
                demux.TryReadContainerStartTicks(), demux.TryReadStreamStartTicks(tracks.SelectedVideoIndex),
                decoder != null ? demux.TryReadStreamStartTicks(selection.SelectedIndex) : null,
                selection.Rejected), token);
            token.ThrowIfCancellationRequested();

            Task? videoTask = null, audioTask = null;
            try
            {
                videoTask = StartWorker(() =>
                {
                    Volatile.Write(ref _videoWorker, Environment.CurrentManagedThreadId);
                    ConsumeVideo(reader, pictures, video, onVideoEof, token);
                }, token);
                if (decoder != null)
                    audioTask = StartWorker(() =>
                    {
                        Volatile.Write(ref _audioWorker, Environment.CurrentManagedThreadId);
                        ConsumeAudio(decoder, sounds, audio, onAudioEof, token);
                    }, token);

                while (demux.ReadPacket(token) is int index)
                {
                    var queue = index == tracks.SelectedVideoIndex ? pictures : index == selection.SelectedIndex ? sounds : null;
                    if (queue == null)
                    {
                        demux.UnrefPacket();
                        continue;
                    }
                    var packet = demux.DetachPacket();
                    try
                    {
                        queue.Put(packet, tracks.Tracks[index]);
                        if (queue == sounds) Interlocked.Increment(ref _audioPackets);
                    }
                    catch
                    {
                        packet.Dispose();
                        throw;
                    }
                }
            }
            catch (Exception error)
            {
                Fail(error, token);
            }
            finally
            {
                pictures.Complete();
                sounds.Complete();
                var workers = Task.WhenAll(videoTask ?? Task.CompletedTask, audioTask ?? Task.CompletedTask);
                while (!token.IsCancellationRequested && !workers.Wait(Math.Min(20, _limits.TimeoutMs)))
                {
                    long videoIdle = pictures.IdleMs, audioIdle = sounds.IdleMs;
                    bool videoStalled = videoIdle >= _limits.TimeoutMs && videoTask is { IsCompleted: false };
                    bool audioStalled = audioIdle >= _limits.TimeoutMs && audioTask is { IsCompleted: false };
                    if (!videoStalled && !audioStalled) continue;
                    int stream = videoStalled ? tracks.SelectedVideoIndex : selection.SelectedIndex;
                    long idle = videoStalled ? videoIdle : audioIdle;
                    Fail(new InvalidDataException($"EOF drain stall stream={stream} idleMs={idle} timeoutMs={_limits.TimeoutMs}."), token);
                }
                // 取消只打断协作等待，两个工作线程均退出后才能释放原生资源。
                workers.GetAwaiter().GetResult();
                if (decoder != null)
                {
                    AudioCorruptionCount = decoder.CorruptPackets + decoder.CorruptFrames;
                    lock (_gate)
                    {
                        _finalAudioSource = decoder.FirstDecodedSourceInfo;
                        _finalAudioFormatChangeCount = decoder.FormatChangeCount;
                        _finalAudioTimestampReanchorCount = decoder.TimestampReanchorCount;
                        _finalAudioMaxTimestampResidualTicks = decoder.MaxTimestampResidualTicks;
                    }
                }
                _activeAudioDecoder = null;
            }
            _fault?.Throw();
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            lock (_gate)
            {
                _pictures = null;
                _sounds = null;
                _producer = 0;
                if (_disposed) _stop.Dispose();
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    ///     <para>保留首个根因并打断另一侧等待。</para>
    ///     <para>Preserves the first cause and interrupts peer waits.</para>
    /// </summary>
    private void Fail(Exception error, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        Interlocked.CompareExchange(ref _fault, ExceptionDispatchInfo.Capture(error), null);
        RequestStop();
    }

    /// <summary>
    ///     <para>取消回调自身失败也必须等待两条工作线程退出后才能清理。</para>
    ///     <para>Even a failing cancellation callback must not bypass joining both workers before cleanup.</para>
    /// </summary>
    private void RequestStop()
    {
        try { _stop.Cancel(); }
        catch (AggregateException error)
        {
            Interlocked.CompareExchange(ref _fault, ExceptionDispatchInfo.Capture(error), null);
        }
    }

    /// <summary>
    ///     <para>独立线程执行解码，异常通知整条管线。</para>
    ///     <para>Runs decoding on a dedicated thread and propagates failure to the pipeline.</para>
    /// </summary>
    private Task StartWorker(Action work, CancellationToken token) => Task.Factory.StartNew(() =>
    {
        try { work(); }
        catch (Exception error) { Fail(error, token); }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>
    ///     <para>检查轨道快照是否包含任意音频轨。</para>
    ///     <para>Checks whether the track snapshot contains any audio track.</para>
    /// </summary>
    private static bool HasAudioTrack(MediaTrackSnapshot tracks)
    {
        for (int i = 0; i < tracks.Tracks.Count; i++)
        {
            if (tracks.Tracks[i].Kind == MediaTrackKind.Audio) return true;
        }
        return false;
    }

    /// <summary>
    ///     <para>逐帧交付，回调异常时收回未移交帧，正常结束时携带内部链接令牌通知视频 EOF。</para>
    ///     <para>Delivers frames, reclaims an untransferred frame on callback failure, and reports video EOF with the internal linked token on normal end.</para>
    /// </summary>
    private void ConsumeVideo(
        MediaVideoReader reader,
        MediaPacketQueue queue,
        Action<DecodedVideoFrame, CancellationToken> emit,
        Action<CancellationToken>? onVideoEof,
        CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var result = reader.ReadNext(token);
            if (result.Status == MediaReadStatus.EndOfStream)
            {
                if (!token.IsCancellationRequested && Volatile.Read(ref _fault) is null)
                    onVideoEof?.Invoke(token);
                return;
            }
            if (result.Status != MediaReadStatus.Frame)
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidDataException(result.Error.Message);
            }
            try
            {
                emit(result.Frame!, token);
                queue.MarkProgress();
            }
            catch
            {
                result.Frame!.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    ///     <para>独立消费音频，归还每包并在队列末尾排空后携带内部链接令牌通知音频 EOF。</para>
    ///     <para>Consumes audio independently, returning every packet and reporting audio EOF with the internal linked token after draining.</para>
    /// </summary>
    private void ConsumeAudio(
        MediaAudioDecoder decoder,
        MediaPacketQueue queue,
        Action<DecodedAudioBlock, CancellationToken> emit,
        Action<CancellationToken>? onAudioEof,
        CancellationToken token)
    {
        Action<DecodedAudioBlock> deliver = block =>
        {
            token.ThrowIfCancellationRequested();
            emit(block, token);
            queue.MarkProgress();
        };
        while (queue.Take() is { } packet)
        {
            using (packet) decoder.DecodePacket(deliver, packet);
        }
        decoder.Drain(deliver);
        if (!token.IsCancellationRequested && Volatile.Read(ref _fault) is null)
            onAudioEof?.Invoke(token);
    }

    /// <summary>
    ///     <para>外部关闭等待生产与释放完成，回调内关闭仅请求取消以免自等待。</para>
    ///     <para>External disposal awaits production and cleanup, while callback disposal only requests cancellation to avoid self-wait.</para>
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (_producer == 0) _stop.Dispose();
                else RequestStop();
            }
            int caller = Environment.CurrentManagedThreadId;
            if (caller == _producer || caller == Volatile.Read(ref _videoWorker) || caller == Volatile.Read(ref _audioWorker))
                return;
            while (_producer != 0) Monitor.Wait(_gate);
        }
    }
}
