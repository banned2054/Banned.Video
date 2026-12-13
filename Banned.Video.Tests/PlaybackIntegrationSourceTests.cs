using System.Runtime.InteropServices;
using Banned.Video.Core.Models;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using FFmpeg.AutoGen.Abstractions;
using static Banned.Video.Tests.PlaybackIntegrationCheck;
using static Banned.Video.Tests.PlaybackTestWait;

namespace Banned.Video.Tests;

/// <summary>
///     <para>真实解码帧源 <see cref="MediaVideoFrameSource" /> 的用例与提交端的会话内用例：打开与读取结果的映射、释放与在途调用的互斥、读取路径的零分配；同一会话内描述符切换与 Busy 重试时 <c>beforeSubmit</c> 与 <c>SubmitFrame</c> 的一一对应。</para>
///     <para>Cases for the real decoded frame source <see cref="MediaVideoFrameSource" /> and for the submitter inside a session: the mapping of open and read results, the mutual exclusion of release and in-flight calls, zero allocation of the read path; plus descriptor switching within one session and the one-to-one correspondence of <c>beforeSubmit</c> and <c>SubmitFrame</c> across Busy retries.</para>
/// </summary>
[TestFixture]
public sealed class PlaybackIntegrationSourceTests
{
    /// <summary>
    ///     <para>打开失败的六种输入及其期望类别，来自各自的样本定义与解码层的公开规则：不存在的路径与目录不属于本地常规文件（RejectedInput），仅音频没有视频轨（NoVideo），
    ///     只有封面（OnlyCoverArt），像素格式不可表示（UnsupportedPixelFormat），空文件是损坏数据（InvalidData）。</para>
    ///     <para>The six inputs that fail to open and their expected categories, taken from each sample definition and the decoding layer's documented rules: a missing path and a directory are not local regular files (RejectedInput), audio only has no video track (NoVideo),
    ///     cover art only (OnlyCoverArt), an unrepresentable pixel format (UnsupportedPixelFormat), and an empty file is corrupt data (InvalidData).</para>
    /// </summary>
    private static readonly (string Input, MediaErrorKind Expected)[] OpenFailures =
    [
        ("missing", MediaErrorKind.RejectedInput),
        ("directory", MediaErrorKind.RejectedInput),
        ("audio-only", MediaErrorKind.NoVideo),
        ("cover-art", MediaErrorKind.OnlyCoverArt),
        ("yuv444", MediaErrorKind.UnsupportedPixelFormat),
        ("empty", MediaErrorKind.InvalidData)
    ];

    /// <summary>
    ///     <para>模拟原生释放失败留下的诊断，无需破坏真实句柄。</para>
    ///     <para>Simulates a native cleanup diagnostic without corrupting real handles.</para>
    /// </summary>
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "set_CleanupFault")]
    private static extern void SetCleanupFault(MediaVideoReader reader, string fault);

    /// <summary>
    ///     <para>关闭故障传递给调度核心，已有打开失败时保留首因。</para>
    ///     <para>Propagates cleanup failures while preserving an earlier open failure.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void ReaderCleanupFault_ReachesPlayback(bool failOpen)
    {
        var reader = new MediaVideoReader();
        SetCleanupFault(reader, "injected cleanup failure");
        var source = new MediaVideoFrameSource(failOpen ? string.Empty : M8MediaSamples.S01EightFrames(), reader);
        var engine = new RecordingEngine(8);
        var submitter = new DecodedFrameSubmitter(engine, new SubmitRecorder(engine, 8).Record);
        var options = new PlaybackCoreOptions { QueueCapacity = 8 };
        var core = new PlaybackCore<DecodedVideoFrame>(source, submitter, new ManualPlaybackClock(), options);
        try
        {
            PlaybackTestWait.Until(() => core.Completion.IsCompleted, "等待关闭故障", () => PlaybackTestWait.Describe("关闭故障", core.Statistics));
            PlaybackStatistics stats = core.Statistics;
            Assert.That(stats.Fault?.Stage, Is.EqualTo(failOpen ? PlaybackFaultStage.Open : PlaybackFaultStage.Cleanup));
            PlaybackFault? cleanup = failOpen ? stats.CleanupFault : stats.Fault;
            Assert.That(cleanup?.Exception?.Message, Is.EqualTo("injected cleanup failure"));
            Assert.That(reader.DisposeCount, Is.EqualTo(1));
            Assert.That(stats.OutstandingReferences, Is.Zero);
        }
        finally
        {
            Dispose(core, "关闭故障收尾");
        }
    }

    [OneTimeSetUp]
    public void RequirePackagedDesktopRuntime()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            Assert.Ignore("The packaged desktop FFmpeg libraries require win-x64.");
    }

    /// <summary>
    ///     <para>打开失败映射为 <see cref="PlaybackFaultStage.Open" /> 阶段的故障：消息保留类别名称、原文与补充细节，原生错误码原样带出，完整错误保存在 <see cref="MediaVideoFrameSource.OpenResult" />，<see cref="MediaVideoFrameSource.Tracks" /> 为空。</para>
    ///     <para>A failed open maps to a fault at the <see cref="PlaybackFaultStage.Open" /> stage: the message keeps the category name, the original text and the supplementary detail, the native error code is carried unchanged, the complete error is kept in <see cref="MediaVideoFrameSource.OpenResult" />, and <see cref="MediaVideoFrameSource.Tracks" /> is null.</para>
    /// </summary>
    [Test]
    public void Source_OpenFailure_MapsToAnOpenFault()
    {
        foreach (var (input, expected) in OpenFailures)
        {
            string path = UnopenableInput(input);
            int nativeBaseline = MediaNativeObjectTracker.LiveCount;
            var reader = new MediaVideoReader();
            using var source = new MediaVideoFrameSource(path, reader);
            Assert.That(source.OpenResult, Is.Null, $"{input}：打开之前没有结果。");
            Assert.That(source.Tracks, Is.Null, input);

            FrameSourceOpenResult result = source.Open(CancellationToken.None);

            Assert.That(result.Succeeded, Is.False, input);
            Assert.That(source.OpenResult is { Succeeded: false, Tracks: null }, Is.True, input);
            MediaError error = source.OpenResult!.Value.Error;
            Assert.That(source.Tracks, Is.Null, input);
            Assert.That(error.Kind, Is.EqualTo(expected), $"{input}: {error.Kind} {error.Message} {error.Detail}");
            Assert.That(error.Message, Is.Not.Empty, input);
            Assert.That(result.Fault, Is.Not.Null, input);
            Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Open), input);
            Assert.That(result.Fault.Exception, Is.Null, input);
            Assert.That(result.Fault.NativeErrorCode, Is.EqualTo(error.NativeErrorCode), input + "：原生错误码原样带出。");
            Assert.That(result.Fault.Message, Does.Contain(error.Kind.ToString()).And.Contain(error.Message), input + "：故障消息保留类别名称与原文。");
            if (error.Detail is not null) Assert.That(result.Fault.Message, Does.Contain(error.Detail), input + "：故障消息保留补充细节。");
            if (expected == MediaErrorKind.InvalidData) Assert.That(error.NativeErrorCode, Is.EqualTo(ffmpeg.AVERROR_INVALIDDATA), "空文件：FFmpeg 的返回码原样带出。");

            source.Dispose();
            Assert.That(reader.DisposeCount, Is.EqualTo(1), input);
            Assert.That(reader.CleanupFault, Is.Null, input);
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline), input + "：原生对象全部归还。");
            if (input is not ("missing" or "directory")) AssertFileIsFree(path, input);
        }
    }

    /// <summary>
    ///     <para>打开成功：<see cref="MediaVideoFrameSource.OpenResult" /> 记录成功与轨道快照，<see cref="MediaVideoFrameSource.Tracks" /> 即同一份快照。</para>
    ///     <para>A successful open: <see cref="MediaVideoFrameSource.OpenResult" /> records the success with the track snapshot, and <see cref="MediaVideoFrameSource.Tracks" /> is that same snapshot.</para>
    /// </summary>
    [Test]
    public void Source_OpenSuccess_ExposesTheTracksAndTheOpenResult()
    {
        var reader = new MediaVideoReader();
        using var source = new MediaVideoFrameSource(M8MediaSamples.S02Video(), reader);

        FrameSourceOpenResult result = source.Open(CancellationToken.None);

        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Fault, Is.Null);
        Assert.That(source.OpenResult is { Succeeded: true, Tracks: not null }, Is.True);
        MediaTrackSnapshot tracks = source.Tracks!;
        Assert.That(source.OpenResult!.Value.Tracks, Is.SameAs(tracks));
        Assert.That(tracks.FormatName, Is.EqualTo("matroska,webm"));
        Assert.That(tracks.Tracks.Select(track => track.Kind), Is.EqualTo(new[] { MediaTrackKind.Video }));
        Assert.That(tracks.SelectedVideoIndex, Is.Zero);
        Assert.That((tracks.Tracks[0].TimeBaseNumerator, tracks.Tracks[0].TimeBaseDenominator), Is.EqualTo((1, 1000)));

        source.Dispose();
    }

    /// <summary>
    ///     <para>读取一帧时的帧计时输入：<see cref="FrameTimingInput.RawPts" />、时间基与时长直接取自帧，标称帧率取选中视频轨（S02 为 25 fps，S01 的 Y4M 头为 F25:1），分别验证有效像素与含行间填充的持有字节数；读完返回流结束。</para>
    ///     <para>The timing input of a read frame: <see cref="FrameTimingInput.RawPts" />, the time base and the duration come straight from the frame, the nominal rate comes from the selected video track (25 fps for S02 and F25:1 in the S01 Y4M header), and active and held byte counts are checked separately; the end of the file reports end of stream.</para>
    /// </summary>
    [Test]
    public void Source_ReadNext_CarriesTheFrameTimingAndBytes()
    {
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        using var source = new MediaVideoFrameSource(M8MediaSamples.S02Video(), new MediaVideoReader());
        Assert.That(source.Open(CancellationToken.None).Succeeded, Is.True);

        // S02：流时间基 1/1000，每帧 40 个刻度；320×180 的 8-bit 4:2:0 共 320 × 180 × 3 / 2 = 86400 字节。
        FrameSourceReadResult<DecodedVideoFrame> first = source.ReadNext(CancellationToken.None);
        using DecodedVideoFrame? firstFrame = first.Frame;
        Assert.That((first.Status, first.Fault), Is.EqualTo((FrameSourceStatus.Frame, (PlaybackFault?)null)));
        Assert.That(first.Timing, Is.EqualTo(new FrameTimingInput(0, 1, 1000, 40, 25, 1)));
        Assert.That(firstFrame!.TotalBytes, Is.EqualTo(320 * 180 * 3L / 2));
        Assert.That(first.FrameBytes, Is.EqualTo(HeldBytes(firstFrame)));
        Assert.That(first.FrameBytes, Is.GreaterThan(firstFrame.TotalBytes), "S02 应覆盖行间填充。");
        Assert.That((first.Frame!.RawPts, first.Frame.TimeBaseNumerator, first.Frame.TimeBaseDenominator, first.Frame.Duration), Is.EqualTo((0L, 1, 1000, 40L)));

        FrameSourceReadResult<DecodedVideoFrame> second = source.ReadNext(CancellationToken.None);
        using DecodedVideoFrame? secondFrame = second.Frame;
        Assert.That(second.Status, Is.EqualTo(FrameSourceStatus.Frame));
        Assert.That(second.Timing, Is.EqualTo(new FrameTimingInput(40, 1, 1000, 40, 25, 1)));
        source.Dispose();

        // S01：流时间基 1/25，8 帧的 PTS 为 0..7、时长各 1 个刻度；64×48 共 4608 字节。
        using var eightFrames = new MediaVideoFrameSource(M8MediaSamples.S01EightFrames(), new MediaVideoReader());
        Assert.That(eightFrames.Open(CancellationToken.None).Succeeded, Is.True);
        for (int index = 0; index < M8MediaSamples.S01Frames; index++)
        {
            FrameSourceReadResult<DecodedVideoFrame> result = eightFrames.ReadNext(CancellationToken.None);
            using DecodedVideoFrame? frame = result.Frame;
            Assert.That(result.Status, Is.EqualTo(FrameSourceStatus.Frame), $"S01 帧 {index}");
            Assert.That(result.Timing, Is.EqualTo(new FrameTimingInput(index, 1, 25, 1, 25, 1)), $"S01 帧 {index} 的帧计时输入");
            Assert.That(frame!.TotalBytes, Is.EqualTo(64L * 48 * 3 / 2), $"S01 帧 {index} 的有效字节数");
            Assert.That(result.FrameBytes, Is.EqualTo(HeldBytes(frame)), $"S01 帧 {index} 的持有字节数");
        }

        FrameSourceReadResult<DecodedVideoFrame> end = eightFrames.ReadNext(CancellationToken.None);
        Assert.That((end.Status, end.Frame, end.Fault), Is.EqualTo((FrameSourceStatus.EndOfStream, (DecodedVideoFrame?)null, (PlaybackFault?)null)));
        Assert.That(eightFrames.ReadNext(CancellationToken.None).Status, Is.EqualTo(FrameSourceStatus.EndOfStream), "结束后恒返回流结束。");
        eightFrames.Dispose();
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline));
    }

    /// <summary>
    ///     <para>按步长独立计算持有量，末行只计有效字节。</para>
    ///     <para>Derives held bytes independently from strides, counting only active bytes in the last row.</para>
    /// </summary>
    private static long HeldBytes(DecodedVideoFrame frame)
    {
        long bytes = 0;
        for (int plane = 0; plane < frame.PlaneCount; plane++)
            bytes += (frame.GetPlaneHeight(plane) - 1L) * frame.GetPlaneStride(plane) + frame.GetPlaneRowBytes(plane);
        return bytes;
    }

    /// <summary>
    ///     <para>队满时峰值包含队首和待入队帧的行间填充。</para>
    ///     <para>At capacity the peak includes inter-row padding in both queued and pending frames.</para>
    /// </summary>
    [Test]
    public void PeakHeldBytes_WhenFull_IncludesBothPaddedFrames()
    {
        string path = M8MediaSamples.S02Video();
        long expected;
        using (var probe = new MediaVideoFrameSource(path, new MediaVideoReader()))
        {
            Assert.That(probe.Open(CancellationToken.None).Succeeded, Is.True);
            using var first = probe.ReadNext(CancellationToken.None).Frame!;
            using var second = probe.ReadNext(CancellationToken.None).Frame!;
            expected = HeldBytes(first) + HeldBytes(second);
        }

        var source = new MediaVideoFrameSource(path, new MediaVideoReader());
        var engine = new RecordingEngine(2);
        var submitter = new DecodedFrameSubmitter(engine, new SubmitRecorder(engine, 2).Record);
        var core = new PlaybackCore<DecodedVideoFrame>(source, submitter, new ManualPlaybackClock(), new PlaybackCoreOptions { QueueCapacity = 1 });
        try
        {
            PlaybackTestWait.Until(() => core.Statistics.WaitingProducers == 1, "等待队满", () => Describe("队满", core.Statistics));
            Assert.That(core.Statistics.PeakHeldBytes, Is.EqualTo(expected));
        }
        finally
        {
            Dispose(core, "队满收尾");
        }
    }

    /// <summary>
    ///     <para>尚未打开就读取：解码会话的异常原样上抛，帧源不吞掉也不改写。</para>
    ///     <para>Reading before any open: the decoding session's exception propagates unchanged; the frame source neither swallows nor rewrites it.</para>
    /// </summary>
    [Test]
    public void Source_ReadNextBeforeOpen_PropagatesTheSessionException()
    {
        using var source = new MediaVideoFrameSource(M8MediaSamples.S01EightFrames(), new MediaVideoReader());
        Assert.That(() => source.ReadNext(CancellationToken.None), Throws.TypeOf<InvalidOperationException>());
        source.Dispose();
    }

    /// <summary>
    ///     <para>读取失败映射为 <see cref="PlaybackFaultStage.Read" /> 阶段的故障，消息保留类别名称与解码层原文；之后再读仍是同一原因（首个原因不被改写），不返回帧也不返回流结束。</para>
    ///     <para>A failed read maps to a fault at the <see cref="PlaybackFaultStage.Read" /> stage whose message keeps the category name and the decoding layer's original text; reading again yields the same cause (the first cause is never rewritten), with neither a frame nor the end of the stream.</para>
    /// </summary>
    [Test]
    public void Source_ReadFailure_MapsToAReadFault_AndKeepsTheFirstCause()
    {
        string path = M8MediaSamples.S02Video();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var reader = new MediaVideoReader();
        // 竞争点：解码器交出首帧、尚未复制进托管池槽时，由阶段钩子注入故障。
        reader.SetStageHook(stage =>
        {
            if (stage == MediaDecodeStage.FrameReceived) throw new InvalidOperationException("injected decode failure");
        });
        using var source = new MediaVideoFrameSource(path, reader);
        Assert.That(source.Open(CancellationToken.None).Succeeded, Is.True);

        FrameSourceReadResult<DecodedVideoFrame> first = source.ReadNext(CancellationToken.None);
        using DecodedVideoFrame? firstFrame = first.Frame;
        Assert.That((first.Status, first.Frame), Is.EqualTo((FrameSourceStatus.Failed, (DecodedVideoFrame?)null)));
        Assert.That(first.Fault, Is.Not.Null);
        Assert.That(first.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Read));
        Assert.That(first.Fault.Exception, Is.Null);
        Assert.That(first.Fault.NativeErrorCode, Is.Zero);
        Assert.That(first.Fault.Message, Does.Contain("Unknown").And.Contain("injected decode failure").And.Contain("FrameReceived"));

        FrameSourceReadResult<DecodedVideoFrame> again = source.ReadNext(CancellationToken.None);
        Assert.That(again.Status, Is.EqualTo(FrameSourceStatus.Failed));
        Assert.That(again.Fault, Is.Not.Null);
        Assert.That(again.Fault!.Message, Is.EqualTo(first.Fault.Message), "首个原因保留，之后不再改写。");
        Assert.That(again.Fault.Message, Is.Not.Null.And.Not.Contain("EndOfStream"), "读取失败不冒充流结束。");

        source.Dispose();
        Assert.That(reader.CleanupFault, Is.Null);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline));
    }

    /// <summary>
    ///     <para>取消的读取同样是 <see cref="FrameSourceStatus.Failed" />，阶段为 Read，故障消息以类别名称 Canceled 开头——会话是否已被取消由调度核心结合自身终态解释。</para>
    ///     <para>A canceled read is likewise <see cref="FrameSourceStatus.Failed" /> at the Read stage, with a fault message starting with the category name Canceled — whether the session was canceled is left to the scheduling core to interpret against its own terminal state.</para>
    /// </summary>
    [Test]
    public void Source_CanceledRead_MapsToFailedWithTheCanceledKind()
    {
        using var cancellation = new CancellationTokenSource();
        using var source = new MediaVideoFrameSource(M8MediaSamples.S02Video(), new MediaVideoReader());
        Assert.That(source.Open(CancellationToken.None).Succeeded, Is.True);
        cancellation.Cancel();

        FrameSourceReadResult<DecodedVideoFrame> result = source.ReadNext(cancellation.Token);

        Assert.That(result.Status, Is.EqualTo(FrameSourceStatus.Failed));
        Assert.That(result.Frame, Is.Null);
        Assert.That(result.Fault, Is.Not.Null);
        Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Read));
        Assert.That(result.Fault.Message, Does.StartWith("Canceled"));
        source.Dispose();
    }

    /// <summary>
    ///     <para>读取仍在进行时从另一个线程释放帧源：解码会话此刻不被释放；读取返回后由读取线程完成释放。在途帧此后仍可安全读取与释放，重复释放不再触碰解码会话。</para>
    ///     <para>Disposing the frame source from another thread while a read is in flight: the decoding session is not released at that moment; the reading thread performs the release once the read returns. The outstanding frame can still be read and disposed safely afterwards, and repeated disposal never touches the session again.</para>
    /// </summary>
    [Test]
    public void Source_DisposeWhileAReadIsInFlight_DefersTheRelease()
    {
        string path = M8MediaSamples.S02Video();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var reader = new MediaVideoReader();
        // 竞争点：读取线程停在读入首个目标包的阶段钩子里，仍在 ReadNext 之内。
        using var gate = new StageGate(reader, MediaDecodeStage.TargetPacketRead);
        using var source = new MediaVideoFrameSource(path, reader);
        Assert.That(source.Open(CancellationToken.None).Succeeded, Is.True);
        Task<FrameSourceReadResult<DecodedVideoFrame>> reading = Task.Run(() => source.ReadNext(CancellationToken.None));
        try
        {
            gate.WaitUntilReached("读取进行中释放");
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline + 4), "竞争点：输入上下文、解码器上下文、包与接收帧都还存活。");

            source.Dispose();
            Assert.That(reader.DisposeCount, Is.Zero, "读取仍在进行：此刻不得释放解码会话。");
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline + 4));

            gate.Proceed();
            FrameSourceReadResult<DecodedVideoFrame> result = reading.WaitAsync(GuardTimeout).GetAwaiter().GetResult();
            Assert.That(result.Status, Is.EqualTo(FrameSourceStatus.Frame));
            Assert.That(reader.DisposeCount, Is.EqualTo(1), "读取返回后由读取线程完成释放。");
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline));
            Assert.That(M8MediaSamples.EffectivePixelHash(result.Frame!), Is.EqualTo(ReferenceFirstFrameHash(path, "读取进行中释放")), "读取返回后会话随即被释放，在途帧的数据不受影响。");
            Assert.That(reader.OutstandingFrameCount, Is.EqualTo(1), "在途帧仍由调用方持有。");

            result.Frame!.Dispose();
            Assert.That(reader.OutstandingFrameCount, Is.Zero);
            source.Dispose();
            Assert.That(reader.DisposeCount, Is.EqualTo(1), "重复释放不再释放解码会话。");
        }
        finally
        {
            gate.Proceed();
            try
            {
                if (reading.Wait(GuardTimeout))
                {
                    if (reading.Result.Frame is { IsDisposed: false } remaining) remaining.Dispose();
                }
                else
                {
                    _ = reading.ContinueWith(static task => task.Result.Frame?.Dispose(), CancellationToken.None,
                                             TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                                             TaskScheduler.Default);
                }
            }
            finally
            {
                source.Dispose();
            }
        }

        AssertFileIsFree(path, "读取进行中释放");
    }

    /// <summary>
    ///     <para>释放幂等：重复调用只释放解码会话一次，原生对象回到基线，文件已放手。</para>
    ///     <para>Disposal is idempotent: repeated calls release the decoding session exactly once, native objects return to the baseline and the file is let go.</para>
    /// </summary>
    [Test]
    public void Source_DisposeIsIdempotent_AndReleasesTheSessionOnce()
    {
        string path = M8MediaSamples.S01EightFrames();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var reader = new MediaVideoReader();
        using var source = new MediaVideoFrameSource(path, reader);
        Assert.That(source.Open(CancellationToken.None).Succeeded, Is.True);

        source.Dispose();
        source.Dispose();
        source.Dispose();

        Assert.That(reader.DisposeCount, Is.EqualTo(1), "解码会话只被释放一次。");
        Assert.That(reader.CleanupFault, Is.Null);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline));
        AssertFileIsFree(path, "释放幂等");
    }

    /// <summary>
    ///     <para>释放之后不得再打开：返回带 Open 阶段故障的失败结果，解码会话不再被触碰。</para>
    ///     <para>No open after disposal: the open returns a failed result with an Open-stage fault and the decoding session is never touched again.</para>
    /// </summary>
    [Test]
    public void Source_DisposeBeforeOpen_ThenOpenReportsDisposed()
    {
        var reader = new MediaVideoReader();
        using var source = new MediaVideoFrameSource(M8MediaSamples.S01EightFrames(), reader);
        source.Dispose();
        Assert.That(reader.DisposeCount, Is.EqualTo(1));

        FrameSourceOpenResult opened = source.Open(CancellationToken.None);

        Assert.That(opened.Succeeded, Is.False);
        Assert.That(opened.Fault, Is.Not.Null);
        Assert.That(opened.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Open));
        Assert.That(opened.Fault.Message, Does.Contain("已释放"));
        Assert.That(reader.Tracks, Is.Null, "释放后不再打开解码会话。");
        Assert.That(source.OpenResult, Is.Null, "释放后的打开不产生打开结果。");

        source.Dispose();
        Assert.That(reader.DisposeCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>读取路径的稳态零分配：同一段循环分别驱动「解码会话」与「帧源」，两者的原生工作与解码层自身的逐帧分配完全相同，测得的分配字节数之差即帧源自身的开销，必须为 0。</para>
    ///     <para>Zero allocation on the steady-state read path: the same loop drives the decoding session and then the frame source, so both do identical native work and incur identical per-frame allocations inside the decoding layer; the difference between the measured allocated bytes is the frame source's own overhead and must be zero.</para>
    /// </summary>
    [Test]
    public void Source_ReadNext_SteadyState_AddsNoAllocationOverTheDecodingSession()
    {
        const int Frames = M8MediaSamples.S02Frames;
        string path = M8MediaSamples.S02Video();
        using var session = new MediaVideoReader();
        using var source = new MediaVideoFrameSource(path, new MediaVideoReader());
        Assert.That(source.Open(CancellationToken.None).Succeeded, Is.True);
        Assert.That(session.Open(path, CancellationToken.None).Succeeded, Is.True);

        // 预热：两条路径各把整个文件读一遍，让本线程上的代码完成即时编译。
        Measure(ReadSession);
        Measure(ReadSource);

        // 测量：各自重新打开后再读一遍，仍在同一线程。
        Assert.That(session.Open(path, CancellationToken.None).Succeeded, Is.True);
        Assert.That(source.Open(CancellationToken.None).Succeeded, Is.True);
        long sessionOnly = Measure(ReadSession);
        long wrapped = Measure(ReadSource);

        TestContext.Out.WriteLine($"Source steady state frames={Frames} decodingSessionBytes={sessionOnly} (per frame {sessionOnly / (double)Frames:F1}) frameSourceBytes={wrapped} overhead={wrapped - sessionOnly}");
        Assert.That(wrapped - sessionOnly, Is.Zero, "帧源在解码会话之上不增加任何逐帧托管分配。");

        (DecodedVideoFrame? Frame, bool End) ReadSession()
        {
            MediaReadResult result = session.ReadNext(CancellationToken.None);
            return (result.Frame, result.Status == MediaReadStatus.EndOfStream);
        }

        (DecodedVideoFrame? Frame, bool End) ReadSource()
        {
            FrameSourceReadResult<DecodedVideoFrame> result = source.ReadNext(CancellationToken.None);
            return (result.Frame, result.Status == FrameSourceStatus.EndOfStream);
        }
    }

    /// <summary>
    ///     <para>I07（会话内描述符切换）：用可控合成帧源在同一会话内让描述符在 SDR 8-bit → HDR 10-bit（带静态元数据）→ HLG 10-bit → 切回 SDR 之间切换并改变 SAR。
    ///     真实提交端逐帧看到更新后的描述符、平面与步长；切回 SDR 的帧 <see cref="HdrMetadata" /> 恰好为 <see cref="HdrMetadata.None" />（不继承上一帧峰值）；
    ///     <c>beforeSubmit</c> 每帧恰好被调用一次并看到当前帧的 SAR。</para>
    ///     <para>I07 (descriptor switching inside one session): a controllable synthetic frame source switches the descriptor within one session from SDR 8-bit to HDR 10-bit with static metadata, to HLG 10-bit and back to SDR while changing the SAR.
    ///     The real submitter sees the updated descriptor, planes and strides frame by frame; the frame that returns to SDR has exactly <see cref="HdrMetadata.None" /> (inheriting no peak from the previous frame),
    ///     and <c>beforeSubmit</c> is called exactly once per frame with that frame's SAR.</para>
    /// </summary>
    [Test]
    public void I07_DescriptorSwitchesInsideOneSession_AreSeenByTheSubmitterFrameByFrame()
    {
        // 期望值直接按每个合成帧的定义写出核心层描述符，不经被测工厂。
        var frames = new (SyntheticFrameDefinition Definition, VideoFrameDescriptor Expected, string Note)[]
        {
            (new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, MediaHdrMetadata.None, 1, 1, 0x11),
                new VideoFrameDescriptor(64, 48, PixelFormat.Yuv420P, ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited),
                "SDR 8-bit"),
            (new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P10Le, MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited, new MediaHdrMetadata(1000f, 0.1f, 1000f, 400f), 1, 1, 0x22),
                new VideoFrameDescriptor(64, 48, PixelFormat.Yuv420P10Le, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited, new HdrMetadata(1000f, 0.1f, 1000f, 400f)),
                "HDR 10-bit 带静态元数据"),
            (new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P10Le, MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Hlg, MediaColorValue.Limited, new MediaHdrMetadata(540f, 0.01f, 500f, 300f), 16, 15, 0x33),
                new VideoFrameDescriptor(64, 48, PixelFormat.Yuv420P10Le, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Hlg, ColorRange.Limited, new HdrMetadata(540f, 0.01f, 500f, 300f)),
                "HLG 10-bit，静态元数据与 SAR 都变了"),
            (new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P10Le, MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Hlg, MediaColorValue.Limited, MediaHdrMetadata.None, 4, 3, 0x44),
                new VideoFrameDescriptor(64, 48, PixelFormat.Yuv420P10Le, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Hlg, ColorRange.Limited),
                "HLG 10-bit，没有静态元数据"),
            (new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P, MediaColorValue.Bt709, MediaColorValue.Bt709, MediaColorValue.Srgb, MediaColorValue.Full, MediaHdrMetadata.None, 1, 1, 0x55),
                new VideoFrameDescriptor(64, 48, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Full),
                "切回 SDR 8-bit")
        };
        var source = new SyntheticFrameSource(frames.Select(frame => frame.Definition).ToArray());
        var clock = new ManualPlaybackClock();
        var engine = new RecordingEngine(frames.Length);
        var recorder = new SubmitRecorder(engine, frames.Length);
        var core = new PlaybackCore<DecodedVideoFrame>(source, new DecodedFrameSubmitter(engine, recorder.Record), clock, new PlaybackCoreOptions());
        try
        {
            long sessionId = core.SessionId;
            for (int index = 0; index < frames.Length; index++)
            {
                // 容量为 4，第 5 帧要等前面的帧被取走才能入队：逐帧等待，而不是等生产端完成。
                WaitEnqueued(core, index, "I07");
                TickAt(core, clock, index * 40L, PlaybackTickKind.FrameSubmitted, index);
                Assert.That(core.NotifyPresented(sessionId, index), Is.True, $"帧 {index} 的呈现确认");
            }
        }
        finally
        {
            Dispose(core, "I07 收尾");
        }

        Assert.Multiple(() =>
        {
            Assert.That(engine.Calls, Is.EqualTo(frames.Length));
            Assert.That(recorder.Calls, Is.EqualTo(frames.Length));
            Assert.That(source.Created, Has.Count.EqualTo(frames.Length));
            Assert.That(source.Created.All(frame => frame.IsDisposed), Is.True, "每一帧都恰好释放一次。");
            Assert.That(core.Statistics.TerminalNotifications, Is.EqualTo(1));
            Assert.That(core.Statistics.OutstandingReferences, Is.Zero);
        });

        for (int index = 0; index < frames.Length; index++)
        {
            (SyntheticFrameDefinition definition, VideoFrameDescriptor expected, string note) = frames[index];
            VideoFrameDescriptor actual = engine.Descriptor(index);
            TestContext.Out.WriteLine($"I07 frame {index} ({note}): {actual.Width}x{actual.Height} {actual.PixelFormat} matrix={actual.ColorMatrix} primaries={actual.ColorPrimaries} transfer={actual.TransferFunction} range={actual.ColorRange} hdr={actual.HdrMetadata} sar={recorder.SarNumerators[index]}/{recorder.SarDenominators[index]}");
            Assert.That(actual, Is.EqualTo(expected), $"帧 {index}（{note}）的描述符随帧更新。");
            Assert.That(actual.HdrMetadata, Is.EqualTo(expected.HdrMetadata), $"帧 {index}（{note}）的 HDR 静态元数据逐帧取自当前帧。");
            if (definition.Hdr == MediaHdrMetadata.None)
                Assert.That(actual.HdrMetadata, Is.EqualTo(HdrMetadata.None), $"帧 {index}（{note}）没有静态元数据：不继承上一帧的峰值。");

            for (int plane = 0; plane < expected.PlaneCount; plane++)
            {
                Assert.That(engine.Stride(index, plane), Is.EqualTo(expected.GetPlaneRowBytes(plane) + SyntheticFrames.RowPadding), $"帧 {index} 平面 {plane} 的步长。");
                Assert.That(engine.Copy(index, plane), Is.All.EqualTo(definition.Fill), $"帧 {index} 平面 {plane} 的像素取自当前帧。");
            }

            Assert.That((recorder.SarNumerators[index], recorder.SarDenominators[index]), Is.EqualTo((definition.SarNumerator, definition.SarDenominator)), $"帧 {index}：回调看到当前帧的 SAR。");
            Assert.That(recorder.EngineCallsBefore[index], Is.EqualTo(index), $"帧 {index}：回调在该帧的 SubmitFrame 之前，且此前恰有 {index} 次提交。");
        }

        Assert.That(recorder.EngineCallsBefore, Is.EqualTo(Enumerable.Range(0, frames.Length).Select(index => (int)index)), "每帧恰好一次回调，且都发生在该帧的 SubmitFrame 之前。");
    }

    /// <summary>
    ///     <para>Busy 路径在提交端之外：外层对第 0 帧连续两次返回 Busy（不进入真实提交端），第三次才转交并被接受。整个会话里 <c>beforeSubmit</c> 与 <c>SubmitFrame</c> 的次数相等且一一对应，
    ///     Busy 后重试成功的那一次同样恰好调用一次回调；被迟到跳过的帧不经过回调。</para>
    ///     <para>The Busy path lies outside the submitter: the outer layer returns Busy twice for frame 0 (never reaching the real submitter) and forwards on the third call, which is accepted. Across the session <c>beforeSubmit</c> and <c>SubmitFrame</c> are called equally often and correspond one to one;
    ///     the call that succeeds after the Busy retries also invokes the hook exactly once, and the frame skipped as late never reaches the hook.</para>
    /// </summary>
    [Test]
    public void BeforeSubmit_IsCalledExactlyOncePerSubmitFrame_IncludingAfterBusyRetries()
    {
        var source = new SyntheticFrameSource(
            new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, MediaHdrMetadata.None, 1, 1, 0x11),
            new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, MediaHdrMetadata.None, 1, 1, 0x22),
            new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, MediaHdrMetadata.None, 1, 1, 0x33),
            new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, MediaHdrMetadata.None, 1, 1, 0x44));
        var clock = new ManualPlaybackClock();
        var engine = new RecordingEngine(4);
        var recorder = new SubmitRecorder(engine, 4);
        // 外层脚本：前两次调用（都是第 0 帧的重试）返回 Busy，之后一律转交给真实提交端。
        var outer = new DelegatingSubmitter(new DecodedFrameSubmitter(engine, recorder.Record), 16, FrameSubmitStatus.Busy, FrameSubmitStatus.Busy);
        var core = new PlaybackCore<DecodedVideoFrame>(source, outer, clock, new PlaybackCoreOptions());
        try
        {
            WaitForProducer(core, 4, "Busy 重试");
            long sessionId = core.SessionId;

            // 期望值来源：与调度核心的 T07② 相同的序列。0 毫秒与 110 毫秒的前两次提交返回 Busy，第 0 帧原样保留；第三次被接受，同一帧只计一次提交。
            TickAt(core, clock, 0, PlaybackTickKind.Busy, 0);
            TickAt(core, clock, 110, PlaybackTickKind.Busy, 0);
            Assert.That((engine.Calls, recorder.Calls), Is.EqualTo((0, 0)), "Busy 期间既没有 SubmitFrame 也没有 beforeSubmit。");
            Assert.That(core.Statistics.ConsumerHeldReferences, Is.EqualTo(1), "待提交帧仍由消费者持有。");

            TickAt(core, clock, 110, PlaybackTickKind.FrameSubmitted, 0);
            Assert.That((engine.Calls, recorder.Calls), Is.EqualTo((1, 1)), "重试成功的那一次：SubmitFrame 一次，beforeSubmit 恰好一次。");
            Assert.That(recorder.RawPts.AsSpan(0, 1).ToArray(), Is.EqualTo(new long[] { 0 }), "回调看到的是重试的第 0 帧。");
            Assert.That(recorder.EngineCallsBefore[0], Is.Zero, "回调发生在该帧的 SubmitFrame 之前。");

            // 第 0 帧被接受后恢复取帧：帧 1、2 在 110 毫秒都已到期，只提交最新的帧 2，帧 1 计入迟到跳过；帧 3 在 120 毫秒到期。
            TickAt(core, clock, 110, PlaybackTickKind.FrameSubmitted, 2);
            Assert.That(core.NotifyPresented(sessionId, 0), Is.True);
            Assert.That(core.NotifyPresented(sessionId, 2), Is.True);
            TickAt(core, clock, 120, PlaybackTickKind.FrameSubmitted, 3);
            Assert.That(core.NotifyPresented(sessionId, 3), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(core.Statistics.LateSkippedFrames, Is.EqualTo(1), "帧 1 被迟到跳过。");
                Assert.That(core.Statistics.SubmittedFrames, Is.EqualTo(3));
                Assert.That(outer.Indexes, Is.EqualTo(new long[] { 0, 0, 0, 2, 3 }), "提交端收到的帧序号。");
            });
        }
        finally
        {
            Dispose(core, "Busy 重试收尾");
        }

        Assert.That(engine.Calls, Is.EqualTo(3), "第 0、2、3 帧各一次 SubmitFrame。");
        Assert.That(recorder.Calls, Is.EqualTo(3), "每次 SubmitFrame 恰好对应一次 beforeSubmit。");
        Assert.That(recorder.RawPts.AsSpan(0, 3).ToArray(), Is.EqualTo(new long[] { 0, 80, 120 }), "回调逐帧看到第 0、2、3 帧；被跳过的帧 1 没有回调。");
        Assert.That(recorder.EngineCallsBefore.AsSpan(0, 3).ToArray(), Is.EqualTo(new[] { 0, 1, 2 }), "每次回调都发生在对应帧的 SubmitFrame 之前。");
        Assert.That(source.Created.All(frame => frame.IsDisposed), Is.True);
        Assert.That(core.Statistics.OutstandingReferences, Is.Zero);
    }

    /// <summary>
    ///     <para>测量完整样本读取，计时区间外核对帧数与正常结束。</para>
    ///     <para>Measures the full sample and checks frame count and normal EOF outside the measurement.</para>
    /// </summary>
    private static long Measure(Func<(DecodedVideoFrame? Frame, bool End)> read)
    {
        int count = 0;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var result = read();
        while (result.Frame is { } frame)
        {
            frame.Dispose();
            count++;
            result = read();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Assert.That(result.End, Is.True, "必须正常读到 EOF。");
        Assert.That(count, Is.EqualTo(M8MediaSamples.S02Frames));
        return allocated;
    }
}
