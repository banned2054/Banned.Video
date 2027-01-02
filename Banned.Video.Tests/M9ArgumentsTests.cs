using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using Banned.Video.Sandbox.Services.M9;
using Banned.Video.Sandbox.Services.M9.Windows;
using Banned.Video.Sandbox.Utils;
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
    ///     <para>用于离线诊断测试的托管共享端点替身。</para>
    ///     <para>Managed shared endpoint substitute for offline diagnostic tests.</para>
    /// </summary>
    private sealed class FakeSharedEndpoint : ISharedEndpoint
    {
        private readonly AutoResetEvent _wake = new(false);
        private long _submitted;

        /// <summary>
        ///     <para>控制释放阶段阻塞以模拟关闭超时。</para>
        ///     <para>Controls release blocking to simulate close timeout.</para>
        /// </summary>
        internal ManualResetEventSlim BlockRelease { get; } = new(true);

        public (AudioFormat Format, int Frames) Open() => (new AudioFormat(48000, 2, AudioSampleFormat.Float32), 960);

        public void Wait() => _wake.WaitOne(20);

        public void Wake() => _wake.Set();

        public void Start() { }

        public void Stop() { }

        public void Reset() => _submitted = 0;

        public int Padding() => 0;

        public void Submit(byte[] bytes, int frames) => _submitted += frames;

        public AudioPositionSnapshot Position(long generation, long underruns) =>
            new(generation, Math.Max(1, _submitted), 48000, 1000, true, AudioClockReliability.DeviceTimestamp, "Fake", TimeSpan.FromMilliseconds(10), false, underruns);

        public void Release() => BlockRelease.Wait(5000);

        public void CloseEvent()
        {
            _wake.Dispose();
            BlockRelease.Dispose();
        }
    }
}
