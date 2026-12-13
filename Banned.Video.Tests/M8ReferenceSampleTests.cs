using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Sandbox.Services.M8;
using Banned.Video.Sandbox.Utils;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Banned.Video.Tests;

/// <summary>
///     <para>核对受控样本的帧数、源元数据与 S03c 像素参考值。</para>
///     <para>Checks controlled sample lengths, source metadata and S03c pixel references.</para>
/// </summary>
[TestFixture]
public sealed class M8ReferenceSampleTests
{
    /// <summary>
    ///     <para>首块读取期间取消时不再读下一块，也不返回前缀摘要。</para>
    ///     <para>Cancellation during the first read prevents another read and a prefix digest.</para>
    /// </summary>
    [Test]
    public void InputHash_StopsBetweenBlocks()
    {
        byte[] bytes = new byte[128 * 1024 + 1];
        bytes[^1] = 1;
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelingStream(bytes, cancellation);
        Assert.That(M8DecodeRunner.HashInput(stream, cancellation.Token), Is.Null);
        Assert.That(stream.Position, Is.EqualTo(64 * 1024));

        using var complete = new MemoryStream(bytes);
        Assert.That(M8DecodeRunner.HashInput(complete, CancellationToken.None), Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(bytes))));
    }

    /// <summary>
    ///     <para>在读取返回前同步触发取消。</para>
    ///     <para>Signals cancellation synchronously before returning from a read.</para>
    /// </summary>
    private sealed class CancelingStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes)
    {
        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            cancellation.Cancel();
            return read;
        }
    }

    /// <summary>
    ///     <para>即使定时器未取消令牌，看门狗也会按实际经过的时间过期。</para>
    ///     <para>The watchdog expires on elapsed time even when the timer has not canceled the token.</para>
    /// </summary>
    [Test]
    public void Watchdog_ExpiresWithoutTimerCallback()
    {
        var watchdog = new M8Watchdog(TimeSpan.FromMilliseconds(100));
        CancellationToken token = watchdog.Token;
        watchdog.Arm();
        // 停掉定时器，模拟回调尚未执行。
        watchdog.Dispose();

        Assert.That(SpinWait.SpinUntil(() => watchdog.HasExpired, TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(token.IsCancellationRequested, Is.False);
    }

    /// <summary>
    ///     <para>看门狗到期时保留输入路径与超时报告，不把中断的哈希记为文件故障。</para>
    ///     <para>Expiry preserves the input path and timeout report without misclassifying interrupted hashing as an I/O fault.</para>
    /// </summary>
    [Test]
    public void Decode_ExpiredWatchdogReportsTimeoutWithoutDigest()
    {
        string path = M8MediaSamples.S01SingleFrame();
        using var watchdog = new M8Watchdog(TimeSpan.Zero);
        Assert.That(watchdog.HasExpired, Is.False);
        watchdog.Arm();
        Assert.That(watchdog.HasExpired, Is.True);
        Assert.That(watchdog.Token.IsCancellationRequested, Is.True);
        M8Report report = M8DecodeRunner.Run(path, watchdog);
        Assert.That(report.Input?.Path, Is.EqualTo(path));
        Assert.That(report.Input?.Sha256, Is.Null);
        Assert.That(report.Input?.FileError, Is.Null);
        Assert.That(report.Summary?.TimedOut, Is.True);
        Assert.That(report.Summary?.Canceled, Is.False);
        Assert.That(report.Summary?.RunnerFault, Is.Null);
    }

    /// <summary>
    ///     <para>阻塞解码超时返回后，工作者仍可使用看门狗。</para>
    ///     <para>The worker can still access its watchdog after a blocked decode times out.</para>
    /// </summary>
    [Test]
    public void Decode_BlockedWorkerOwnsWatchdogAfterTimeout()
    {
        var resume = new TaskCompletionSource();
        var expired = new TaskCompletionSource<bool>();
        M8Report report = M8DecodeRunner.RunBounded("blocked", TimeSpan.Zero, (_, watchdog) =>
        {
            resume.Task.Wait(TimeSpan.FromSeconds(15));
            expired.SetResult(watchdog.Token.IsCancellationRequested);
            return new M8Report();
        });
        resume.SetResult();
        Assert.That(expired.Task.Wait(TimeSpan.FromSeconds(3)), Is.True);
        Assert.That(expired.Task.Result, Is.True);
        Assert.That(report.Summary?.TimedOut, Is.True);
        Assert.That(report.Checks.Single(c => c.Name == M8CheckNames.RunTimedOut).Status, Is.EqualTo(M8CheckStatus.Fail));
    }

    /// <summary>
    ///     <para>回读阻塞时保留已提交但未复制的帧。</para>
    ///     <para>A blocked copy preserves the submitted frame in the non-final snapshot.</para>
    /// </summary>
    [Test]
    public void Readback_BlockedCopyReportsLiveProgress()
    {
        var resume = new TaskCompletionSource();
        var engine = new RefusingEngine(false, resume.Task);
        var request = new M8ReadbackRequest(M8MediaSamples.S01SingleFrame(), 64, 48, M8Arguments.NoExpect, false, false, TimeSpan.FromSeconds(1));
        var watchdog = new M8Watchdog(request.Timeout);
        watchdog.Arm();
        M8Report report = M8ReadbackRunner.Run(request, watchdog, () => engine, null);
        resume.SetResult();
        Assert.That(SpinWait.SpinUntil(() => engine.Disposed, TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(report.Readback?.TimedOut, Is.True);
        Assert.That(report.Readback?.FramesSubmitted, Is.EqualTo(1));
        Assert.That(report.Readback?.FramesReadBack, Is.Zero);
        Assert.That(report.Playback?.Statistics.SubmittedFrames, Is.EqualTo(1));
        Assert.That(report.Playback?.Note, Does.Contain("非最终"));
    }

    /// <summary>
    ///     <para>回读在输入阶段超时时保留报告并跳过引擎创建。</para>
    ///     <para>A timeout during input identification preserves the report and skips engine creation.</para>
    /// </summary>
    [Test]
    public void Readback_ExpiredWatchdogStopsBeforeEngineCreation()
    {
        var request = new M8ReadbackRequest(M8MediaSamples.S01SingleFrame(), 64, 48, M8Arguments.NoExpect, false, false, TimeSpan.Zero);
        var watchdog = new M8Watchdog(request.Timeout);
        watchdog.Arm();
        M8Report report = M8ReadbackRunner.Run(request, watchdog, () => throw new InvalidOperationException(), null);
        Assert.That(report.Input?.Path, Is.EqualTo(request.InputPath));
        Assert.That(report.Input?.Sha256, Is.Null);
        Assert.That(report.Readback?.TimedOut, Is.True);
        Assert.That(report.Readback?.RunnerFault, Is.Null);
    }

    /// <summary>
    ///     <para>拒帧或设备故障后不能再次渲染旧画面。</para>
    ///     <para>Rejection and device failure must not trigger another render of stale pixels.</para>
    /// </summary>
    [TestCase(false, "rejected the source frame")]
    [TestCase(true, "Device unusable")]
    [TestCase(null, "Render refused")]
    public void Readback_TerminalRefusalStopsBeforeRetry(bool? deviceFailure, string reason)
    {
        var engine = new RefusingEngine(deviceFailure);
        var request = new M8ReadbackRequest(M8MediaSamples.S01SingleFrame(), 64, 48, M8Arguments.NoExpect, false, false, TimeSpan.FromSeconds(10));
        var watchdog = new M8Watchdog(request.Timeout);
        watchdog.Arm();
        M8Report report = M8ReadbackRunner.Run(request, watchdog, () => engine, null);

        Assert.That(report.Playback?.Capacity, Is.EqualTo(1));
        int attempts = deviceFailure is null ? M8ReadbackRunner.MaxConsecutiveRefusals : 1;
        Assert.That(engine.RenderCalls, Is.EqualTo(attempts));
        Assert.That(engine.CopiesAfterRefusal, Is.EqualTo(attempts - 1));
        Assert.That(report.Checks.Single(c => c.Name == M8CheckNames.NoRejectedFrames).Status,
                    Is.EqualTo(deviceFailure == false ? M8CheckStatus.Fail : M8CheckStatus.Pass));
        Assert.That(report.Readback?.RenderRefusedFrames, Is.EqualTo(1));
        Assert.That(report.Readback?.FramesReadBack, Is.EqualTo(0));
        Assert.That(report.Readback?.RunnerFault, Does.Contain(reason));
        Assert.That(report.Readback?.TimedOut, Is.False);
    }

    /// <summary>
    ///     <para>模拟首次渲染失败、重试会接受旧帧的引擎。</para>
    ///     <para>Simulates a first render failure followed by acceptance of stale content on retry.</para>
    /// </summary>
    private sealed class RefusingEngine(bool? deviceFailure, Task? resume = null) : IReadbackRenderEngine
    {
        internal int RenderCalls;
        internal int CopiesAfterRefusal;
        internal volatile bool Disposed;
        public bool RenderReadbackFrame() => ++RenderCalls > 1 ? deviceFailure.HasValue : resume is not null;
        public bool LastReadbackFrameRejected => deviceFailure == false && resume is null && RenderCalls == 1;
        public bool IsDeviceUnusable => deviceFailure == true && RenderCalls > 0;

        public bool TryCopyReadbackFrame(nint destination, int rowBytes)
        {
            if (RenderCalls == 0) return false;
            resume?.Wait(TimeSpan.FromSeconds(15));
            CopiesAfterRefusal++;
            return false;
        }

        public string BackendName => nameof(RefusingEngine);
        public string AdapterName => BackendName;
        public bool IsInitialized => true;
        public bool IsReadbackTargetAttached { get; private set; }
        public VideoRenderOptions RenderOptions { get; set; }
        public long ReadbackFrameCount => 0;
        public long ReadbackBytes => 0;
        public TimeSpan LastReadbackLatency => TimeSpan.Zero;
        public void Initialize() { }
        public void SubmitFrame(VideoFrameData frame) { }
        public void AttachReadbackTarget(int pixelWidth, int pixelHeight) => IsReadbackTargetAttached = true;

        public Task DetachReadbackTargetAsync()
        {
            IsReadbackTargetAttached = false;
            return Task.CompletedTask;
        }

        public void SetHookShaders(IReadOnlyList<MpvHookShader> shaders) => throw new NotSupportedException();
        public void AttachSurface(NativeSurfaceHandle surface, int pixelWidth, int pixelHeight) => throw new NotSupportedException();
        public void DetachSurface() => throw new NotSupportedException();
        public void RenderFrame() => throw new NotSupportedException();
        public void Resize(int pixelWidth, int pixelHeight) => throw new NotSupportedException();
        public void Dispose() => Disposed = true;
    }

    [OneTimeSetUp]
    public void RequirePackagedDesktopRuntime()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            Assert.Ignore("The packaged desktop FFmpeg libraries require win-x64.");
    }

    /// <summary>
    ///     <para>单帧输入走普通模式，声明 S01 时必须读满八帧。</para>
    ///     <para>Accepts a single frame in ordinary mode and requires eight frames for S01.</para>
    /// </summary>
    [Test]
    public void SingleFrame_RequiresOrdinaryMode()
    {
        using var reader = new MediaVideoReader();
        Assert.That(reader.Open(M8MediaSamples.S01SingleFrame(), CancellationToken.None).Succeeded, Is.True);
        var first = reader.ReadNext(CancellationToken.None);
        Assert.That(first.Status, Is.EqualTo(MediaReadStatus.Frame));
        using (var frame = first.Frame!)
        {
            Assert.That(M8PixelChecks.MatchesSource(M8Arguments.NoExpect, frame.Width, frame.Height, frame.SarNumerator, frame.SarDenominator,
                                                    frame.PixelFormat, frame.Color, frame.Hdr), Is.True);
        }

        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.EndOfStream));
        Assert.That(reader.DecodedFrameCount, Is.EqualTo(1));
        Assert.That(M8PixelChecks.MatchesFrameCount(M8Arguments.NoExpect, reader.DecodedFrameCount), Is.True);
        Assert.That(M8PixelChecks.MatchesFrameCount("s01", reader.DecodedFrameCount), Is.False);
        Assert.That(M8PixelChecks.MatchesFrameCount("s01", 7), Is.False);
        Assert.That(M8PixelChecks.MatchesFrameCount("s01", 8), Is.True);
        Assert.That(M8PixelChecks.MatchesFrameCount("s01", 9), Is.False);
    }

    /// <summary>
    ///     <para>即使输出比例相同，也要核对源尺寸和像素宽高比。</para>
    ///     <para>Checks source dimensions and SAR even when display proportions match.</para>
    /// </summary>
    [TestCase("s06a", 720, 576, 16, 15, true)]
    [TestCase("s06a", 360, 288, 16, 15, false)]
    [TestCase("s06a", 720, 576, 1, 1, false)]
    [TestCase("s06b", 360, 640, 1, 1, true)]
    [TestCase("s06b", 180, 320, 1, 1, false)]
    [TestCase("s06b", 360, 640, 0, 0, false)]
    [TestCase("s06b", 360, 640, 16, 15, false)]
    public void S06_RequiresSourceGeometry(string sample, int width, int height, int numerator, int denominator, bool expected)
    {
        Assert.That(M8PixelChecks.MatchesSource(sample, width, height, numerator, denominator, MediaPixelFormat.Yuv420P, default, default),
                    Is.EqualTo(expected));
    }

    /// <summary>
    ///     <para>S03a 不做绝对像素比对，仍须逐项验证十位格式和色彩标签。</para>
    ///     <para>Checks the ten-bit format and color tags of S03a independently of absolute pixel comparisons.</para>
    /// </summary>
    [Test]
    public void S03a_RequiresTenBitBt2020PqLimited()
    {
        static MediaColorField Field(MediaColorValue value) => new(value, null, MediaColorFieldSource.Default, null);
        static bool Matches(MediaColorInfo color, MediaPixelFormat format = MediaPixelFormat.Yuv420P10Le) =>
            M8PixelChecks.MatchesSource("s03a", 96, 64, 1, 1, format, color, MediaHdrMetadata.None);

        var bt2020 = Field(MediaColorValue.Bt2020);
        var color = new MediaColorInfo(bt2020, bt2020, Field(MediaColorValue.Pq), Field(MediaColorValue.Limited), null);
        Assert.That(Matches(color), Is.True);
        Assert.That(Matches(color, MediaPixelFormat.Yuv420P), Is.False);
        Assert.That(Matches(color with { Matrix = Field(MediaColorValue.Bt709) }), Is.False);
        Assert.That(Matches(color with { Primaries = Field(MediaColorValue.Bt709) }), Is.False);
        Assert.That(Matches(color with { Transfer = Field(MediaColorValue.Bt1886) }), Is.False);
        Assert.That(Matches(color with { Range = Field(MediaColorValue.Full) }), Is.False);
    }

    /// <summary>
    ///     <para>最高灰阶应精确映射到目标白点，超差两码仍须失败。</para>
    ///     <para>The brightest grey maps to target white. A two-code deviation must still fail.</para>
    /// </summary>
    [Test]
    public void S03c_WhiteEndpointHasAnIndependentReference()
    {
        var color = M8PixelReference.HdrBt2020PqLimited10;
        Assert.That(M8PixelReference.ForSample("s03c"), Is.EqualTo(color));
        Assert.That(M8PixelReference.Bt2390Eetf(1000, 1000, 203), Is.EqualTo(203));
        var white = M8PixelReference.ToDisplay(color, 723, 512, 512);
        Assert.That(M8PixelReference.Round(white), Is.EqualTo(new M8ReferenceCodes(true, 255, 255, 255)));
        Assert.That(M8PixelChecks.ExpectedBox("s03c"), Is.EqualTo(new M8PixelRect(0, 40, 1280, 640)));

        byte[] pixels = [255, 255, 255, 255, 255, 255, 255, 255];
        var frame = new M8BgraFrame(pixels, 8, 2, 1);
        var block = new M8SampleBlock("grey7", 0, 0, 2, 1, 723, 512, 512);
        int tolerance = M8PixelChecks.ChannelTolerance("s03c");
        Assert.That(tolerance, Is.EqualTo(1));
        Assert.That(M8PixelChecks.SampleReference(frame, block, white, tolerance).Flat, Is.True);
        pixels[4] = 253;
        var changed = M8PixelChecks.SampleReference(frame, block, white, tolerance);
        Assert.That(changed.Flat, Is.False);
        Assert.That(changed.WithinTolerance, Is.False);
    }

    /// <summary>
    ///     <para>竖屏的两条半像素边界均包含像素中心，紧邻的黑边不允许偏离一个码值。</para>
    ///     <para>Both half-pixel edges include pixel centers. Adjacent bars reject even a one-code deviation.</para>
    /// </summary>
    [Test]
    public void S06b_ClosedEdgesPreserveStrictBlackBars()
    {
        byte[] pixels = new byte[1280 * 720 * 4];
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        pixels[437 * 4] = 255;
        pixels[(719 * 1280 + 842) * 4] = 255;
        var frame = new M8BgraFrame(pixels, 1280 * 4, 1280, 720);
        var content = M8PixelChecks.ContentRect("s06b");
        var expected = M8PixelChecks.ExpectedBox("s06b");
        var layout = M8PixelChecks.Measure(frame, content);
        Assert.That(expected.Width, Is.EqualTo(405));
        Assert.That(M8PixelChecks.EdgeDeviation(layout, expected), Is.EqualTo(1));
        Assert.That(layout.NonBlackBarPixels, Is.Zero);

        pixels[436 * 4] = 1;
        pixels[843 * 4] = 1;
        Assert.That(M8PixelChecks.Measure(frame, content).NonBlackBarPixels, Is.EqualTo(2));
    }

    /// <summary>
    ///     <para>灰阶条码值等于 64 + round(876 × PQ OETF(目标亮度))，PQ OETF 用 ST.2084 的常数独立标量计算。</para>
    ///     <para>Each grey code equals 64 + round(876 × PQ OETF(target luminance)), with the PQ OETF computed as an independent scalar function from the ST.2084 constants.</para>
    /// </summary>
    [Test]
    public void Definition_GreyCodesFollowThePqTransferFunction()
    {
        int[] nits = M8MediaSamples.S03cLumaNits;
        Assert.That(M8MediaSamples.S03cLumaCodes, Has.Length.EqualTo(nits.Length));
        Assert.That(M8MediaSamples.S03cLumaCodes[Array.IndexOf(nits, 100)], Is.EqualTo(M8MediaSamples.S03cColorLuma), "色块区与 100 nits 灰阶条同一亮度。");

        for (int bar = 0; bar < nits.Length; bar++)
        {
            int expected = 64 + (int)Math.Round(876d * PqOetf(nits[bar]));
            Assert.That(M8MediaSamples.S03cLumaCodes[bar], Is.EqualTo(expected), $"{nits[bar]} nits");
        }

        // 反向核对：把码值还原成亮度，与目标亮度的偏差不超过半个量化步长（约 0.6% 的相对误差）。
        for (int bar = 0; bar < nits.Length; bar++)
        {
            double decoded = PqEotf((M8MediaSamples.S03cLumaCodes[bar] - 64) / 876d);
            Assert.That(Math.Abs(decoded - nits[bar]), Is.LessThanOrEqualTo(0.006 * nits[bar] + 0.05), $"{nits[bar]} nits");
        }
    }

    /// <summary>
    ///     <para>解码出的每一帧逐行等于样本定义，色彩标签为矩阵 Bt2020、原色 Bt2020、传输 Pq、量程 Limited，没有 HDR 静态元数据，像素宽高比 1:1。</para>
    ///     <para>Every decoded frame equals the sample definition row by row, with matrix Bt2020, primaries Bt2020, transfer Pq and range Limited, no HDR static metadata and square pixels.</para>
    /// </summary>
    [Test]
    public void S03c_DecodedFramesMatchTheDefinition()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaVideoReader();
        MediaOpenResult opened = reader.Open(M8MediaSamples.S03cReference(), CancellationToken.None);
        Assert.That(opened.Succeeded, Is.True, $"open failed: {opened.Error.Kind} {opened.Error.Message} {opened.Error.Detail}");
        MediaTrackSnapshot tracks = opened.Tracks!;
        Assert.That(tracks.FormatName, Is.EqualTo("matroska,webm"));
        Assert.That(tracks.Tracks, Has.Count.EqualTo(1));
        Assert.That(tracks.SelectedVideoIndex, Is.Zero);
        MediaVideoTrackInfo video = tracks.Tracks[0].Video!;
        Assert.That((video.Width, video.Height, video.PixelFormatName), Is.EqualTo((128, 64, "yuv420p10le")));

        byte[] expected = M8MediaSamples.BuildS03cFrame();
        var geometry = new MediaPlaneGeometry(128, 64, MediaPixelFormat.Yuv420P10Le);
        for (int index = 0; index < M8MediaSamples.S03cFrames; index++)
        {
            MediaReadResult result = reader.ReadNext(CancellationToken.None);
            Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Frame), $"frame {index}: {result.Error.Kind} {result.Error.Message} {result.Error.Detail}");
            DecodedVideoFrame frame = result.Frame!;
            Assert.That((frame.Width, frame.Height, frame.PixelFormat, frame.PlaneCount), Is.EqualTo((128, 64, MediaPixelFormat.Yuv420P10Le, 3)));
            Assert.That(M8MediaSamples.EffectivePixelHash(frame), Is.EqualTo(M8MediaSamples.EffectivePixelHash(geometry, expected)), $"frame {index}");

            // 上半幅（第 0～31 行）第 bar 条：亮度 = 灰阶码值，U = V = 中性值。
            ReadOnlySpan<byte> luma = frame.GetPlane(0);
            int lumaStride = frame.GetPlaneStride(0), chromaStride = frame.GetPlaneStride(1);
            ReadOnlySpan<byte> u = frame.GetPlane(1), v = frame.GetPlane(2);
            int bars = M8MediaSamples.S03cLumaCodes.Length;
            for (int bar = 0; bar < bars; bar++)
            {
                int column = bar * 16 + 8;
                Assert.That(Sample(luma, lumaStride, column, 16), Is.EqualTo(M8MediaSamples.S03cLumaCodes[bar]), $"灰阶条 {bar}");
                Assert.That(Sample(luma, lumaStride, column, 31), Is.EqualTo(M8MediaSamples.S03cLumaCodes[bar]), $"灰阶条 {bar} 下沿");

                // 下半幅（第 32～63 行）第 bar 个色块：亮度取色块亮度，(U, V) 取样本定义。
                Assert.That(Sample(luma, lumaStride, column, 32), Is.EqualTo(M8MediaSamples.S03cColorLuma), $"色块 {bar}");
                (int patchU, int patchV) = M8MediaSamples.S03cColorPatches[bar];
                Assert.That(Sample(u, chromaStride, bar * 8 + 4, 24), Is.EqualTo(patchU), $"色块 {bar} 的 U");
                Assert.That(Sample(v, chromaStride, bar * 8 + 4, 24), Is.EqualTo(patchV), $"色块 {bar} 的 V");
            }

            Assert.That(Sample(u, chromaStride, 4, 8), Is.EqualTo(M8MediaSamples.S03cNeutralChroma));
            Assert.That(Sample(v, chromaStride, 4, 8), Is.EqualTo(M8MediaSamples.S03cNeutralChroma));
            Assert.That((frame.Color.Matrix.Value, frame.Color.Primaries.Value, frame.Color.Transfer.Value, frame.Color.Range.Value),
                        Is.EqualTo((MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited)));
            Assert.That(frame.Hdr, Is.EqualTo(MediaHdrMetadata.None), "样本没有静态元数据，内容峰值回退到渲染选项。");
            Assert.That(frame.Diagnostic, Is.Null);
            Assert.That((frame.SarNumerator, frame.SarDenominator), Is.EqualTo((1, 1)), "Y4M 头部 A1:1。");
            frame.Dispose();
        }

        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.EndOfStream));
        Assert.That(reader.DecodedFrameCount, Is.EqualTo(M8MediaSamples.S03cFrames));
        reader.Dispose();
        Assert.That(reader.OutstandingFrameCount, Is.Zero);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline), "原生对象全部归还。");
    }

    // 取平面 (x, y) 处的 16 位小端样本。
    private static int Sample(ReadOnlySpan<byte> plane, int stride, int x, int y) => BinaryPrimitives.ReadUInt16LittleEndian(plane.Slice(y * stride + x * 2, 2));

    // SMPTE ST.2084 的 OETF 与 EOTF，常数取自标准；只用于核对本样本码值的含义。
    private static double PqOetf(double nits)
    {
        const double m1 = 2610.0 / 16384, m2 = 2523.0 / 4096 * 128, c1 = 3424.0 / 4096, c2 = 2413.0 / 4096 * 32, c3 = 2392.0 / 4096 * 32;
        double y = Math.Pow(nits / 10000, m1);
        return Math.Pow((c1 + c2 * y) / (1 + c3 * y), m2);
    }

    private static double PqEotf(double code)
    {
        const double m1 = 2610.0 / 16384, m2 = 2523.0 / 4096 * 128, c1 = 3424.0 / 4096, c2 = 2413.0 / 4096 * 32, c3 = 2392.0 / 4096 * 32;
        double p = Math.Pow(code, 1 / m2);
        return 10000 * Math.Pow(Math.Max(p - c1, 0) / (c2 - c3 * p), 1 / m1);
    }
}
