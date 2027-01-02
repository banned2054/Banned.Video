using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M9.Windows;
using Banned.Video.Sandbox.Utils;
using System.Text.Json;

namespace Banned.Video.Sandbox.Services.M9;

/// <summary>
///     <para>M9 桌面播放终态报告的托管数据模型，全部累计计数、字节数与时间戳使用 64 位整数。</para>
///     <para>Managed data model for the M9 desktop playback terminal report, using 64-bit integers for all counters, byte sizes and timestamps.</para>
/// </summary>
internal sealed class M9ReportData
{
    /// <summary>
    ///     <para>运行参数。</para>
    ///     <para>Run arguments.</para>
    /// </summary>
    internal required M9PlayArguments Arguments { get; init; }

    /// <summary>
    ///     <para>输入文件字节数（不读取全文）。</para>
    ///     <para>Input file byte length without reading the full file.</para>
    /// </summary>
    internal long InputFileBytes { get; init; }

    /// <summary>
    ///     <para>构建配置标识。</para>
    ///     <para>Build configuration label.</para>
    /// </summary>
    internal string Build { get; init; } =
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    /// <summary>
    ///     <para>轨道快照。</para>
    ///     <para>Track snapshot.</para>
    /// </summary>
    internal MediaTrackSnapshot? Tracks { get; init; }

    /// <summary>
    ///     <para>实际选中的音频流索引，无音轨为 -1。</para>
    ///     <para>Actually selected audio stream index, or -1 when absent.</para>
    /// </summary>
    internal int SelectedAudioIndex { get; init; } = -1;

    /// <summary>
    ///     <para>选流阶段被拒绝的音频候选流及原因。</para>
    ///     <para>Audio candidate streams rejected during track selection and their reasons.</para>
    /// </summary>
    internal IReadOnlyList<MediaTrackRejection> RejectedAudioCandidates { get; init; } = [];

    /// <summary>
    ///     <para>首帧解码视频参数。</para>
    ///     <para>First decoded video frame metadata.</para>
    /// </summary>
    internal M9VideoSummary? Video { get; init; }

    /// <summary>
    ///     <para>所选音轨解码前的源音频格式信息。</para>
    ///     <para>Source audio format metadata of the selected audio track before resampling.</para>
    /// </summary>
    internal AudioSourceInfo? AudioSource { get; init; }

    /// <summary>
    ///     <para>请求音频格式。</para>
    ///     <para>Requested audio format.</para>
    /// </summary>
    internal AudioFormat RequestedAudioFormat { get; init; }

    /// <summary>
    ///     <para>协商音频格式。</para>
    ///     <para>Negotiated audio format.</para>
    /// </summary>
    internal AudioFormat? NegotiatedAudioFormat { get; init; }

    /// <summary>
    ///     <para>是否发生采样率转换。</para>
    ///     <para>Whether sample-rate conversion occurred.</para>
    /// </summary>
    internal bool? SampleRateConverted { get; init; }

    /// <summary>
    ///     <para>是否发生声道降混或布局转换。</para>
    ///     <para>Whether channel downmixing or layout conversion occurred.</para>
    /// </summary>
    internal bool? ChannelDownmixedOrConverted { get; init; }

    /// <summary>
    ///     <para>是否发生样本格式编码转换。</para>
    ///     <para>Whether sample format encoding conversion occurred.</para>
    /// </summary>
    internal bool? SampleFormatConverted { get; init; }

    /// <summary>
    ///     <para>是否发生平面（planar）到交错（interleaved）布局转换。</para>
    ///     <para>Whether planar-to-interleaved sample layout conversion occurred.</para>
    /// </summary>
    internal bool? PlanarToInterleavedConverted { get; init; }

    /// <summary>
    ///     <para>解码过程中观察到的音频源格式动态变化次数。</para>
    ///     <para>Count of dynamic source audio format changes observed during decoding.</para>
    /// </summary>
    internal long AudioFormatChangeCount { get; init; }

    /// <summary>
    ///     <para>排除首次建锚与格式变化后的纯时间戳重锚次数。</para>
    ///     <para>Count of pure timestamp discontinuity reanchors excluding initial anchoring and format changes.</para>
    /// </summary>
    internal long AudioTimestampReanchorCount { get; init; }

    /// <summary>
    ///     <para>有效音频输入时间戳相对累计样本期望时间的最大绝对残差（毫秒）。</para>
    ///     <para>Maximum absolute residual in milliseconds between valid audio timestamps and expected sample time.</para>
    /// </summary>
    internal double AudioMaxTimestampResidualMs { get; init; }

    /// <summary>
    ///     <para>协调器因正向间断补入的静音帧数（不含欠载补零）。</para>
    ///     <para>Silence frames inserted by the coordinator for forward timeline gaps, excluding underruns.</para>
    /// </summary>
    internal long AudioInsertedSilenceFrames { get; init; }

    /// <summary>
    ///     <para>协调器因时间戳重叠裁剪跳过的音频帧数。</para>
    ///     <para>Audio frames trimmed by the coordinator for overlapping timestamps.</para>
    /// </summary>
    internal long AudioSkippedOverlapFrames { get; init; }

    /// <summary>
    ///     <para>首块解码音频的绝对媒体时间（百纳秒刻度）。</para>
    ///     <para>Absolute media time of the first decoded audio block in 100 ns ticks.</para>
    /// </summary>
    internal long? FirstAudioBlockTicks { get; init; }

    /// <summary>
    ///     <para>首块解码音频相对共同原点的时间（百纳秒刻度）。</para>
    ///     <para>Start time of the first decoded audio block relative to the shared origin in 100 ns ticks.</para>
    /// </summary>
    internal long? FirstAudioRelativeTicks { get; init; }

    /// <summary>
    ///     <para>共同原点（百纳秒刻度）。</para>
    ///     <para>Shared origin in 100 ns ticks.</para>
    /// </summary>
    internal long? OriginTicks { get; init; }

    /// <summary>
    ///     <para>原点是否估计回退。</para>
    ///     <para>Whether origin used an estimated fallback.</para>
    /// </summary>
    internal bool OriginEstimated { get; init; }

    /// <summary>
    ///     <para>原点诊断说明。</para>
    ///     <para>Origin diagnostic text.</para>
    /// </summary>
    internal string? OriginDiagnostic { get; init; }

    /// <summary>
    ///     <para>启动后早于原点的迟到有效时间戳计数。</para>
    ///     <para>Count of late valid timestamps preceding the origin.</para>
    /// </summary>
    internal long EarlierPtsAfterStartCount { get; init; }

    /// <summary>
    ///     <para>共同原点提交原因。</para>
    ///     <para>Reason why the shared origin was committed.</para>
    /// </summary>
    internal OriginCommitReason OriginCommitReason { get; init; }

    /// <summary>
    ///     <para>提交瞬间暂存的视频帧数。</para>
    ///     <para>Staged video frame count at origin commit.</para>
    /// </summary>
    internal int StagedVideoFramesAtCommit { get; init; }

    /// <summary>
    ///     <para>提交瞬间暂存的音频块数。</para>
    ///     <para>Staged audio block count at origin commit.</para>
    /// </summary>
    internal int StagedAudioBlocksAtCommit { get; init; }

    /// <summary>
    ///     <para>提交瞬间是否已观察到真实视频时间戳。</para>
    ///     <para>Whether an actual video PTS was observed at commit.</para>
    /// </summary>
    internal bool VideoPtsObservedAtCommit { get; init; }

    /// <summary>
    ///     <para>提交瞬间是否已观察到真实音频时间戳。</para>
    ///     <para>Whether an actual audio PTS was observed at commit.</para>
    /// </summary>
    internal bool AudioPtsObservedAtCommit { get; init; }

    /// <summary>
    ///     <para>启动后迟到轨首个真实有效时间到达且未打破原点时为真。</para>
    ///     <para>Whether a late-arriving track verified the committed origin after startup.</para>
    /// </summary>
    internal bool OriginVerifiedAfterStartup { get; init; }

    /// <summary>
    ///     <para>首个确认呈现帧相对原点时间（滴答）。</para>
    ///     <para>First confirmed video frame time relative to origin in ticks.</para>
    /// </summary>
    internal long? FirstFrameRelativeTicks { get; init; }

    /// <summary>
    ///     <para>首个确认呈现距播放启动毫秒数。</para>
    ///     <para>Milliseconds from playback start to first confirmed presentation.</para>
    /// </summary>
    internal long? FirstPresentedAtMs { get; init; }

    /// <summary>
    ///     <para>有效播放计时（毫秒）。</para>
    ///     <para>Effective active playing duration in milliseconds.</para>
    /// </summary>
    internal long EffectivePlayingMs { get; init; }

    /// <summary>
    ///     <para>音频结束时刻（毫秒）。</para>
    ///     <para>Audio EOF elapsed milliseconds.</para>
    /// </summary>
    internal long? AudioEofAtMs { get; init; }

    /// <summary>
    ///     <para>视频结束时刻（毫秒）。</para>
    ///     <para>Video EOF elapsed milliseconds.</para>
    /// </summary>
    internal long? VideoEofAtMs { get; init; }

    /// <summary>
    ///     <para>实际屏幕物理边界文本。</para>
    ///     <para>Actual screen physical bounds string.</para>
    /// </summary>
    internal string? ActualScreenBounds { get; init; }

    /// <summary>
    ///     <para>实际屏幕缩放倍率。</para>
    ///     <para>Actual screen DPI scale factor.</para>
    /// </summary>
    internal double? ActualScreenScale { get; init; }

    /// <summary>
    ///     <para>请求的渲染定时器节拍间隔（毫秒）。</para>
    ///     <para>Requested render timer interval in milliseconds.</para>
    /// </summary>
    internal double RequestedRenderIntervalMs { get; init; }

    /// <summary>
    ///     <para>最终呈现路径。</para>
    ///     <para>Final presentation path name.</para>
    /// </summary>
    internal string PresentationPath { get; init; } = "None";

    /// <summary>
    ///     <para>GPU 提交帧数。</para>
    ///     <para>GPU submitted frame count.</para>
    /// </summary>
    internal long SubmittedFrames { get; init; }

    /// <summary>
    ///     <para>宿主持久确认呈现帧数。</para>
    ///     <para>Host confirmed presented frame count.</para>
    /// </summary>
    internal long ConfirmedFrames { get; init; }

    /// <summary>
    ///     <para>共享纹理交付帧数。</para>
    ///     <para>Shared texture delivered frame count.</para>
    /// </summary>
    internal long SharedFrames { get; init; }

    /// <summary>
    ///     <para>兼容回读交付帧数。</para>
    ///     <para>Compatibility readback delivered frame count.</para>
    /// </summary>
    internal long ReadbackFrames { get; init; }

    /// <summary>
    ///     <para>迟到跳过帧数。</para>
    ///     <para>Late skipped frame count.</para>
    /// </summary>
    internal long LateSkippedFrames { get; init; }

    /// <summary>
    ///     <para>拒帧总数。</para>
    ///     <para>Total rejected frame count.</para>
    /// </summary>
    internal long RejectedFrames { get; init; }

    /// <summary>
    ///     <para>GPU 侧拒帧数。</para>
    ///     <para>GPU-side rejected frame count.</para>
    /// </summary>
    internal long GpuRejectedFrames { get; init; }

    /// <summary>
    ///     <para>最后确认呈现帧序号。</para>
    ///     <para>Index of the last confirmed presented frame.</para>
    /// </summary>
    internal long LastConfirmedFrameIndex { get; init; } = -1;

    /// <summary>
    ///     <para>最小化暂停次数。</para>
    ///     <para>Minimized suspension count.</para>
    /// </summary>
    internal long Suspensions { get; init; }

    /// <summary>
    ///     <para>音频输出诊断快照。</para>
    ///     <para>Audio output diagnostic snapshot.</para>
    /// </summary>
    internal WasapiOutputDiagnostics? Output { get; init; }

    /// <summary>
    ///     <para>路由自动恢复成功次数。</para>
    ///     <para>Count of successful automatic audio route recoveries.</para>
    /// </summary>
    internal long RouteRecoveryCount { get; init; }

    /// <summary>
    ///     <para>最近一次路由事件原因名称。</para>
    ///     <para>Name of the most recent audio route event reason.</para>
    /// </summary>
    internal string LastRouteReason { get; init; } = "None";

    /// <summary>
    ///     <para>最近一次路由事件的底层 HRESULT，无事件时为空。</para>
    ///     <para>Underlying HRESULT of the most recent route event, or null if none.</para>
    /// </summary>
    internal int? LastRouteHResult { get; init; }

    /// <summary>
    ///     <para>不可恢复路由故障的详细说明，健康或已恢复时为空。</para>
    ///     <para>Failure detail of an unrecoverable route interruption, or null when healthy or recovered.</para>
    /// </summary>
    internal string? RouteFailureDetail { get; init; }

    /// <summary>
    ///     <para>协调器确认内容帧数。</para>
    ///     <para>Coordinator confirmed content frames.</para>
    /// </summary>
    internal long ConfirmedContentFrames { get; init; }

    /// <summary>
    ///     <para>音频时钟状态名。</para>
    ///     <para>Audio clock state name.</para>
    /// </summary>
    internal string ClockState { get; init; } = "None";

    /// <summary>
    ///     <para>软件调度偏差摘要。</para>
    ///     <para>Software scheduling skew summary.</para>
    /// </summary>
    internal M9SyncSummary Sync { get; init; }

    /// <summary>
    ///     <para>环形诊断缓冲与分段耗时汇总。</para>
    ///     <para>Diagnostic ring buffer and timing breakdown summary.</para>
    /// </summary>
    internal M9DiagnosticsSummary? Diagnostics { get; init; }

    /// <summary>
    ///     <para>视频调度队列峰值深度。</para>
    ///     <para>Peak video scheduling queue depth.</para>
    /// </summary>
    internal long PeakVideoQueueDepth { get; init; }

    /// <summary>
    ///     <para>最终视频调度队列深度。</para>
    ///     <para>Final video scheduling queue depth.</para>
    /// </summary>
    internal long FinalVideoQueueDepth { get; init; }

    /// <summary>
    ///     <para>最终视频桥接队列深度。</para>
    ///     <para>Final video bridge queue depth.</para>
    /// </summary>
    internal long FinalVideoBridgeDepth { get; init; }

    /// <summary>
    ///     <para>最终未归还帧引用数。</para>
    ///     <para>Final outstanding frame references.</para>
    /// </summary>
    internal long OutstandingReferences { get; init; }

    /// <summary>
    ///     <para>工作线程是否已退出。</para>
    ///     <para>Whether background workers have exited.</para>
    /// </summary>
    internal bool WorkersExited { get; init; }

    /// <summary>
    ///     <para>FFmpeg 原生对象计数增量。</para>
    ///     <para>Delta of live FFmpeg native objects.</para>
    /// </summary>
    internal long NativeObjectDelta { get; init; }

    /// <summary>
    ///     <para>Vulkan 验证层是否启用。</para>
    ///     <para>Whether Vulkan validation layer was enabled.</para>
    /// </summary>
    internal bool ValidationEnabled { get; init; }

    /// <summary>
    ///     <para>Vulkan 验证层错误计数。</para>
    ///     <para>Vulkan validation error count.</para>
    /// </summary>
    internal long ValidationErrorCount { get; init; }

    /// <summary>
    ///     <para>Vulkan 验证层警告计数。</para>
    ///     <para>Vulkan validation warning count.</para>
    /// </summary>
    internal long ValidationWarningCount { get; init; }

    /// <summary>
    ///     <para>清理故障文本。</para>
    ///     <para>Cleanup fault message.</para>
    /// </summary>
    internal string? CleanupFault { get; init; }

    /// <summary>
    ///     <para>终态类别。</para>
    ///     <para>Terminal outcome kind.</para>
    /// </summary>
    internal M9TerminalKind TerminalKind { get; init; }

    /// <summary>
    ///     <para>最终进程退出码。</para>
    ///     <para>Final process exit code.</para>
    /// </summary>
    internal int ExitCode { get; init; }

    /// <summary>
    ///     <para>失败阶段名称。</para>
    ///     <para>Failure stage name.</para>
    /// </summary>
    internal string? FailureStage { get; init; }

    /// <summary>
    ///     <para>失败原因说明。</para>
    ///     <para>Failure description.</para>
    /// </summary>
    internal string? Failure { get; init; }
}

/// <summary>
///     <para>首帧解码视频的只读元数据摘要。</para>
///     <para>Read-only metadata summary of the first decoded video frame.</para>
/// </summary>
internal readonly record struct M9VideoSummary(
    int Width,
    int Height,
    string PixelFormat,
    int BitDepth,
    string ColorMatrix,
    string ColorPrimaries,
    string ColorTransfer,
    string ColorRange,
    int NominalRateNumerator,
    int NominalRateDenominator,
    int TimeBaseNumerator,
    int TimeBaseDenominator,
    long FirstFrameRawPts);

/// <summary>
///     <para>以零反射 <see cref="Utf8JsonWriter" /> 和 <see cref="FileMode.CreateNew" /> 写出 M9 终态报告（100% NativeAOT 兼容）。</para>
///     <para>Writes the M9 terminal report using reflection-free <see cref="Utf8JsonWriter" /> and <see cref="FileMode.CreateNew" /> for full NativeAOT compatibility.</para>
/// </summary>
internal static class M9ReportWriter
{
    /// <summary>
    ///     <para>独占创建全新 JSON 报告文件，已存在或写入失败时返回假并带出错误信息。</para>
    ///     <para>Exclusively creates a new JSON report file, returning false with an error message on conflict or I/O failure.</para>
    /// </summary>
    internal static bool TryWrite(string path, M9ReportData data, out string? error)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            WriteDocument(json, data);
            json.Flush();
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = $"写入 M9 报告失败：{exception.Message} / Failed to write M9 report: {exception.Message}";
            return false;
        }
    }

    /// <summary>
    ///     <para>按固定分组结构写出完整 JSON 文档。</para>
    ///     <para>Writes the full JSON document in the fixed section layout.</para>
    /// </summary>
    private static void WriteDocument(Utf8JsonWriter json, M9ReportData d)
    {
        json.WriteStartObject();
        WriteInput(json, d);
        WriteTracks(json, d);
        WriteVideo(json, d);
        WriteAudio(json, d);
        WriteTimeline(json, d);
        WritePresentation(json, d);
        WriteOutputAndClock(json, d);
        WriteSync(json, d.Sync);
        WriteDiagnostics(json, d.Diagnostics);
        WriteCleanupAndTerminal(json, d);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出输入与运行参数分组。</para>
    ///     <para>Writes the input and run arguments section.</para>
    /// </summary>
    private static void WriteInput(Utf8JsonWriter json, M9ReportData d)
    {
        json.WriteStartObject("input");
        json.WriteString("path", d.Arguments.InputPath);
        json.WriteNumber("fileBytes", d.InputFileBytes);
        WriteNullableLong(json, "containerDurationUs", d.Tracks?.ContainerDurationInTimeBase);
        json.WriteString("build", d.Build);
        json.WriteStartObject("arguments");
        WriteNullableLong(json, "durationMs", d.Arguments.DurationMs);
        WriteNullableLong(json, "maxFrames", d.Arguments.MaxFrames);
        json.WriteBoolean("muted", d.Arguments.Muted);
        json.WriteString("screen", d.Arguments.ScreenSelector);
        json.WriteBoolean("forceReadback", d.Arguments.ForceReadback);
        json.WriteBoolean("expectShared", d.Arguments.ExpectShared);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出轨道枚举与选轨分组。</para>
    ///     <para>Writes the tracks enumeration and selection section.</para>
    /// </summary>
    private static void WriteTracks(Utf8JsonWriter json, M9ReportData d)
    {
        json.WriteStartObject("tracks");
        json.WriteNumber("selectedVideoIndex", d.Tracks?.SelectedVideoIndex ?? -1);
        json.WriteNumber("selectedAudioIndex", d.SelectedAudioIndex);
        long attachments = 0;
        json.WriteStartArray("streams");
        if (d.Tracks is { } snapshot)
        {
            foreach (MediaTrackInfo track in snapshot.Tracks)
            {
                if (track.Kind == MediaTrackKind.Attachment) attachments++;
                json.WriteStartObject();
                json.WriteNumber("index", track.Index);
                json.WriteString("kind", track.Kind.ToString());
                json.WriteBoolean("isDefault", track.IsDefault);
                json.WriteString("codec", track.CodecName);
                json.WriteNumber("codecId", track.CodecId);
                json.WriteEndObject();
            }
        }
        json.WriteEndArray();
        json.WriteNumber("attachmentCount", attachments);
        WriteRejections(json, "rejectedVideoCandidates", d.Tracks?.RejectedVideoCandidates);
        WriteRejections(json, "rejectedAudioCandidates", d.RejectedAudioCandidates);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出候选流拒绝原因数组。</para>
    ///     <para>Writes a candidate stream rejection array.</para>
    /// </summary>
    private static void WriteRejections(Utf8JsonWriter json, string name, IReadOnlyList<MediaTrackRejection>? rejections)
    {
        json.WriteStartArray(name);
        if (rejections is not null)
        {
            foreach (MediaTrackRejection r in rejections)
            {
                json.WriteStartObject();
                json.WriteNumber("streamIndex", r.StreamIndex);
                json.WriteString("reason", r.Reason.ToString());
                json.WriteString("detail", r.Detail);
                json.WriteEndObject();
            }
        }
        json.WriteEndArray();
    }

    /// <summary>
    ///     <para>写出视频参数分组。</para>
    ///     <para>Writes the video metadata section.</para>
    /// </summary>
    private static void WriteVideo(Utf8JsonWriter json, M9ReportData d)
    {
        json.WriteStartObject("video");
        if (d.Video is { } v)
        {
            json.WriteNumber("width", v.Width);
            json.WriteNumber("height", v.Height);
            json.WriteString("pixelFormat", v.PixelFormat);
            json.WriteNumber("bitDepth", v.BitDepth);
            json.WriteString("colorMatrix", v.ColorMatrix);
            json.WriteString("colorPrimaries", v.ColorPrimaries);
            json.WriteString("colorTransfer", v.ColorTransfer);
            json.WriteString("colorRange", v.ColorRange);
            json.WriteString("nominalRate", $"{v.NominalRateNumerator}/{v.NominalRateDenominator}");
            json.WriteString("timeBase", $"{v.TimeBaseNumerator}/{v.TimeBaseDenominator}");
            json.WriteNumber("firstFrameRawPts", v.FirstFrameRawPts);
        }
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出音频源格式、协商格式、真实转换标志与拒绝原因分组。</para>
    ///     <para>Writes the audio source metadata, negotiated format, conversion booleans and rejection reasons section.</para>
    /// </summary>
    private static void WriteAudio(Utf8JsonWriter json, M9ReportData d)
    {
        json.WriteStartObject("audio");
        string? codec = null;
        if (d.Tracks is { } tracks && d.SelectedAudioIndex >= 0)
        {
            foreach (MediaTrackInfo t in tracks.Tracks)
            {
                if (t.Index == d.SelectedAudioIndex)
                {
                    codec = t.CodecName;
                    break;
                }
            }
        }
        json.WriteNumber("selectedStreamIndex", d.SelectedAudioIndex);
        json.WriteString("sourceCodec", codec);
        WriteNullableLong(json, "sourceSampleRate", d.AudioSource?.SampleRate);
        WriteNullableLong(json, "sourceChannels", d.AudioSource?.Channels);
        json.WriteString("sourceChannelLayout", d.AudioSource?.ChannelLayout);
        json.WriteString("sourceSampleFormat", d.AudioSource?.SampleFormat);
        WriteNullableBool(json, "sourceIsPlanar", d.AudioSource?.IsPlanar);
        WriteNullableBool(json, "sourceIsInterleaved", d.AudioSource?.IsPlanar is { } isPlanar ? !isPlanar : null);
        WriteAudioFormat(json, "requestedFormat", d.RequestedAudioFormat);
        if (d.NegotiatedAudioFormat is { } negotiated) WriteAudioFormat(json, "negotiatedFormat", negotiated);
        else json.WriteNull("negotiatedFormat");
        WriteNullableBool(json, "sampleRateConverted", d.SampleRateConverted);
        WriteNullableBool(json, "channelDownmixedOrConverted", d.ChannelDownmixedOrConverted);
        WriteNullableBool(json, "sampleFormatConverted", d.SampleFormatConverted);
        WriteNullableBool(json, "planarToInterleavedConverted", d.PlanarToInterleavedConverted);
        json.WriteNumber("audioFormatChangeCount", d.AudioFormatChangeCount);
        json.WriteNumber("audioTimestampReanchorCount", d.AudioTimestampReanchorCount);
        WriteNullableDouble(json, "audioMaxTimestampResidualMs", d.AudioMaxTimestampResidualMs);
        json.WriteNumber("audioInsertedSilenceFrames", d.AudioInsertedSilenceFrames);
        json.WriteNumber("audioSkippedOverlapFrames", d.AudioSkippedOverlapFrames);
        WriteNullableLong(json, "firstAudioBlockTicks", d.FirstAudioBlockTicks);
        WriteRejections(json, "rejectedAudioReasons", d.RejectedAudioCandidates);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出时间线里程碑分组。</para>
    ///     <para>Writes the timeline milestones section.</para>
    /// </summary>
    private static void WriteTimeline(Utf8JsonWriter json, M9ReportData d)
    {
        json.WriteStartObject("timeline");
        WriteNullableLong(json, "originTicks", d.OriginTicks);
        json.WriteBoolean("originEstimated", d.OriginEstimated);
        json.WriteString("originDiagnostic", d.OriginDiagnostic);
        json.WriteNumber("earlierPtsAfterStartCount", d.EarlierPtsAfterStartCount);
        json.WriteString("originCommitReason", d.OriginCommitReason.ToString());
        json.WriteNumber("stagedVideoFramesAtCommit", d.StagedVideoFramesAtCommit);
        json.WriteNumber("stagedAudioBlocksAtCommit", d.StagedAudioBlocksAtCommit);
        json.WriteBoolean("videoPtsObservedAtCommit", d.VideoPtsObservedAtCommit);
        json.WriteBoolean("audioPtsObservedAtCommit", d.AudioPtsObservedAtCommit);
        json.WriteBoolean("originVerifiedAfterStartup", d.OriginVerifiedAfterStartup);
        WriteNullableLong(json, "firstFrameRelativeTicks", d.FirstFrameRelativeTicks);
        WriteNullableLong(json, "firstAudioRelativeTicks", d.FirstAudioRelativeTicks);
        WriteNullableLong(json, "firstPresentedAtMs", d.FirstPresentedAtMs);
        json.WriteNumber("effectivePlayingMs", d.EffectivePlayingMs);
        WriteNullableLong(json, "audioEofAtMs", d.AudioEofAtMs);
        WriteNullableLong(json, "videoEofAtMs", d.VideoEofAtMs);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出呈现交付分组。</para>
    ///     <para>Writes the presentation delivery section.</para>
    /// </summary>
    private static void WritePresentation(Utf8JsonWriter json, M9ReportData d)
    {
        json.WriteStartObject("presentation");
        json.WriteString("selectedScreen", d.Arguments.ScreenSelector);
        json.WriteString("actualScreenBounds", d.ActualScreenBounds);
        WriteNullableDouble(json, "actualScreenScale", d.ActualScreenScale);
        json.WriteString("path", d.PresentationPath);
        WriteNullableDouble(json, "requestedRenderIntervalMs", d.RequestedRenderIntervalMs > 0 ? d.RequestedRenderIntervalMs : null);
        json.WriteNumber("submittedFrames", d.SubmittedFrames);
        json.WriteNumber("confirmedFrames", d.ConfirmedFrames);
        json.WriteNumber("sharedFrames", d.SharedFrames);
        json.WriteNumber("readbackFrames", d.ReadbackFrames);
        json.WriteNumber("lateSkippedFrames", d.LateSkippedFrames);
        json.WriteNumber("rejectedFrames", d.RejectedFrames);
        json.WriteNumber("gpuRejectedFrames", d.GpuRejectedFrames);
        json.WriteNumber("lastConfirmedFrameIndex", d.LastConfirmedFrameIndex);
        json.WriteNumber("suspensions", d.Suspensions);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出音频输出与时钟快照分组。</para>
    ///     <para>Writes the audio output and clock snapshot sections.</para>
    /// </summary>
    private static void WriteOutputAndClock(Utf8JsonWriter json, M9ReportData d)
    {
        WasapiOutputDiagnostics o = d.Output ?? default;
        json.WriteStartObject("output");
        json.WriteNumber("openCount", o.OpenCount);
        json.WriteNumber("closeCount", o.CloseCount);
        json.WriteNumber("generation", o.Generation);
        json.WriteNumber("acceptedFrames", o.AcceptedFrames);
        json.WriteNumber("consumedFrames", o.ConsumedFrames);
        json.WriteNumber("nativeSubmittedFrames", o.NativeSubmittedFrames);
        json.WriteNumber("devicePosition", o.LastSnapshot.Position);
        json.WriteNumber("confirmedContentFrames", d.ConfirmedContentFrames);
        json.WriteNumber("underrunFrames", o.UnderrunFrames);
        json.WriteBoolean("started", o.Started);
        json.WriteString("gracefulStopOutcome", o.GracefulStopOutcome.ToString());
        json.WriteString("failureKind", o.FailureKind.ToString());
        json.WriteString("lastError", o.LastError);
        json.WriteNumber("routeRecoveryCount", d.RouteRecoveryCount);
        json.WriteString("lastRouteReason", d.LastRouteReason);
        WriteNullableLong(json, "lastRouteHResult", d.LastRouteHResult);
        json.WriteString("routeFailureDetail", d.RouteFailureDetail);
        json.WriteEndObject();

        json.WriteStartObject("clock");
        json.WriteString("state", d.ClockState);
        json.WriteString("source", o.LastSnapshot.Source);
        json.WriteNumber("frequency", o.LastSnapshot.Frequency);
        json.WriteString("reliability", o.LastSnapshot.Reliability.ToString());
        json.WriteBoolean("isValid", o.LastSnapshot.IsValid);
        json.WriteNumber("sampledAtClockTicks", o.LastSnapshot.SampledAtClockTicks);
        json.WriteNumber("estimatedLatencyMs", o.LastSnapshot.EstimatedLatency.TotalMilliseconds);
        json.WriteBoolean("downstreamLatencyDeducted", o.LastSnapshot.DownstreamLatencyDeducted);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出有界软件调度偏差统计分组。</para>
    ///     <para>Writes the bounded software scheduling skew section.</para>
    /// </summary>
    private static void WriteSync(Utf8JsonWriter json, M9SyncSummary s)
    {
        json.WriteStartObject("sync");
        json.WriteString("measurementKind", "software_scheduling_skew");
        json.WriteString("definition", "audioMediaTimeMs - videoTargetMediaTimeMs (positive means video late; not physical A/V offset)");
        json.WriteString("driftDefinition", "lastMinuteMedianMs - firstMinuteMedianMs (1 ms bounded histogram median)");
        json.WriteNumber("histogramQuantizationMs", s.HistogramQuantizationMs);
        json.WriteNumber("validSamples", s.ValidSamples);
        WriteNullableDouble(json, "signedMedianMs", s.SignedMedianMs);
        WriteNullableDouble(json, "absP95Ms", s.AbsP95Ms);
        WriteNullableDouble(json, "absMaxMs", s.AbsMaxMs);
        WriteNullableDouble(json, "minMs", s.MinMs);
        WriteNullableDouble(json, "maxMs", s.MaxMs);
        WriteNullableDouble(json, "firstMinuteMedianMs", s.FirstMinuteMedianMs);
        WriteNullableDouble(json, "lastMinuteMedianMs", s.LastMinuteMedianMs);
        WriteNullableDouble(json, "driftMs", s.DriftMs);
        json.WriteNumber("overflowLowCount", s.OverflowLowCount);
        json.WriteNumber("overflowHighCount", s.OverflowHighCount);
        json.WriteBoolean("overflowTruncated", s.OverflowTruncated);
        json.WriteNumber("prebufferOrWaitingSamples", s.PrebufferOrWaitingSamples);
        json.WriteNumber("pausedSamples", s.PausedSamples);
        json.WriteNumber("invalidClockSamples", s.InvalidClockSamples);
        json.WriteNumber("monotonicHandoffSamples", s.MonotonicHandoffSamples);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出环形诊断分段统计、最大偏差快照与末段事件序列。</para>
    ///     <para>Writes diagnostic breakdown metrics, peak skew snapshot and trailing event ring.</para>
    /// </summary>
    private static void WriteDiagnostics(Utf8JsonWriter json, M9DiagnosticsSummary? diag)
    {
        json.WriteStartObject("diagnostics");
        if (diag is { } d)
        {
            json.WriteNumber("ringCapacity", d.RingCapacity);
            json.WriteNumber("totalEvents", d.TotalEvents);
            WriteMetric(json, "dueToSubmit", d.DueToSubmit);
            WriteMetric(json, "submitToDelivered", d.SubmitToDelivered);
            WriteMetric(json, "tickGap", d.TickGap);
            WriteMetric(json, "renderTimerGap", d.RenderTimerGap);
            WriteMetric(json, "audioQuery", d.AudioQuery);
            if (d.MaxSkew is { } peak)
            {
                json.WriteStartObject("maxSkewSnapshot");
                json.WriteNumber("frameIndex", peak.FrameIndex);
                json.WriteNumber("atMs", peak.AtMs);
                WriteNullableDouble(json, "deliveredSkewMs", peak.DeliveredSkewMs);
                WriteNullableDouble(json, "dueToSubmitMs", peak.DueToSubmitMs);
                WriteNullableDouble(json, "submitToDeliveredMs", peak.SubmitToDeliveredMs);
                WriteNullableDouble(json, "tickGapMs", peak.TickGapMs);
                WriteNullableDouble(json, "audioQueryMs", peak.AudioQueryMs);
                json.WriteNumber("lateSkippedTotal", peak.LateSkippedTotal);
                json.WriteEndObject();
            }
            else json.WriteNull("maxSkewSnapshot");

            json.WriteStartArray("tailEvents");
            foreach (M9DiagEvent ev in d.TailEvents)
            {
                json.WriteStartObject();
                json.WriteNumber("monotonicTicks", ev.MonotonicTicks);
                json.WriteString("kind", ev.EventKind.ToString());
                json.WriteNumber("frameIndex", ev.FrameIndex);
                WriteNullableLong(json, "rawPts", ev.RawPts);
                WriteNullableLong(json, "normalizedStartTicks", ev.NormalizedStartTicks);
                WriteNullableLong(json, "audioMediaTicks", ev.AudioMediaTicks);
                WriteNullableDouble(json, "tickGapMs", ev.TickGapMs);
                WriteNullableDouble(json, "dueToSubmitMs", ev.DueToSubmitMs);
                WriteNullableDouble(json, "submitToDeliveredMs", ev.SubmitToDeliveredMs);
                WriteNullableDouble(json, "deliveredSkewMs", ev.DeliveredSkewMs);
                WriteNullableDouble(json, "audioQueryMs", ev.AudioQueryMs);
                json.WriteNumber("lateSkippedDelta", ev.LateSkippedDelta);
                json.WriteString("presentationPath", ev.PresentationPath.ToString());
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出单个分段耗时汇总对象。</para>
    ///     <para>Writes a single timing breakdown metric summary object.</para>
    /// </summary>
    private static void WriteMetric(Utf8JsonWriter json, string name, M9MetricSummary m)
    {
        json.WriteStartObject(name);
        json.WriteNumber("count", m.Count);
        WriteNullableDouble(json, "medianMs", m.MedianMs);
        WriteNullableDouble(json, "p95Ms", m.P95Ms);
        WriteNullableDouble(json, "maxMs", m.MaxMs);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出清理与终态分组。</para>
    ///     <para>Writes the cleanup and terminal outcome sections.</para>
    /// </summary>
    private static void WriteCleanupAndTerminal(Utf8JsonWriter json, M9ReportData d)
    {
        json.WriteStartObject("cleanup");
        json.WriteNumber("peakVideoQueueDepth", d.PeakVideoQueueDepth);
        json.WriteNumber("finalVideoQueueDepth", d.FinalVideoQueueDepth);
        json.WriteNumber("finalVideoBridgeDepth", d.FinalVideoBridgeDepth);
        json.WriteNumber("outstandingReferences", d.OutstandingReferences);
        json.WriteBoolean("workersExited", d.WorkersExited);
        json.WriteNumber("nativeObjectDelta", d.NativeObjectDelta);
        json.WriteBoolean("validationEnabled", d.ValidationEnabled);
        json.WriteNumber("validationErrorCount", d.ValidationErrorCount);
        json.WriteNumber("validationWarningCount", d.ValidationWarningCount);
        json.WriteString("cleanupFault", d.CleanupFault);
        json.WriteEndObject();

        json.WriteStartObject("terminal");
        json.WriteString("kind", d.TerminalKind.ToString());
        json.WriteNumber("exitCode", d.ExitCode);
        json.WriteString("failureStage", d.FailureStage);
        json.WriteString("failure", d.Failure);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出音频格式对象。</para>
    ///     <para>Writes an AudioFormat object.</para>
    /// </summary>
    private static void WriteAudioFormat(Utf8JsonWriter json, string name, AudioFormat format)
    {
        json.WriteStartObject(name);
        json.WriteNumber("sampleRate", format.SampleRate);
        json.WriteNumber("channels", format.Channels);
        json.WriteString("channelLayout", format.ChannelLayout.ToString());
        json.WriteString("sampleFormat", format.SampleFormat.ToString());
        json.WriteBoolean("isInterleaved", format.IsInterleaved);
        json.WriteEndObject();
    }

    /// <summary>
    ///     <para>写出可空 64 位整数。</para>
    ///     <para>Writes a nullable 64-bit integer.</para>
    /// </summary>
    private static void WriteNullableLong(Utf8JsonWriter json, string name, long? value)
    {
        if (value.HasValue) json.WriteNumber(name, value.Value);
        else json.WriteNull(name);
    }

    /// <summary>
    ///     <para>写出可空布尔值。</para>
    ///     <para>Writes a nullable boolean.</para>
    /// </summary>
    private static void WriteNullableBool(Utf8JsonWriter json, string name, bool? value)
    {
        if (value.HasValue) json.WriteBoolean(name, value.Value);
        else json.WriteNull(name);
    }

    /// <summary>
    ///     <para>写出可空有限浮点数。</para>
    ///     <para>Writes a nullable finite double.</para>
    /// </summary>
    private static void WriteNullableDouble(Utf8JsonWriter json, string name, double? value)
    {
        if (value is { } v && double.IsFinite(v)) json.WriteNumber(name, v);
        else json.WriteNull(name);
    }
}
