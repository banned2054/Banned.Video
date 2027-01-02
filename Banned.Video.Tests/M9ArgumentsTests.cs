using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M9;
using Banned.Video.Sandbox.Services.M9.Windows;
using Banned.Video.Sandbox.Utils;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Banned.Video.Tests;

/// <summary>
///     <para>M9 桌面有声播放 CLI 参数解析、有界同步统计、退出码策略与 JSON 报告的纯离线单元测试。</para>
///     <para>Pure offline unit tests for M9 desktop playback CLI parsing, bounded sync statistics, exit-code policy and JSON reporting.</para>
/// </summary>
[TestFixture]
public sealed class M9ArgumentsTests
{
    private string _tempDir = null!;

    /// <summary>
    ///     <para>为每个测试建立隔离的临时目录。</para>
    ///     <para>Creates an isolated temporary directory for each test.</para>
    /// </summary>
    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "BannedVideo_M9Args_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>
    ///     <para>清理临时目录。</para>
    ///     <para>Cleans up the temporary directory.</para>
    /// </summary>
    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    /// <summary>
    ///     <para>验证 <see cref="M9Arguments.IsRequested" /> 仅匹配 <c>--m9-play</c> 而不误匹配 <c>--m9-wasapi-silent</c> 或 <c>--m8*</c>。</para>
    ///     <para>Verifies <see cref="M9Arguments.IsRequested" /> matches only <c>--m9-play</c> and not <c>--m9-wasapi-silent</c> or <c>--m8*</c>.</para>
    /// </summary>
    [Test]
    public void IsRequested_DistinguishesM9PlayFromOtherModes()
    {
        Assert.That(M9Arguments.IsRequested(["--m9-play"]), Is.True);
        Assert.That(M9Arguments.IsRequested(["--M9-PLAY", "--input", "a.mkv"]), Is.True);
        Assert.That(M9Arguments.IsRequested(["--m9-play=bad"]), Is.True);
        Assert.That(M9Arguments.IsRequested(["--m9-wasapi-silent"]), Is.False);
        Assert.That(M9Arguments.IsRequested(["--m8-smoke"]), Is.False);
        Assert.That(M9Arguments.IsRequested([]), Is.False);
    }

    /// <summary>
    ///     <para>验证合法参数支持空格与 <c>=值</c> 两种写法、开关忽略大小写并保留路径原始大小写。</para>
    ///     <para>Verifies valid arguments accept both space and <c>=value</c> forms, ignore switch case and preserve path casing.</para>
    /// </summary>
    [Test]
    public void Parse_ValidSpaceAndEqualsForms_PreservesPathCasing()
    {
        M9ArgumentResult result = M9Arguments.Parse([
            "--M9-PLAY",
            "--Input", @"C:\Media\CaseSensitive\Clip.MKV",
            @"--report=C:\Out\RunReport.JSON",
            "--DURATION-MS=15000",
            "--max-frames", "360",
            "--Muted",
            "--screen=primary",
            "--expect-shared"
        ]);

        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Arguments, Is.Not.Null);
        Assert.That(result.Arguments!.InputPath, Is.EqualTo(@"C:\Media\CaseSensitive\Clip.MKV"));
        Assert.That(result.Arguments.ReportPath, Is.EqualTo(@"C:\Out\RunReport.JSON"));
        Assert.That(result.Arguments.DurationMs, Is.EqualTo(15000L));
        Assert.That(result.Arguments.MaxFrames, Is.EqualTo(360L));
        Assert.That(result.Arguments.Muted, Is.True);
        Assert.That(result.Arguments.ScreenSelector, Is.EqualTo("primary"));
        Assert.That(result.Arguments.ForceReadback, Is.False);
        Assert.That(result.Arguments.ExpectShared, Is.True);
    }

    /// <summary>
    ///     <para>验证 <c>--m9-play</c> 与 <c>--m8*</c>、<c>--selftest*</c>、<c>--hook*</c>、<c>--m9-wasapi-silent</c> 严格互斥。</para>
    ///     <para>Verifies <c>--m9-play</c> is strictly mutually exclusive with <c>--m8*</c>, <c>--selftest*</c>, <c>--hook*</c> and <c>--m9-wasapi-silent</c>.</para>
    /// </summary>
    [TestCase("--m8-smoke")]
    [TestCase("--selftest")]
    [TestCase("--hook=test.glsl")]
    [TestCase("--m9-wasapi-silent")]
    public void Parse_ConflictingModes_Rejected(string conflicting)
    {
        M9ArgumentResult result = M9Arguments.Parse([
            "--m9-play",
            "--input", "a.mkv",
            "--report", "r.json",
            conflicting
        ]);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Error.Kind, Is.EqualTo(M9ArgumentErrorKind.ConflictingMode));
    }

    /// <summary>
    ///     <para>验证互斥开关、缺必填项、非法数值、重复开关、未知开关、位置参数与标志附值均被拒绝。</para>
    ///     <para>Verifies mutually exclusive flags, missing required options, invalid numbers, duplicates, unknown switches, positional args and flag values are rejected.</para>
    /// </summary>
    [Test]
    public void Parse_InvalidCombinations_RejectedWithExpectedKind()
    {
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "a.mkv", "--report", "r.json", "--force-readback", "--expect-shared"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InvalidValue));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "a.mkv"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.MissingRequired));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--report", "r.json"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.MissingRequired));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "a.mkv", "--report", "r.json", "--duration-ms", "0"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InvalidValue));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "a.mkv", "--report", "r.json", "--max-frames=-3"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InvalidValue));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "a.mkv", "--input", "b.mkv", "--report", "r.json"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.DuplicateSwitch));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "a.mkv", "--report", "r.json", "--unknown"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.UnknownSwitch));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "a.mkv", "--report", "r.json", "extra.mkv"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.UnexpectedArgument));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "a.mkv", "--report", "r.json", "--muted=true"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InvalidValue));
        Assert.That(
            M9Arguments.Parse(["--m9-play", "--input", "--report", "r.json"]).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.MissingValue));
    }

    /// <summary>
    ///     <para>验证环境路径校验拒绝 URL、UNC、设备名、目录输入、已存在报告与同路径冲突，接受合法本地输入与全新报告路径。</para>
    ///     <para>Verifies environment validation rejects URLs, UNC, device names, directory inputs, existing reports and path conflicts, while accepting valid local input and new report paths.</para>
    /// </summary>
    [Test]
    public void Validate_Paths_EnforcesLocalFileAndCreateNewReport()
    {
        string inputFile = Path.Combine(_tempDir, "Sample.mkv");
        File.WriteAllBytes(inputFile, [1, 2, 3, 4]);
        string existingReport = Path.Combine(_tempDir, "existing.json");
        File.WriteAllText(existingReport, "{}");
        string newReport = Path.Combine(_tempDir, "sub", "fresh.json");

        M9ArgumentResult ok = M9Arguments.Validate(new M9PlayArguments(inputFile, newReport));
        Assert.That(ok.Succeeded, Is.True);
        Assert.That(Directory.Exists(Path.Combine(_tempDir, "sub")), Is.True);

        Assert.That(
            M9Arguments.Validate(new M9PlayArguments("https://example.com/v.mkv", newReport)).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InputNotLocalFile));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(@"\\server\share\v.mkv", newReport)).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InputNotLocalFile));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments("NUL", newReport)).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InputNotLocalFile));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(_tempDir, newReport)).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InputNotLocalFile));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(Path.Combine(_tempDir, "missing.mkv"), newReport)).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.InputNotLocalFile));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(inputFile, existingReport)).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.ReportAlreadyExists));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(inputFile, inputFile)).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.PathConflict));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(inputFile, _tempDir)).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.PathConflict));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(inputFile, @"\\server\share\report.json")).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.ReportDirectoryUnwritable));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(inputFile, @"\\?\C:\Temp\report.json")).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.ReportDirectoryUnwritable));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(inputFile, @"\\.\NUL")).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.ReportDirectoryUnwritable));
        Assert.That(
            M9Arguments.Validate(new M9PlayArguments(inputFile, "CON")).Error.Kind,
            Is.EqualTo(M9ArgumentErrorKind.ReportDirectoryUnwritable));
    }

    /// <summary>
    ///     <para>验证有界同步统计在长片量级（20 万样本、200 秒媒体时间）下保持恒定内存并准确汇总中位数、P95、极值、首末一分钟漂移与特殊区间计数。</para>
    ///     <para>Verifies bounded sync statistics remain constant-memory over 200,000 samples (200 s media time) and accurately summarize median, P95, extrema, first/last-minute drift and non-active interval counts.</para>
    /// </summary>
    [Test]
    public void SyncStatistics_LongRunBoundedHistogram_ComputesMetricsAndSeparatesIntervals()
    {
        var stats = new M9SyncStatistics();

        // 分别记录预缓冲、暂停、失效时钟与单调钟交接样本
        stats.Record(10.0, 0.0, AudioClockState.Waiting, clockValid: false, isPaused: false);
        stats.Record(10.0, 0.0, AudioClockState.Running, clockValid: true, isPaused: true);
        stats.Record(10.0, 0.0, AudioClockState.Running, clockValid: false, isPaused: false);
        stats.Record(10.0, 0.0, AudioClockState.Monotonic, clockValid: true, isPaused: false);

        // 写入 200,000 帧（跨度 200 秒媒体时间），从 -2 ms 线性漂移至 +18 ms
        const int total = 200_000;
        for (int i = 0; i < total; i++)
        {
            double frac = (double)i / (total - 1);
            double skew = -2.0 + 20.0 * frac;
            double mediaMs = 200_000.0 * frac;
            stats.Record(skew, mediaMs, AudioClockState.Running, clockValid: true, isPaused: false);
        }

        M9SyncSummary summary = stats.Summarize();
        Assert.That(summary.ValidSamples, Is.EqualTo(total));
        Assert.That(summary.HistogramQuantizationMs, Is.EqualTo(1.0));
        Assert.That(summary.OverflowLowCount, Is.EqualTo(0));
        Assert.That(summary.OverflowHighCount, Is.EqualTo(0));
        Assert.That(summary.OverflowTruncated, Is.False);
        Assert.That(summary.PrebufferOrWaitingSamples, Is.EqualTo(1));
        Assert.That(summary.PausedSamples, Is.EqualTo(1));
        Assert.That(summary.InvalidClockSamples, Is.EqualTo(1));
        Assert.That(summary.MonotonicHandoffSamples, Is.EqualTo(1));
        Assert.That(summary.MinMs, Is.EqualTo(-2.0).Within(1e-6));
        Assert.That(summary.MaxMs, Is.EqualTo(18.0).Within(1e-6));
        Assert.That(summary.AbsMaxMs, Is.EqualTo(18.0).Within(1e-6));
        Assert.That(summary.SignedMedianMs, Is.EqualTo(8.0).Within(1.0));
        Assert.That(summary.AbsP95Ms, Is.EqualTo(17.0).Within(1.0));
        // 首 60 秒中位数约 +1.0 ms，末 60 秒（140s..200s）中位数约 +15.0 ms，漂移约 +14.0 ms
        Assert.That(summary.FirstMinuteMedianMs, Is.EqualTo(1.0).Within(1.0));
        Assert.That(summary.LastMinuteMedianMs, Is.EqualTo(15.0).Within(1.0));
        Assert.That(summary.DriftMs, Is.EqualTo(14.0).Within(1.5));
    }

    /// <summary>
    ///     <para>验证偶数样本有符号中位数取两中间秩均值，以及超 ±500 ms 溢出桶与极值统计。</para>
    ///     <para>Verifies even-count signed median averages the two middle ranks and overflow buckets beyond ±500 ms are reported accurately.</para>
    /// </summary>
    [Test]
    public void SyncStatistics_EvenSampleMedianAndOverflowBuckets_Accurate()
    {
        var even = new M9SyncStatistics();
        even.Record(0.0, 0.0, AudioClockState.Running, clockValid: true, isPaused: false);
        even.Record(100.0, 1000.0, AudioClockState.Running, clockValid: true, isPaused: false);
        Assert.That(even.Summarize().SignedMedianMs, Is.EqualTo(50.0).Within(1e-6));

        var overflow = new M9SyncStatistics();
        overflow.Record(-650.0, 0.0, AudioClockState.Running, clockValid: true, isPaused: false);
        overflow.Record(10.0, 1000.0, AudioClockState.Running, clockValid: true, isPaused: false);
        overflow.Record(750.0, 2000.0, AudioClockState.Running, clockValid: true, isPaused: false);
        M9SyncSummary summary = overflow.Summarize();
        Assert.That(summary.OverflowLowCount, Is.EqualTo(1));
        Assert.That(summary.OverflowHighCount, Is.EqualTo(1));
        Assert.That(summary.OverflowTruncated, Is.True);
        Assert.That(summary.MinMs, Is.EqualTo(-650.0));
        Assert.That(summary.MaxMs, Is.EqualTo(750.0));
        Assert.That(summary.AbsMaxMs, Is.EqualTo(750.0));
    }

    /// <summary>
    ///     <para>验证运行停止条件、共享预期与退出码映射（0 / 1 / 3）。</para>
    ///     <para>Verifies run stop conditions, shared presentation expectation and exit-code mapping (0 / 1 / 3).</para>
    /// </summary>
    [Test]
    public void PlaybackRun_StopLimitsAndExitCodes_MatchContract()
    {
        var args = new M9PlayArguments("a.mkv", "r.json", DurationMs: 5000, MaxFrames: 120, ExpectShared: true);
        var run = new M9PlaybackRun(args);

        Assert.That(run.ReachedDurationLimit(4999), Is.False);
        Assert.That(run.ReachedDurationLimit(5000), Is.True);
        Assert.That(run.ReachedFrameLimit(119), Is.False);
        Assert.That(run.ReachedFrameLimit(120), Is.True);
        Assert.That(args.MeetsSharedExpectation(sharedFrames: 10, readbackFrames: 0), Is.True);
        Assert.That(args.MeetsSharedExpectation(sharedFrames: 10, readbackFrames: 1), Is.False);

        Assert.That(M9PlaybackRun.ResolveExitCode(M9TerminalKind.NaturalEnd, null), Is.EqualTo(0));
        Assert.That(M9PlaybackRun.ResolveExitCode(M9TerminalKind.DurationLimit, null), Is.EqualTo(0));
        Assert.That(M9PlaybackRun.ResolveExitCode(M9TerminalKind.FrameLimit, null), Is.EqualTo(0));
        Assert.That(M9PlaybackRun.ResolveExitCode(M9TerminalKind.WindowClosed, null), Is.EqualTo(3));
        Assert.That(M9PlaybackRun.ResolveExitCode(M9TerminalKind.WindowClosed, "cleanup failed"), Is.EqualTo(1));
        Assert.That(M9PlaybackRun.ResolveExitCode(M9TerminalKind.Faulted, "decode failed"), Is.EqualTo(1));
        Assert.That(M9PlaybackRun.ResolveExitCode(M9TerminalKind.Canceled, null), Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证报告写出器包含全部 11 个分组、保留 64 位长片计数并拒绝覆盖已存在文件。</para>
    ///     <para>Verifies the report writer emits all 11 sections, preserves 64-bit long-media counters and refuses to overwrite an existing file.</para>
    /// </summary>
    [Test]
    public void ReportWriter_WritesAllSectionsWith64BitCounters_AndRefusesOverwrite()
    {
        string reportPath = Path.Combine(_tempDir, "report.json");
        var data = new M9ReportData
        {
            Arguments = new M9PlayArguments(@"C:\Media\Movie.mkv", reportPath, DurationMs: 60000, Muted: true),
            InputFileBytes = 6_650_000_000L,
            SelectedAudioIndex = 2,
            RejectedAudioCandidates = [new MediaTrackRejection(1, MediaTrackRejectionReason.NoDecoder, "eac3 unavailable")],
            AudioSource = new AudioSourceInfo(48000, 6, "Surround51Side", "AV_SAMPLE_FMT_FLTP", "Float32", IsPlanar: true),
            RequestedAudioFormat = M9PlaybackRun.RequestedAudioFormat,
            NegotiatedAudioFormat = new AudioFormat(48000, 2, AudioSampleFormat.Float32),
            SampleRateConverted = false,
            ChannelDownmixedOrConverted = true,
            SampleFormatConverted = false,
            PlanarToInterleavedConverted = true,
            AudioFormatChangeCount = 0,
            FirstAudioBlockTicks = 210_000L,
            FirstAudioRelativeTicks = 210_000L,
            OriginTicks = 0,
            OriginCommitReason = OriginCommitReason.BothTracksObserved,
            StagedVideoFramesAtCommit = 1,
            StagedAudioBlocksAtCommit = 1,
            VideoPtsObservedAtCommit = true,
            AudioPtsObservedAtCommit = true,
            OriginVerifiedAfterStartup = false,
            Diagnostics = new M9DiagnosticRing().Summarize(),
            EffectivePlayingMs = 8_520_000L,
            PresentationPath = "SharedTexture",
            SubmittedFrames = 204_480L,
            ConfirmedFrames = 204_480L,
            SharedFrames = 204_480L,
            LastConfirmedFrameIndex = 204_479L,
            Output = new WasapiOutputDiagnostics(
                OpenCount: 1,
                CloseCount: 1,
                Generation: 1,
                NegotiatedFormat: new AudioFormat(48000, 2, AudioSampleFormat.Float32),
                AcceptedFrames: 409_000_000L,
                ConsumedFrames: 409_000_000L,
                NativeSubmittedFrames: 409_000_000L,
                UnderrunFrames: 0,
                Started: true,
                LastSnapshot: new AudioPositionSnapshot(
                    DeviceGeneration: 1,
                    Position: 409_000_000L,
                    Frequency: 48000,
                    SampledAtClockTicks: 123456L,
                    IsValid: true,
                    Reliability: AudioClockReliability.DeviceTimestamp,
                    Source: "IAudioClock",
                    EstimatedLatency: TimeSpan.FromMilliseconds(20),
                    DownstreamLatencyDeducted: false,
                    UnderrunFrames: 0),
                FailureKind: WasapiFailureKind.None,
                LastError: null),
            ConfirmedContentFrames = 409_000_000L,
            ClockState = "Running",
            Sync = new M9SyncStatistics().Summarize(),
            WorkersExited = true,
            TerminalKind = M9TerminalKind.NaturalEnd,
            ExitCode = M9PlaybackRun.PassExitCode
        };

        Assert.That(M9ReportWriter.TryWrite(reportPath, data, out string? error), Is.True, error);
        Assert.That(M9ReportWriter.TryWrite(reportPath, data, out string? overwriteError), Is.False);
        Assert.That(overwriteError, Is.Not.Null.And.Not.Empty);

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        JsonElement root = doc.RootElement;
        string[] expectedSections =
        [
            "input", "tracks", "video", "audio", "timeline",
            "presentation", "output", "clock", "sync", "cleanup", "terminal"
        ];
        foreach (string section in expectedSections)
            Assert.That(root.TryGetProperty(section, out _), Is.True, $"Missing section: {section}");

        Assert.That(root.GetProperty("input").GetProperty("fileBytes").GetInt64(), Is.EqualTo(6_650_000_000L));
        Assert.That(root.GetProperty("output").GetProperty("acceptedFrames").GetInt64(), Is.EqualTo(409_000_000L));
        Assert.That(root.GetProperty("output").GetProperty("routeRecoveryCount").GetInt64(), Is.EqualTo(0));
        Assert.That(root.GetProperty("output").GetProperty("lastRouteReason").GetString(), Is.EqualTo("None"));
        Assert.That(root.GetProperty("output").GetProperty("lastRouteHResult").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(root.GetProperty("output").GetProperty("routeFailureDetail").ValueKind, Is.EqualTo(JsonValueKind.Null));

        // 另写一份带路由故障诊断的报告，验证非空字段准确序列化
        string faultReportPath = Path.Combine(_tempDir, "route-fault-report.json");
        var faultData = new M9ReportData
        {
            Arguments = new M9PlayArguments(@"C:\Media\Movie.mkv", faultReportPath),
            RouteRecoveryCount = 2,
            LastRouteReason = AudioRouteReason.FormatUnavailable.ToString(),
            LastRouteHResult = WasapiErrors.UnsupportedFormat,
            RouteFailureDetail = "Unrecoverable: sample rate mismatch."
        };
        Assert.That(M9ReportWriter.TryWrite(faultReportPath, faultData, out string? faultErr), Is.True, faultErr);
        using JsonDocument faultDoc = JsonDocument.Parse(File.ReadAllText(faultReportPath));
        JsonElement faultOut = faultDoc.RootElement.GetProperty("output");
        Assert.That(faultOut.GetProperty("routeRecoveryCount").GetInt64(), Is.EqualTo(2));
        Assert.That(faultOut.GetProperty("lastRouteReason").GetString(), Is.EqualTo("FormatUnavailable"));
        Assert.That(faultOut.GetProperty("lastRouteHResult").GetInt32(), Is.EqualTo(WasapiErrors.UnsupportedFormat));
        Assert.That(faultOut.GetProperty("routeFailureDetail").GetString(), Is.EqualTo("Unrecoverable: sample rate mismatch."));
        Assert.That(root.GetProperty("audio").GetProperty("selectedStreamIndex").GetInt32(), Is.EqualTo(2));
        Assert.That(root.GetProperty("audio").GetProperty("sourceSampleRate").GetInt32(), Is.EqualTo(48000));
        Assert.That(root.GetProperty("audio").GetProperty("sourceChannels").GetInt32(), Is.EqualTo(6));
        Assert.That(root.GetProperty("audio").GetProperty("sampleRateConverted").GetBoolean(), Is.False);
        Assert.That(root.GetProperty("audio").GetProperty("channelDownmixedOrConverted").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("audio").GetProperty("sampleFormatConverted").GetBoolean(), Is.False);
        Assert.That(root.GetProperty("audio").GetProperty("sourceIsPlanar").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("audio").GetProperty("sourceIsInterleaved").GetBoolean(), Is.False);
        Assert.That(root.GetProperty("audio").GetProperty("planarToInterleavedConverted").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("audio").GetProperty("audioFormatChangeCount").GetInt64(), Is.EqualTo(0));
        Assert.That(root.GetProperty("audio").GetProperty("firstAudioBlockTicks").GetInt64(), Is.EqualTo(210_000L));
        Assert.That(root.GetProperty("audio").GetProperty("rejectedAudioReasons").GetArrayLength(), Is.EqualTo(1));
        Assert.That(root.GetProperty("sync").GetProperty("measurementKind").GetString(), Is.EqualTo("software_scheduling_skew"));
        Assert.That(root.GetProperty("sync").GetProperty("driftDefinition").GetString(), Does.Contain("lastMinuteMedianMs - firstMinuteMedianMs"));
        Assert.That(root.GetProperty("sync").GetProperty("histogramQuantizationMs").GetDouble(), Is.EqualTo(1.0));
        Assert.That(root.GetProperty("timeline").GetProperty("originCommitReason").GetString(), Is.EqualTo("BothTracksObserved"));
        Assert.That(root.GetProperty("diagnostics").GetProperty("ringCapacity").GetInt32(), Is.EqualTo(256));
        Assert.That(root.GetProperty("terminal").GetProperty("exitCode").GetInt32(), Is.EqualTo(0));
    }

    /// <summary>
    ///     <para>验证 WASAPI 诊断快照在未打开、正常关闭、跨代重开清空旧快照与关闭超时重试场景下保持一致。</para>
    ///     <para>Verifies WASAPI diagnostic snapshots stay consistent across unopened, normal close, cross-generation reopen reset and close timeout retry.</para>
    /// </summary>
    [Test]
    public async Task WasapiOutputDiagnostics_UnopenedClosedTimeoutAndReopen_AreConsistent()
    {
        var clock = new SystemPlaybackClock();
        FakeSharedEndpoint? current = null;
        var output = new WasapiAudioOutput(clock, initiallyMuted: true, create: () => current = new FakeSharedEndpoint());

        WasapiOutputDiagnostics beforeOpen = output.GetDiagnostics();
        Assert.That(beforeOpen.OpenCount, Is.EqualTo(0));
        Assert.That(beforeOpen.CloseCount, Is.EqualTo(0));
        Assert.That(beforeOpen.Generation, Is.EqualTo(0));
        Assert.That(beforeOpen.NegotiatedFormat, Is.Null);

        AudioFormat format = await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Float32));
        byte[] pcm = new byte[format.BytesPerFrame * 480];
        using (var block = new AudioBlock(1, TimeSpan.Zero, format, pcm))
            Assert.That(output.TryWrite(block).AcceptedFrames, Is.EqualTo(480));
        output.Start(1);
        AudioPositionSnapshot snap1 = output.GetPositionSnapshot(1);
        Assert.That(snap1.Position, Is.GreaterThan(0));
        await output.CloseAsync(1);

        WasapiOutputDiagnostics afterGen1 = output.GetDiagnostics();
        Assert.That(afterGen1.OpenCount, Is.EqualTo(1));
        Assert.That(afterGen1.CloseCount, Is.EqualTo(1));
        Assert.That(afterGen1.AcceptedFrames, Is.EqualTo(480));
        Assert.That(afterGen1.Started, Is.True);
        Assert.That(afterGen1.LastSnapshot.Position, Is.EqualTo(snap1.Position));

        // 跨代重开时必须立即清空上一代快照，避免首次采样前读取到旧代位置
        await output.OpenAsync(2, new AudioFormat(48000, 2, AudioSampleFormat.Float32));
        WasapiOutputDiagnostics gen2Opened = output.GetDiagnostics();
        Assert.That(gen2Opened.Generation, Is.EqualTo(2));
        Assert.That(gen2Opened.OpenCount, Is.EqualTo(2));
        Assert.That(gen2Opened.LastSnapshot.Position, Is.EqualTo(0));
        Assert.That(gen2Opened.LastSnapshot.DeviceGeneration, Is.EqualTo(0));

        // 阻塞端点释放以触发关闭超时，放行后重试关闭应恢复一致计数
        current!.BlockRelease.Reset();
        await Assert.ThrowsAsync<TimeoutException>(async () => await output.CloseAsync(2));
        WasapiOutputDiagnostics afterTimeout = output.GetDiagnostics();
        Assert.That(afterTimeout.CloseCount, Is.EqualTo(1));
        Assert.That(afterTimeout.LastError, Is.Not.Null);

        current.BlockRelease.Set();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await output.CloseAsync(2));
        WasapiOutputDiagnostics afterRetry = output.GetDiagnostics();
        Assert.That(afterRetry.CloseCount, Is.EqualTo(2));
    }

    /// <summary>
    ///     <para>验证非零 PCM 跨多周期淡出时，拒绝新写入、逐帧线性衰减归零无突跳，且播放头在 fadeEnd - 1 时不停流、越过 fadeEnd 后才停流。</para>
    ///     <para>Verifies multi-period non-zero PCM fade-out rejects new writes, ramps linearly frame-by-frame without jumps, does not stop at fadeEnd - 1 and stops once playback head reaches fadeEnd.</para>
    /// </summary>
    [Test]
    public async Task WasapiFadeOut_ActiveNonZeroPcm_RampsToZeroRejectsNewWritesAndStopsAfterPlaybackHeadPasses()
    {
        var clock = new SystemPlaybackClock();
        // FrameCapacity = 60 使 48 kHz 下 240 帧（5 ms）淡出严格跨越 4 个设备提交周期
        var endpoint = new FakeSharedEndpoint { AutoAdvanceHead = false, FrameCapacity = 60, MaxSubmittedFramesBeforePause = 60 };
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => endpoint);
        AudioFormat format = await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Float32));

        byte[] pcm = new byte[format.BytesPerFrame * 4800];
        MemoryMarshal.Cast<byte, float>(pcm.AsSpan()).Fill(1.0f);
        using (var block = new AudioBlock(1, TimeSpan.Zero, format, pcm))
            Assert.That(output.TryWrite(block).AcceptedFrames, Is.EqualTo(4800));
        output.Start(1);

        // 等待初始 60 帧提交完毕并保持暂停，先发起淡出（及同代并发复用），再放行 240 帧提交空间
        while (endpoint.SubmittedFrames < 60) await Task.Delay(5);
        long fadeStartFrame = endpoint.SubmittedFrames;

        Task<AudioGracefulStopOutcome> fadeTask = output.FadeOutAndStopAsync(1, timeoutMs: 1000).AsTask();
        Task<AudioGracefulStopOutcome> duplicateFadeTask = output.FadeOutAndStopAsync(1, timeoutMs: 1000).AsTask();
        using (var extra = new AudioBlock(1, TimeSpan.Zero, format, pcm.AsSpan(0, format.BytesPerFrame * 16)))
            Assert.That(output.TryWrite(extra).AcceptedFrames, Is.EqualTo(0));

        // 放行 240 帧（4 个 60 帧周期）提交空间，等待全部淡出帧提交完毕
        long fadeEndFrame = fadeStartFrame + 240;
        Volatile.Write(ref endpoint.MaxSubmittedFramesBeforePause, fadeEndFrame);
        for (int i = 0; i < 100 && endpoint.SubmittedFrames < fadeEndFrame; i++)
        {
            endpoint.Wake();
            await Task.Delay(5);
        }
        Assert.That(endpoint.SubmittedFrames, Is.GreaterThanOrEqualTo(fadeEndFrame));

        // 播放头边界验证：停在 fadeEnd - 1 时绝不能停流
        Volatile.Write(ref endpoint.ManualHeadPosition, fadeEndFrame - 1);
        endpoint.Wake();
        await Task.Delay(30);
        Assert.That(fadeTask.IsCompleted, Is.False);
        Assert.That(endpoint.StopCalls, Is.EqualTo(0));

        // 推进播放头至 fadeEnd，确认停流且两次同代调用均返回 Applied
        Volatile.Write(ref endpoint.ManualHeadPosition, fadeEndFrame);
        endpoint.Wake();
        AudioGracefulStopOutcome outcome = await fadeTask;
        AudioGracefulStopOutcome duplicateOutcome = await duplicateFadeTask;
        Assert.That(outcome, Is.EqualTo(AudioGracefulStopOutcome.Applied));
        Assert.That(duplicateOutcome, Is.EqualTo(AudioGracefulStopOutcome.Applied));
        Assert.That(endpoint.StopCalls, Is.GreaterThanOrEqualTo(1));
        Assert.That(output.GetDiagnostics().GracefulStopOutcome, Is.EqualTo(AudioGracefulStopOutcome.Applied));

        // 逐帧验证 240 帧从 1.0 线性衰减到 0.0，中间无突降到 0
        float[] allSamples = endpoint.CopySubmittedSamples();
        int startIdx = (int)(fadeStartFrame * 2);
        for (int f = 0; f < 240; f++)
        {
            float expected = (239 - f) / 240.0f;
            float actualL = allSamples[startIdx + f * 2];
            float actualR = allSamples[startIdx + f * 2 + 1];
            Assert.That(actualL, Is.EqualTo(expected).Within(1e-4f), $"Frame {f} L mismatch");
            Assert.That(actualR, Is.EqualTo(expected).Within(1e-4f), $"Frame {f} R mismatch");
        }

        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>验证短环缓冲（仅 24 帧非零 PCM、需要 240 帧淡出）由末有效样本连续线性衰减至 0、无突跳且不计入欠载。</para>
    ///     <para>Verifies a short ring buffer (24 non-zero frames for a 240-frame ramp) decays continuously from the last valid sample to 0 without jumps or underrun counts.</para>
    /// </summary>
    [Test]
    public async Task WasapiFadeOut_ShortRingBuffer_DecaysContinuouslyWithoutJumpOrUnderrun()
    {
        var clock = new SystemPlaybackClock();
        var endpoint = new FakeSharedEndpoint { AutoAdvanceHead = false, FrameCapacity = 240, MaxSubmittedFramesBeforePause = 0 };
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => endpoint);
        AudioFormat format = await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Float32));

        // 仅写入 24 帧非零 1.0f PCM（远小于 240 帧 5 ms 淡出窗口）
        byte[] shortPcm = new byte[format.BytesPerFrame * 24];
        MemoryMarshal.Cast<byte, float>(shortPcm.AsSpan()).Fill(1.0f);
        using (var block = new AudioBlock(1, TimeSpan.Zero, format, shortPcm))
            Assert.That(output.TryWrite(block).AcceptedFrames, Is.EqualTo(24));

        output.Start(1);
        // 先发布淡出请求再放行写入空间，避免普通 Pump() 抢先消费 24 帧
        Task<AudioGracefulStopOutcome> fadeTask = output.FadeOutAndStopAsync(1, timeoutMs: 1000).AsTask();
        Volatile.Write(ref endpoint.MaxSubmittedFramesBeforePause, 240);
        endpoint.AutoAdvanceHead = true;
        endpoint.Wake();

        AudioGracefulStopOutcome outcome = await fadeTask;
        Assert.That(outcome, Is.EqualTo(AudioGracefulStopOutcome.Applied));
        Assert.That(output.GetDiagnostics().UnderrunFrames, Is.EqualTo(0));

        // 验证第 0..239 帧（跨越第 24 帧环缓冲耗尽点）连续线性衰减至 0，无任何突跳
        float[] samples = endpoint.CopySubmittedSamples();
        Assert.That(samples.Length, Is.GreaterThanOrEqualTo(240 * 2));
        for (int f = 0; f < 240; f++)
        {
            float expected = (239 - f) / 240.0f;
            Assert.That(samples[f * 2], Is.EqualTo(expected).Within(1e-4f), $"Short-ring frame {f} mismatch");
        }

        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>验证正常播放发生部分欠载（末帧已补零）后，空环缓冲淡出全段保持为 0，绝不复活旧的非零样本。</para>
    ///     <para>Verifies fade-out after a partial underrun stays strictly zero and never revives stale non-zero samples.</para>
    /// </summary>
    [Test]
    public async Task WasapiFadeOut_AfterPartialUnderrun_StaysZeroWithoutRevivingStaleSample()
    {
        var clock = new SystemPlaybackClock();
        var endpoint = new FakeSharedEndpoint { AutoAdvanceHead = false, FrameCapacity = 60, MaxSubmittedFramesBeforePause = 60 };
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => endpoint);
        AudioFormat format = await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Float32));

        // 写入 24 帧非零 PCM；60 帧首周期产生 24 帧内容 + 36 帧补零部分欠载
        byte[] pcm = new byte[format.BytesPerFrame * 24];
        MemoryMarshal.Cast<byte, float>(pcm.AsSpan()).Fill(1.0f);
        using (var block = new AudioBlock(1, TimeSpan.Zero, format, pcm))
            Assert.That(output.TryWrite(block).AcceptedFrames, Is.EqualTo(24));

        output.Start(1);
        while (endpoint.SubmittedFrames < 60) await Task.Delay(5);
        long fadeStartFrame = endpoint.SubmittedFrames;

        // 此时环缓冲已空且末帧为补零静音；发起淡出后放行空间
        Task<AudioGracefulStopOutcome> fadeTask = output.FadeOutAndStopAsync(1, timeoutMs: 1000).AsTask();
        Volatile.Write(ref endpoint.MaxSubmittedFramesBeforePause, fadeStartFrame + 240);
        endpoint.AutoAdvanceHead = true;
        endpoint.Wake();

        Assert.That(await fadeTask, Is.EqualTo(AudioGracefulStopOutcome.Applied));
        float[] samples = endpoint.CopySubmittedSamples();
        int fadeStartIdx = (int)(fadeStartFrame * 2);
        Assert.That(samples.Length, Is.GreaterThanOrEqualTo(fadeStartIdx + 240 * 2));
        for (int i = fadeStartIdx; i < fadeStartIdx + 240 * 2; i++)
            Assert.That(samples[i], Is.EqualTo(0.0f).Within(1e-6f), $"Revived non-zero sample at index {i}");

        await output.CloseAsync(1);
    }

    /// <summary>
    ///     <para>验证音频线程确定进入阻塞点后，优雅淡出在单一预算内异步返回 TimedOut（绝不阻塞调用线程 2 秒）。</para>
    ///     <para>Verifies fade-out returns TimedOut asynchronously within the single timeout budget once the worker is deterministically blocked, never stalling callers for 2 s.</para>
    /// </summary>
    [Test]
    public async Task WasapiFadeOut_BlockedWorker_TimesOutWithinUnifiedBudget()
    {
        var clock = new SystemPlaybackClock();
        var endpoint = new FakeSharedEndpoint { AutoAdvanceHead = false };
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => endpoint);
        await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Float32));
        output.Start(1);

        // 等待工作线程确定进入 Wait() 阻塞屏障后再发起 150 ms 预算的淡出
        endpoint.BlockWait.Reset();
        endpoint.WaitBlocked.Reset();
        endpoint.Wake();
        Assert.That(endpoint.WaitBlocked.Wait(2000), Is.True, "Worker did not reach Wait barrier.");

        var sw = Stopwatch.StartNew();
        AudioGracefulStopOutcome outcome = await output.FadeOutAndStopAsync(1, timeoutMs: 150);
        sw.Stop();
        Assert.That(outcome, Is.EqualTo(AudioGracefulStopOutcome.TimedOut));
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(600));

        endpoint.BlockWait.Set();
        await output.CloseAsync(1);
        Assert.That(output.GetDiagnostics().CloseCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证已静音、未启动、自然 EOF 与已故障输出不重复执行淡出并返回对应跳过状态。</para>
    ///     <para>Verifies muted, not-running, natural-EOF and faulted outputs skip fade-out with the expected outcome.</para>
    /// </summary>
    [Test]
    public async Task WasapiFadeOut_MutedNotRunningNaturalEofAndFaulted_SkipsWithoutReFading()
    {
        var clock = new SystemPlaybackClock();
        var fmt = new AudioFormat(48000, 2, AudioSampleFormat.Float32);

        // 1. 已静音
        var mutedOut = new WasapiAudioOutput(clock, initiallyMuted: true, create: () => new FakeSharedEndpoint());
        await mutedOut.OpenAsync(1, fmt);
        mutedOut.Start(1);
        Assert.That(await mutedOut.FadeOutAndStopAsync(1, 200), Is.EqualTo(AudioGracefulStopOutcome.SkippedMuted));
        await mutedOut.CloseAsync(1);

        // 2. 已打开但尚未启动
        var notStarted = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => new FakeSharedEndpoint());
        await notStarted.OpenAsync(1, fmt);
        Assert.That(await notStarted.FadeOutAndStopAsync(1, 200), Is.EqualTo(AudioGracefulStopOutcome.SkippedNotRunning));
        await notStarted.CloseAsync(1);

        // 3. 自然 EOF 排空后已停流
        var eofEp = new FakeSharedEndpoint { AutoAdvanceHead = true };
        var eofOut = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => eofEp);
        AudioFormat neg = await eofOut.OpenAsync(1, fmt);
        byte[] shortPcm = new byte[neg.BytesPerFrame * 240];
        using (var block = new AudioBlock(1, TimeSpan.Zero, neg, shortPcm))
            eofOut.TryWrite(block);
        eofOut.Start(1);
        await eofOut.DrainAsync(1);
        Assert.That(await eofOut.FadeOutAndStopAsync(1, 200), Is.EqualTo(AudioGracefulStopOutcome.SkippedNotRunning));
        await eofOut.CloseAsync(1);

        // 4. 设备已故障
        var faultEp = new FakeSharedEndpoint { ThrowOnSubmit = true };
        var faultOut = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => faultEp);
        await faultOut.OpenAsync(1, fmt);
        Assert.Throws<InvalidOperationException>(() => faultOut.Start(1));
        Assert.That(await faultOut.FadeOutAndStopAsync(1, 200), Is.EqualTo(AudioGracefulStopOutcome.SkippedFailed));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await faultOut.CloseAsync(1));
    }

    /// <summary>
    ///     <para>验证播放头停滞时优雅淡出有界超时返回 TimedOut，且后续常规关闭仍可安全回收。</para>
    ///     <para>Verifies fade-out returns TimedOut within the bound when the playback head stalls and subsequent close still succeeds cleanly.</para>
    /// </summary>
    [Test]
    public async Task WasapiFadeOut_PlaybackHeadStalled_TimesOutAndCloseStillSucceeds()
    {
        var clock = new SystemPlaybackClock();
        var endpoint = new FakeSharedEndpoint { AutoAdvanceHead = false };
        var output = new WasapiAudioOutput(clock, initiallyMuted: false, create: () => endpoint);
        AudioFormat format = await output.OpenAsync(1, new AudioFormat(48000, 2, AudioSampleFormat.Float32));
        byte[] pcm = new byte[format.BytesPerFrame * 960];
        MemoryMarshal.Cast<byte, float>(pcm.AsSpan()).Fill(0.5f);
        using (var block = new AudioBlock(1, TimeSpan.Zero, format, pcm))
            output.TryWrite(block);
        output.Start(1);

        AudioGracefulStopOutcome outcome = await output.FadeOutAndStopAsync(1, timeoutMs: 80);
        Assert.That(outcome, Is.EqualTo(AudioGracefulStopOutcome.TimedOut));
        Assert.That(output.GetDiagnostics().GracefulStopOutcome, Is.EqualTo(AudioGracefulStopOutcome.TimedOut));

        await output.CloseAsync(1);
        Assert.That(output.GetDiagnostics().CloseCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证关闭顺序始终在呈现分离完成后才清空 FrameTick，且仅在未静音无故障的达限或关窗终态执行优雅淡出。</para>
    ///     <para>Verifies shutdown clears FrameTick only after presentation detach and runs graceful fade-out only for unmuted fault-free DurationLimit, FrameLimit or WindowClosed.</para>
    /// </summary>
    [TestCase("DurationLimit", false, null, true)]
    [TestCase("FrameLimit", false, null, true)]
    [TestCase("WindowClosed", false, null, true)]
    [TestCase("DurationLimit", true, null, false)]
    [TestCase("NaturalEnd", false, null, false)]
    [TestCase("Faulted", false, "decode error", false)]
    [TestCase("Canceled", false, null, false)]
    public async Task ShutdownSequence_PreservesFrameTickUntilAfterDetach_AndFadesOnlyOnCleanStop(
        string terminalName, bool muted, string? failure, bool expectFade)
    {
        M9TerminalKind terminal = Enum.Parse<M9TerminalKind>(terminalName);
        var events = new List<string>();
        await M9PlaybackRun.RunShutdownSequenceAsync(
            terminal,
            muted,
            failure,
            gracefulFadeOutAsync: () => { events.Add("FadeOut"); return Task.CompletedTask; },
            disposeSessionAsync: () => { events.Add("DisposeSession"); return Task.CompletedTask; },
            drainAndDetachPresentationAsync: () => { events.Add("DrainDetach"); return Task.FromResult(true); },
            clearFrameTick: () => events.Add("ClearFrameTick"),
            disposeEngineAsync: () => { events.Add("DisposeEngine"); return Task.CompletedTask; },
            stopRouteRecoveryAsync: () => { events.Add("StopRouteRecovery"); return Task.FromResult(true); });

        string[] expected = expectFade
            ? ["StopRouteRecovery", "FadeOut", "DisposeSession", "DrainDetach", "ClearFrameTick", "DisposeEngine"]
            : ["StopRouteRecovery", "DisposeSession", "DrainDetach", "ClearFrameTick", "DisposeEngine"];
        Assert.That(events, Is.EqualTo(expected));
    }

    /// <summary>
    ///     <para>验证停止路由恢复返回失败或抛异常时跳过音频淡出与会话回收，同时仍完成呈现分离、清空 FrameTick 与释放渲染引擎。</para>
    ///     <para>Verifies route-stop failure or exception skips fade-out and session disposal while still detaching presentation, clearing FrameTick and disposing the engine.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ShutdownSequence_RouteStopFailure_SkipsFadeOutAndDisposeSession_StillDetachesAndDisposesEngine(
        bool throwOnRouteStop)
    {
        var events = new List<string>();
        await M9PlaybackRun.RunShutdownSequenceAsync(
            M9TerminalKind.DurationLimit,
            muted: false,
            failure: null,
            gracefulFadeOutAsync: () => { events.Add("FadeOut"); return Task.CompletedTask; },
            disposeSessionAsync: () => { events.Add("DisposeSession"); return Task.CompletedTask; },
            drainAndDetachPresentationAsync: () => { events.Add("DrainDetach"); return Task.FromResult(true); },
            clearFrameTick: () => events.Add("ClearFrameTick"),
            disposeEngineAsync: () => { events.Add("DisposeEngine"); return Task.CompletedTask; },
            stopRouteRecoveryAsync: () =>
            {
                events.Add("StopRouteRecovery");
                if (throwOnRouteStop) throw new TimeoutException("Simulated route stop timeout.");
                return Task.FromResult(false);
            });

        Assert.That(events, Is.EqualTo(new[] { "StopRouteRecovery", "DrainDetach", "ClearFrameTick", "DisposeEngine" }));
    }

    /// <summary>
    ///     <para>验证呈现分离失败或抛异常时绝不清空 FrameTick 也不销毁 Vulkan 引擎，并验证淡出失败判定映射。</para>
    ///     <para>Verifies detach failure or exception never clears FrameTick or disposes the Vulkan engine, and verifies fade-out failure classification.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ShutdownSequence_DetachFailure_PreservesFrameTickAndSkipsEngineDispose(bool throwOnDetach)
    {
        var events = new List<string>();
        await M9PlaybackRun.RunShutdownSequenceAsync(
            M9TerminalKind.DurationLimit,
            muted: false,
            failure: null,
            gracefulFadeOutAsync: () => { events.Add("FadeOut"); return Task.CompletedTask; },
            disposeSessionAsync: () => { events.Add("DisposeSession"); return Task.CompletedTask; },
            drainAndDetachPresentationAsync: () =>
            {
                events.Add("DrainDetach");
                if (throwOnDetach) throw new TimeoutException("Simulated drain timeout.");
                return Task.FromResult(false);
            },
            clearFrameTick: () => events.Add("ClearFrameTick"),
            disposeEngineAsync: () => { events.Add("DisposeEngine"); return Task.CompletedTask; });

        Assert.That(events, Is.EqualTo(new[] { "FadeOut", "DisposeSession", "DrainDetach" }));
        Assert.That(M9PlaybackRun.IsGracefulFadeOutFailure(AudioGracefulStopOutcome.Applied), Is.False);
        Assert.That(M9PlaybackRun.IsGracefulFadeOutFailure(AudioGracefulStopOutcome.SkippedMuted), Is.False);
        Assert.That(M9PlaybackRun.IsGracefulFadeOutFailure(AudioGracefulStopOutcome.SkippedNotRunning), Is.False);
        Assert.That(M9PlaybackRun.IsGracefulFadeOutFailure(AudioGracefulStopOutcome.NotAttempted), Is.False);
        Assert.That(M9PlaybackRun.IsGracefulFadeOutFailure(AudioGracefulStopOutcome.TimedOut), Is.True);
        Assert.That(M9PlaybackRun.IsGracefulFadeOutFailure(AudioGracefulStopOutcome.Failed), Is.True);
        Assert.That(M9PlaybackRun.IsGracefulFadeOutFailure(AudioGracefulStopOutcome.SkippedFailed), Is.True);
    }

    /// <summary>
    ///     <para>验证 256 槽位环形诊断缓冲写入超过 400 条事件时不越界、无重复计数、忽略非有效同步样本（如单调钟交接）并准确保留最大确认偏差快照。</para>
    ///     <para>Verifies the 256-slot diagnostic ring stays bounded past 400 events without double counting, ignores non-valid sync samples and accurately tracks peak skew and timing breakdowns.</para>
    /// </summary>
    [Test]
    public void DiagnosticRing_Exceeding256Events_StaysBoundedAndTracksMaxSkewAndBreakdown()
    {
        var ring = new M9DiagnosticRing();
        for (int i = 0; i < 400; i++)
        {
            bool isPeak = i == 120;
            double due = isPeak ? 12.0 : 2.0;
            double s2d = isPeak ? 31.0 : 6.0;
            double delivered = isPeak ? 43.0 : 8.0;
            double gap = isPeak ? 33.0 : 16.0;
            double query = isPeak ? 4.0 : 1.0;
            ring.RecordTick(gap, query);
            ring.Record(
                new M9DiagEvent(
                    MonotonicTicks: i * 160_000L,
                    EventKind: M9DiagEventKind.Submitted,
                    FrameIndex: i,
                    RawPts: i * 40,
                    NormalizedStartTicks: i * 400_000L,
                    AudioMediaTicks: i * 400_000L + (long)(due * 10_000),
                    TickGapMs: gap,
                    DueToSubmitMs: due,
                    SubmitToDeliveredMs: double.NaN,
                    DeliveredSkewMs: double.NaN,
                    AudioQueryMs: query,
                    LateSkippedDelta: 0,
                    PresentationPath: M9DiagPath.None),
                atMs: i * 16L,
                lateSkippedTotal: i >= 120 ? 2 : 0);
            ring.Record(
                new M9DiagEvent(
                    MonotonicTicks: i * 160_000L + 60_000L,
                    EventKind: M9DiagEventKind.Delivered,
                    FrameIndex: i,
                    RawPts: i * 40,
                    NormalizedStartTicks: i * 400_000L,
                    AudioMediaTicks: i * 400_000L + (long)(delivered * 10_000),
                    TickGapMs: gap,
                    DueToSubmitMs: due,
                    SubmitToDeliveredMs: s2d,
                    DeliveredSkewMs: delivered,
                    AudioQueryMs: query,
                    LateSkippedDelta: isPeak ? 2 : 0,
                    PresentationPath: M9DiagPath.GpuShared),
                atMs: i * 16L,
                lateSkippedTotal: i >= 120 ? 2 : 0,
                isValidSyncSample: true);
        }

        // 注入一条非 Running 有效集的超大偏差（例如单调钟交接），不得污染 maxSkewSnapshot 与 submitToDelivered 有效统计
        ring.Record(
            new M9DiagEvent(
                MonotonicTicks: 90_000_000L,
                EventKind: M9DiagEventKind.Delivered,
                FrameIndex: 400,
                RawPts: 16000,
                NormalizedStartTicks: 160_000_000L,
                AudioMediaTicks: 162_000_000L,
                TickGapMs: 16.0,
                DueToSubmitMs: 1.0,
                SubmitToDeliveredMs: 199.0,
                DeliveredSkewMs: 200.0,
                AudioQueryMs: 1.0,
                LateSkippedDelta: 0,
                PresentationPath: M9DiagPath.GpuShared),
            atMs: 6500L,
            lateSkippedTotal: 2,
            isValidSyncSample: false);

        M9DiagnosticsSummary summary = ring.Summarize(maxTailEvents: 32);
        Assert.That(summary.RingCapacity, Is.EqualTo(256));
        Assert.That(summary.TotalEvents, Is.EqualTo(801));
        Assert.That(summary.TailEvents.Length, Is.EqualTo(32));
        Assert.That(summary.TailEvents[^1].FrameIndex, Is.EqualTo(400));

        Assert.That(summary.MaxSkew, Is.Not.Null);
        Assert.That(summary.MaxSkew!.Value.FrameIndex, Is.EqualTo(120));
        Assert.That(summary.MaxSkew.Value.DeliveredSkewMs, Is.EqualTo(43.0).Within(1e-6));
        Assert.That(summary.MaxSkew.Value.DueToSubmitMs, Is.EqualTo(12.0).Within(1e-6));
        Assert.That(summary.MaxSkew.Value.SubmitToDeliveredMs, Is.EqualTo(31.0).Within(1e-6));
        Assert.That(summary.MaxSkew.Value.TickGapMs, Is.EqualTo(33.0).Within(1e-6));
        Assert.That(summary.MaxSkew.Value.AudioQueryMs, Is.EqualTo(4.0).Within(1e-6));
        Assert.That(summary.MaxSkew.Value.LateSkippedTotal, Is.EqualTo(2));

        Assert.That(summary.DueToSubmit.Count, Is.EqualTo(400));
        Assert.That(summary.DueToSubmit.MedianMs, Is.EqualTo(2.0).Within(1.0));
        Assert.That(summary.DueToSubmit.MaxMs, Is.EqualTo(12.0).Within(1e-6));
        Assert.That(summary.SubmitToDelivered.Count, Is.EqualTo(400));
        Assert.That(summary.SubmitToDelivered.MedianMs, Is.EqualTo(6.0).Within(1.0));
        Assert.That(summary.SubmitToDelivered.MaxMs, Is.EqualTo(31.0).Within(1e-6));
        Assert.That(summary.TickGap.Count, Is.EqualTo(400));
        Assert.That(summary.TickGap.MedianMs, Is.EqualTo(16.0).Within(1.0));
        Assert.That(summary.AudioQuery.Count, Is.EqualTo(400));
        Assert.That(summary.AudioQuery.MaxMs, Is.EqualTo(4.0).Within(1e-6));
    }

    /// <summary>
    ///     <para>验证启动暂存触顶提交、双向空轨提前 EOF 提交原因与后验原点验证，且绝不重写已提交原点。</para>
    ///     <para>Verifies staging-cap commit, bidirectional empty-track early EOF commit reasons and post-startup verification without rewriting OriginTicks.</para>
    /// </summary>
    [Test]
    public void StartupBuffer_StagingCapCommit_RecordsReasonAndVerifiesLateOriginWithoutRewrite()
    {
        var fmt = new AudioFormat(48000, 2, AudioSampleFormat.Float32);
        byte[] pcm = new byte[fmt.BytesPerFrame * 48];
        var openInfo = new MediaAvOpenInfo(
            new MediaTrackSnapshot("test.mkv", "matroska", 0, [], -1, []), 1, ContainerStartTicks: 1_000_000, VideoStartTicks: 1_000_000, AudioStartTicks: 1_000_000);

        using var bridge1 = new AvVideoFrameSource(2);
        var verified = new AvStartupBuffer(videoCapacity: 2, audioLimit: 2);
        verified.SetOpenInfo(openInfo);
        verified.StageAudio(new AudioBlock(1, TimeSpan.FromTicks(1_000_000), fmt, pcm), isEstimated: false);
        verified.StageAudio(new AudioBlock(1, TimeSpan.FromTicks(1_100_000), fmt, pcm), isEstimated: false);
        Assert.That(verified.CanCommit(), Is.True);
        long origin1 = verified.Commit(bridge1, isStopping: false);
        Assert.That(origin1, Is.EqualTo(1_000_000));
        Assert.That(verified.CommitReason, Is.EqualTo(OriginCommitReason.AudioStagingCap));
        Assert.That(verified.StagedAudioBlocksAtCommit, Is.EqualTo(2));
        Assert.That(verified.StagedVideoFramesAtCommit, Is.EqualTo(0));
        Assert.That(verified.VideoPtsObservedAtCommit, Is.False);
        Assert.That(verified.AudioPtsObservedAtCommit, Is.True);
        Assert.That(verified.OriginVerifiedAfterStartup, Is.False);

        // 后到视频真实首帧 >= 原点：标记后验验证通过，且原点保持不变
        verified.RecordLateEarlierPts(1_200_000, "video");
        Assert.That(verified.OriginVerifiedAfterStartup, Is.True);
        Assert.That(verified.OriginTicks, Is.EqualTo(1_000_000));
        Assert.That(verified.EarlierPtsAfterStartCount, Is.EqualTo(0));
        verified.DisposeAll();

        // 后到视频早于原点：后验验证保持 false 且原点仍不重写
        using var bridge2 = new AvVideoFrameSource(2);
        var broken = new AvStartupBuffer(videoCapacity: 2, audioLimit: 2);
        broken.SetOpenInfo(openInfo);
        broken.StageAudio(new AudioBlock(1, TimeSpan.FromTicks(1_000_000), fmt, pcm), isEstimated: false);
        broken.StageAudio(new AudioBlock(1, TimeSpan.FromTicks(1_100_000), fmt, pcm), isEstimated: false);
        broken.Commit(bridge2, isStopping: false);
        broken.RecordLateEarlierPts(500_000, "video");
        Assert.That(broken.OriginVerifiedAfterStartup, Is.False);
        Assert.That(broken.EarlierPtsAfterStartCount, Is.EqualTo(1));
        Assert.That(broken.OriginTicks, Is.EqualTo(1_000_000));
        broken.DisposeAll();

        // 视频空轨先 EOF、随后音频首块到达：先断言 CanCommit()，再确认报告 VideoEofBeforeAudio
        using var bridge3 = new AvVideoFrameSource(2);
        var videoEof = new AvStartupBuffer(videoCapacity: 2, audioLimit: 2);
        videoEof.SetOpenInfo(openInfo);
        videoEof.MarkVideoEofBeforeStart();
        videoEof.StageAudio(new AudioBlock(1, TimeSpan.FromTicks(1_000_000), fmt, pcm), isEstimated: false);
        Assert.That(videoEof.CanCommit(), Is.True);
        videoEof.Commit(bridge3, isStopping: false);
        Assert.That(videoEof.CommitReason, Is.EqualTo(OriginCommitReason.VideoEofBeforeAudio));
        videoEof.DisposeAll();

        // 音频空轨先 EOF 且暂存真实视频首帧：先断言 CanCommit()，再确认报告 AudioEofBeforeVideo
        using var reader = new FFmpeg.MediaVideoReader();
        Assert.That(reader.Open(M8MediaSamples.S02Video(), CancellationToken.None).Succeeded, Is.True);
        var read = reader.ReadNext(CancellationToken.None);
        Assert.That(read.Status, Is.EqualTo(FFmpeg.MediaReadStatus.Frame));
        using var bridge4 = new AvVideoFrameSource(2);
        var audioEof = new AvStartupBuffer(videoCapacity: 2, audioLimit: 2);
        audioEof.SetOpenInfo(openInfo);
        audioEof.MarkAudioEofPending(beforeStart: true);
        audioEof.StageVideo(read.Frame!, 1_000_000);
        Assert.That(audioEof.CanCommit(), Is.True);
        audioEof.Commit(bridge4, isStopping: false);
        Assert.That(audioEof.CommitReason, Is.EqualTo(OriginCommitReason.AudioEofBeforeVideo));
        audioEof.DisposeAll();
    }

    /// <summary>
    ///     <para>用于离线诊断与淡出测试的托管共享端点替身。</para>
    ///     <para>Managed shared endpoint substitute for offline diagnostic and fade-out tests.</para>
    /// </summary>
    private sealed class FakeSharedEndpoint : ISharedEndpoint
    {
        private readonly AutoResetEvent _wake = new(false);
        private readonly object _sampleLock = new();
        private readonly List<float> _submittedSamples = [];
        private long _submitted;
        private int _stopCalls;

        /// <summary>
        ///     <para>控制释放阶段阻塞以模拟关闭超时。</para>
        ///     <para>Controls release blocking to simulate close timeout.</para>
        /// </summary>
        internal ManualResetEventSlim BlockRelease { get; } = new(true);

        /// <summary>
        ///     <para>控制 Wait 阶段阻塞以模拟卡顿音频线程。</para>
        ///     <para>Controls Wait blocking to simulate a stalled audio worker.</para>
        /// </summary>
        internal ManualResetEventSlim BlockWait { get; } = new(true);

        /// <summary>
        ///     <para>工作线程已进入 Wait 阻塞点时置位的确定性屏障。</para>
        ///     <para>Deterministic barrier signaled when the worker thread enters the Wait blocking point.</para>
        /// </summary>
        internal ManualResetEventSlim WaitBlocked { get; } = new(false);

        /// <summary>
        ///     <para>是否自动推进播放头到已提交位置。</para>
        ///     <para>Whether the simulated playback head automatically advances to submitted frames.</para>
        /// </summary>
        internal volatile bool AutoAdvanceHead = true;

        /// <summary>
        ///     <para>手动模式下的播放头位置（帧）。</para>
        ///     <para>Manual playback head position in frames when AutoAdvanceHead is false.</para>
        /// </summary>
        internal long ManualHeadPosition;

        /// <summary>
        ///     <para>提交帧数上限（达到后 Padding 报告满，用于精确控制周期推进）。</para>
        ///     <para>Maximum submitted frames before Padding reports full, enabling deterministic period control.</para>
        /// </summary>
        internal long MaxSubmittedFramesBeforePause = long.MaxValue;

        /// <summary>
        ///     <para>是否在提交时抛出设备异常。</para>
        ///     <para>Whether Submit throws a simulated device error.</para>
        /// </summary>
        internal volatile bool ThrowOnSubmit;

        /// <summary>
        ///     <para>模拟设备缓冲区容量（帧）。</para>
        ///     <para>Simulated endpoint buffer capacity in frames.</para>
        /// </summary>
        internal int FrameCapacity { get; init; } = 960;

        /// <summary>
        ///     <para>已调用停流的次数。</para>
        ///     <para>Number of Stop calls observed.</para>
        /// </summary>
        internal int StopCalls => Volatile.Read(ref _stopCalls);

        /// <summary>
        ///     <para>累计提交给端点的总帧数。</para>
        ///     <para>Cumulative frames submitted to the endpoint.</para>
        /// </summary>
        internal long SubmittedFrames => Interlocked.Read(ref _submitted);

        /// <summary>
        ///     <para>复制截至目前已提交的全部浮点样本快照。</para>
        ///     <para>Copies a snapshot of all float samples submitted so far.</para>
        /// </summary>
        internal float[] CopySubmittedSamples()
        {
            lock (_sampleLock) return [.. _submittedSamples];
        }

        public (AudioFormat Format, int Frames) Open() => (new AudioFormat(48000, 2, AudioSampleFormat.Float32), FrameCapacity);

        public void Wait()
        {
            if (!BlockWait.IsSet)
            {
                WaitBlocked.Set();
                BlockWait.Wait(5000);
            }
            _wake.WaitOne(10);
        }

        public void Wake() => _wake.Set();

        public void Start() { }

        public void Stop() => Interlocked.Increment(ref _stopCalls);

        public void Reset() => Interlocked.Exchange(ref _submitted, 0);

        public int Padding() =>
            Interlocked.Read(ref _submitted) >= Volatile.Read(ref MaxSubmittedFramesBeforePause) ? FrameCapacity : 0;

        public void Submit(byte[] bytes, int frames)
        {
            if (ThrowOnSubmit) throw new IOException("Simulated WASAPI submit failure.");
            ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, frames * 8));
            lock (_sampleLock)
            {
                for (int i = 0; i < floats.Length; i++) _submittedSamples.Add(floats[i]);
            }
            Interlocked.Add(ref _submitted, frames);
        }

        public AudioPositionSnapshot Position(long generation, long underruns)
        {
            long pos = AutoAdvanceHead ? Math.Max(1, Interlocked.Read(ref _submitted)) : Volatile.Read(ref ManualHeadPosition);
            return new AudioPositionSnapshot(generation, pos, 48000, 1000, true, AudioClockReliability.DeviceTimestamp, "Fake", TimeSpan.FromMilliseconds(10), false, underruns);
        }

        public void Release() => BlockRelease.Wait(5000);

        public void CloseEvent()
        {
            _wake.Dispose();
            BlockRelease.Dispose();
            BlockWait.Dispose();
            WaitBlocked.Dispose();
        }
    }
}
