namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>跨设备累计本进程导出的共享纹理 NT 句柄，在所有引擎排空后检查收支。</para>
///     <para>Tracks exported shared-texture NT handles across devices for checks after all engines drain.</para>
/// </summary>
internal sealed class SharedTextureHandleCounter(Func<nint, bool> closeHandle)
{
    private long _created;
    private long _closed;
    private long _failed;

    /// <summary>
    ///     <para>读取累计创建、成功关闭和关闭失败次数。各项仅在无并发创建和释放时构成一致快照。</para>
    ///     <para>Reads creations, successful closes and failures. The snapshot is consistent only when creation and release are idle.</para>
    /// </summary>
    internal (long Created, long Closed, long Failed) Snapshot =>
        (Interlocked.Read(ref _created), Interlocked.Read(ref _closed), Interlocked.Read(ref _failed));

    /// <summary>
    ///     <para>登记已取得所有权的非空句柄，包括随后因初始化失败而回滚的句柄。</para>
    ///     <para>Counts owned non-null handles, including those rolled back during initialization.</para>
    /// </summary>
    internal void Created(nint handle)
    {
        if (handle != 0) Interlocked.Increment(ref _created);
    }

    /// <summary>
    ///     <para>关闭失败仍保留未归还余额，不中断其余 COM 资源的释放。</para>
    ///     <para>A failed close leaves an outstanding balance without interrupting the remaining COM cleanup.</para>
    /// </summary>
    internal void Close(nint handle)
    {
        if (handle == 0) return;
        if (closeHandle(handle)) Interlocked.Increment(ref _closed);
        else Interlocked.Increment(ref _failed);
    }
}
