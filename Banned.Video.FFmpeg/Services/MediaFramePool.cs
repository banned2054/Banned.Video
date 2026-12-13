using Banned.Video.FFmpeg.Models;

namespace Banned.Video.FFmpeg;

/// <summary>
///     <para>帧池中的一个槽：持有帧的平面几何，每个平面各持一个独立的托管数组，同一时间至多被一帧占用。</para>
    ///     <para>One slot of the frame pool: it holds the plane geometry of the frame and one managed array per plane, and at most one frame occupies a slot at a time.</para>
/// </summary>
internal sealed class MediaFrameSlot
{
    /// <summary>
    ///     <para>槽所对应的平面几何，决定各平面的宽、高与行字节数。</para>
    ///     <para>Plane geometry of the slot, which determines the width, height and row bytes of every plane.</para>
    /// </summary>
    public required MediaPlaneGeometry Geometry { get; init; }

    /// <summary>
    ///     <para>各平面的托管数组，长度等于有效跨度。</para>
    ///     <para>Managed array of each plane, sized to the effective span.</para>
    /// </summary>
    public required byte[][] Planes { get; init; }

    /// <summary>
    ///     <para>各平面的托管步长，恒为非负。</para>
    ///     <para>Managed stride of each plane; never negative.</para>
    /// </summary>
    public required int[] Strides { get; init; }

    /// <summary>
    ///     <para>全部平面的有效像素字节总数，不含行尾填充。</para>
    ///     <para>Total active pixel bytes of all planes, excluding row padding.</para>
    /// </summary>
    public required long ActiveBytes { get; init; }

    /// <summary>
    ///     <para>槽所属的帧池，归还时使用。</para>
    ///     <para>Frame pool owning the slot, used when returning it.</para>
    /// </summary>
    public required MediaFramePool Owner { get; init; }
}

/// <summary>
///     <para>会话内的托管帧池：没有空闲槽时才分配新槽，行尾填充只在分配时写入一次哨兵。</para>
    ///     <para>Managed frame pool of one session: a new slot is allocated only when no free slot matches, and row padding is written with the sentinel once at allocation.</para>
/// </summary>
/// <remarks>
///     <para>
///         取槽只发生在生产者线程，归还可来自任意线程，因此池内部用锁保护。
///         行尾填充字节只在槽分配时写一次 <c>0xAA</c>，之后的复制只写有效行字节，不重写填充。
///     </para>
///     <para>
///         Renting happens only on the producer thread while returning may come from any thread, so the pool is guarded by a lock.
///         Row padding bytes are written once with <c>0xAA</c> when the slot is allocated; later copies write only active row bytes
///         and never rewrite the padding.
///     </para>
/// </remarks>
internal sealed class MediaFramePool
{
    /// <summary>
    ///     <para>行尾填充字节的哨兵值。</para>
    ///     <para>Sentinel value written into row padding bytes.</para>
    /// </summary>
    internal const byte PaddingSentinel = 0xAA;

    private readonly object _gate = new();
    private readonly List<MediaFrameSlot> _free = [];
    private bool _closed;
    private int _inUse;

    /// <summary>
    ///     <para>在创建槽前同步并发测试。</para>
    ///     <para>Synchronizes concurrency tests before slot creation.</para>
    /// </summary>
    internal Action? BeforeCreate { get; init; }

    /// <summary>
    ///     <para>当前保留的空闲与在途槽总数。</para>
    ///     <para>Total number of idle and outstanding slots currently retained.</para>
    /// </summary>
    public int AllocatedCount
    {
        get
        {
            lock (_gate) return _free.Count + _inUse;
        }
    }

    /// <summary>
    ///     <para>当前被在途帧占用、尚未归还的槽数量。</para>
    ///     <para>Number of slots currently held by outstanding frames and not yet returned.</para>
    /// </summary>
    public int InUseCount
    {
        get
        {
            lock (_gate) return _inUse;
        }
    }

    /// <summary>
    ///     <para>取出或新建一个与给定几何及步长匹配的槽。</para>
    ///     <para>Takes or creates a slot matching the given geometry and strides.</para>
    /// </summary>
    /// <param name="geometry">
    ///     <para>帧的平面几何。</para>
    ///     <para>Plane geometry of the frame.</para>
    /// </param>
    /// <param name="strides">
    ///     <para>各平面的托管步长，即原步长的绝对值与行字节数的较大者。</para>
    ///     <para>Managed stride of each plane, i.e. the larger of the absolute source stride and the row bytes.</para>
    /// </param>
    /// <returns>
    ///     <para>独占的槽。</para>
    ///     <para>The exclusively held slot.</para>
    /// </returns>
    internal MediaFrameSlot Rent(MediaPlaneGeometry geometry, ReadOnlySpan<int> strides)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            for (int i = _free.Count - 1; i >= 0; i--)
            {
                MediaFrameSlot candidate = _free[i];
                if (!Matches(candidate, geometry, strides)) continue;
                _free.RemoveAt(i);
                _inUse++;
                return candidate;
            }
        }

        // 大平面的分配和填充不阻塞旧帧归还。创建成功后才替换空闲槽。
        BeforeCreate?.Invoke();
        MediaFrameSlot slot = Create(geometry, strides);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_free.Count > 0) _free.RemoveAt(0);
            _inUse++;
            return slot;
        }
    }

    /// <summary>
    ///     <para>归还槽；池已关闭时直接丢弃，归还永远只记一次。</para>
    ///     <para>Returns a slot; it is dropped when the pool is closed, and a return is always counted once.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>要归还的槽。</para>
    ///     <para>The slot to return.</para>
    /// </param>
    internal void Return(MediaFrameSlot slot)
    {
        lock (_gate)
        {
            _inUse--;
            if (!_closed) _free.Add(slot);
        }
    }

    /// <summary>
    ///     <para>关闭池并丢弃全部空闲槽；在途帧之后仍可安全释放。</para>
    ///     <para>Closes the pool and drops all free slots; outstanding frames can still be disposed safely afterwards.</para>
    /// </summary>
    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _free.Clear();
        }
    }

    private MediaFrameSlot Create(MediaPlaneGeometry geometry, ReadOnlySpan<int> strides)
    {
        int count = geometry.PlaneCount;
        var planes = new byte[count][];
        var stridesCopy = new int[count];
        long activeBytes = 0;
        for (int i = 0; i < count; i++)
        {
            int rows = geometry.GetPlaneHeight(i);
            int rowBytes = geometry.GetPlaneRowBytes(i);
            stridesCopy[i] = strides[i];
            activeBytes += (long)rows * rowBytes;

            // 数组长度为有效跨度；用哨兵整体填充一次，此后行尾填充不再被改写。
            var plane = new byte[checked((rows - 1) * strides[i] + rowBytes)];
            Array.Fill(plane, PaddingSentinel);
            planes[i] = plane;
        }

        return new MediaFrameSlot
        {
            Geometry = geometry,
            Planes = planes,
            Strides = stridesCopy,
            ActiveBytes = activeBytes,
            Owner = this
        };
    }

    private static bool Matches(MediaFrameSlot slot, MediaPlaneGeometry geometry, ReadOnlySpan<int> strides)
    {
        if (slot.Geometry != geometry) return false;
        for (int i = 0; i < strides.Length; i++)
            if (slot.Strides[i] != strides[i])
                return false;
        return true;
    }
}
