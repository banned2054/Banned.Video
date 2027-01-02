using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;
using System.Runtime.InteropServices;
using static Banned.Video.FFmpeg.MediaDemuxer;
using static Banned.Video.FFmpeg.Utils.FFmpegNative;

namespace Banned.Video.FFmpeg.Services;

/// <summary>
///     <para>独占一个已脱离读包槽的包，生命周期覆盖解码器暂忙重试。</para>
///     <para>Owns one detached packet across decoder retries.</para>
/// </summary>
internal sealed class MediaPacket : IDisposable
{
    private nint _handle;

    /// <summary>
    ///     <para>读取包头及附加数据大小，成功移交后负责原生释放。</para>
    ///     <para>Reads packet metadata and side data size and assumes release responsibility on transfer.</para>
    /// </summary>
    internal MediaPacket(nint handle)
    {
        _handle = handle;
        Index = Marshal.ReadInt32(handle, OffsetOf<AVPacket>(nameof(AVPacket.stream_index)));
        Flags = Marshal.ReadInt32(handle, OffsetOf<AVPacket>(nameof(AVPacket.flags)));
        Bytes = Marshal.ReadInt32(handle, OffsetOf<AVPacket>(nameof(AVPacket.size)));
        if (Bytes < 0) throw new InvalidDataException("Invalid packet size.");
        int count = Marshal.ReadInt32(handle, OffsetOf<AVPacket>(nameof(AVPacket.side_data_elems)));
        nint side = Marshal.ReadIntPtr(handle, OffsetOf<AVPacket>(nameof(AVPacket.side_data)));
        for (int i = 0; i < count; i++)
        {
            int offset = checked(i * Marshal.SizeOf<AVPacketSideData>() + OffsetOf<AVPacketSideData>(nameof(AVPacketSideData.size)));
            Bytes = checked(Bytes + (long)(ulong)Marshal.ReadInt64(side, offset));
        }

        long pts = Marshal.ReadInt64(handle, OffsetOf<AVPacket>(nameof(AVPacket.pts)));
        if (pts == ffmpeg.AV_NOPTS_VALUE) pts = Marshal.ReadInt64(handle, OffsetOf<AVPacket>(nameof(AVPacket.dts)));
        Timestamp = pts == ffmpeg.AV_NOPTS_VALUE ? null : pts;
        Duration = Math.Max(0, Marshal.ReadInt64(handle, OffsetOf<AVPacket>(nameof(AVPacket.duration))));
    }

    /// <summary>
    ///     <para>流索引。</para>
    ///     <para>Stream index.</para>
    /// </summary>
    internal int Index { get; }

    /// <summary>
    ///     <para>原始包标志。</para>
    ///     <para>Original packet flags.</para>
    /// </summary>
    internal int Flags { get; }

    /// <summary>
    ///     <para>负载及附加数据字节数。</para>
    ///     <para>Payload and side data bytes.</para>
    /// </summary>
    internal long Bytes { get; }

    /// <summary>
    ///     <para>流时间基下的展示时间，缺失时采用解码时间。</para>
    ///     <para>Presentation time in stream units with decode time fallback.</para>
    /// </summary>
    internal long? Timestamp { get; }

    /// <summary>
    ///     <para>流时间基下的时长，未知为零。</para>
    ///     <para>Duration in stream units or zero if unknown.</para>
    /// </summary>
    internal long Duration { get; }

    /// <summary>
    ///     <para>同步借给指定解码器，不转移所有权。</para>
    ///     <para>Lends the packet synchronously to a decoder without transferring ownership.</para>
    /// </summary>
    internal int Send(nint context)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        return avcodec_send_packet(context, _handle);
    }

    /// <summary>
    ///     <para>同时归还引用和包本身。</para>
    ///     <para>Releases both packet and references.</para>
    /// </summary>
    public void Dispose()
    {
        if (_handle == 0) return;
        av_packet_free(ref _handle);
        MediaNativeObjectTracker.Released();
    }
}

/// <summary>
///     <para>单轨压缩包的三项硬上限与无进展超时，时间以毫秒计。</para>
///     <para>Per-stream packet, byte and duration limits with a no-progress timeout in milliseconds.</para>
/// </summary>
internal sealed record PacketLimits(int Packets = 256, int Bytes = 16 * 1024 * 1024, int Milliseconds = 2000, int TimeoutMs = 5000);

/// <summary>
///     <para>单生产者单消费者队列，封口后允许排空，取消后由所有者清理残包。</para>
///     <para>Single-producer single-consumer queue draining after completion and reclaimed by its owner after cancellation.</para>
/// </summary>
internal sealed class MediaPacketQueue(PacketLimits limits, CancellationToken token) : IDisposable
{
    private readonly Queue<MediaPacket> _items = new();
    private long _bytes;
    private bool _complete;
    private volatile bool _paused;
    private int _waitingPut;
    private long _lastRead;
    private long _progressAt;

    /// <summary>
    ///     <para>生产者当前是否阻塞在满队列等待空间分支。</para>
    ///     <para>Whether the producer is currently waiting for space in a full packet queue.</para>
    /// </summary>
    internal bool IsWaitingToPut => Volatile.Read(ref _waitingPut) > 0;

    /// <summary>
    ///     <para>排空期间距最近取包或成功交付的毫秒数；主动暂停期间冻结为零。</para>
    ///     <para>Milliseconds since the latest dequeue or successful delivery during drain; frozen at zero while paused.</para>
    /// </summary>
    internal long IdleMs
    {
        get
        {
            if (_paused) return 0;
            long elapsed = Environment.TickCount64 - Volatile.Read(ref _progressAt);
            return _paused ? 0 : Math.Max(0, elapsed);
        }
    }

    /// <summary>
    ///     <para>切换主动暂停态：恢复时先刷新进度基线再发布未暂停状态，避免并发监测误报停滞。</para>
    ///     <para>Toggles explicit pause state, refreshing the progress baseline before publishing resumed state to prevent false stall detection.</para>
    /// </summary>
    internal void SetPaused(bool paused)
    {
        lock (_items)
        {
            if (_paused == paused) return;
            if (!paused)
            {
                Volatile.Write(ref _progressAt, Environment.TickCount64);
                _paused = false;
                Monitor.PulseAll(_items);
            }
            else
            {
                _paused = true;
            }
        }
    }

    /// <summary>
    ///     <para>封口时启动计时，消费有进展时续期。</para>
    ///     <para>Starts timing at completion and refreshes it on consumer progress.</para>
    /// </summary>
    internal void MarkProgress() => Volatile.Write(ref _progressAt, Environment.TickCount64);

    /// <summary>
    ///     <para>成功入队时接管包，等待期间仍归生产者。</para>
    ///     <para>Takes ownership upon enqueue, leaving the producer responsible during waits.</para>
    /// </summary>
    internal void Put(MediaPacket packet, MediaTrackInfo track)
    {
        if (track.TimeBaseNumerator <= 0 || track.TimeBaseDenominator <= 0)
            throw new InvalidDataException($"Invalid packet time base on stream {track.Index}.");
        lock (_items)
        {
            long start = Environment.TickCount64;
            long progress = _lastRead;
            bool waiting = false;
            try
            {
                while (true)
                {
                    if (_complete) throw new InvalidOperationException("Packet queue is closed.");
                    token.ThrowIfCancellationRequested();
                    if (progress != _lastRead)
                    {
                        progress = _lastRead;
                        start = Environment.TickCount64;
                    }
                    var span = SpanWith(packet);
                    Int128 duration = span * track.TimeBaseNumerator * 1000;
                    Int128 maximum = (Int128)limits.Milliseconds * track.TimeBaseDenominator;
                    if (_items.Count < limits.Packets && packet.Bytes <= limits.Bytes - _bytes && duration <= maximum)
                    {
                        _items.Enqueue(packet);
                        _bytes += packet.Bytes;
                        Monitor.PulseAll(_items);
                        return;
                    }

                    if (!waiting)
                    {
                        Interlocked.Increment(ref _waitingPut);
                        waiting = true;
                    }
                    if (_paused)
                    {
                        // 主动暂停期间冻结解复用停滞计时，但仍每 20 ms 响应取消与封口。
                        start = Environment.TickCount64;
                        progress = _lastRead;
                        Monitor.Wait(_items, 20);
                        continue;
                    }

                    long elapsed = Environment.TickCount64 - start;
                    if (packet.Bytes > limits.Bytes ||
                        (Int128)packet.Duration * track.TimeBaseNumerator * 1000 > maximum ||
                        elapsed >= limits.TimeoutMs)
                        throw new InvalidDataException($"Demux stall stream={track.Index} packets={_items.Count}/{limits.Packets} " +
                            $"bytes={_bytes}+{packet.Bytes}/{limits.Bytes} spanMs={duration / track.TimeBaseDenominator}/{limits.Milliseconds} " +
                            $"consumed={progress} idleMs={elapsed}.");
                    Monitor.Wait(_items, (int)Math.Min(20, limits.TimeoutMs - elapsed));
                }
            }
            finally
            {
                if (waiting) Interlocked.Decrement(ref _waitingPut);
            }
        }
    }

    /// <summary>
    ///     <para>按最早起点和最迟终点计算跨度，未知时间由累计时长补充。</para>
    ///     <para>Measures earliest start to latest end with summed durations covering missing timestamps.</para>
    /// </summary>
    private Int128 SpanWith(MediaPacket packet)
    {
        Int128 sum = packet.Duration;
        Int128 first = packet.Timestamp ?? long.MaxValue;
        Int128 last = packet.Timestamp.HasValue ? first + packet.Duration : long.MinValue;
        foreach (var item in _items)
        {
            sum += item.Duration;
            if (item.Timestamp is not long pts) continue;
            first = Int128.Min(first, pts);
            last = Int128.Max(last, (Int128)pts + item.Duration);
        }
        return Int128.Max(sum, last - first);
    }

    /// <summary>
    ///     <para>取走一个包，只有封口且已空才返回空值。</para>
    ///     <para>Transfers one packet or returns null only when completed and empty.</para>
    /// </summary>
    internal MediaPacket? Take()
    {
        lock (_items)
        {
            while (_items.Count == 0 && !_complete)
            {
                token.ThrowIfCancellationRequested();
                Monitor.Wait(_items, 20);
            }
            token.ThrowIfCancellationRequested();
            if (!_items.TryDequeue(out var packet)) return null;
            _bytes -= packet.Bytes;
            _lastRead++;
            MarkProgress();
            Monitor.PulseAll(_items);
            return packet;
        }
    }

    /// <summary>
    ///     <para>生产者完成后唤醒读端。</para>
    ///     <para>Wakes the reader at producer completion.</para>
    /// </summary>
    internal void Complete()
    {
        lock (_items)
        {
            if (_complete) return;
            _complete = true;
            MarkProgress();
            Monitor.PulseAll(_items);
        }
    }

    /// <summary>
    ///     <para>双方退出后释放剩余包。</para>
    ///     <para>Releases remaining packets after both sides exit.</para>
    /// </summary>
    public void Dispose()
    {
        lock (_items)
        {
            Complete();
            while (_items.TryDequeue(out var packet)) packet.Dispose();
            _bytes = 0;
        }
    }
}
