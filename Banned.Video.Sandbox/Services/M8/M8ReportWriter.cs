using Banned.Video.FFmpeg.Models;
using Banned.Video.Playback.Models;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Banned.Video.Sandbox.Services.M8;

/// <summary>
///     <para>用源生成的 JSON 元数据写入普通报告段，单独处理定制格式。</para>
///     <para>Writes standard sections using generated JSON metadata and handles custom formats separately.</para>
/// </summary>
internal static class M8ReportWriter
{
    private const string TimestampFormat = "O";

    // 报告只落盘为 JSON 文件、不嵌入 HTML，因此用宽松编码，使中文等非 ASCII 字符保持可读。
    private static readonly JsonWriterOptions Options = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    ///     <para>把报告写到一个新文件：目录不存在则创建；文件以 <see cref="FileMode.CreateNew" /> 打开，已存在即失败，绝不覆盖。</para>
    ///     <para>Writes the report to a new file: a missing directory is created; the file is opened with <see cref="FileMode.CreateNew" />, so an existing file makes it fail and is never overwritten.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         写入中途失败（例如磁盘已满）时可能留下不完整的文件，本方法不清理它：残留文件无法解析，不会被误读为通过，
    ///         同一路径的下一次运行会因「报告已存在」被拒绝。参数校验阶段的目录可写性判定不创建探针文件，
    ///         访问控制层面的拒写只会在这里以失败的形式出现。
    ///     </para>
    ///     <para>
    ///         A failure part way through (a full disk, for example) may leave an incomplete file, which this method does not clean up:
    ///         a leftover file does not parse and cannot be mistaken for a pass, and the next run on the same path is rejected as
    ///         "report already exists". The directory writability check of argument validation creates no probe file, so an
    ///         access-control denial surfaces only here, as a failure.
    ///     </para>
    /// </remarks>
    /// <param name="path">
    ///     <para>报告文件路径。</para>
    ///     <para>Report file path.</para>
    /// </param>
    /// <param name="report">
    ///     <para>待写出的报告。</para>
    ///     <para>Report to write.</para>
    /// </param>
    /// <param name="error">
    ///     <para>失败原因，成功时为 null。</para>
    ///     <para>Failure reason, or null on success.</para>
    /// </param>
    /// <returns>
    ///     <para>写出完整并落盘时为 true。</para>
    ///     <para>True when the report was written completely and flushed to disk.</para>
    /// </returns>
    internal static bool TryWrite(string path, M8Report report, out string? error)
    {
        ArgumentNullException.ThrowIfNull(report);
        string fullPath = path;
        try
        {
            fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using (var writer = new Utf8JsonWriter(stream, Options))
            {
                Write(writer, report);
            }

            stream.Flush(flushToDisk: true);
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
                                              InvalidOperationException or JsonException or OverflowException)
        {
            error = $"报告写入失败，未清理残留文件：{fullPath}：{exception.Message} / Writing the report failed and leftovers were not cleaned up: {fullPath}: {exception.Message}";
            return false;
        }
    }

    /// <summary>
    ///     <para>把报告的每一段显式写入 JSON 写入器；段属性为 null 时写出 JSON null，逐帧记录中的色彩、HDR 与回读结果只在携带时出现。</para>
    ///     <para>Writes every section of the report explicitly to the JSON writer; a null section property is written as JSON null, and the color, HDR and read-back result of a frame record appear only when carried.</para>
    /// </summary>
    /// <param name="writer">
    ///     <para>尚未位于对象内部的 JSON 写入器。</para>
    ///     <para>A JSON writer that is not already inside an object.</para>
    /// </param>
    /// <param name="report">
    ///     <para>待写出的报告。</para>
    ///     <para>Report to write.</para>
    /// </param>
    internal static void Write(Utf8JsonWriter writer, M8Report report)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(report);

        writer.WriteStartObject();
        writer.WriteString("schema", M8Report.Schema);
        writer.WriteString("runId", report.RunId);
        writer.WriteString("timestampUtc", report.TimestampUtc.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture));
        writer.WriteString("mode", report.Mode);
        M8JsonContext json = M8JsonContext.Default;
        WriteSection(writer, "build", report.Build, json.M8BuildInfo);
        WriteSection(writer, "arguments", report.Arguments, json.M8ArgumentsSection);
        WriteSection(writer, "libraries", report.Libraries, json.Libraries);
        writer.WriteString("librariesError", report.LibrariesError);
        WriteSection(writer, "input", report.Input, json.M8InputSection);
        WriteSection(writer, "videoTrack", report.VideoTrack, json.M8VideoTrackSection);
        WriteFrames(writer, report.Frames);
        WriteSection(writer, "summary", report.Summary, json.M8DecodeSummary);
        WriteSection(writer, "gpu", report.Gpu, json.M8GpuSection);
        WritePlayback(writer, report.Playback);
        WriteSection(writer, "readbackSummary", report.Readback, json.M8ReadbackSummary);
        WriteSection(writer, "layout", report.Layout, json.M8LayoutSection);
        WriteReference(writer, report.Reference);
        WriteSection(writer, "paddedStridePass", report.PaddedStridePass, json.M8PaddedStrideSection);
        WriteChecks(writer, report.Checks);
        writer.WritePropertyName("outcome");
        writer.WriteStartObject();
        writer.WriteString("status", report.Status);
        writer.WriteNumber("exitCode", report.ExitCode);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>
    ///     <para>按源生成契约写入报告段，缺失段保留为 null。</para>
    ///     <para>Writes a section using generated metadata, preserving missing sections as null.</para>
    /// </summary>
    private static void WriteSection<T>(Utf8JsonWriter writer, string name, T? section, JsonTypeInfo<T> typeInfo) where T : class
    {
        writer.WritePropertyName(name);
        if (section is null) writer.WriteNullValue();
        else JsonSerializer.Serialize(writer, section, typeInfo);
    }

    private static void WriteFrames(Utf8JsonWriter writer, M8FrameLog frames)
    {
        IReadOnlyList<M8FrameRecord> records = frames.Records;
        writer.WritePropertyName("frames");
        writer.WriteStartObject();
        writer.WriteNumber("total", frames.TotalCount);
        writer.WriteNumber("kept", records.Count);
        writer.WriteNumber("omitted", frames.OmittedCount);
        writer.WriteNumber("maxKept", M8FrameLog.MaxKeptRecords);
        writer.WritePropertyName("records");
        writer.WriteStartArray();
        foreach (M8FrameRecord record in records)
        {
            writer.WriteStartObject();
            writer.WriteNumber("index", record.Index);
            WriteNumber(writer, "rawPts", record.RawPts);
            writer.WritePropertyName("timeBase");
            JsonSerializer.Serialize(writer, record.TimeBase, M8JsonContext.Default.M8Ratio);
            WriteNumber(writer, "ptsTicks", record.PtsTicks);
            writer.WriteString("ptsMs", record.PtsMs);
            WriteNumber(writer, "durationInTimeBase", record.DurationInTimeBase);
            WriteNumber(writer, "durationTicks", record.DurationTicks);
            writer.WriteString("hash", record.Hash);
            writer.WriteNumber("lengthBytes", record.LengthBytes);
            writer.WriteNumber("width", record.Width);
            writer.WriteNumber("height", record.Height);
            writer.WriteString("pixelFormat", record.PixelFormat);
            if (record.Color is { } color)
            {
                writer.WritePropertyName("color");
                JsonSerializer.Serialize(writer, color, M8JsonContext.Default.MediaColorInfo);
            }

            if (record.Hdr is { } hdr) WriteFrameHdr(writer, hdr);
            if (record.RendererPeakBasis is { } peakBasis) writer.WriteString("rendererPeakBasis", peakBasis);

            writer.WriteString("diagnostic", record.Diagnostic);
            if (record.Readback is { } readback) WriteFrameReadback(writer, readback);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    ///     <para>记录帧 HDR 静态元数据以及有效峰值字段的来源。</para>
    ///     <para>Writes frame HDR static metadata and the provenance of the effective peak fields.</para>
    /// </summary>
    private static void WriteFrameHdr(Utf8JsonWriter writer, MediaHdrMetadata hdr)
    {
        writer.WriteStartObject("hdr");
        WriteNumber(writer, "masteringDisplayMaxLuminance", (double)hdr.MasteringDisplayMaxLuminance);
        WriteNumber(writer, "masteringDisplayMinLuminance", (double)hdr.MasteringDisplayMinLuminance);
        WriteNumber(writer, "maxContentLightLevel", (double)hdr.MaxContentLightLevel);
        WriteNumber(writer, "maxFrameAverageLightLevel", (double)hdr.MaxFrameAverageLightLevel);
        writer.WriteString("masteringDisplayMaxLuminanceSource", hdr.MasteringDisplayMaxLuminanceSource.ToString());
        writer.WriteString("maxContentLightLevelSource", hdr.MaxContentLightLevelSource.ToString());
        writer.WriteEndObject();
    }

    // 回读结果只在 readback 模式的报告里出现；decode 报告的逐帧记录保持原样。
    private static void WriteFrameReadback(Utf8JsonWriter writer, M8ReadbackInfo readback)
    {
        writer.WriteBoolean("readback", readback.Copied);
        writer.WriteString("bgraSha256", readback.BgraSha256);
        WriteNumber(writer, "hotPathAllocatedBytes", readback.HotPathAllocatedBytes);
        if (readback.HotPathAllocatedBytes is not null) writer.WriteBoolean("hotPathMeasured", readback.HotPathMeasured);
        WriteNumber(writer, "copyAllocatedBytes", readback.CopyAllocatedBytes);
        WriteNumber(writer, "submitToCopyLatencyMs", readback.SubmitToCopyLatencyMs);
        // 该帧的命名检查与报告级检查项同形：名称、结论、明细，以及未运行是否判为失败。
        if (readback.Checks is not null) WriteChecks(writer, readback.Checks);
        else writer.WriteNull("checks");

        WriteSection(writer, "samples", readback.Samples, M8JsonContext.Default.Samples);
    }

    private static void WriteChecks(Utf8JsonWriter writer, IReadOnlyList<M8Check> checks)
    {
        writer.WritePropertyName("checks");
        writer.WriteStartArray();
        foreach (M8Check check in checks)
        {
            writer.WriteStartObject();
            writer.WriteString("name", check.Name);
            writer.WriteString("status", StatusText(check.Status));
            writer.WriteString("detail", check.Detail);
            writer.WriteBoolean("notRunIsFailure", check.NotRunIsFailure);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WritePlayback(Utf8JsonWriter writer, M8PlaybackSection? playback)
    {
        writer.WritePropertyName("playback");
        if (playback is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("state", playback.State);
        writer.WriteNumber("sessionId", playback.SessionId);
        writer.WriteString("clock", playback.Clock);
        writer.WriteNumber("capacity", playback.Capacity);
        writer.WriteString("note", playback.Note);
        writer.WritePropertyName("statistics");
        WriteStatistics(writer, playback.Statistics);
        writer.WriteEndObject();
    }

    // PlaybackStatistics 的全部字段逐个显式写出，不做反射序列化。
    private static void WriteStatistics(Utf8JsonWriter writer, in PlaybackStatistics statistics)
    {
        writer.WriteStartObject();
        writer.WriteNumber("framesRead", statistics.FramesRead);
        writer.WriteNumber("framesEnqueued", statistics.FramesEnqueued);
        writer.WriteNumber("lateSkippedFrames", statistics.LateSkippedFrames);
        writer.WriteNumber("rejectedFrames", statistics.RejectedFrames);
        writer.WriteNumber("unpresentedReplacedFrames", statistics.UnpresentedReplacedFrames);
        writer.WriteNumber("submittedFrames", statistics.SubmittedFrames);
        writer.WriteNumber("presentedFrames", statistics.PresentedFrames);
        writer.WriteNumber("readbackFrames", statistics.ReadbackFrames);
        writer.WriteNumber("queueDepth", statistics.QueueDepth);
        writer.WriteNumber("peakQueueDepth", statistics.PeakQueueDepth);
        writer.WriteNumber("queueCapacity", statistics.QueueCapacity);
        writer.WriteNumber("outstandingReferences", statistics.OutstandingReferences);
        writer.WriteNumber("producerHeldReferences", statistics.ProducerHeldReferences);
        writer.WriteNumber("consumerHeldReferences", statistics.ConsumerHeldReferences);
        writer.WriteNumber("peakHeldBytes", statistics.PeakHeldBytes);
        writer.WriteNumber("missingTimestampsLastDuration", statistics.MissingTimestampsLastDuration);
        writer.WriteNumber("missingTimestampsNominalRate", statistics.MissingTimestampsNominalRate);
        writer.WriteNumber("duplicateTimestamps", statistics.DuplicateTimestamps);
        writer.WriteNumber("regressedTimestamps", statistics.RegressedTimestamps);
        writer.WriteNumber("staleNotifications", statistics.StaleNotifications);
        writer.WriteBoolean("producerCompleted", statistics.ProducerCompleted);
        writer.WriteNumber("lastFrameIndex", statistics.LastFrameIndex);
        writer.WriteBoolean("lastFrameSubmitted", statistics.LastFrameSubmitted);
        writer.WriteBoolean("lastFrameConfirmed", statistics.LastFrameConfirmed);
        writer.WriteNumber("endHoldUntilTicks", statistics.EndHoldUntilTicks);
        writer.WriteString("fault", statistics.Fault is { } fault ? $"{fault.Stage}: {fault.Message}" : null);
        writer.WriteString("cleanupFault", statistics.CleanupFault is { } cleanupFault ? $"{cleanupFault.Stage}: {cleanupFault.Message}" : null);
        writer.WriteNumber("terminalNotifications", statistics.TerminalNotifications);
        writer.WriteNumber("waitingProducers", statistics.WaitingProducers);
        writer.WriteEndObject();
    }

    private static void WriteReference(Utf8JsonWriter writer, M8ReferenceSection? reference)
    {
        writer.WritePropertyName("reference");
        if (reference is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("sampleId", reference.SampleId);
        writer.WriteString("source", reference.Source);
        WriteSection(writer, "colorFieldsUsed", reference.ColorFieldsUsed, M8JsonContext.Default.M8SampleColor);
        WriteNumber(writer, "bitDepth", reference.BitDepth);
        WriteNumber(writer, "sourcePeakNits", reference.SourcePeakNits);
        WriteNumber(writer, "targetPeakNits", reference.TargetPeakNits);
        writer.WriteString("chain", reference.Chain);
        writer.WritePropertyName("tolerance");
        writer.WriteStartObject();
        writer.WriteNumber("channelCodes", reference.ChannelCodes);
        writer.WriteNumber("layoutPixels", reference.LayoutPixels);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteNumber(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteNumber(name, value.Value);
    }

    private static void WriteNumber(Utf8JsonWriter writer, string name, double? value)
    {
        if (value is { } number && double.IsFinite(number)) writer.WriteNumber(name, number);
        else writer.WriteNull(name);
    }

    private static string StatusText(M8CheckStatus status) => status switch
    {
        M8CheckStatus.Pass => M8Report.PassStatus,
        M8CheckStatus.Fail => M8Report.FailStatus,
        _ => "notRun",
    };
}

/// <summary>
///     <para>生成报告段及其嵌套模型的 JSON 元数据。</para>
///     <para>Generates JSON metadata for report sections and their nested models.</para>
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             UseStringEnumConverter = true,
                             GenerationMode = JsonSourceGenerationMode.Metadata,
                             Converters = new[] { typeof(M8FloatConverter), typeof(M8DoubleConverter) })]
[JsonSerializable(typeof(M8BuildInfo))]
[JsonSerializable(typeof(M8ArgumentsSection))]
[JsonSerializable(typeof(M8InputSection))]
[JsonSerializable(typeof(M8VideoTrackSection))]
[JsonSerializable(typeof(M8DecodeSummary))]
[JsonSerializable(typeof(M8GpuSection))]
[JsonSerializable(typeof(M8ReadbackSummary))]
[JsonSerializable(typeof(M8LayoutSection))]
[JsonSerializable(typeof(M8PaddedStrideSection))]
[JsonSerializable(typeof(M8SampleColor))]
[JsonSerializable(typeof(MediaColorInfo))]
[JsonSerializable(typeof(M8Ratio))]
[JsonSerializable(typeof(IReadOnlyList<M8LibraryInfo>), TypeInfoPropertyName = "Libraries")]
[JsonSerializable(typeof(IReadOnlyList<M8SampleResult>), TypeInfoPropertyName = "Samples")]
internal sealed partial class M8JsonContext : JsonSerializerContext
{
}

/// <summary>
///     <para>按十进制写出亮度，非有限值写为 null。</para>
///     <para>Writes luminance as decimal and nonfinite values as null.</para>
/// </summary>
internal sealed class M8FloatConverter : JsonConverter<float>
{
    /// <inheritdoc />
    public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetSingle();

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
    {
        if (float.IsFinite(value)) writer.WriteNumberValue((decimal)value);
        else writer.WriteNullValue();
    }
}

/// <summary>
///     <para>将非有限测量值写为 null。</para>
///     <para>Writes nonfinite measurements as null.</para>
/// </summary>
internal sealed class M8DoubleConverter : JsonConverter<double>
{
    /// <inheritdoc />
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDouble();

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
    {
        if (double.IsFinite(value)) writer.WriteNumberValue(value);
        else writer.WriteNullValue();
    }
}
