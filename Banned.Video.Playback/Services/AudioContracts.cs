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
///     <para>音频输出优雅淡出停止的执行结果分类。</para>
///     <para>Outcome classification of a graceful audio fade-out stop.</para>
/// </summary>
internal enum AudioGracefulStopOutcome
{
    /// <summary>
    ///     <para>未尝试优雅淡出停止。</para>
    ///     <para>Graceful fade-out stop was not attempted.</para>
    /// </summary>
    NotAttempted,

    /// <summary>
    ///     <para>已完成线性淡出并确认播放头越过淡出尾帧后停流。</para>
    ///     <para>Linear fade-out completed and stream stopped after playback head passed the faded tail.</para>
    /// </summary>
    Applied,

    /// <summary>
    ///     <para>因已处于静音或零音量状态而跳过淡出。</para>
    ///     <para>Skipped because the output is already muted or at zero volume.</para>
    /// </summary>
    SkippedMuted,

    /// <summary>
    ///     <para>因流未运行、已自然结束或已关闭而跳过淡出。</para>
    ///     <para>Skipped because the stream is not running, already ended naturally or already closed.</para>
    /// </summary>
    SkippedNotRunning,

    /// <summary>
    ///     <para>因设备已处于故障态而跳过淡出。</para>
    ///     <para>Skipped because the output is already faulted.</para>
    /// </summary>
    SkippedFailed,

    /// <summary>
    ///     <para>淡出等待超时，已安全回退至常规关闭流程。</para>
    ///     <para>Fade-out wait timed out and safely fell back to standard close.</para>
    /// </summary>
    TimedOut,

    /// <summary>
    ///     <para>淡出期间设备发生故障，已安全回退至常规关闭流程。</para>
    ///     <para>Output failed during fade-out and safely fell back to standard close.</para>
    /// </summary>
    Failed
}

/// <summary>
///     <para>可选扩展契约：支持在常规关闭前执行短时线性淡出停流以消除非零 PCM 硬截断爆音。</para>
///     <para>Optional extension contract supporting a short linear fade-out before close to avoid non-zero PCM cutoff pops.</para>
/// </summary>
internal interface IGracefulAudioStop
{
    /// <summary>
    ///     <para>在有界超时内禁止新写入、按协商采样率执行约 5 ms 线性淡出归零并等待播放头越过淡出尾帧后停流。</para>
    ///     <para>Stops new writes, applies a ~5 ms linear fade-out at the negotiated sample rate and stops the stream after the playback head passes the faded tail within a bounded timeout.</para>
    /// </summary>
    ValueTask<AudioGracefulStopOutcome> FadeOutAndStopAsync(
        long generation, int timeoutMs = 400, CancellationToken cancellationToken = default);
}

/// <summary>
///     <para>设备重协商后的混音格式无法在播放侧无损/同采样率转换时抛出的不可恢复异常。</para>
///     <para>Unrecoverable exception thrown when a renegotiated device mix format cannot be converted by the playback session.</para>
/// </summary>
internal sealed class AudioFormatUnavailableException : InvalidOperationException
{
    /// <summary>
    ///     <para>以描述信息构造格式不可用异常。</para>
    ///     <para>Creates a format-unavailable exception with the specified message.</para>
    /// </summary>
    internal AudioFormatUnavailableException(string message) : base(message) { }
}

/// <summary>
///     <para>平台无关的音频路由恢复宿主契约：将底层输出故障与路由切换桥接到双轨播放会话，保持 Playback 零 WASAPI 依赖。</para>
///     <para>Platform-neutral audio route recovery host contract bridging output faults and route changes to dual-track playback without WASAPI dependencies in Playback.</para>
/// </summary>
internal interface IAudioRouteHandler
{
    /// <summary>
    ///     <para>绑定已打开的音频输出与播放协调器，注册阻塞态与不可恢复故障回调。</para>
    ///     <para>Attaches an open audio output and playback coordinator with blocking and unrecoverable-fault callbacks.</para>
    /// </summary>
    void Attach<TFrame>(
        IAudioOutput output,
        AudioPlaybackCoordinator<TFrame> coordinator,
        long initialGeneration,
        Action<bool> onRouteBlockedChanged,
        Action<Exception> onUnrecoverableFault) where TFrame : class, IDisposable;

    /// <summary>
    ///     <para>同步兜底拦截输出写入或采样异常；若已交由路由恢复接管返回真，否则返回假。</para>
    ///     <para>Synchronously intercepts an output write or sample error, returning true when route recovery takes ownership.</para>
    /// </summary>
    bool TryHandleOutputError(long failedGeneration, Exception error);

    /// <summary>
    ///     <para>幂等停止路由恢复并等待全部在途恢复续体退出；不关闭底层音频输出。</para>
    ///     <para>Idempotently stops route recovery and awaits in-flight continuations without closing the audio output.</para>
    /// </summary>
    ValueTask StopAsync();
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
