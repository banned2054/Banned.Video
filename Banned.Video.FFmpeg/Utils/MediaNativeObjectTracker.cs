namespace Banned.Video.FFmpeg.Utils;

/// <summary>
///     <para>统计本层分配且尚未释放的原生对象净数，用于证明会话释放后原生资源全部归还。</para>
///     <para>Counts native objects allocated by this layer and not yet released, proving that sessions return every native resource.</para>
/// </summary>
internal static class MediaNativeObjectTracker
{
    private static int _liveCount;

    /// <summary>
    ///     <para>当前净存活的原生对象数量。</para>
    ///     <para>Number of native objects currently alive.</para>
    /// </summary>
    internal static int LiveCount => Volatile.Read(ref _liveCount);

    /// <summary>
    ///     <para>登记新分配的原生对象。</para>
    ///     <para>Records a newly allocated native object.</para>
    /// </summary>
    /// <param name="count">
    ///     <para>新增对象数量。</para>
    ///     <para>Number of objects added.</para>
    /// </param>
    internal static void Added(int count = 1) => Interlocked.Add(ref _liveCount, count);

    /// <summary>
    ///     <para>登记已释放的原生对象。</para>
    ///     <para>Records released native objects.</para>
    /// </summary>
    /// <param name="count">
    ///     <para>释放对象数量。</para>
    ///     <para>Number of objects released.</para>
    /// </param>
    internal static void Released(int count = 1) => Interlocked.Add(ref _liveCount, -count);
}
