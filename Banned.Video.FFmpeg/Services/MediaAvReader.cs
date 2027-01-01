using Banned.Video.FFmpeg.Models;
using System.Runtime.ExceptionServices;

namespace Banned.Video.FFmpeg.Services;

/// <summary>
///     <para>一次性双轨生产会话，调用线程独占解复用器，每个解码器由一个独立消费者驱动。</para>
///     <para>Single-use dual-stream session with caller-owned demuxing and one independent consumer per decoder.</para>
/// </summary>
internal sealed class MediaAvReader : IDisposable
{
    private readonly PacketLimits _limits;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private bool _disposed, _started;
    private int _producer, _videoWorker, _audioWorker;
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
    ///     <para>成功返回的视频回调接管帧，两个回调并行且阻塞时必须响应令牌。仅测试允许跳过不可解码音轨。</para>
    ///     <para>Successful video callbacks take ownership. Concurrent callbacks must honor cancellation when blocking. Only tests may ignore undecodable audio.</para>
    /// </summary>
    internal void Run(
        string path, PcmFormat target, Action<DecodedVideoFrame, CancellationToken> video,
        Action<DecodedAudioBlock, CancellationToken> audio, CancellationToken cancellationToken,
        bool allowSilentFallback = false)
    {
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
            using var reader = new MediaVideoReader();
            var opened = reader.OpenCore(path, token, demux, pictures.Take);
            token.ThrowIfCancellationRequested();
            if (!opened.Succeeded) throw new InvalidDataException($"{opened.Error.Kind}: {opened.Error.Message}");
            var tracks = opened.Tracks!;
            using var decoder = demux.OpenAudio(target, out var selection);
            AudioFailure = selection.Failure;
            if (decoder != null) AudioDecoderCount++;
            else if (AudioFailure != MediaErrorKind.None && !allowSilentFallback)
                throw new InvalidDataException($"Audio selection failed: {AudioFailure}. {string.Join(", ", selection.Rejected)}");

            Task? videoTask = null, audioTask = null;
            try
            {
                videoTask = StartWorker(() =>
                {
                    Volatile.Write(ref _videoWorker, Environment.CurrentManagedThreadId);
                    ConsumeVideo(reader, pictures, video, token);
                }, token);
                if (decoder != null)
                    audioTask = StartWorker(() =>
                    {
                        Volatile.Write(ref _audioWorker, Environment.CurrentManagedThreadId);
                        ConsumeAudio(decoder, sounds, audio, token);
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
                if (decoder != null) AudioCorruptionCount = decoder.CorruptPackets + decoder.CorruptFrames;
            }
            _fault?.Throw();
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            lock (_gate)
            {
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
    ///     <para>逐帧交付，回调异常时收回未移交帧。</para>
    ///     <para>Delivers frames and reclaims an untransferred frame on callback failure.</para>
    /// </summary>
    private static void ConsumeVideo(
        MediaVideoReader reader, MediaPacketQueue queue, Action<DecodedVideoFrame, CancellationToken> emit,
        CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var result = reader.ReadNext(token);
            if (result.Status == MediaReadStatus.EndOfStream) return;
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
    ///     <para>独立消费音频，归还每包并在队列末尾排空。</para>
    ///     <para>Consumes audio independently, returning every packet and draining at queue end.</para>
    /// </summary>
    private static void ConsumeAudio(
        MediaAudioDecoder decoder, MediaPacketQueue queue, Action<DecodedAudioBlock, CancellationToken> emit,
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
