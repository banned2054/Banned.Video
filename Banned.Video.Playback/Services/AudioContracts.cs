using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>单流音频输出，除幂等关闭外拒绝非当前代次。</para>
///     <para>Single-stream output rejecting stale generations except for idempotent close.</para>
/// </summary>
internal interface IAudioOutput
{
    /// <summary>
    ///     <para>以严格递增的正代次打开并返回协商格式。</para>
    ///     <para>Opens with a strictly increasing positive generation and returns the negotiated format.</para>
    /// </summary>
    ValueTask<AudioFormat> OpenAsync(long generation, AudioFormat requested, CancellationToken cancellationToken = default);

    /// <summary>
    ///     <para>从帧偏移同步复制可接收部分，调用方保留块及未写尾部。</para>
    ///     <para>Copies accepted frames from the offset synchronously, leaving the block and unwritten tail with the caller.</para>
    /// </summary>
    AudioWriteResult TryWrite(AudioBlock block, int frameOffset = 0);

    /// <summary>
    ///     <para>启动或恢复消费。</para>
    ///     <para>Starts or resumes consumption.</para>
    /// </summary>
    void Start(long generation);

    /// <summary>
    ///     <para>暂停并保留未播数据。</para>
    ///     <para>Pauses and retains unplayed data.</para>
    /// </summary>
    void Pause(long generation);

    /// <summary>
    ///     <para>停止并清空，取消未完成的排空。</para>
    ///     <para>Stops, clears the queue and cancels pending drains.</para>
    /// </summary>
    void Discard(long generation);

    /// <summary>
    ///     <para>等待自然播完，取消等待不清空数据。</para>
    ///     <para>Waits for natural completion without discarding data on cancellation.</para>
    /// </summary>
    Task DrainAsync(long generation, CancellationToken cancellationToken = default);

    /// <summary>
    ///     <para>采样播放头位置与可信度。</para>
    ///     <para>Samples playback position and reliability.</para>
    /// </summary>
    AudioPositionSnapshot GetPositionSnapshot(long generation);

    /// <summary>
    ///     <para>幂等关闭指定代次，返回前等待回调退出，旧代关闭不影响新代。</para>
    ///     <para>Closes a generation idempotently after callbacks exit, leaving newer generations intact.</para>
    /// </summary>
    ValueTask CloseAsync(long generation);
}

/// <summary>
///     <para>输出端的运行时增益与静音控制，供系统中断策略压低或恢复实际 PCM 幅度。</para>
///     <para>Runtime gain and mute control on an output, allowing interruption policies to duck or restore actual PCM amplitude.</para>
/// </summary>
internal interface IAudioGainControl
{
    /// <summary>
    ///     <para>设置零到一的增益倍率与静音状态，由输出端平滑渐变生效。</para>
    ///     <para>Sets a gain multiplier from zero to one and mute state, applied with a smooth ramp by the output.</para>
    /// </summary>
    void SetGain(float multiplier, bool muted = false);
}

/// <summary>
///     <para>设备关闭与恢复的通用失败分类，不依赖具体平台类型。</para>
///     <para>Platform-neutral failure classification for device closing and recovery.</para>
/// </summary>
internal static class AudioDeviceFailureClassifier
{
    /// <summary>
    ///     <para>沿异常链判断是否为旧设备线程仍持有资源的关闭超时。</para>
    ///     <para>Walks the exception chain to detect a close timeout where the old worker still owns resources.</para>
    /// </summary>
    internal static bool IsCloseTimeout(Exception? error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
            if (current is TimeoutException) return true;
        return false;
    }
}
