using Banned.Video.Playback.Models;
using System.Text.Json.Serialization;

namespace Banned.Video.Sandbox.Services.M8;

/// <summary>
///     <para>独立样本定义中的颜色字段。</para>
///     <para>A color field from the independent sample definition.</para>
/// </summary>
internal sealed record M8ColorFieldInfo(string? Value, string? RawName, string Source, string? Diagnostic);

/// <summary>
///     <para>参考计算使用的样本颜色，来源可为解码器枚举以外的 SampleDefinition。</para>
///     <para>Sample colors for the reference calculation, allowing SampleDefinition outside the decoder's source enum.</para>
/// </summary>
internal sealed record M8SampleColor(M8ColorFieldInfo Matrix, M8ColorFieldInfo Primaries, M8ColorFieldInfo Transfer, M8ColorFieldInfo Range, string? ChromaLocation);

/// <summary>
///     <para>验证层计数的一次快照。</para>
///     <para>One snapshot of the validation layer counters.</para>
/// </summary>
/// <param name="ValidationEnabled">
///     <para>验证层是否启用。</para>
///     <para>Whether the validation layer is enabled.</para>
/// </param>
/// <param name="Errors">
///     <para>累计 Error 级消息数。</para>
///     <para>Cumulative number of Error-severity messages.</para>
/// </param>
/// <param name="Warnings">
///     <para>累计 Warning 级消息数。</para>
///     <para>Cumulative number of Warning-severity messages.</para>
/// </param>
/// <param name="LastError">
///     <para>引擎记录的最近一次错误，没有则为 null。</para>
///     <para>Most recent error recorded by the engine, or null.</para>
/// </param>
internal readonly record struct M8ValidationCounts(bool ValidationEnabled, uint Errors, uint Warnings, string? LastError);

/// <summary>
///     <para>实际生效的渲染管线选项。</para>
///     <para>Render pipeline options actually in effect.</para>
/// </summary>
/// <param name="ScalingFilter">
///     <para>缩放滤波的枚举名。</para>
///     <para>Enum name of the scaling filter.</para>
/// </param>
/// <param name="PeakNits">
///     <para>源峰值亮度（nit）。</para>
///     <para>Source peak luminance in nits.</para>
/// </param>
/// <param name="TargetNits">
///     <para>目标峰值亮度（nit）。</para>
///     <para>Target peak luminance in nits.</para>
/// </param>
/// <param name="TargetTransfer">
///     <para>目标传输函数的枚举名。</para>
///     <para>Enum name of the target transfer function.</para>
/// </param>
/// <param name="ToneMappingEnabled">
///     <para>色调映射是否开启。</para>
///     <para>Whether tone mapping is enabled.</para>
/// </param>
/// <param name="DebandEnabled">
///     <para>去色带是否开启。</para>
///     <para>Whether debanding is enabled.</para>
/// </param>
/// <param name="DitherEnabled">
///     <para>抖动是否开启。</para>
///     <para>Whether dithering is enabled.</para>
/// </param>
internal sealed record M8RenderOptionsInfo(string ScalingFilter, float PeakNits, float TargetNits, string TargetTransfer,
                                           bool ToneMappingEnabled, bool DebandEnabled, bool DitherEnabled);

/// <summary>
///     <para>报告的 GPU 段：适配器、离屏目标、16-bit 纹理能力、实际渲染选项、验证层计数与引擎自己的帧数读数。</para>
///     <para>GPU section of the report: adapter, offscreen target, 16-bit texture capability, effective render options, validation counters and the engine's own frame counters.</para>
/// </summary>
/// <param name="BackendName">
///     <para>后端标识。</para>
///     <para>Backend identifier.</para>
/// </param>
/// <param name="AdapterName">
///     <para>所选图形适配器名称。</para>
///     <para>Name of the selected graphics adapter.</para>
/// </param>
/// <param name="InstanceApiVersion">
///     <para>Vulkan 实例 API 版本文本，未初始化为 null。</para>
///     <para>Vulkan instance API version text, or null before initialization.</para>
/// </param>
/// <param name="DeviceApiVersion">
///     <para>所选物理设备支持的 API 版本文本，没有设备为 null。</para>
///     <para>API version supported by the selected physical device, or null without a device.</para>
/// </param>
/// <param name="DriverVersion">
///     <para>驱动版本号的数值文本。</para>
///     <para>Numeric text of the driver version.</para>
/// </param>
/// <param name="TargetWidth">
///     <para>离屏目标宽度（像素）。</para>
///     <para>Offscreen target width in pixels.</para>
/// </param>
/// <param name="TargetHeight">
///     <para>离屏目标高度（像素）。</para>
///     <para>Offscreen target height in pixels.</para>
/// </param>
/// <param name="TargetFormat">
///     <para>离屏目标图像格式；引擎没有对外提供，恒为 null，原因见 <paramref name="TargetFormatNote" />。</para>
///     <para>Offscreen target image format; always null because the engine does not expose it, see <paramref name="TargetFormatNote" />.</para>
/// </param>
/// <param name="TargetFormatNote">
///     <para>写明 <paramref name="TargetFormat" /> 为 null 的原因与宿主实际收到的像素格式。</para>
///     <para>Why <paramref name="TargetFormat" /> is null and the pixel format the host actually receives.</para>
/// </param>
/// <param name="NativeR16Unorm">
///     <para>是否原生支持 <c>R16_UNORM</c> 纹理；没有设备为 null。</para>
///     <para>Whether <c>R16_UNORM</c> textures are natively supported, or null without a device.</para>
/// </param>
/// <param name="NativeR16G16Unorm">
///     <para>是否原生支持 <c>R16G16_UNORM</c> 纹理；没有设备为 null。</para>
///     <para>Whether <c>R16G16_UNORM</c> textures are natively supported, or null without a device.</para>
/// </param>
/// <param name="ActiveUploadPath">
///     <para>引擎报告的当前平面上传路径，尚无已提交帧为 <c>n/a</c>。</para>
///     <para>Active plane upload path reported by the engine, <c>n/a</c> before any submitted frame.</para>
/// </param>
/// <param name="RenderOptions">
///     <para>实际生效的渲染选项；引擎未创建为 null。</para>
///     <para>Render options actually in effect, or null without an engine.</para>
/// </param>
/// <param name="ValidationBefore">
///     <para>开始提交之前的验证层计数。</para>
///     <para>Validation counters before the first submission.</para>
/// </param>
/// <param name="ValidationAfter">
///     <para>分离目标之后、释放引擎之前的验证层计数。</para>
///     <para>Validation counters after the target was detached and before the engine was released.</para>
/// </param>
/// <param name="EngineSubmittedFrames">
///     <para>引擎累计接受的离屏帧命令数（含排空时未经宿主消费的复制）。</para>
///     <para>Cumulative offscreen frame commands the engine accepted, including copies drained without host consumption.</para>
/// </param>
/// <param name="EnginePlaneUploads">
///     <para>引擎累计的视频平面上传次数。</para>
///     <para>Cumulative video plane uploads by the engine.</para>
/// </param>
/// <param name="EngineReadbackCommands">
///     <para>引擎累计录制的附件回读命令数。</para>
///     <para>Cumulative attachment read-back commands the engine recorded.</para>
/// </param>
/// <param name="EngineReadbackFrames">
///     <para>引擎累计交给宿主的回读帧数。</para>
///     <para>Cumulative read-back frames the engine delivered to the host.</para>
/// </param>
/// <param name="EngineReadbackBytes">
///     <para>引擎累计复制到宿主的像素字节数，不含行尾填充。</para>
///     <para>Cumulative pixel bytes the engine copied to the host, excluding row padding.</para>
/// </param>
/// <param name="LastReadbackLatencyMs">
///     <para>最近一帧从提交到宿主复制完成的耗时（毫秒），含轮询间隔。</para>
///     <para>Latency of the most recent submission-to-host-copy in milliseconds, including polling intervals.</para>
/// </param>
/// <param name="DeviceUnusable">
///     <para>结束时设备是否已被标记为不可复用。</para>
///     <para>Whether the device was marked unusable at the end.</para>
/// </param>
/// <param name="TargetAttachedAtEnd">
///     <para>结束时引擎是否仍持有回读目标。</para>
///     <para>Whether the engine still owned the readback target at the end.</para>
/// </param>
internal sealed record M8GpuSection(
    string BackendName, string AdapterName, string? InstanceApiVersion, string? DeviceApiVersion, string? DriverVersion,
    int TargetWidth, int TargetHeight, string? TargetFormat, string TargetFormatNote, bool? NativeR16Unorm, bool? NativeR16G16Unorm,
    string? ActiveUploadPath, M8RenderOptionsInfo? RenderOptions, M8ValidationCounts? ValidationBefore, M8ValidationCounts? ValidationAfter,
    long? EngineSubmittedFrames, long? EnginePlaneUploads, long? EngineReadbackCommands, long? EngineReadbackFrames, long? EngineReadbackBytes,
    double? LastReadbackLatencyMs, bool? DeviceUnusable, bool? TargetAttachedAtEnd);

/// <summary>
///     <para>报告的 playback 段：紧凑行距那一遍的会话状态与统计快照。</para>
///     <para>Playback section of the report: session state and statistics snapshot of the compact-stride pass.</para>
/// </summary>
/// <param name="State">
///     <para>会话结束或失败时刻的生命周期状态枚举名。</para>
///     <para>Enum name of the lifecycle state when the session ended or failed.</para>
/// </param>
/// <param name="SessionId">
///     <para>会话编号。</para>
///     <para>Session id.</para>
/// </param>
/// <param name="Clock">
///     <para>使用的时钟，固定为 <c>controlled</c>：由运行器手动推进。</para>
///     <para>The clock in use, always <c>controlled</c>: advanced manually by the runner.</para>
/// </param>
/// <param name="Capacity">
///     <para>排队帧数上限。</para>
///     <para>Queue capacity in frames.</para>
/// </param>
/// <param name="Statistics">
///     <para>会话结束或失败时刻的统计快照（全字段）。</para>
///     <para>Statistics snapshot with every field, taken when the session ended or failed.</para>
/// </param>
/// <param name="Note">
///     <para>读这份快照时需要知道的说明。</para>
///     <para>What a reader of this snapshot needs to know.</para>
/// </param>
internal sealed record M8PlaybackSection(string State, long SessionId, string Clock, int Capacity, PlaybackStatistics Statistics, string Note);

/// <summary>
///     <para>一个采样块里与参考值不相等的单个像素通道。</para>
///     <para>One pixel channel of a sampled block that differs from the reference.</para>
/// </summary>
/// <param name="X">
///     <para>目标像素列。</para>
///     <para>Target pixel column.</para>
/// </param>
/// <param name="Y">
///     <para>目标像素行。</para>
///     <para>Target pixel row.</para>
/// </param>
/// <param name="Channel">
///     <para>通道名：<c>R</c>、<c>G</c> 或 <c>B</c>。</para>
///     <para>Channel name: <c>R</c>, <c>G</c> or <c>B</c>.</para>
/// </param>
/// <param name="Measured">
///     <para>实测码值。</para>
///     <para>Measured code value.</para>
/// </param>
/// <param name="Expected">
///     <para>参考码值。</para>
///     <para>Reference code value.</para>
/// </param>
/// <param name="Difference">
///     <para>实测减参考。</para>
///     <para>Measured minus reference.</para>
/// </param>
internal readonly record struct M8SampleDeviation(int X, int Y, string Channel, int Measured, int Expected, int Difference);

/// <summary>
///     <para>一个采样块的比对结果：期望值、块内各通道的实测最小 / 最大值、是否平坦、最大差值与超差像素清单。</para>
///     <para>Comparison result of one sampled block: expected value, measured per-channel minimum / maximum inside the block, flatness, largest difference and the list of deviating pixels.</para>
/// </summary>
/// <param name="Name">
///     <para>采样块名称，例如 <c>marker</c>、<c>grey3</c>、<c>patch5</c>、<c>left</c>。</para>
///     <para>Sample block name, for example <c>marker</c>, <c>grey3</c>, <c>patch5</c> or <c>left</c>.</para>
/// </param>
/// <param name="X">
///     <para>块左上角的像素列。</para>
///     <para>Pixel column of the block's top-left corner.</para>
/// </param>
/// <param name="Y">
///     <para>块左上角的像素行。</para>
///     <para>Pixel row of the block's top-left corner.</para>
/// </param>
/// <param name="Width">
///     <para>块宽度（像素）。</para>
///     <para>Block width in pixels.</para>
/// </param>
/// <param name="Height">
///     <para>块高度（像素）。</para>
///     <para>Block height in pixels.</para>
/// </param>
/// <param name="HasReference">
///     <para>是否有可用的独立参考：超出 BT.709 色域或只做通道排序检查时为 false，此时期望值无意义。</para>
///     <para>Whether an independent reference exists: false outside the BT.709 gamut or for a channel-order-only check, in which case the expected values are meaningless.</para>
/// </param>
/// <param name="ExpectedR">
///     <para>参考红通道 8 位码值。</para>
///     <para>Reference 8-bit red code.</para>
/// </param>
/// <param name="ExpectedG">
///     <para>参考绿通道 8 位码值。</para>
///     <para>Reference 8-bit green code.</para>
/// </param>
/// <param name="ExpectedB">
///     <para>参考蓝通道 8 位码值。</para>
///     <para>Reference 8-bit blue code.</para>
/// </param>
/// <param name="IdealR">
///     <para>未取整的参考红通道值（0 到 255），没有参考为 null。</para>
///     <para>Unrounded reference red value from 0 to 255, or null without a reference.</para>
/// </param>
/// <param name="IdealG">
///     <para>未取整的参考绿通道值，没有参考为 null。</para>
///     <para>Unrounded reference green value, or null without a reference.</para>
/// </param>
/// <param name="IdealB">
///     <para>未取整的参考蓝通道值，没有参考为 null。</para>
///     <para>Unrounded reference blue value, or null without a reference.</para>
/// </param>
/// <param name="MinR">
///     <para>块内红通道最小码值。</para>
///     <para>Smallest red code inside the block.</para>
/// </param>
/// <param name="MaxR">
///     <para>块内红通道最大码值。</para>
///     <para>Largest red code inside the block.</para>
/// </param>
/// <param name="MinG">
///     <para>块内绿通道最小码值。</para>
///     <para>Smallest green code inside the block.</para>
/// </param>
/// <param name="MaxG">
///     <para>块内绿通道最大码值。</para>
///     <para>Largest green code inside the block.</para>
/// </param>
/// <param name="MinB">
///     <para>块内蓝通道最小码值。</para>
///     <para>Smallest blue code inside the block.</para>
/// </param>
/// <param name="MaxB">
///     <para>块内蓝通道最大码值。</para>
///     <para>Largest blue code inside the block.</para>
/// </param>
/// <param name="Flat">
///     <para>块内逐像素是否完全相同。</para>
///     <para>Whether every pixel of the block is identical.</para>
/// </param>
/// <param name="MaxAbsDiff">
///     <para>块内全部像素、全部通道与参考的最大绝对差值，没有参考为 null。</para>
///     <para>Largest absolute difference from the reference over every pixel and channel of the block, or null without a reference.</para>
/// </param>
/// <param name="Tolerance">
///     <para>单通道允许的最大差值（码），没有参考为 null。</para>
///     <para>Largest permitted per-channel difference in codes, or null without a reference.</para>
/// </param>
/// <param name="WithinTolerance">
///     <para>是否在容差内；没有参考时表示通道排序检查是否通过。</para>
///     <para>Whether the block is within tolerance; without a reference, whether the channel-order check passed.</para>
/// </param>
/// <param name="Deviations">
///     <para>与参考不相等的像素通道（有界，只保留最前面的若干条），没有为 null。</para>
///     <para>Pixel channels that differ from the reference (bounded, only the first few are kept), or null.</para>
/// </param>
internal sealed record M8SampleResult(
    string Name, int X, int Y, int Width, int Height, bool HasReference,
    int ExpectedR, int ExpectedG, int ExpectedB, double? IdealR, double? IdealG, double? IdealB,
    [property: JsonPropertyName("measuredMinR")] byte MinR,
    [property: JsonPropertyName("measuredMaxR")] byte MaxR,
    [property: JsonPropertyName("measuredMinG")] byte MinG,
    [property: JsonPropertyName("measuredMaxG")] byte MaxG,
    [property: JsonPropertyName("measuredMinB")] byte MinB,
    [property: JsonPropertyName("measuredMaxB")] byte MaxB,
    bool Flat, int? MaxAbsDiff, int? Tolerance, bool WithinTolerance,
    IReadOnlyList<M8SampleDeviation>? Deviations);

/// <summary>
///     <para>逐帧记录里的回读结果。</para>
///     <para>Read-back result carried by a per-frame record.</para>
/// </summary>
/// <param name="Copied">
///     <para>该帧是否已从离屏目标复制到宿主缓冲。</para>
///     <para>Whether this frame was copied from the offscreen target to the host buffer.</para>
/// </param>
/// <param name="BgraSha256">
///     <para>回读像素区的 SHA-256 小写十六进制：按实际行距逐行、不含行尾填充；未回读为 null。</para>
///     <para>Lowercase hex SHA-256 of the read-back pixel region, row by row at the actual stride without row padding; null when not read back.</para>
/// </param>
/// <param name="HotPathAllocatedBytes">
///     <para>「提交 + 离屏渲染调用」在渲染线程上的堆分配字节数；该帧未被提交为 null。</para>
///     <para>Heap bytes allocated on the render thread by the "submit + offscreen render call" pair; null when the frame was not submitted.</para>
/// </param>
/// <param name="HotPathMeasured">
///     <para>该帧是否计入稳态零分配判定，即是否在预热之后。</para>
///     <para>Whether this frame counts toward the steady-state zero-allocation decision, that is whether it is past the warm-up.</para>
/// </param>
/// <param name="CopyAllocatedBytes">
///     <para>回读复制调用自身的堆分配字节数（另列，不计入热路径）；未回读为 null。</para>
///     <para>Heap bytes allocated by the read-back copy call itself (listed separately, not part of the hot path); null when not read back.</para>
/// </param>
/// <param name="SubmitToCopyLatencyMs">
///     <para>引擎报告的该帧从提交到复制完成的耗时（毫秒）；未回读为 null。</para>
///     <para>Submission-to-copy latency of this frame in milliseconds as reported by the engine; null when not read back.</para>
/// </param>
/// <param name="Checks">
///     <para>该帧的命名检查与差值明细，没有为 null。</para>
///     <para>Named checks of this frame with their difference details, or null.</para>
/// </param>
/// <param name="Samples">
///     <para>该帧每个采样点的实测与期望，没有为 null。</para>
///     <para>Measured and expected values of every sample point of this frame, or null.</para>
/// </param>
internal sealed record M8ReadbackInfo(
    bool Copied, string? BgraSha256, long? HotPathAllocatedBytes, bool HotPathMeasured, long? CopyAllocatedBytes,
    double? SubmitToCopyLatencyMs, IReadOnlyList<M8Check>? Checks, IReadOnlyList<M8SampleResult>? Samples);

/// <summary>
///     <para>报告的 layout 段：回读像素实测的非黑包围盒、按显示宽高比得到的期望矩形、留黑与不透明度。</para>
///     <para>Layout section of the report: the non-black bounding box measured on the read-back pixels, the expected rectangle from the display aspect, black bars and opacity.</para>
/// </summary>
/// <param name="Criterion">
///     <para>内容像素的判定规则。</para>
///     <para>Rule that decides what counts as a content pixel.</para>
/// </param>
/// <param name="Left">
///     <para>首个回读帧实测包围盒的左边界（含），没有帧为 null。</para>
///     <para>Inclusive left edge of the bounding box measured on the first read-back frame, or null without frames.</para>
/// </param>
/// <param name="Top">
///     <para>首个回读帧实测包围盒的上边界（含）。</para>
///     <para>Inclusive top edge of the bounding box measured on the first read-back frame.</para>
/// </param>
/// <param name="Width">
///     <para>首个回读帧实测包围盒的宽度（像素）。</para>
///     <para>Width in pixels of the bounding box measured on the first read-back frame.</para>
/// </param>
/// <param name="Height">
///     <para>首个回读帧实测包围盒的高度（像素）。</para>
///     <para>Height in pixels of the bounding box measured on the first read-back frame.</para>
/// </param>
/// <param name="ExpectedLeft">
///     <para>期望矩形的左边界；未声明样本为 null。</para>
///     <para>Left edge of the expected rectangle, or null without a declared sample.</para>
/// </param>
/// <param name="ExpectedTop">
///     <para>期望矩形的上边界。</para>
///     <para>Top edge of the expected rectangle.</para>
/// </param>
/// <param name="ExpectedWidth">
///     <para>期望矩形的宽度（像素）。</para>
///     <para>Width of the expected rectangle in pixels.</para>
/// </param>
/// <param name="ExpectedHeight">
///     <para>期望矩形的高度（像素）。</para>
///     <para>Height of the expected rectangle in pixels.</para>
/// </param>
/// <param name="ExpectedBasis">
///     <para>期望矩形的来历（源尺寸、像素宽高比与拟合方式）。</para>
///     <para>How the expected rectangle was derived: source size, sample aspect and the fit rule.</para>
/// </param>
/// <param name="FramesMeasured">
///     <para>做了布局实测的帧数。</para>
///     <para>Number of frames whose layout was measured.</para>
/// </param>
/// <param name="FramesWithinOnePixel">
///     <para>四条边偏差都不超过 1 像素的帧数；未声明样本为 null。</para>
///     <para>Number of frames whose four edges all deviate by at most one pixel, or null without a declared sample.</para>
/// </param>
/// <param name="MaxEdgeDeviationPixels">
///     <para>全部帧里四条边偏差的最大值；未声明样本为 null。</para>
///     <para>Largest edge deviation over all frames, or null without a declared sample.</para>
/// </param>
/// <param name="FirstMismatchFrame">
///     <para>第一个边偏差超过 1 像素的帧号，没有为 null。</para>
///     <para>Frame index of the first frame whose edge deviation exceeds one pixel, or null.</para>
/// </param>
/// <param name="BarsPureBlack">
///     <para>全部帧在期望内容矩形之外是否都是纯黑不透明；未声明样本为 null。</para>
///     <para>Whether every frame is pure black and opaque outside the expected content rectangle, or null without a declared sample.</para>
/// </param>
/// <param name="FirstBarsFrame">
///     <para>第一个在内容矩形之外出现非纯黑像素的帧号，没有为 null。</para>
///     <para>Frame index of the first frame with a non-black pixel outside the content rectangle, or null.</para>
/// </param>
/// <param name="FirstBarsPixel">
///     <para>该帧第一个这样的像素坐标文本，没有为 null。</para>
///     <para>Text of the first such pixel in that frame, or null.</para>
/// </param>
/// <param name="AlphaAllOpaque">
///     <para>全部回读帧的像素 alpha 是否都是 255。</para>
///     <para>Whether every pixel of every read-back frame has an alpha of 255.</para>
/// </param>
/// <param name="FirstAlphaFrame">
///     <para>第一个出现非 255 alpha 的帧号，没有为 null。</para>
///     <para>Frame index of the first frame with an alpha other than 255, or null.</para>
/// </param>
/// <param name="FirstAlphaPixel">
///     <para>该帧第一个这样的像素坐标文本，没有为 null。</para>
///     <para>Text of the first such pixel in that frame, or null.</para>
/// </param>
internal sealed record M8LayoutSection(
    string Criterion,
    [property: JsonPropertyName("contentLeft")] int? Left,
    [property: JsonPropertyName("contentTop")] int? Top,
    [property: JsonPropertyName("contentWidth")] int? Width,
    [property: JsonPropertyName("contentHeight")] int? Height,
    int? ExpectedLeft, int? ExpectedTop, int? ExpectedWidth, int? ExpectedHeight,
    string? ExpectedBasis, long FramesMeasured, long? FramesWithinOnePixel, int? MaxEdgeDeviationPixels, long? FirstMismatchFrame,
    bool? BarsPureBlack, long? FirstBarsFrame, string? FirstBarsPixel, bool AlphaAllOpaque, long? FirstAlphaFrame, string? FirstAlphaPixel);

/// <summary>
///     <para>报告的 reference 段：参与参考计算的色彩字段、参考链路、峰值与容差。</para>
///     <para>Reference section of the report: the color fields that took part in the reference computation, the reference chain, peaks and tolerances.</para>
/// </summary>
/// <param name="SampleId">
///     <para>受控样本标识，未声明为 <c>none</c>。</para>
///     <para>Controlled sample id, <c>none</c> when none is declared.</para>
/// </param>
/// <param name="Source">
///     <para>参考值的来源：依据的公开标准条文与本仓库参考实现的函数名。</para>
///     <para>Source of the reference values: the public standard clauses relied on and the function names of this repository's reference implementation.</para>
/// </param>
/// <param name="ColorFieldsUsed">
///     <para>样本定义的矩阵、原色、传输与量程；无数值参考时为 null。</para>
///     <para>Matrix, primaries, transfer and range from the sample definition, or null without a numeric reference.</para>
/// </param>
/// <param name="BitDepth">
///     <para>参与计算的分量的位深。</para>
///     <para>Bit depth of the components that took part.</para>
/// </param>
/// <param name="SourcePeakNits">
///     <para>参考计算使用的源峰值（nit）及其来历；SDR 源等于目标峰值。</para>
///     <para>Source peak in nits used by the reference computation and where it came from; equals the target peak for SDR sources.</para>
/// </param>
/// <param name="TargetPeakNits">
///     <para>参考计算使用的目标峰值（nit）。</para>
///     <para>Target peak in nits used by the reference computation.</para>
/// </param>
/// <param name="Chain">
///     <para>参考链路的文字说明。</para>
///     <para>Text describing the reference chain.</para>
/// </param>
/// <param name="ChannelCodes">
///     <para>8 位输出单通道允许的最大差值（码）。</para>
///     <para>Largest permitted per-channel difference of the 8-bit output in codes.</para>
/// </param>
/// <param name="LayoutPixels">
///     <para>布局边界允许的最大偏差（像素）。</para>
///     <para>Largest permitted layout edge deviation in pixels.</para>
/// </param>
internal sealed record M8ReferenceSection(
    string SampleId, string Source, M8SampleColor? ColorFieldsUsed, int? BitDepth, double? SourcePeakNits, double? TargetPeakNits,
    string? Chain, int ChannelCodes, int LayoutPixels);

/// <summary>
///     <para>报告的 paddedStridePass 段：带填充行距的一遍与紧凑行距的一遍的比对结果。</para>
///     <para>PaddedStridePass section of the report: comparison between the padded-stride pass and the compact-stride pass.</para>
/// </summary>
/// <param name="RowBytes">
///     <para>带填充一遍的每行字节数。</para>
///     <para>Bytes per row of the padded pass.</para>
/// </param>
/// <param name="CompactRowBytes">
///     <para>紧凑一遍的每行字节数，即像素行宽。</para>
///     <para>Bytes per row of the compact pass, that is the pixel row width.</para>
/// </param>
/// <param name="PaddingByte">
///     <para>预填到填充区的哨兵值。</para>
///     <para>Sentinel value prefilled into the padding.</para>
/// </param>
/// <param name="FramesCompared">
///     <para>两遍逐帧比对的帧数。</para>
///     <para>Number of frames compared one by one between the two passes.</para>
/// </param>
/// <param name="FramesComparedByteWise">
///     <para>其中直接逐字节比对的帧数，其余按像素区 SHA-256 比对。</para>
///     <para>How many of them were compared byte by byte; the rest were compared by the SHA-256 of the pixel region.</para>
/// </param>
/// <param name="PixelRegionIdentical">
///     <para>像素区是否逐帧相同；没有比对为 null。</para>
///     <para>Whether the pixel region is identical frame by frame, or null when nothing was compared.</para>
/// </param>
/// <param name="PaddingUntouched">
///     <para>填充区是否保持哨兵值；没有比对为 null。</para>
///     <para>Whether the padding kept its sentinel, or null when nothing was compared.</para>
/// </param>
/// <param name="ChangedPaddingBytes">
///     <para>被改动的填充字节总数。</para>
///     <para>Total number of padding bytes that were changed.</para>
/// </param>
/// <param name="FirstMismatchFrame">
///     <para>第一个像素区不相同的帧号，没有为 null。</para>
///     <para>Frame index of the first frame whose pixel region differs, or null.</para>
/// </param>
/// <param name="Note">
///     <para>补充说明，例如带填充的一遍没有执行的原因。</para>
///     <para>Supplementary note, for example why the padded pass did not run.</para>
/// </param>
internal sealed record M8PaddedStrideSection(
    int RowBytes, int CompactRowBytes, int PaddingByte, long FramesCompared, long FramesComparedByteWise,
    bool? PixelRegionIdentical, bool? PaddingUntouched, long ChangedPaddingBytes, long? FirstMismatchFrame, string? Note);

/// <summary>
///     <para>回读运行的汇总：帧数、终态、各阶段耗时、原生对象与引用、稳态分配测量。</para>
///     <para>Summary of a read-back run: frame counts, terminal state, per-stage timing, native objects and references, and the steady-state allocation measurement.</para>
/// </summary>
internal sealed class M8ReadbackSummary
{
    /// <summary>
    ///     <para>被提交端接受的帧数（紧凑行距的一遍）。</para>
    ///     <para>Frames accepted by the submitter in the compact-stride pass.</para>
    /// </summary>
    public long FramesSubmitted { get; init; }

    /// <summary>
    ///     <para>复制到宿主并经 <c>NotifyReadback</c> 确认交付的帧数（紧凑行距的一遍）。</para>
    ///     <para>Frames copied to the host and confirmed through <c>NotifyReadback</c> in the compact-stride pass.</para>
    /// </summary>
    public long FramesReadBack { get; init; }

    /// <summary>
    ///     <para>离屏渲染调用连续 10 次不接受而放弃的帧数。</para>
    ///     <para>Frames abandoned after ten consecutive refusals of the offscreen render call.</para>
    /// </summary>
    public long RenderRefusedFrames { get; init; }

    /// <summary>
    ///     <para>会话终态的枚举名（<c>NotRun</c> 表示尚未进入任何状态）。</para>
    ///     <para>Enum name of the session's terminal state (<c>NotRun</c> before any state was reached).</para>
    /// </summary>
    public string EndState { get; init; } = "NotRun";

    /// <summary>
    ///     <para>会话记录的首个故障（阶段与消息），没有则为 null。</para>
    ///     <para>First fault recorded by the session with its stage and message, or null.</para>
    /// </summary>
    public string? Fault { get; init; }

    /// <summary>
    ///     <para>会话清理阶段记录的附加错误，没有则为 null。</para>
    ///     <para>Additional error recorded during the session's cleanup, or null.</para>
    /// </summary>
    public string? CleanupFault { get; init; }

    /// <summary>
    ///     <para>运行看门狗或目标分离是否超时。</para>
    ///     <para>Whether the run watchdog or target detach timed out.</para>
    /// </summary>
    public bool TimedOut { get; init; }

    /// <summary>
    ///     <para>运行器自身的未预期异常文本，没有则为 null。</para>
    ///     <para>Text of an unexpected exception raised by the runner itself, or null.</para>
    /// </summary>
    public string? RunnerFault { get; init; }

    /// <summary>
    ///     <para>释放引擎或会话时捕获到的异常文本，没有则为 null。</para>
    ///     <para>Text of an exception caught while releasing the engine or the session, or null.</para>
    /// </summary>
    public string? DisposeFault { get; init; }

    /// <summary>
    ///     <para>打开阶段的耗时（微秒）：从创建会话到帧源打开完成。</para>
    ///     <para>Elapsed time of the open stage in microseconds, from creating the session until the frame source opened.</para>
    /// </summary>
    public long OpenElapsedMicroseconds { get; init; }

    /// <summary>
    ///     <para>附着离屏目标的耗时（微秒）。</para>
    ///     <para>Elapsed time of attaching the offscreen target in microseconds.</para>
    /// </summary>
    public long AttachElapsedMicroseconds { get; init; }

    /// <summary>
    ///     <para>渲染阶段的耗时（微秒）：从首帧提交前到最后一次回读复制完成。</para>
    ///     <para>Elapsed time of the render stage in microseconds, from just before the first submission until the last read-back copy completed.</para>
    /// </summary>
    public long RenderElapsedMicroseconds { get; init; }

    /// <summary>
    ///     <para>分离离屏目标的耗时（微秒）。</para>
    ///     <para>Elapsed time of detaching the offscreen target in microseconds.</para>
    /// </summary>
    public long DetachElapsedMicroseconds { get; init; }

    /// <summary>
    ///     <para>释放阶段的耗时（微秒）：释放引擎。</para>
    ///     <para>Elapsed time of the disposal stage in microseconds: releasing the engine.</para>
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
    ///     <para>会话结束后仍未归还的帧引用数。</para>
    ///     <para>Frame references still outstanding after the session ended.</para>
    /// </summary>
    public int OutstandingReferences { get; init; }

    /// <summary>
    ///     <para>稳态测量之前的预热帧数。</para>
    ///     <para>Number of warm-up frames before the steady-state measurement.</para>
    /// </summary>
    public int WarmUpFrames { get; init; }

    /// <summary>
    ///     <para>计入稳态判定的帧数。</para>
    ///     <para>Number of frames that count toward the steady-state decision.</para>
    /// </summary>
    public long HotPathMeasuredFrames { get; init; }

    /// <summary>
    ///     <para>受测帧里「提交 + 离屏渲染调用」的单帧最大堆分配字节数。</para>
    ///     <para>Largest per-frame heap allocation of the "submit + offscreen render call" pair among the measured frames.</para>
    /// </summary>
    public long HotPathMaxAllocatedBytes { get; init; }

    /// <summary>
    ///     <para>受测帧的堆分配字节总数。</para>
    ///     <para>Total heap bytes allocated by the measured frames.</para>
    /// </summary>
    public long HotPathTotalAllocatedBytes { get; init; }

    /// <summary>
    ///     <para>受测帧里分配字节数不为零的帧数。</para>
    ///     <para>Number of measured frames with a non-zero allocation.</para>
    /// </summary>
    public long HotPathNonZeroFrames { get; init; }

    /// <summary>
    ///     <para>全部回读复制调用的堆分配字节总数（另列）。</para>
    ///     <para>Total heap bytes allocated by all read-back copy calls (listed separately).</para>
    /// </summary>
    public long CopyAllocatedBytesTotal { get; init; }

    /// <summary>
    ///     <para>首帧从提交到复制完成的耗时（毫秒）。</para>
    ///     <para>Submission-to-copy latency of the first frame in milliseconds.</para>
    /// </summary>
    public double? FirstFrameLatencyMs { get; init; }

    /// <summary>
    ///     <para>末帧从提交到复制完成的耗时（毫秒）。</para>
    ///     <para>Submission-to-copy latency of the last frame in milliseconds.</para>
    /// </summary>
    public double? LastFrameLatencyMs { get; init; }

    /// <summary>
    ///     <para>带填充行距的一遍回读的帧数；没有执行该遍为 null。</para>
    ///     <para>Frames read back in the padded-stride pass, or null when that pass did not run.</para>
    /// </summary>
    public long? PaddedPassFramesReadBack { get; init; }
}
