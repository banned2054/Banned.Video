using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.Sandbox.Utils;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Banned.Video.Sandbox.Services.M8;

/// <summary>
///     <para>单个检查项的三态结论。</para>
///     <para>Three-valued conclusion of one check.</para>
/// </summary>
internal enum M8CheckStatus
{
    /// <summary>
    ///     <para>检查已执行且满足。</para>
    ///     <para>The check ran and its condition holds.</para>
    /// </summary>
    Pass,

    /// <summary>
    ///     <para>检查已执行且不满足。</para>
    ///     <para>The check ran and its condition does not hold.</para>
    /// </summary>
    Fail,

    /// <summary>
    ///     <para>检查没有执行：前提不成立或能力缺失，原因写在明细里。</para>
    ///     <para>The check did not run: its precondition was not met or the capability is missing, and the reason is in the detail.</para>
    /// </summary>
    NotRun
}

/// <summary>
///     <para>一个检查项：名称、结论与明细。</para>
///     <para>One check: name, conclusion and detail.</para>
/// </summary>
/// <param name="Name">
///     <para>稳定的检查项名称，报告之间按它比对。</para>
///     <para>Stable check name used to compare across reports.</para>
/// </param>
/// <param name="Status">
///     <para>结论。</para>
///     <para>Conclusion.</para>
/// </param>
/// <param name="Detail">
///     <para>可读明细，失败与未运行时写明原因。</para>
///     <para>Readable detail; states the reason on failure and when not run.</para>
/// </param>
/// <param name="NotRunIsFailure">
///     <para>结论为 <see cref="M8CheckStatus.NotRun" /> 时是否使整体结论失败：默认为 true（前提不成立即失败）；只有「按请求本就不适用」的检查才以 false 创建，例如验证层未启用、未声明受控样本。</para>
///     <para>Whether a <see cref="M8CheckStatus.NotRun" /> conclusion fails the overall outcome: true by default (an unmet precondition is a failure); only checks that are inapplicable by request are created with false, for example a disabled validation layer or no declared controlled sample.</para>
/// </param>
internal sealed record M8Check(string Name, M8CheckStatus Status, string Detail, bool NotRunIsFailure = true);

/// <summary>
///     <para>解码模式必须出现的检查项名称；后续模式在此基础上追加自己的检查项。</para>
///     <para>Names of the checks the decode mode must report; later modes add their own checks on top.</para>
/// </summary>
internal static class M8CheckNames
{
    /// <summary>
    ///     <para>参数解析与环境校验通过。</para>
    ///     <para>Argument parsing and environment validation passed.</para>
    /// </summary>
    internal const string ArgumentsValid = "ArgumentsValid";

    /// <summary>
    ///     <para>输入成功打开并建立了持续解码状态。</para>
    ///     <para>The input was opened and the continuous decode state was established.</para>
    /// </summary>
    internal const string InputOpened = "InputOpened";

    /// <summary>
    ///     <para>选中了一条可解码的视频轨。</para>
    ///     <para>A decodable video track was selected.</para>
    /// </summary>
    internal const string VideoTrackSelected = "VideoTrackSelected";

    /// <summary>
    ///     <para>解码出的帧数大于零。</para>
    ///     <para>More than zero frames were decoded.</para>
    /// </summary>
    internal const string FramesDecoded = "FramesDecoded";

    /// <summary>
    ///     <para>读到流结束。</para>
    ///     <para>End of stream was reached.</para>
    /// </summary>
    internal const string EndOfStreamReached = "EndOfStreamReached";

    /// <summary>
    ///     <para>交付的全部帧引用都已归还。</para>
    ///     <para>Every delivered frame reference was returned.</para>
    /// </summary>
    internal const string FramesAllReturned = "FramesAllReturned";

    /// <summary>
    ///     <para>原生对象净存活数在释放后回到打开前的值。</para>
    ///     <para>The native object count returned to its pre-open value after disposal.</para>
    /// </summary>
    internal const string NativeObjectsReleased = "NativeObjectsReleased";

    /// <summary>
    ///     <para>解码会话已释放。</para>
    ///     <para>The decode session was disposed.</para>
    /// </summary>
    internal const string ReaderDisposed = "ReaderDisposed";

    /// <summary>
    ///     <para>报告已写出。</para>
    ///     <para>The report was written.</para>
    /// </summary>
    internal const string ReportWritten = "ReportWritten";

    /// <summary>
    ///     <para>运行被取消（仅在取消时出现，结论为 Fail）。</para>
    ///     <para>The run was canceled (present only on cancellation, with conclusion Fail).</para>
    /// </summary>
    internal const string RunCanceled = "RunCanceled";

    /// <summary>
    ///     <para>运行超过看门狗时限（仅在超时时出现，结论为 Fail）。</para>
    ///     <para>The run exceeded the watchdog limit (present only on timeout, with conclusion Fail).</para>
    /// </summary>
    internal const string RunTimedOut = "RunTimedOut";

    /// <summary>
    ///     <para>运行器自身发生未预期异常（仅在发生时出现，结论为 Fail）。</para>
    ///     <para>The runner itself hit an unexpected exception (present only when it happens, with conclusion Fail).</para>
    /// </summary>
    internal const string RunnerFault = "RunnerFault";

    /// <summary>
    ///     <para>图形适配器与逻辑设备就绪，可以建立离屏呈现目标（readback）。</para>
    ///     <para>The graphics adapter and logical device are ready for an offscreen presentation target (readback).</para>
    /// </summary>
    internal const string GpuAdapterReady = "GpuAdapterReady";

    /// <summary>
    ///     <para>离屏回读目标按请求的尺寸附着成功（readback）。</para>
    ///     <para>The offscreen readback target was attached at the requested size (readback).</para>
    /// </summary>
    internal const string ReadbackTargetAttached = "ReadbackTargetAttached";

    /// <summary>
    ///     <para>首帧提交后复制到宿主缓冲成功（readback）。</para>
    ///     <para>The first submitted frame was copied to the host buffer (readback).</para>
    /// </summary>
    internal const string FirstCopySucceeded = "FirstCopySucceeded";

    /// <summary>
    ///     <para>回读帧的帧号从 0 起连续且按序出现，没有缺号（readback）。</para>
    ///     <para>The indexes of the read-back frames run from 0 without gaps and in order (readback).</para>
    /// </summary>
    internal const string FrameIndexesContinuous = "FrameIndexesContinuous";

    /// <summary>
    ///     <para>单步模式没有帧因多帧同时到期而被跳过（readback）。</para>
    ///     <para>No frame was skipped as late in the single-step mode (readback).</para>
    /// </summary>
    internal const string NoLateSkips = "NoLateSkips";

    /// <summary>
    ///     <para>没有帧被提交端或离屏渲染路径拒绝（readback）。</para>
    ///     <para>No frame was refused by the submitter or by the offscreen render path (readback).</para>
    /// </summary>
    internal const string NoRejectedFrames = "NoRejectedFrames";

    /// <summary>
    ///     <para>每一个被接受的提交都恰好对应一次回读，引擎交给宿主的帧数与运行器消费的帧数一致（readback）。</para>
    ///     <para>Every accepted submission matches exactly one read-back, and the frames the engine delivered equal the frames the runner consumed (readback).</para>
    /// </summary>
    internal const string EverySubmittedFrameReadBack = "EverySubmittedFrameReadBack";

    /// <summary>
    ///     <para>末帧已提交、已回读并经 <c>NotifyReadback</c> 确认（readback）。</para>
    ///     <para>The last frame was submitted, read back and confirmed through <c>NotifyReadback</c> (readback).</para>
    /// </summary>
    internal const string LastFrameMatched = "LastFrameMatched";

    /// <summary>
    ///     <para>会话以自然结束为终态，且终态通知恰好发出一次（readback）。</para>
    ///     <para>The session reached its natural end and the terminal notification was issued exactly once (readback).</para>
    /// </summary>
    internal const string EndedExactlyOnce = "EndedExactlyOnce";

    /// <summary>
    ///     <para>声明受控样本时，每个采样块的三通道实测值与独立参考的差值都在容差内（readback）。</para>
    ///     <para>With a declared controlled sample, every sampled block stays within tolerance against the independent reference on all three channels (readback).</para>
    /// </summary>
    internal const string AllFramesWithinTolerance = "AllFramesWithinTolerance";

    /// <summary>
    ///     <para>通道排序正确：左右色块的红蓝主导关系与样本定义一致（readback，s03a）。</para>
    ///     <para>The channel order is correct: the red / blue dominance of the left and right patches matches the sample definition (readback, s03a).</para>
    /// </summary>
    internal const string ChannelOrderCorrect = "ChannelOrderCorrect";

    /// <summary>
    ///     <para>实测非黑包围盒与期望内容矩形的每条边偏差不超过 1 像素（readback）。</para>
    ///     <para>Every edge of the measured non-black bounding box deviates from the expected content rectangle by at most one pixel (readback).</para>
    /// </summary>
    internal const string LayoutWithinOnePixel = "LayoutWithinOnePixel";

    /// <summary>
    ///     <para>期望内容矩形之外的像素全部为纯黑不透明（readback）。</para>
    ///     <para>Every pixel outside the expected content rectangle is pure black and opaque (readback).</para>
    /// </summary>
    internal const string BarsPureBlack = "BarsPureBlack";

    /// <summary>
    ///     <para>回读缓冲全部像素的 alpha 均为 255（readback）。</para>
    ///     <para>Every pixel of the read-back buffer has an alpha of 255 (readback).</para>
    /// </summary>
    internal const string AlphaOpaque = "AlphaOpaque";

    /// <summary>
    ///     <para>带填充行距的一遍里填充字节保持哨兵值、像素区与紧凑行距的一遍逐字节相同（readback，声明样本时）。</para>
    ///     <para>In the padded-stride pass the padding bytes keep their sentinel and the pixel region is byte-identical to the compact-stride pass (readback, with a declared sample).</para>
    /// </summary>
    internal const string PaddedStridePreserved = "PaddedStridePreserved";

    /// <summary>
    ///     <para>Vulkan 验证层累计 Error 为零；验证层未启用的构建下不参与判定。</para>
    ///     <para>The Vulkan validation layer reported zero Errors; it does not take part in builds where the layer is not enabled.</para>
    /// </summary>
    internal const string ValidationLayerZeroErrors = "ValidationLayerZeroErrors";

    /// <summary>
    ///     <para>Vulkan 验证层累计 Warning 为零；验证层未启用的构建下不参与判定。</para>
    ///     <para>The Vulkan validation layer reported zero Warnings; it does not take part in builds where the layer is not enabled.</para>
    /// </summary>
    internal const string ValidationLayerZeroWarnings = "ValidationLayerZeroWarnings";

    /// <summary>
    ///     <para>停止提交后 <c>DetachReadbackTargetAsync</c> 成功完成，在途帧已排空（readback）。</para>
    ///     <para><c>DetachReadbackTargetAsync</c> completed successfully after submissions stopped, with in-flight work drained (readback).</para>
    /// </summary>
    internal const string DetachReadbackCompleted = "DetachReadbackCompleted";

    /// <summary>
    ///     <para>会话结束后未归还的帧引用数为零（readback）。</para>
    ///     <para>Zero frame references were outstanding after the session ended (readback).</para>
    /// </summary>
    internal const string NoOutstandingReferences = "NoOutstandingReferences";

    /// <summary>
    ///     <para>预热之后每一帧的「提交 + 离屏渲染调用」在渲染线程上零堆分配（readback）。</para>
    ///     <para>After warm-up, every frame's "submit + offscreen render call" allocates nothing on the heap on the render thread (readback).</para>
    /// </summary>
    internal const string RenderHotPathZeroAllocSteady = "RenderHotPathZeroAllocSteady";
}

/// <summary>
///     <para>报告头中的构建信息。</para>
///     <para>Build information of the report header.</para>
/// </summary>
/// <param name="Configuration">
///     <para>构建配置，Debug 或 Release，由编译符号得出。</para>
///     <para>Build configuration, Debug or Release, derived from the compilation symbol.</para>
/// </param>
/// <param name="NativeAot">
///     <para>是否以 NativeAOT 运行（运行时不支持动态代码）。</para>
    ///     <para>Whether the process runs as NativeAOT (the runtime does not support dynamic code).</para>
/// </param>
/// <param name="Rid">
///     <para>运行时标识。</para>
    ///     <para>Runtime identifier.</para>
/// </param>
/// <param name="Os">
///     <para>操作系统描述。</para>
    ///     <para>Operating system description.</para>
/// </param>
/// <param name="Architecture">
///     <para>进程架构。</para>
    ///     <para>Process architecture.</para>
/// </param>
/// <param name="Framework">
///     <para>框架描述。</para>
    ///     <para>Framework description.</para>
/// </param>
/// <param name="ProcessPath">
///     <para>可执行文件路径，不可得时为 null。</para>
    ///     <para>Executable path, or null when unavailable.</para>
/// </param>
internal sealed record M8BuildInfo(string Configuration, bool NativeAot, string Rid, string Os, string Architecture, string Framework, string? ProcessPath);

/// <summary>
///     <para>实际生效的参数。</para>
///     <para>The arguments actually in effect.</para>
/// </summary>
/// <param name="Mode">
///     <para>运行模式名称。</para>
    ///     <para>Run mode name.</para>
/// </param>
/// <param name="InputPath">
///     <para>规范化后的输入路径。</para>
///     <para>Normalized input path.</para>
/// </param>
/// <param name="ReportPath">
///     <para>规范化后的报告路径。</para>
///     <para>Normalized report path.</para>
/// </param>
/// <param name="TargetWidth">
///     <para>回读目标宽度；readback 模式下是实际生效的取值（未给出时为默认值），其他模式为 null。</para>
///     <para>Readback target width; in readback mode it is the value actually in effect (the default when absent), null in other modes.</para>
/// </param>
/// <param name="TargetHeight">
///     <para>回读目标高度；readback 模式下是实际生效的取值（未给出时为默认值），其他模式为 null。</para>
///     <para>Readback target height; in readback mode it is the value actually in effect (the default when absent), null in other modes.</para>
/// </param>
/// <param name="Expect">
///     <para>受控样本标识，readback 模式下为实际生效的小写标识（未给出时为 <c>none</c>），其他模式为 <c>none</c>。</para>
///     <para>Controlled sample id; the lowercase id actually in effect for readback (<c>none</c> when absent), <c>none</c> in other modes.</para>
/// </param>
/// <param name="Dither">
///     <para>抖动是否开启，readback 模式下为实际生效的取值（未给出时关闭），其他模式为 null。</para>
///     <para>Whether dithering is on; the value actually in effect for readback (off when absent), null in other modes.</para>
/// </param>
/// <param name="Deband">
///     <para>去色带是否开启，readback 模式下为实际生效的取值（未给出时关闭），其他模式为 null。</para>
///     <para>Whether debanding is on; the value actually in effect for readback (off when absent), null in other modes.</para>
/// </param>
/// <param name="TimeoutMilliseconds">
///     <para>整体看门狗时限（毫秒），为实际生效的取值。</para>
///     <para>Whole-run watchdog limit in milliseconds, as actually in effect.</para>
/// </param>
internal sealed record M8ArgumentsSection(string Mode, string InputPath, string ReportPath, int? TargetWidth, int? TargetHeight,
                                          string Expect, bool? Dither, bool? Deband, int TimeoutMilliseconds);

/// <summary>
///     <para>一个实际加载的原生库。</para>
///     <para>One loaded native library.</para>
/// </summary>
/// <param name="Name">
///     <para>库名。</para>
    ///     <para>Library name.</para>
    /// </param>
/// <param name="Path">
///     <para>实际加载路径。</para>
    ///     <para>Path actually loaded.</para>
    /// </param>
/// <param name="Version">
    ///     <para>运行时版本。</para>
    ///     <para>Runtime version.</para>
    /// </param>
/// <param name="VersionMajor">
///     <para>ABI 主版本。</para>
    ///     <para>ABI major version.</para>
    /// </param>
/// <param name="License">
///     <para>许可声明字符串。</para>
    ///     <para>License string.</para>
    /// </param>
/// <param name="Configuration">
///     <para>构建配置字符串。</para>
    ///     <para>Build configuration string.</para>
/// </param>
internal sealed record M8LibraryInfo(string Name, string Path, string Version, int VersionMajor, string License, string Configuration);

/// <summary>
///     <para>有理数，例如时间基或帧率。</para>
///     <para>A rational number such as a time base or a frame rate.</para>
/// </summary>
/// <param name="Numerator">
///     <para>分子。</para>
    ///     <para>Numerator.</para>
    /// </param>
/// <param name="Denominator">
///     <para>分母。</para>
    ///     <para>Denominator.</para>
    /// </param>
internal readonly record struct M8Ratio(int Numerator, int Denominator);

/// <summary>
///     <para>轨道原始信息和按其时间基换算的时长。</para>
///     <para>Original track metadata and duration rescaled from its time base.</para>
/// </summary>
internal record M8TrackInfo(MediaTrackInfo Track)
{
    /// <summary>
    ///     <para>轨道时长（微秒），未知时为 null。</para>
    ///     <para>Track duration in microseconds, or null when unknown.</para>
    /// </summary>
    public long? DurationMicroseconds => Track.DurationInTimeBase is { } duration
        ? M8TimeMath.ToMicroseconds(duration, Track.TimeBaseNumerator, Track.TimeBaseDenominator)
        : null;
}

/// <summary>
///     <para>选中视频轨的有效比例，未指定的 0/0 写为 null。</para>
///     <para>Ratios of the selected video track, with unspecified 0/0 written as null.</para>
/// </summary>
internal sealed record M8VideoTrackSection(MediaTrackInfo Track, M8Ratio? NominalRate, M8Ratio? SampleAspectRatio) : M8TrackInfo(Track);

/// <summary>
///     <para>报告的输入段：文件标识与打开结果。</para>
///     <para>Input section of the report: file identity and open result.</para>
/// </summary>
/// <param name="Path">
///     <para>规范化后的输入路径。</para>
    ///     <para>Normalized input path.</para>
    /// </param>
/// <param name="LengthBytes">
///     <para>文件字节数，读取失败为 null。</para>
    ///     <para>File length in bytes, or null when it cannot be read.</para>
    /// </param>
/// <param name="Sha256">
///     <para>文件内容的 SHA-256 小写十六进制（流式计算），读取失败为 null。</para>
    ///     <para>Lowercase hex SHA-256 of the file content (streamed), or null when it cannot be read.</para>
    /// </param>
/// <param name="FileError">
///     <para>读取文件标识时的错误，没有则为 null。</para>
    ///     <para>Error while reading the file identity, or null when there is none.</para>
    /// </param>
/// <param name="FormatName">
///     <para>解复用器的 FFmpeg 公开名称，未打开为 null。</para>
    ///     <para>FFmpeg public name of the demuxer, or null when not opened.</para>
    /// </param>
/// <param name="FormatLongName">
///     <para>解复用器的完整名称，缺失为 null。</para>
    ///     <para>Full name of the demuxer, or null when absent.</para>
    /// </param>
/// <param name="ContainerDurationMicroseconds">
///     <para>容器时长（微秒），未知为 null。</para>
    ///     <para>Container duration in microseconds, or null when unknown.</para>
    /// </param>
/// <param name="Tracks">
///     <para>轨道清单，未打开为 null。</para>
    ///     <para>Track list, or null when not opened.</para>
    /// </param>
/// <param name="SelectedVideoIndex">
///     <para>选中的视频轨流索引，未选中为 null。</para>
    ///     <para>Stream index of the selected video track, or null when none is selected.</para>
    /// </param>
/// <param name="RejectedVideoCandidates">
///     <para>被排除的视频轨候选及原因。</para>
    ///     <para>Rejected video track candidates with their reasons.</para>
    /// </param>
/// <param name="OpenError">
///     <para>打开失败的原因，成功为 null。</para>
    ///     <para>Reason of the failed open, or null on success.</para>
    /// </param>
internal sealed record M8InputSection(string Path, long? LengthBytes, string? Sha256, string? FileError, string? FormatName, string? FormatLongName,
                                      long? ContainerDurationMicroseconds, IReadOnlyList<M8TrackInfo>? Tracks, int? SelectedVideoIndex,
                                      IReadOnlyList<MediaTrackRejection>? RejectedVideoCandidates, MediaError? OpenError);

/// <summary>
///     <para>原生对象净存活数的三个采样点。</para>
///     <para>Three sampling points of the native object count.</para>
/// </summary>
/// <param name="BeforeOpen">
///     <para>打开前。</para>
///     <para>Before the open.</para>
/// </param>
/// <param name="AfterRun">
///     <para>读取结束之后、释放之前。</para>
///     <para>After reading ended and before disposal.</para>
/// </param>
/// <param name="AfterDispose">
///     <para>释放之后。</para>
///     <para>After disposal.</para>
/// </param>
internal readonly record struct M8NativeObjectCounts(int BeforeOpen, int AfterRun, int AfterDispose);
