using Banned.Video.Core.Services;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.Playback;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>面向宿主的播放会话门面：创建即启动后台打开与生产者，把真实解码帧源、调度核心与渲染引擎提交端接成一条「文件 → 解码帧 → 调度 → SubmitFrame」的调用链。</para>
///     <para>Host-facing playback session facade: creation starts the background open and the producer at once, joining the real decoded frame source, the scheduling core and the render-engine submitter into one "file → decoded frames → scheduling → SubmitFrame" call chain.</para>
/// </summary>
/// <remarks>
///     <para>
///         呈现节拍由宿主在每个节拍调用 <see cref="Core" /> 的 <c>Tick</c> 驱动，并用 <c>NotifyPresented</c> / <c>NotifyReadback</c> 确认交付；
///         本门面不拥有渲染引擎，释放仍由宿主负责。自然结束、取消与故障分别使 <see cref="Completion" /> 为成功、已取消与已故障。
///         打开失败属于故障，并另外经 <see cref="OpeningAsync" /> 以 <see cref="MediaPlaybackOpenException" /> 报告。
///     </para>
///     <para>
///         The host drives presentation by calling <c>Tick</c> on <see cref="Core" /> on every tick and confirms delivery with
///         <c>NotifyPresented</c> / <c>NotifyReadback</c>. This facade does not own the render engine; the host still releases it. A natural
///         end, a cancellation and a fault leave <see cref="Completion" /> completed, canceled and faulted respectively. A failed open counts
///         as a fault and is additionally reported through <see cref="OpeningAsync" /> as a <see cref="MediaPlaybackOpenException" />.
///     </para>
/// </remarks>
internal sealed class VideoPlaybackSession : IAsyncDisposable
{
    private VideoPlaybackSession(PlaybackCore<DecodedVideoFrame> core, MediaVideoFrameSource source)
    {
        Core = core;
        Source = source;
    }

    /// <summary>
    ///     <para>创建会话并立即在后台线程上开始打开文件与解码取帧，调用线程不等待。</para>
    ///     <para>Creates the session and immediately starts opening the file and decoding frames on a background thread; the calling thread does not wait.</para>
    /// </summary>
    /// <param name="path">
    ///     <para>本地媒体文件的路径。</para>
    ///     <para>Path of a local media file.</para>
    /// </param>
    /// <param name="engine">
    ///     <para>接收帧的渲染引擎；会话不取得它的所有权。</para>
    ///     <para>The render engine receiving the frames; the session does not take ownership of it.</para>
    /// </param>
    /// <param name="clock">
    ///     <para>播放调度使用的单调时钟。</para>
    ///     <para>The monotonic clock used for playback scheduling.</para>
    /// </param>
    /// <param name="options">
    ///     <para>调度选项。</para>
    ///     <para>The scheduling options.</para>
    /// </param>
    /// <param name="beforeSubmit">
    ///     <para>宿主可选的回调，在每次 <c>SubmitFrame</c> 之前同步调用一次并收到当前帧。</para>
    ///     <para>Optional host hook, called synchronously once before every <c>SubmitFrame</c> with the current frame.</para>
    /// </param>
    /// <param name="reader">
    ///     <para>仅供测试注入的解码会话；省略时由帧源新建。</para>
    ///     <para>The decoding session, injectable for tests only; the frame source creates one when omitted.</para>
    /// </param>
    /// <returns>
    ///     <para>已启动的新会话。</para>
    ///     <para>The new session, already started.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="path" />、<paramref name="engine" />、<paramref name="clock" /> 或 <paramref name="options" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="path" />, <paramref name="engine" />, <paramref name="clock" /> or <paramref name="options" /> is <see langword="null" />.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="options" /> 的排队容量小于 1 或交付超时不为正。</para>
    ///     <para>The queue capacity of <paramref name="options" /> is less than 1, or its delivery timeout is not positive.</para>
    /// </exception>
    public static VideoPlaybackSession Create(string path, IVideoRenderEngine engine, IPlaybackClock clock, PlaybackCoreOptions options, Action<DecodedVideoFrame>? beforeSubmit = null, MediaVideoReader? reader = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        var source = new MediaVideoFrameSource(path, reader);
        var submitter = new DecodedFrameSubmitter(engine, beforeSubmit);
        return new VideoPlaybackSession(new PlaybackCore<DecodedVideoFrame>(source, submitter, clock, options), source);
    }

    /// <summary>
    ///     <para>进程内单调递增、跨会话唯一的会话编号。</para>
    ///     <para>A session id that increases monotonically within the process and is unique across sessions.</para>
    /// </summary>
    public long SessionId => Core.SessionId;

    /// <summary>
    ///     <para>会话的调度核心：呈现端在每个节拍调用它的 <c>Tick</c>，并用 <c>NotifyPresented</c> / <c>NotifyReadback</c> 确认交付。</para>
    ///     <para>The scheduling core of the session: the presenter calls its <c>Tick</c> on every tick and confirms delivery with <c>NotifyPresented</c> / <c>NotifyReadback</c>.</para>
    /// </summary>
    public PlaybackCore<DecodedVideoFrame> Core { get; }

    /// <summary>
    ///     <para>会话的真实解码帧源，打开后可从中读取轨道快照与打开结果。</para>
    ///     <para>The real decoded frame source of the session; the track snapshot and the open result can be read from it once opened.</para>
    /// </summary>
    public MediaVideoFrameSource Source { get; }

    /// <summary>
    ///     <para>等待后台打开完成并返回轨道快照。打不开时以 <see cref="MediaPlaybackOpenException" /> 结束；调用方令牌被取消时按任务惯例以取消异常结束。</para>
    ///     <para>Waits for the background open and returns the track snapshot. When the media cannot be opened it ends with a <see cref="MediaPlaybackOpenException" />; when the caller's token is cancelled it ends with a cancellation exception as tasks conventionally do.</para>
    /// </summary>
    /// <param name="cancellationToken">
    ///     <para>只用于取消本次等待，不影响后台打开本身；终止会话请用 <see cref="Cancel" />。</para>
    ///     <para>Only cancels this wait and never affects the background open itself; use <see cref="Cancel" /> to stop the session.</para>
    /// </param>
    /// <returns>
    ///     <para>打开成功后的轨道快照。</para>
    ///     <para>The track snapshot once the open succeeded.</para>
    /// </returns>
    /// <exception cref="MediaPlaybackOpenException">
    ///     <para>
    ///         打开失败（含输入被拒绝、没有可播放的视频轨、原生库不可用等），或在打开完成之前会话已被取消——后者的错误类别为
    ///         <see cref="MediaErrorKind.Canceled" />，可与真正的打开失败区分。
    ///     </para>
    ///     <para>
    ///         The open failed (including a rejected input, no playable video track or an unavailable native library), or the session was
    ///         cancelled before the open completed — the latter carries the <see cref="MediaErrorKind.Canceled" /> category and can be
    ///         told apart from a genuine open failure.
    ///     </para>
    /// </exception>
    /// <exception cref="OperationCanceledException">
    ///     <para><paramref name="cancellationToken" /> 在等待期间被取消。</para>
    ///     <para><paramref name="cancellationToken" /> was cancelled while waiting.</para>
    /// </exception>
    public Task<MediaTrackSnapshot> OpeningAsync(CancellationToken cancellationToken)
    {
        Task opening = Core.Opening;
        return opening.IsCompletedSuccessfully ? Task.FromResult(Source.Tracks!) : WaitForOpeningAsync(opening, cancellationToken);
    }

    /// <summary>
    ///     <para>进入终态且清理完成时恰好完成一次：自然结束为成功，取消为已取消，故障（含打开失败）为已故障。</para>
    ///     <para>Completes exactly once when a terminal state has been entered and cleanup has finished: completed for a natural end, canceled for a cancellation, faulted for a fault (including a failed open).</para>
    /// </summary>
    public Task Completion => Core.Completion;

    /// <summary>
    ///     <para>非阻塞地终止会话：阻止新工作、唤醒生产者并归还已排队的帧；解码会话若正阻塞在读取中，会在它返回后再完成清理。</para>
    ///     <para>Stops the session without blocking: refuses new work, wakes the producer and releases queued frames; a decoding session blocked in a read finishes its cleanup only after it returns.</para>
    /// </summary>
    public void Cancel() => Core.Cancel();

    /// <summary>
    ///     <para>释放会话：尚未进入终态时先取消，再等待清理完成。幂等、可重复调用，不在调用线程上同步等待，也不抛出取消或故障。</para>
    ///     <para>Releases the session: cancels first when no terminal state has been reached, then waits for cleanup. Idempotent and safe to call repeatedly; never blocks the calling thread synchronously and never throws for a cancellation or a fault.</para>
    /// </summary>
    /// <returns>
    ///     <para>清理完成时结束的任务。终态与首个故障原因保存在 <see cref="Core" /> 的状态与统计中。</para>
    ///     <para>A task that completes when cleanup has finished. The terminal state and the first fault cause are kept in the state and statistics of <see cref="Core" />.</para>
    /// </returns>
    public ValueTask DisposeAsync() => Core.DisposeAsync();

    private async Task<MediaTrackSnapshot> WaitForOpeningAsync(Task opening, CancellationToken cancellationToken)
    {
        try
        {
            await opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 调用方的令牌被取消：按任务惯例原样上抛，不算打开失败。
            throw;
        }
        catch (Exception error)
        {
            throw CreateOpenException(error);
        }

        return Source.Tracks ?? throw new MediaPlaybackOpenException(new MediaError(MediaErrorKind.Unknown, "帧源报告打开成功，却没有给出轨道快照。"));
    }

    // 打开失败的原因优先取帧源保存的原始错误，类别、原生错误码与细节原样保留；帧源没有给出结果时由任务的结局还原：
    // 打开流程抛出了异常按未知错误带出原文，会话在打开完成之前被取消按取消带出。
    private MediaPlaybackOpenException CreateOpenException(Exception error)
    {
        MediaOpenResult? outcome = Source.OpenResult;
        if (outcome is { Succeeded: false }) return new MediaPlaybackOpenException(outcome.GetValueOrDefault().Error);

        return error is PlaybackFaultException { Fault: var fault }
            ? new MediaPlaybackOpenException(new MediaError(MediaErrorKind.Unknown, fault.Message, fault.NativeErrorCode, fault.Exception?.Message))
            : new MediaPlaybackOpenException(new MediaError(MediaErrorKind.Canceled, "打开在完成之前被取消。"));
    }
}
