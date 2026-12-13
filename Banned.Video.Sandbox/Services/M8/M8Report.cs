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
///     <para>逐帧记录：时间戳、有效像素哈希与帧参数。</para>
///     <para>Per-frame record: timestamps, effective pixel hash and frame parameters.</para>
/// </summary>
/// <param name="Index">
///     <para>帧序号，从零开始。</para>
    ///     <para>Frame index starting at zero.</para>
/// </param>
/// <param name="RawPts">
///     <para>流时间基单位的原始呈现时间戳，未知为 null。</para>
    ///     <para>Raw presentation timestamp in stream time base units, or null when unknown.</para>
/// </param>
/// <param name="TimeBase">
///     <para>流时间基。</para>
    ///     <para>Stream time base.</para>
    /// </param>
/// <param name="PtsTicks">
///     <para>以首帧归零后的 100 ns 滴答数（整数换算），无法换算为 null。</para>
    ///     <para>Ticks of 100 ns since the first frame (integer conversion), or null when it cannot be converted.</para>
/// </param>
/// <param name="PtsMs">
///     <para>归零后 PTS 的十进制毫秒文本。</para>
    ///     <para>Decimal millisecond text of the zero-based PTS.</para>
/// </param>
/// <param name="DurationInTimeBase">
///     <para>流时间基单位的帧时长，未知为 null。</para>
    ///     <para>Frame duration in stream time base units, or null when unknown.</para>
/// </param>
/// <param name="DurationTicks">
///     <para>换算为 100 ns 滴答的帧时长，未知为 null。</para>
    ///     <para>Frame duration converted to 100 ns ticks, or null when unknown.</para>
/// </param>
/// <param name="Hash">
///     <para>有效像素哈希。</para>
    ///     <para>Effective pixel hash.</para>
/// </param>
/// <param name="LengthBytes">
///     <para>有效像素字节总数。</para>
    ///     <para>Total active pixel bytes.</para>
/// </param>
/// <param name="Width">
///     <para>帧宽度。</para>
    ///     <para>Frame width.</para>
/// </param>
/// <param name="Height">
///     <para>帧高度。</para>
    ///     <para>Frame height.</para>
/// </param>
/// <param name="PixelFormat">
///     <para>像素布局的枚举名。</para>
    ///     <para>Enum name of the pixel layout.</para>
/// </param>
/// <param name="Color">
///     <para>仅当相对上一帧发生变化时携带，否则为 null。</para>
    ///     <para>Carried only when it changed relative to the previous frame, otherwise null.</para>
/// </param>
/// <param name="Hdr">
///     <para>仅当相对上一帧发生变化时携带，否则为 null。</para>
    ///     <para>Carried only when it changed relative to the previous frame, otherwise null.</para>
/// </param>
/// <param name="Diagnostic">
///     <para>解码帧的诊断文本，没有则为 null。</para>
///     <para>Diagnostic text of the decoded frame, or null when there is none.</para>
/// </param>
/// <param name="Readback">
///     <para>仅 readback 模式的报告携带：该帧的回读结果；decode 模式为 null。</para>
///     <para>Carried by readback-mode reports only: the read-back result of this frame; null in the decode mode.</para>
/// </param>
/// <param name="RendererPeakBasis">
///     <para>离屏渲染内容峰值所使用的输入字段及其来源。</para>
///     <para>Input field and provenance used for the offscreen renderer's content peak.</para>
/// </param>
internal sealed record M8FrameRecord(long Index, long? RawPts, M8Ratio TimeBase, long? PtsTicks, string? PtsMs, long? DurationInTimeBase, long? DurationTicks,
                                     string Hash, long LengthBytes, int Width, int Height, string PixelFormat, MediaColorInfo? Color, MediaHdrMetadata? Hdr, string? Diagnostic,
                                     M8ReadbackInfo? Readback = null, string? RendererPeakBasis = null);

/// <summary>
///     <para>首帧或末帧的定位信息。</para>
///     <para>Locator of the first or the last frame.</para>
/// </summary>
/// <param name="Index">
///     <para>帧序号。</para>
///     <para>Frame index.</para>
/// </param>
/// <param name="RawPts">
///     <para>原始呈现时间戳，未知为 null。</para>
///     <para>Raw presentation timestamp, or null when unknown.</para>
/// </param>
/// <param name="PtsTicks">
///     <para>归零后的 100 ns 滴答数，无法换算为 null。</para>
///     <para>Zero-based 100 ns ticks, or null when it cannot be converted.</para>
/// </param>
/// <param name="PtsMs">
///     <para>归零后 PTS 的十进制毫秒文本。</para>
///     <para>Decimal millisecond text of the zero-based PTS.</para>
/// </param>
/// <param name="Hash">
///     <para>有效像素哈希。</para>
///     <para>Effective pixel hash.</para>
/// </param>
internal sealed record M8FramePoint(long Index, long? RawPts, long? PtsTicks, string? PtsMs, string Hash);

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

/// <summary>
///     <para>解码运行的汇总。</para>
///     <para>Summary of a decode run.</para>
/// </summary>
internal sealed class M8DecodeSummary
{
    /// <summary>
    ///     <para>解出并交付的帧数。</para>
    ///     <para>Number of decoded and delivered frames.</para>
    /// </summary>
    public long FramesDecoded { get; init; }

    /// <summary>
    ///     <para>最后一次读取的状态枚举名（Frame、EndOfStream、Failed、Canceled 或 NotRun）。</para>
    ///     <para>Enum name of the last read status (Frame, EndOfStream, Failed, Canceled or NotRun).</para>
    /// </summary>
    public string EndStatus { get; init; } = "NotRun";

    /// <summary>
    ///     <para>是否读到流结束。</para>
    ///     <para>Whether end of stream was reached.</para>
    /// </summary>
    public bool EndOfStreamReached { get; init; }

    /// <summary>
    ///     <para>失败或取消的原因，没有则为 null。</para>
    ///     <para>Reason of the failure or cancellation, or null when there is none.</para>
    /// </summary>
    public MediaError? Error { get; init; }

    /// <summary>
    ///     <para>首帧定位，没有帧为 null。</para>
    ///     <para>First frame locator, or null when there is no frame.</para>
    /// </summary>
    public M8FramePoint? FirstFrame { get; init; }

    /// <summary>
    ///     <para>末帧定位，没有帧为 null。</para>
    ///     <para>Last frame locator, or null when there is no frame.</para>
    /// </summary>
    public M8FramePoint? LastFrame { get; init; }

    /// <summary>
    ///     <para>打开阶段的耗时（微秒）。</para>
    ///     <para>Elapsed time of the open stage in microseconds.</para>
    /// </summary>
    public long OpenElapsedMicroseconds { get; init; }

    /// <summary>
    ///     <para>Decode 阶段的耗时（微秒）：从开始打开到读取结束。</para>
    ///     <para>Elapsed time of the Decode stage in microseconds, from the start of the open until reading ends.</para>
    /// </summary>
    public long DecodeElapsedMicroseconds { get; init; }

    /// <summary>
    ///     <para>释放阶段的耗时（微秒）。</para>
    ///     <para>Elapsed time of the disposal stage in microseconds.</para>
    /// </summary>
    public long DisposeElapsedMicroseconds { get; init; }

    /// <summary>
    ///     <para>运行器全程的耗时（微秒），含文件标识的计算。</para>
    ///     <para>Elapsed time of the whole runner in microseconds, including the file identity computation.</para>
    /// </summary>
    public long TotalElapsedMicroseconds { get; init; }

    /// <summary>
    ///     <para>原生对象净存活数的三个采样点。</para>
    ///     <para>Three sampling points of the native object count.</para>
    /// </summary>
    public M8NativeObjectCounts NativeObjectsLive { get; init; }

    /// <summary>
    ///     <para>释放前仍未归还的帧引用数。</para>
    ///     <para>Frame references still not returned before disposal.</para>
    /// </summary>
    public int OutstandingFrames { get; init; }

    /// <summary>
    ///     <para>会话的释放调用次数。</para>
    ///     <para>How many times the session was disposed.</para>
    /// </summary>
    public int DisposeCount { get; init; }

    /// <summary>
    ///     <para>会话实际读数：成功打开的解码器总数，恒为 0 或 1；会话不可读时为 null。</para>
    ///     <para>Actual session reading: total decoders opened, always 0 or 1; null when the session cannot be read.</para>
    /// </summary>
    public int? OpenedDecoderCount { get; init; }

    /// <summary>
    ///     <para>应用会话打开的音频解码器数量；无法判定时为 null。</para>
    ///     <para>Number of audio decoders opened by the application session, or null when unavailable.</para>
    /// </summary>
    public int? AudioDecodersOpened { get; init; }

    /// <summary>
    ///     <para>计数范围为应用会话。FFmpeg 原生探测期间的临时解码器在范围外。</para>
    ///     <para>Scope is the application-owned session. Temporary decoders during native FFmpeg probing are outside this scope.</para>
    /// </summary>
    public string AudioDecodersOpenedScope => "applicationOwned";

    /// <summary>
    ///     <para><see cref="AudioDecodersOpened" /> 的来源：<c>derived</c> 表示由会话的实际读数与会话契约推得，<c>unavailable</c> 表示无法判定。</para>
    ///     <para>Origin of <see cref="AudioDecodersOpened" />: <c>derived</c> when derived from actual session readings and the session contract, <c>unavailable</c> when undecidable.</para>
    /// </summary>
    public string AudioDecodersOpenedBasis { get; init; } = "unavailable";

    /// <summary>
    ///     <para>音频解码器读数的依据说明。</para>
    ///     <para>Explanation of the audio decoder reading basis.</para>
    /// </summary>
    public string AudioDecodersOpenedDetail { get; init; } = string.Empty;

    /// <summary>
    ///     <para>本次运行是否因非超时取消而终止。</para>
    ///     <para>Whether this run ended by cancellation other than a timeout.</para>
    /// </summary>
    public bool Canceled { get; init; }

    /// <summary>
    ///     <para>本次运行是否触发看门狗超时。</para>
    ///     <para>Whether this run hit the watchdog timeout.</para>
    /// </summary>
    public bool TimedOut { get; init; }

    /// <summary>
    ///     <para>运行器自身的未预期异常文本，没有则为 null。</para>
    ///     <para>Text of an unexpected exception raised by the runner itself, or null when there is none.</para>
    /// </summary>
    public string? RunnerFault { get; init; }

    /// <summary>
    ///     <para>会话释放原生对象时记录的托管异常文本，没有则为 null。</para>
    ///     <para>Text of a managed exception the session recorded while releasing native objects, or null when there was none.</para>
    /// </summary>
    public string? CleanupFault { get; init; }

    /// <summary>
    ///     <para>运行器调用会话释放时捕获到的异常文本，没有则为 null。</para>
    ///     <para>Text of the exception caught by the runner while disposing the session, or null when there was none.</para>
    /// </summary>
    public string? DisposeFault { get; init; }
}

/// <summary>
///     <para>逐帧记录的有界日志：总帧数不超过 4096 时全部保留；超过时保留前 2048 帧与最近的 2048 帧，并记下省略数量，内存占用不随时长增长。</para>
///     <para>Bounded log of per-frame records: everything is kept while the frame count stays within 4096; beyond that the first 2048 frames and the most recent 2048 frames are kept and the omitted count is recorded, so memory does not grow with duration.</para>
/// </summary>
internal sealed class M8FrameLog
{
    /// <summary>
    ///     <para>最多保留的记录条数。</para>
    ///     <para>Maximum number of records kept.</para>
    /// </summary>
    internal const int MaxKeptRecords = 4096;

    private const int EdgeRecords = MaxKeptRecords / 2;

    private readonly List<M8FrameRecord> _head = new(EdgeRecords);
    private readonly M8FrameRecord?[] _tail = new M8FrameRecord?[EdgeRecords];
    private int _tailStart;
    private int _tailCount;
    private long _omitted;
    private MediaColorInfo? _colorBeforeTail;
    private MediaHdrMetadata? _hdrBeforeTail;

    /// <summary>
    ///     <para>加入的记录总数，含被省略的。</para>
    ///     <para>Total number of records added, including omitted ones.</para>
    /// </summary>
    internal long TotalCount { get; private set; }

    /// <summary>
    ///     <para>因超过上限而省略的记录数。</para>
    ///     <para>Number of records omitted for exceeding the limit.</para>
    /// </summary>
    internal long OmittedCount => _omitted;

    /// <summary>
    ///     <para>当前保留的记录数。</para>
    ///     <para>Number of records currently kept.</para>
    /// </summary>
    internal int KeptCount => _head.Count + _tailCount;

    /// <summary>
    ///     <para>按帧序号排列的保留记录。</para>
    ///     <para>Kept records in frame order.</para>
    /// </summary>
    internal IReadOnlyList<M8FrameRecord> Records
    {
        get
        {
            var records = new List<M8FrameRecord>(KeptCount);
            records.AddRange(_head);
            for (int offset = 0; offset < _tailCount; offset++) records.Add(_tail[(_tailStart + offset) % EdgeRecords]!);
            if (_omitted > 0)
            {
                // 跨过省略区间后，尾段首帧需独立给出色彩与 HDR，优先保留该帧自身的变化。
                var first = records[EdgeRecords];
                records[EdgeRecords] = first with { Color = first.Color ?? _colorBeforeTail, Hdr = first.Hdr ?? _hdrBeforeTail };
            }

            return records;
        }
    }

    /// <summary>
    ///     <para>加入一条记录；头部已满后进入环形尾部，尾部溢出时最旧的记录被省略并计数。</para>
    ///     <para>Adds a record; once the head is full it goes to the ring tail, and when the tail overflows the oldest record is omitted and counted.</para>
    /// </summary>
    /// <param name="record">
    ///     <para>逐帧记录。</para>
    ///     <para>Per-frame record.</para>
    /// </param>
    internal void Add(M8FrameRecord record)
    {
        if (_head.Count < EdgeRecords || _tailCount == EdgeRecords)
        {
            var beforeTail = _head.Count < EdgeRecords ? record : _tail[_tailStart]!;
            _colorBeforeTail = beforeTail.Color ?? _colorBeforeTail;
            _hdrBeforeTail = beforeTail.Hdr ?? _hdrBeforeTail;
        }

        if (_head.Count < EdgeRecords)
        {
            _head.Add(record);
        }
        else if (_tailCount < EdgeRecords)
        {
            _tail[(_tailStart + _tailCount) % EdgeRecords] = record;
            _tailCount++;
        }
        else
        {
            _tail[_tailStart] = record;
            _tailStart = (_tailStart + 1) % EdgeRecords;
            _omitted++;
        }

        TotalCount++;
    }
}

/// <summary>
///     <para>M8 验收报告的模型：按段组织的不可变快照加一张可追加的检查项表，由 <see cref="M8ReportWriter" /> 逐段写为 JSON。</para>
    ///     <para>Model of an M8 verification report: immutable per-section snapshots plus an appendable check table, written section by section to JSON by <see cref="M8ReportWriter" />.</para>
    /// </summary>
/// <remarks>
///     <para>
///         追加报告段时增加一个段属性并在写入器补一个按段写出的方法，已有段与检查项不受影响。
///         <see cref="Status" /> 与 <see cref="ExitCode" /> 由 <see cref="ApplyOutcome" /> 依据检查项表得出：全部为 Pass 才是通过；
///         结论为 <see cref="M8CheckStatus.NotRun" /> 的检查项默认同样判为失败，只有明确标为「未运行不算失败」的才被放过。
///     </para>
///     <para>
///         To add a section, add one section property and one section-writing method in the writer; existing sections and checks are
///         unaffected. <see cref="Status" /> and <see cref="ExitCode" /> are derived from the check table by <see cref="ApplyOutcome" />: pass only when every check is Pass;
///         a check concluded <see cref="M8CheckStatus.NotRun" /> also counts as failure unless it is explicitly marked as "not run is not a failure".
///     </para>
/// </remarks>
internal sealed class M8Report
{
    /// <summary>
    ///     <para>报告结构的标识。</para>
    ///     <para>Identifier of the report structure.</para>
    /// </summary>
    internal const string Schema = "banned-video.m8/2";

    /// <summary>
    ///     <para>全部检查通过时的状态文本。</para>
    ///     <para>Status text when every check passes.</para>
    /// </summary>
    internal const string PassStatus = "pass";

    /// <summary>
    ///     <para>存在失败或未运行检查项时的状态文本。</para>
    ///     <para>Status text when there is a failed or not-run check.</para>
    /// </summary>
    internal const string FailStatus = "fail";

    /// <summary>
    ///     <para>创建只带运行标识与时间的空报告。</para>
    ///     <para>Creates an empty report carrying only the run identity and time.</para>
    /// </summary>
    internal M8Report()
    {
        RunId = Guid.NewGuid().ToString("N");
        TimestampUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    ///     <para>本次运行的唯一标识。</para>
    ///     <para>Unique identity of this run.</para>
    /// </summary>
    internal string RunId { get; }

    /// <summary>
    ///     <para>运行开始时刻（UTC）。</para>
    ///     <para>Run start time in UTC.</para>
    /// </summary>
    internal DateTimeOffset TimestampUtc { get; }

    /// <summary>
    ///     <para>运行模式名称。</para>
    ///     <para>Run mode name.</para>
    /// </summary>
    internal string Mode { get; set; } = string.Empty;

    /// <summary>
    ///     <para>结论：<see cref="PassStatus" /> 或 <see cref="FailStatus" />。</para>
    ///     <para>Outcome: <see cref="PassStatus" /> or <see cref="FailStatus" />.</para>
    /// </summary>
    internal string Status { get; set; } = FailStatus;

    /// <summary>
    ///     <para>与结论对应的进程退出码；模式尚未实现等参数之外的原因可由入口改写。</para>
    ///     <para>Process exit code matching the outcome; causes beyond the checks, such as an unimplemented mode, may overwrite it in the entry.</para>
    /// </summary>
    internal int ExitCode { get; set; } = 1;

    /// <summary>
    ///     <para>构建信息段。</para>
    ///     <para>Build section.</para>
    /// </summary>
    internal M8BuildInfo Build { get; set; } = M8ReportEnvironment.DescribeBuild();

    /// <summary>
    ///     <para>实际生效的参数段。</para>
    ///     <para>Effective arguments section.</para>
    /// </summary>
    internal M8ArgumentsSection? Arguments { get; set; }

    /// <summary>
    ///     <para>实际加载的原生库段；加载失败为 null，原因见 <see cref="LibrariesError" />。</para>
    ///     <para>Loaded native libraries section; null when loading failed, see <see cref="LibrariesError" /> for the reason.</para>
    /// </summary>
    internal IReadOnlyList<M8LibraryInfo>? Libraries { get; set; }

    /// <summary>
    ///     <para>原生库加载失败的原因，没有则为 null。</para>
    ///     <para>Reason of the native library load failure, or null when there is none.</para>
    /// </summary>
    internal string? LibrariesError { get; set; }

    /// <summary>
    ///     <para>输入段；尚未读取输入为 null。</para>
    ///     <para>Input section; null when no input has been read.</para>
    /// </summary>
    internal M8InputSection? Input { get; set; }

    /// <summary>
    ///     <para>选中视频轨段；没有选中为 null。</para>
    ///     <para>Selected video track section; null when none is selected.</para>
    /// </summary>
    internal M8VideoTrackSection? VideoTrack { get; set; }

    /// <summary>
    ///     <para>逐帧记录段（有界）。</para>
    ///     <para>Per-frame record section (bounded).</para>
    /// </summary>
    internal M8FrameLog Frames { get; } = new();

    /// <summary>
    ///     <para>解码汇总段；未执行解码为 null。</para>
    ///     <para>Decode summary section; null when no decode ran.</para>
    /// </summary>
    internal M8DecodeSummary? Summary { get; set; }

    /// <summary>
    ///     <para>图形适配器、离屏目标与验证层状态段；readback 之外的模式为 null。</para>
    ///     <para>Graphics adapter, offscreen target and validation layer section; null outside the readback mode.</para>
    /// </summary>
    internal M8GpuSection? Gpu { get; set; }

    /// <summary>
    ///     <para>播放会话的统计快照段；readback 之外的模式为 null。</para>
    ///     <para>Playback session statistics snapshot section; null outside the readback mode.</para>
    /// </summary>
    internal M8PlaybackSection? Playback { get; set; }

    /// <summary>
    ///     <para>回读运行汇总段；readback 之外的模式为 null。</para>
    ///     <para>Read-back run summary section; null outside the readback mode.</para>
    /// </summary>
    internal M8ReadbackSummary? Readback { get; set; }

    /// <summary>
    ///     <para>画面布局实测段：非黑包围盒、留黑与不透明度；readback 之外的模式为 null。</para>
    ///     <para>Measured picture layout section: non-black bounding box, black bars and opacity; null outside the readback mode.</para>
    /// </summary>
    internal M8LayoutSection? Layout { get; set; }

    /// <summary>
    ///     <para>独立参考值段；readback 之外的模式为 null。</para>
    ///     <para>Independent reference value section; null outside the readback mode.</para>
    /// </summary>
    internal M8ReferenceSection? Reference { get; set; }

    /// <summary>
    ///     <para>带填充行距的一遍的比对结果段；只有 readback 模式且声明了受控样本时非空。</para>
    ///     <para>Comparison result of the padded-stride pass; non-null only in readback mode with a declared controlled sample.</para>
    /// </summary>
    internal M8PaddedStrideSection? PaddedStridePass { get; set; }

    /// <summary>
    ///     <para>检查项表，按加入顺序排列。</para>
    ///     <para>Check table in insertion order.</para>
    /// </summary>
    internal List<M8Check> Checks { get; } = [];

    /// <summary>
    ///     <para>设置检查项：同名则替换，否则追加。</para>
    ///     <para>Sets a check: an existing name is replaced, otherwise it is appended.</para>
    /// </summary>
    /// <param name="name">
    ///     <para>检查项名称。</para>
    ///     <para>Check name.</para>
    /// </param>
    /// <param name="status">
    ///     <para>结论。</para>
    ///     <para>Conclusion.</para>
    /// </param>
    /// <param name="detail">
    ///     <para>明细。</para>
    ///     <para>Detail.</para>
    /// </param>
    /// <param name="notRunIsFailure">
    ///     <para>结论为 <see cref="M8CheckStatus.NotRun" /> 时是否使整体结论失败，默认为 true。</para>
    ///     <para>Whether a <see cref="M8CheckStatus.NotRun" /> conclusion fails the overall outcome; true by default.</para>
    /// </param>
    internal void SetCheck(string name, M8CheckStatus status, string detail, bool notRunIsFailure = true)
    {
        for (int i = 0; i < Checks.Count; i++)
        {
            if (!Checks[i].Name.Equals(name, StringComparison.Ordinal)) continue;
            Checks[i] = new M8Check(name, status, detail, notRunIsFailure);
            return;
        }

        Checks.Add(new M8Check(name, status, detail, notRunIsFailure));
    }

    /// <summary>
    ///     <para>按检查项表得出结论：表非空且全部为 Pass 才是通过，退出码为 0；任何 Fail 都记为失败，NotRun 仅在未标为「不算失败」时记为失败，退出码为 1。</para>
    ///     <para>Derives the outcome from the check table: pass, with exit code 0, only when the table is non-empty and every check is Pass; any Fail counts as failure, and a NotRun counts as failure unless marked "not a failure"; the failing exit code is 1.</para>
    /// </summary>
    internal void ApplyOutcome()
    {
        bool passed = Checks.Count > 0;
        foreach (M8Check check in Checks)
        {
            passed &= check.Status == M8CheckStatus.Pass || (check.Status == M8CheckStatus.NotRun && !check.NotRunIsFailure);
        }

        Status = passed ? PassStatus : FailStatus;
        ExitCode = passed ? 0 : 1;
    }
}

/// <summary>
///     <para>为报告提供运行环境事实：构建信息。</para>
///     <para>Supplies runtime environment facts for reports: build information.</para>
/// </summary>
internal static class M8ReportEnvironment
{
    /// <summary>
    ///     <para>描述当前进程的构建：配置由编译符号得出，其余取自运行时信息。</para>
    ///     <para>Describes the build of the current process: the configuration comes from the compilation symbol and the rest from runtime information.</para>
    /// </summary>
    /// <returns>
    ///     <para>构建信息段。</para>
    ///     <para>Build section.</para>
    /// </returns>
    internal static M8BuildInfo DescribeBuild()
    {
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        return new M8BuildInfo(configuration, !RuntimeFeature.IsDynamicCodeSupported, RuntimeInformation.RuntimeIdentifier, RuntimeInformation.OSDescription,
                               RuntimeInformation.ProcessArchitecture.ToString(), RuntimeInformation.FrameworkDescription, Environment.ProcessPath);
    }
}
