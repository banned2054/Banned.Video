using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>内容帧包含原有静音，欠载帧仅指本次追加的零帧。</para>
///     <para>Content includes recorded silence, while underruns count only zero frames appended by this read.</para>
/// </summary>
internal readonly record struct PcmReadResult(int ContentFrames, int UnderrunFrames);

/// <summary>
///     <para>固定容量交错 PCM 队列，仅支持单生产者写、单消费者读，禁止多写者或多读者。</para>
///     <para>Fixed interleaved PCM queue for one producer and one consumer only, excluding concurrent writers or concurrent readers.</para>
/// </summary>
internal sealed class PcmRingBuffer
{
    private readonly byte[] _buffer;
    private readonly int _cycle;
    // 游标以帧计，在两倍容量处回绕，同一物理槽的两圈可区分满和空。
    private int _write;
    private int _read;
    private long _underruns;

    /// <summary>
    ///     <para>按完整帧预分配全部存储。</para>
    ///     <para>Preallocates all storage in whole frames.</para>
    /// </summary>
    public PcmRingBuffer(AudioFormat format, int capacityFrames)
    {
        if (!format.IsInterleaved || format.BytesPerFrame <= 0)
            throw new ArgumentException("Expected interleaved PCM.", nameof(format));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityFrames);
        Format = format;
        CapacityFrames = capacityFrames;
        _cycle = checked(2 * capacityFrames);
        _buffer = new byte[checked(capacityFrames * format.BytesPerFrame)];
    }

    /// <summary>
    ///     <para>固定的交错格式。</para>
    ///     <para>Fixed interleaved format.</para>
    /// </summary>
    public AudioFormat Format { get; }

    /// <summary>
    ///     <para>可用的全部帧容量。</para>
    ///     <para>Total usable capacity in frames.</para>
    /// </summary>
    public int CapacityFrames { get; }

    /// <summary>
    ///     <para>自上次重置以来的累计补零帧数。</para>
    ///     <para>Cumulative zero-filled underrun frames since reset.</para>
    /// </summary>
    public long UnderrunFrames => Volatile.Read(ref _underruns);

    /// <summary>
    ///     <para>仅生产者调用，返回已复制帧数，未写尾部由调用方保留。</para>
    ///     <para>Producer only, returning copied frames and leaving the unwritten tail with the caller.</para>
    /// </summary>
    public int Write(ReadOnlySpan<byte> source)
    {
        int requested = CountFrames(source.Length);
        int write = _write;
        int free = CapacityFrames - Distance(write, Volatile.Read(ref _read));
        int frames = Math.Min(requested, free);
        if (frames == 0) return 0;

        int offset = write % CapacityFrames * Format.BytesPerFrame;
        int bytes = frames * Format.BytesPerFrame;
        int first = Math.Min(bytes, _buffer.Length - offset);
        source[..first].CopyTo(_buffer.AsSpan(offset));
        source[first..bytes].CopyTo(_buffer);

        // 两段复制完成后才发布下一可写位置。
        Volatile.Write(ref _write, Advance(write, frames));
        return frames;
    }

    /// <summary>
    ///     <para>仅消费者调用，按序取出已发布内容并将目标缓冲的缺口补零。</para>
    ///     <para>Consumer only, reading published content in order and zero-filling any shortfall.</para>
    /// </summary>
    public PcmReadResult Read(Span<byte> destination)
    {
        int requested = CountFrames(destination.Length);
        int read = _read;
        int frames = Math.Min(requested, Distance(Volatile.Read(ref _write), read));
        int offset = read % CapacityFrames * Format.BytesPerFrame;
        int bytes = frames * Format.BytesPerFrame;
        int first = Math.Min(bytes, _buffer.Length - offset);
        _buffer.AsSpan(offset, first).CopyTo(destination);
        _buffer.AsSpan(0, bytes - first).CopyTo(destination[first..]);

        // 完成读取后才允许生产者覆盖这些槽，补零不消耗队列。
        Volatile.Write(ref _read, Advance(read, frames));
        int missing = requested - frames;
        if (missing > 0)
        {
            destination[bytes..].Clear();
            Volatile.Write(ref _underruns, _underruns + missing);
        }
        return new PcmReadResult(frames, missing);
    }

    /// <summary>
    ///     <para>仅消费者调用，按序取出当前可用帧（不超过目标容量），不补零也不计入欠载，供优雅淡出连续衰减使用。</para>
    ///     <para>Consumer only, reading currently available frames up to destination capacity without zero-filling or counting underruns, for continuous graceful fade-out.</para>
    /// </summary>
    public int ReadAvailable(Span<byte> destination)
    {
        int requested = CountFrames(destination.Length);
        int read = _read;
        int frames = Math.Min(requested, Distance(Volatile.Read(ref _write), read));
        if (frames == 0) return 0;

        int offset = read % CapacityFrames * Format.BytesPerFrame;
        int bytes = frames * Format.BytesPerFrame;
        int first = Math.Min(bytes, _buffer.Length - offset);
        _buffer.AsSpan(offset, first).CopyTo(destination);
        _buffer.AsSpan(0, bytes - first).CopyTo(destination[first..]);

        Volatile.Write(ref _read, Advance(read, frames));
        return frames;
    }

    /// <summary>
    ///     <para>仅控制线程在读写双方停止后清空有效帧，保留欠载统计。</para>
    ///     <para>Control thread only after both sides stop, discarding content while retaining underrun statistics.</para>
    /// </summary>
    public void Discard() => Volatile.Write(ref _read, Volatile.Read(ref _write));

    /// <summary>
    ///     <para>仅控制线程在读写双方停止后重置游标与统计，重新启动前须完成。</para>
    ///     <para>Control thread only after both sides stop, resetting cursors and statistics before restart.</para>
    /// </summary>
    public void Reset()
    {
        Volatile.Write(ref _read, 0);
        Volatile.Write(ref _write, 0);
        Volatile.Write(ref _underruns, 0);
    }

    /// <summary>
    ///     <para>拒绝非整帧缓冲。</para>
    ///     <para>Rejects buffers containing partial frames.</para>
    /// </summary>
    private int CountFrames(int bytes)
    {
        if (bytes % Format.BytesPerFrame != 0) throw new ArgumentException("Expected whole PCM frames.");
        return bytes / Format.BytesPerFrame;
    }

    /// <summary>
    ///     <para>已发布且尚未读取的帧数。</para>
    ///     <para>Published frames not yet consumed.</para>
    /// </summary>
    private int Distance(int write, int read) => write >= read ? write - read : _cycle - read + write;

    /// <summary>
    ///     <para>在双圈内推进，避免游标相加溢出。</para>
    ///     <para>Advances within two laps without overflowing cursor addition.</para>
    /// </summary>
    private int Advance(int cursor, int frames) =>
        frames >= _cycle - cursor ? frames - (_cycle - cursor) : cursor + frames;
}
