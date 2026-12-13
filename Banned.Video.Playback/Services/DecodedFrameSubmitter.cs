using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.FFmpeg;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>以渲染引擎为同步提交端的帧提交端：每次提交先调用宿主回调，再把由当前帧构造的核心层帧视图交给 <see cref="IVideoRenderEngine.SubmitFrame" />，返回即视为源帧数据已被复制。</para>
///     <para>A frame submitter backed by the render engine: each submission first calls the host hook, then hands the core frame view built from the current frame to <see cref="IVideoRenderEngine.SubmitFrame" />; once the call returns, the source frame data is regarded as copied.</para>
/// </summary>
/// <remarks>
///     <para>
///         <c>beforeSubmit</c> 在每次 <c>SubmitFrame</c> 之前被同步调用恰好一次，并能看到当前帧；它抛出的异常按
///         <see cref="FrameSubmitStatus.Failed" /> 处理，此时不再调用 <c>SubmitFrame</c>。GPU 暂忙（<see cref="FrameSubmitStatus.Busy" />）
///         由本类之外的路径负责：本类从不返回 Busy，外层在暂忙期间不调用本类、重试时才转交进来，因此回调与 <c>SubmitFrame</c> 始终一一对应。
///         核心层视图只在本方法的同步调用期间存在，不缓存、不入队；成功路径零堆分配，故障对象只在实际出错时分配。
///     </para>
///     <para>
///         <c>beforeSubmit</c> is called synchronously exactly once before every <c>SubmitFrame</c> and sees the current frame; an exception it
///         throws is treated as <see cref="FrameSubmitStatus.Failed" /> and <c>SubmitFrame</c> is then not called. A busy GPU
///         (<see cref="FrameSubmitStatus.Busy" />) is handled by a path outside this class: this class never returns Busy, and the outer layer
///         does not call into it while busy and forwards here only on retry, so the hook and <c>SubmitFrame</c> always correspond one to one.
///         The core view exists only during this method's synchronous call and is neither cached nor queued; the success path does not
///         allocate, and fault objects are allocated only when something actually fails.
///     </para>
/// </remarks>
internal sealed class DecodedFrameSubmitter : IFrameSubmitter<DecodedVideoFrame>
{
    private readonly IVideoRenderEngine _engine;
    private readonly Action<DecodedVideoFrame>? _beforeSubmit;

    /// <summary>
    ///     <para>创建以指定渲染引擎为目标的提交端。</para>
    ///     <para>Creates a submitter that targets the given render engine.</para>
    /// </summary>
    /// <param name="engine">
    ///     <para>接收帧的渲染引擎；本类不取得它的所有权，释放仍由宿主负责。</para>
    ///     <para>The render engine receiving the frames; this class does not take ownership and the host still releases it.</para>
    /// </param>
    /// <param name="beforeSubmit">
    ///     <para>宿主可选的回调，在每次 <c>SubmitFrame</c> 之前同步调用一次并收到当前帧，例如在像素宽高比变化时更新引擎的显示比例。</para>
    ///     <para>Optional host hook, called synchronously once before every <c>SubmitFrame</c> with the current frame, for example to update the engine's display aspect when the sample aspect ratio changes.</para>
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="engine" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="engine" /> is <see langword="null" />.</para>
    /// </exception>
    public DecodedFrameSubmitter(IVideoRenderEngine engine, Action<DecodedVideoFrame>? beforeSubmit = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _beforeSubmit = beforeSubmit;
    }

    /// <summary>
    ///     <para>接收帧的渲染引擎。</para>
    ///     <para>The render engine receiving the frames.</para>
    /// </summary>
    public IVideoRenderEngine Engine => _engine;

    /// <summary>
    ///     <para>提交一帧：先调用 <c>beforeSubmit</c>，再由 <see cref="DecodedFrameDescriptorFactory" /> 得到描述符、由帧的平面与步长得到视图，调用 <c>SubmitFrame</c> 后返回。</para>
    ///     <para>Submits one frame: calls <c>beforeSubmit</c> first, takes the descriptor from <see cref="DecodedFrameDescriptorFactory" /> and the views from the frame's planes and strides, calls <c>SubmitFrame</c> and returns.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>待提交的解码帧，尚未释放。</para>
    ///     <para>The decoded frame to submit; not disposed yet.</para>
    /// </param>
    /// <param name="frameIndex">
    ///     <para>该帧在会话内的序号。</para>
    ///     <para>The frame's index within the session.</para>
    /// </param>
    /// <returns>
    ///     <para>
    ///         引擎正常返回为 <see cref="FrameSubmitStatus.Accepted" />；引擎抛出 <see cref="ArgumentException" />（含
    ///         <see cref="ArgumentOutOfRangeException" />）或 <see cref="OverflowException" /> 为 <see cref="FrameSubmitStatus.Rejected" />，
    ///         其余异常（含 <see cref="ObjectDisposedException" />）为 <see cref="FrameSubmitStatus.Failed" />。失败与拒绝都携带原异常，
    ///         本类不抛出异常。GPU 暂忙由本类之外的路径负责，这里不返回 <see cref="FrameSubmitStatus.Busy" />。
    ///     </para>
    ///     <para>
    ///         <see cref="FrameSubmitStatus.Accepted" /> when the engine returns normally; <see cref="FrameSubmitStatus.Rejected" /> when the engine
    ///         throws <see cref="ArgumentException" /> (including <see cref="ArgumentOutOfRangeException" />) or <see cref="OverflowException" />;
    ///         <see cref="FrameSubmitStatus.Failed" /> for any other exception (including <see cref="ObjectDisposedException" />). Both failures and
    ///         rejections carry the original exception, and this class never throws. A busy GPU is handled by a path outside this class, so
    ///         <see cref="FrameSubmitStatus.Busy" /> is never returned here.
    ///     </para>
    /// </returns>
    /// <remarks>
    ///     <para>帧自身的取值无法构成合法的核心层描述符时，工厂抛出的异常同样按拒绝处理：这是该帧特有的问题，重试没有意义。</para>
    ///     <para>When the frame's own values cannot form a valid core descriptor, the exception thrown by the factory is likewise treated as a rejection: the problem is specific to that frame and retrying is pointless.</para>
    /// </remarks>
    public FrameSubmitResult Submit(DecodedVideoFrame frame, long frameIndex)
    {
        ArgumentNullException.ThrowIfNull(frame);
        try
        {
            _beforeSubmit?.Invoke(frame);
        }
        catch (Exception error)
        {
            return Failed(frameIndex, "提交前回调抛出异常", error);
        }

        try
        {
            VideoFrameDescriptor descriptor = DecodedFrameDescriptorFactory.Create(frame);
            VideoFrameData data = descriptor.PlaneCount == 3
                ? new VideoFrameData(descriptor, Plane(frame, 0), Plane(frame, 1), Plane(frame, 2))
                : new VideoFrameData(descriptor, Plane(frame, 0), Plane(frame, 1));
            _engine.SubmitFrame(data);
            return new FrameSubmitResult { Status = FrameSubmitStatus.Accepted };
        }
        catch (Exception error) when (error is ArgumentException or OverflowException)
        {
            // 描述符构造和引擎暂存都可能拒绝帧参数。
            return new FrameSubmitResult
            {
                Status = FrameSubmitStatus.Rejected,
                Fault = new PlaybackFault(PlaybackFaultStage.Submit, $"第 {frameIndex} 帧提交被拒绝：{error.Message}", error, 0)
            };
        }
        catch (Exception error)
        {
            return Failed(frameIndex, $"向渲染引擎提交第 {frameIndex} 帧时抛出异常", error);
        }
    }

    private static VideoFramePlane Plane(DecodedVideoFrame frame, int planeIndex) => new(frame.GetPlane(planeIndex), frame.GetPlaneStride(planeIndex));

    private static FrameSubmitResult Failed(long frameIndex, string reason, Exception error) =>
        new() { Status = FrameSubmitStatus.Failed, Fault = new PlaybackFault(PlaybackFaultStage.Submit, $"{reason}（帧 {frameIndex}）：{error.Message}", error, 0) };
}
