using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Banned.Video.Core.Models;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;

namespace Banned.Video.Tests;

/// <summary>
///     <para>用受控样本验证持续解码会话：逐帧字节、时间戳、排空、HDR、像素宽高比、轨道选择、输入拒绝、失败注入、重复打开与跨会话隔离。</para>
///     <para>Verifies the continuous decoding session with controlled samples: per-frame bytes, timestamps, draining, HDR, sample aspect ratio, track selection, input rejection, fault injection, repeated opens and isolation between sessions.</para>
/// </summary>
[TestFixture]
public sealed class MediaVideoReaderTests
{
    /// <summary><para>单次打开后逐包分派两轨，取消与重复释放不遗留借用。</para>
    /// <para>Dispatches both streams after one open and checks cancellation and repeated disposal.</para></summary>
    [Test]
    public void DemuxerReturnsBothStreams()
    {
        string path = M8MediaSamples.S02LongAudio();
        using var demux = new MediaDemuxer();
        Assert.That(demux.Open(path, default).Succeeded, Is.True);
        Assert.Throws<InvalidOperationException>(() => demux.Open(path, default));
        Assert.Throws<OperationCanceledException>(() => demux.ReadPacket(new CancellationToken(true)));
        int[] counts = new int[2];
        while (demux.ReadPacket(default) is int index)
        {
            if (counts[index]++ == 0) Assert.Throws<InvalidOperationException>(() => demux.ReadPacket(default));
            demux.UnrefPacket();
        }
        Assert.That(counts, Is.All.Positive);
        demux.Dispose();
        Assert.That(demux.CleanupFault, Is.Null);
        Assert.Throws<ObjectDisposedException>(() => demux.ReadPacket(default));
    }

    /// <summary><para>默认音轨优先，失败后按索引回退。</para>
    /// <para>Prefers default audio and falls back in index order on failure.</para></summary>
    [Test]
    public void AudioSelectionRecordsRejections()
    {
        var first = new MediaTrackInfo(0, MediaTrackKind.Audio, "pcm", 1, false, false, null, 1, 48000, null, null);
        MediaTrackInfo[] tracks = [first with { Index = 1 }, first, first with { Index = 2, IsDefault = true }];
        Assert.That(MediaTrackSelection.SelectAudio(tracks, _ => true, _ => null).SelectedIndex, Is.EqualTo(2));
        var fallback = MediaTrackSelection.SelectAudio(tracks, t => t.Index != 0,
            t => t.IsDefault ? MediaTrackRejectionReason.DecoderOpenFailed : null);
        Assert.That(fallback.SelectedIndex, Is.EqualTo(1));
        Assert.That(fallback.Rejected.Select(r => r.Reason),
                    Is.EqualTo(new[] { MediaTrackRejectionReason.DecoderOpenFailed, MediaTrackRejectionReason.NoDecoder }));

        // 无音轨时返回负索引且无故障、无拒绝记录
        var videoOnly = new MediaTrackInfo(0, MediaTrackKind.Video, "h264", 1, true, false, null, 1, 1000, null, null);
        var noAudio = MediaTrackSelection.SelectAudio([videoOnly], _ => true, _ => null);
        Assert.That(noAudio.SelectedIndex, Is.EqualTo(-1));
        Assert.That(noAudio.Failure, Is.EqualTo(MediaErrorKind.None));
        Assert.That(noAudio.Rejected, Is.Empty);

        // 全部音轨均不可解码时，按最接近可解码的失败原因汇总并记录全部拒绝项
        var allNoDecoder = MediaTrackSelection.SelectAudio(tracks, _ => false, _ => null);
        Assert.That(allNoDecoder.SelectedIndex, Is.EqualTo(-1));
        Assert.That(allNoDecoder.Failure, Is.EqualTo(MediaErrorKind.NoDecoder));
        Assert.That(allNoDecoder.Rejected, Has.Count.EqualTo(3));

        var allFailed = MediaTrackSelection.SelectAudio(
            tracks,
            t => t.Index == 2,
            _ => MediaTrackRejectionReason.DecoderOpenFailed);
        Assert.That(allFailed.SelectedIndex, Is.EqualTo(-1));
        Assert.That(allFailed.Failure, Is.EqualTo(MediaErrorKind.DecoderError));
        Assert.That(allFailed.Rejected.Select(r => (r.StreamIndex, r.Reason)), Is.EqualTo(new[]
        {
            (2, MediaTrackRejectionReason.DecoderOpenFailed),
            (0, MediaTrackRejectionReason.NoDecoder),
            (1, MediaTrackRejectionReason.NoDecoder)
        }));
    }

    /// <summary>
    ///     <para>解复用器在仍持有未归还包时直接释放，必须安全清理且原生对象计数归零。</para>
    ///     <para>Disposing MediaDemuxer while holding an unreturned packet cleans up safely with zero native leaks.</para>
    /// </summary>
    [Test]
    public void Demuxer_DisposeWhileHoldingUnreturnedPacket_ReleasesCleanly()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var demux = new MediaDemuxer();
        Assert.That(demux.Open(M8MediaSamples.S02AudioVideo(), default).Succeeded, Is.True);
        Assert.That(demux.ReadPacket(default), Is.Not.Null);

        // 不调用 UnrefPacket 直接释放，验证内部释放借用包并归零原生对象
        demux.Dispose();
        demux.Dispose();
        Assert.That(demux.CleanupFault, Is.Null);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
    }

    /// <summary>
    ///     <para>仅在目标包读取回调内访问当前包。</para>
    ///     <para>Accesses the current packet only during the target packet callback.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_packet")]
    private static extern ref nint CurrentPacket(MediaDemuxer demuxer);

    /// <summary><para>定位损坏注入的包所有者。</para>
    /// <para>Locates the packet owner for corruption injection.</para></summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_demuxer")]
    private static extern ref MediaDemuxer PacketOwner(MediaVideoReader reader);

    /// <summary>
    ///     <para>仅在收帧回调内访问接收帧。</para>
    ///     <para>Accesses the received frame only during the frame callback.</para>
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_frame")]
    private static extern ref nint CurrentFrame(MediaVideoReader reader);

    /// <summary>
    ///     <para>显式损坏标记必须阻止帧交付，保留失败原因并释放会话。</para>
    ///     <para>Explicit corruption must prevent delivery, preserve the failure and release the session.</para>
    /// </summary>
    [TestCase(true, false, "AV_PKT_FLAG_CORRUPT")]
    [TestCase(false, false, "frame is corrupt")]
    [TestCase(false, true, "decode_error_flags=0x4")]
    public void ReadNext_ExplicitCorruptionFailsAndReleasesSession(bool packet, bool decodeError, string diagnostic)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S01EightFrames();
        using var reader = new MediaVideoReader();
        Open(reader, path);
        var target = packet ? MediaDecodeStage.TargetPacketRead : MediaDecodeStage.FrameReceived;
        reader.SetStageHook(stage =>
        {
            if (stage != target) return;
            nint owner = packet ? CurrentPacket(PacketOwner(reader)) : CurrentFrame(reader);
            int offset = packet ? (int)Marshal.OffsetOf<AVPacket>(nameof(AVPacket.flags))
                : (int)Marshal.OffsetOf<AVFrame>(decodeError ? nameof(AVFrame.decode_error_flags) : nameof(AVFrame.flags));
            int mask = packet ? ffmpeg.AV_PKT_FLAG_CORRUPT
                : decodeError ? ffmpeg.FF_DECODE_ERROR_CONCEALMENT_ACTIVE : ffmpeg.AV_FRAME_FLAG_CORRUPT;
            Marshal.WriteInt32(owner, offset, Marshal.ReadInt32(owner, offset) | mask);
        });

        MediaReadResult result = reader.ReadNext(CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Failed));
        Assert.That(result.Frame, Is.Null);
        Assert.That(result.Error.Kind, Is.EqualTo(MediaErrorKind.InvalidData));
        Assert.That(result.Error.Message, Does.Contain(diagnostic).And.Contain(target.ToString()));
        Assert.That(reader.DecodedFrameCount, Is.Zero);
        Assert.That(reader.ReadNext(CancellationToken.None).Error, Is.EqualTo(result.Error));
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    // 独立参考值：按样本定义用另一段程序（perl）生成同样的字节后计算的 SHA-256。
    private const string S01FileHash = "074ee734f5359884c6123b162bde3fce9b29e750a663a2a150f7d04b801b5a64";
    private const string S01SingleFileHash = "99555cbf13ad9358648e993d876e5b09239dd252d79b3507b6dca8611610e73c";
    private const string S01ChromaHash = "7f3e5e4e65eca4390e9242558012bc9bdad133d7ac9f6aed53fa156a2288f73b";
    private static readonly string[] S01LumaHashes =
    [
        "af726ece5bda15bba10c7e64aac18910d341bbcc62c992753380bd5704c46a72",
        "a34b74fc547b26524a23ec663cf89aa78f5479c4f467fee740266d9df2782e65",
        "7f1d7e4b94cb34b826b1a1f846af838667fbb15ef0f7451d874cbcdc5fd909d2",
        "ef81d010e0832539e136d88c8806142b2efbe0cde2aef327915ce11f72895608",
        "cf1654924297959de37f5cfa9da146045f62f079166371ca842f17de0eafa342",
        "f8c9a33c683155185c719bd8b0c7cbe7a2caef7e8038703d7a916a786353c331",
        "3b5a572a5f42d57cc4c2fa9bac866929bffb8a80982b54871070d36aebf522db",
        "5234ada1b95e80e7f8914e199d8ff760b5ea2a34b12ccd5eaee89890f872dee8"
    ];

    // 失败注入里所有等待的上限，只作防挂起保护：到达竞争点由受控事件确认，不靠等待时长驱动断言。
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

    [OneTimeSetUp]
    public void RequirePackagedDesktopRuntime()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            Assert.Ignore("The packaged desktop FFmpeg libraries require win-x64.");
    }

    /// <summary>
    ///     <para>输出实际加载的原生 FFmpeg 库及版本、许可证、配置，并核对 ABI 主版本。</para>
    ///     <para>Prints the actually loaded native FFmpeg libraries with versions, license and configuration, and checks the ABI major versions.</para>
    /// </summary>
    [Test]
    public void NativeLibraries_ArePackagedAndValidated()
    {
        IReadOnlyList<FFmpegLibraryInfo> libraries = FFmpegLibraries.Load();

        foreach (FFmpegLibraryInfo library in libraries)
        {
            TestContext.Out.WriteLine($"LIB {library.Name} {library.Version} license=[{library.License}] path={library.Path}");
            TestContext.Out.WriteLine($"    configuration={library.Configuration}");
        }

        Assert.That(libraries.Select(info => (info.Name, info.Version.Major)), Is.EquivalentTo(new[]
        {
            ("avutil", 61), ("swresample", 7), ("swscale", 10), ("avcodec", 63), ("avformat", 63), ("avfilter", 12), ("avdevice", 63)
        }));
        Assert.That(libraries.Select(info => info.License), Is.All.StartWith("LGPL version 3"), "只接受 LGPL 构建的共享库。");
    }

    /// <summary>
    ///     <para>输出测试实际使用的 ffmpeg 可执行文件与编码器可用性，供报告引用。</para>
    ///     <para>Prints the ffmpeg executable actually used by the tests and the encoder availability for the report.</para>
    /// </summary>
    [Test]
    public void SampleTools_AreReported()
    {
        (string path, string version) = M8MediaSamples.DescribeCli();
        TestContext.Out.WriteLine($"CLI {version}");
        TestContext.Out.WriteLine($"    path={path}");
        foreach (var (name, available) in M8MediaSamples.EncoderAvailability())
            TestContext.Out.WriteLine($"    encoder {name}={(available ? "yes" : "no")}");

        Assert.That(version, Does.StartWith("ffmpeg version "));
        Assert.That(File.Exists(path), Is.True, path);
    }

    /// <summary>
    ///     <para>S01 的 8 帧逐字节等于生成数据（Y / U / V 分别按步长逐行比较），PTS 0..7、时长 40 ms，随后返回流结束。</para>
    ///     <para>The 8 S01 frames equal the generated data byte for byte (Y / U / V compared row by row with the stride), PTS 0..7 with a 40 ms duration, followed by end of stream.</para>
    /// </summary>
    [Test]
    public void S01_EightFramesMatchGeneratedBytesAndTiming()
    {
        string path = M8MediaSamples.S01EightFrames();
        Assert.That(M8MediaSamples.Sha256Hex(File.ReadAllBytes(path)), Is.EqualTo(S01FileHash), "样本定义的独立参考哈希。");
        Assert.That(new FileInfo(path).Length, Is.EqualTo(36953), "41 字节头部加 8 × (6 字节 FRAME 标记 + 4608 字节平面)。");
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaVideoReader();
        MediaTrackSnapshot tracks = Open(reader, path).Tracks!;

        Assert.That(tracks.FormatName, Is.EqualTo("yuv4mpegpipe"));
        Assert.That(tracks.Tracks, Has.Count.EqualTo(1));
        Assert.That(tracks.SelectedVideoIndex, Is.Zero);
        MediaTrackInfo stream = tracks.Tracks[0];
        MediaVideoTrackInfo video = stream.Video!;
        Assert.That(stream.Kind, Is.EqualTo(MediaTrackKind.Video));
        Assert.That((video.Width, video.Height, video.PixelFormatName), Is.EqualTo((64, 48, "yuv420p")));
        Assert.That(video.PixelFormat, Is.EqualTo(MediaPixelFormat.Yuv420P));
        Assert.That((stream.TimeBaseNumerator, stream.TimeBaseDenominator), Is.EqualTo((1, 25)));

        for (int index = 0; index < M8MediaSamples.S01Frames; index++)
        {
            DecodedVideoFrame frame = ReadFrame(reader, index);
            Assert.That((frame.Width, frame.Height, frame.PixelFormat, frame.PlaneCount), Is.EqualTo((64, 48, MediaPixelFormat.Yuv420P, 3)), $"frame {index}");
            Assert.That(PlaneHash(frame, 0), Is.EqualTo(S01LumaHashes[index]), $"frame {index} Y");
            Assert.That(PlaneHash(frame, 1), Is.EqualTo(S01ChromaHash), $"frame {index} U");
            Assert.That(PlaneHash(frame, 2), Is.EqualTo(S01ChromaHash), $"frame {index} V");
            AssertRowByRow(frame, M8MediaSamples.BuildS01Frame(index));
            Assert.That((frame.RawPts, frame.TimeBaseNumerator, frame.TimeBaseDenominator, frame.Duration), Is.EqualTo(((long)index, 1, 25, 1L)), $"frame {index} timing");
            Assert.That(Milliseconds(frame), Is.EqualTo(index * 40.0).Within(1e-9), $"frame {index} 换算为毫秒");
            Assert.That(frame.TotalBytes, Is.EqualTo(64 * 48 * 3 / 2));
            Assert.That((frame.SarNumerator, frame.SarDenominator), Is.EqualTo((1, 1)), "Y4M 头部 A1:1。");
            TestContext.Out.WriteLine($"S01 frame {index}: pts={frame.RawPts} tb=1/25 duration={frame.Duration} stride={frame.GetPlaneStride(0)}/{frame.GetPlaneStride(1)} Y={PlaneHash(frame, 0)} U={PlaneHash(frame, 1)} V={PlaneHash(frame, 2)}");
            frame.Dispose();
        }

        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.EndOfStream));
        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.EndOfStream), "结束后恒返回流结束。");
        Assert.That(reader.DecodedFrameCount, Is.EqualTo(8));
        Assert.That(reader.OpenedDecoderCount, Is.EqualTo(1));
        reader.Dispose();
        AssertReleased(reader, baseline, path, disposeCount: 1);
    }

    /// <summary>
    ///     <para>S01 单帧版本在 1 帧后返回流结束。</para>
    ///     <para>The single-frame S01 sample returns end of stream after one frame.</para>
    /// </summary>
    [Test]
    public void S01_SingleFrameEndsAfterOneFrame()
    {
        string path = M8MediaSamples.S01SingleFrame();
        Assert.That(M8MediaSamples.Sha256Hex(File.ReadAllBytes(path)), Is.EqualTo(S01SingleFileHash));
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaVideoReader();
        Open(reader, path);

        DecodedVideoFrame first = ReadFrame(reader, 0);
        Assert.That(first.RawPts, Is.Zero);
        Assert.That(PlaneHash(first, 0), Is.EqualTo(S01LumaHashes[0]));
        first.Dispose();
        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.EndOfStream));
        Assert.That(reader.DecodedFrameCount, Is.EqualTo(1));
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    /// <summary>
    ///     <para>未标记颜色的 SDR 视频（Y4M 头部不带色彩标记）按默认策略取值：标清高度下 Bt601、Bt1886、Limited，且没有 HDR 元数据。</para>
    ///     <para>An untagged SDR video (Y4M header without colour tags) takes the default policy: Bt601 at standard-definition height, Bt1886, Limited, and no HDR metadata.</para>
    /// </summary>
    [Test]
    public void S01_UntaggedVideoUsesDefaultColorPolicy()
    {
        using var reader = new MediaVideoReader();
        Open(reader, M8MediaSamples.S01EightFrames());
        DecodedVideoFrame frame = ReadFrame(reader, 0);

        Assert.That(frame.Color.Matrix, Is.EqualTo(new MediaColorField(MediaColorValue.Bt601, null, MediaColorFieldSource.Default, null)));
        Assert.That(frame.Color.Primaries, Is.EqualTo(new MediaColorField(MediaColorValue.Bt601, null, MediaColorFieldSource.Default, null)));
        Assert.That(frame.Color.Transfer, Is.EqualTo(new MediaColorField(MediaColorValue.Bt1886, null, MediaColorFieldSource.Default, null)));
        Assert.That(frame.Color.Range, Is.EqualTo(new MediaColorField(MediaColorValue.Limited, null, MediaColorFieldSource.Default, null)));
        Assert.That(frame.Hdr, Is.EqualTo(MediaHdrMetadata.None));
        Assert.That(frame.Diagnostic, Is.Null, "默认取值不是错误，不产生诊断。");
        frame.Dispose();
    }

    /// <summary>
    ///     <para>S02 三个封装的轨道清单正确；有效像素哈希序列与归零 PTS 序列逐帧相同（50 帧，末帧 1960 ms）；音轨更长时视频仍在末帧后结束，且只为视频轨打开解码器。</para>
    ///     <para>The three S02 containers report the right track lists; their effective pixel hash and zero-based PTS sequences are identical frame by frame (50 frames, last at 1960 ms); a longer audio track still ends the video after its last frame, and a decoder is opened only for the video track.</para>
    /// </summary>
    [Test]
    public void S02_ThreeContainersDecodeIdentically()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var runs = new List<(string Name, MediaTrackSnapshot Tracks, string[] Hashes, long[] Pts)>();
        foreach (var (name, path) in new[] { ("v", M8MediaSamples.S02Video()), ("av", M8MediaSamples.S02AudioVideo()), ("long", M8MediaSamples.S02LongAudio()) })
        {
            using var reader = new MediaVideoReader();
            MediaTrackSnapshot tracks = Open(reader, path).Tracks!;
            var hashes = new List<string>();
            var pts = new List<long>();
            MediaReadResult result;
            while ((result = Read(reader, hashes, pts)).Status == MediaReadStatus.Frame) { }

            Assert.That(result.Status, Is.EqualTo(MediaReadStatus.EndOfStream), $"{name}.mkv: {result.Status} {result.Error.Kind} {result.Error.Message} {result.Error.Detail}");
            Assert.That(reader.CleanupFault, Is.Null);
            Assert.That(reader.OpenedDecoderCount, Is.EqualTo(1), $"{name}.mkv 只为视频轨打开一个解码器。");
            runs.Add((name, tracks, hashes.ToArray(), pts.ToArray()));
            AssertReleased(reader, baseline, path, disposeCount: 0);
        }

        Assert.That(runs[0].Tracks.FormatName, Is.EqualTo("matroska,webm"));
        Assert.That(runs[0].Tracks.Tracks.Select(track => track.Kind), Is.EqualTo(new[] { MediaTrackKind.Video }));
        Assert.That(runs[1].Tracks.Tracks.Select(track => track.Kind), Is.EqualTo(new[] { MediaTrackKind.Video, MediaTrackKind.Audio }), "av.mkv");
        Assert.That(runs[2].Tracks.Tracks.Select(track => track.Kind), Is.EqualTo(new[] { MediaTrackKind.Audio, MediaTrackKind.Video }), "long.mkv 音频在流索引 0。");
        Assert.That(runs[2].Tracks.SelectedVideoIndex, Is.EqualTo(1), "仍选中视频轨。");
        Assert.That(runs[2].Tracks.Tracks[0].CodecName, Is.EqualTo("pcm_s16le"));
        Assert.That(runs[2].Tracks.ContainerDurationInTimeBase, Is.EqualTo(3_000_000), "容器时长 3 s（微秒）。");
        Assert.That(runs[1].Tracks.ContainerDurationInTimeBase, Is.EqualTo(2_000_000));

        Assert.That(runs[0].Hashes, Has.Length.EqualTo(M8MediaSamples.S02Frames));
        Assert.That(runs[1].Hashes, Is.EqualTo(runs[0].Hashes), "有效像素哈希序列逐帧相同。");
        Assert.That(runs[2].Hashes, Is.EqualTo(runs[0].Hashes), "有效像素哈希序列逐帧相同。");
        Assert.That(runs[1].Pts, Is.EqualTo(runs[0].Pts));
        Assert.That(runs[2].Pts, Is.EqualTo(runs[0].Pts));
        Assert.That(runs[0].Pts, Is.EqualTo(Enumerable.Range(0, M8MediaSamples.S02Frames).Select(index => (long)index * 40)), "时间基 1/1000 下 50 fps 源每帧 40 ms。");
        Assert.That(runs[0].Pts[^1], Is.EqualTo(1960));
        TestContext.Out.WriteLine($"S02 first-frame hash={runs[0].Hashes[0]}");
        TestContext.Out.WriteLine($"S02 last-frame hash={runs[0].Hashes[^1]} last pts={runs[0].Pts[^1]} ms");
    }

    /// <summary>
    ///     <para>S02 的 v.mkv 只带量程标签（color_range=tv），矩阵、原色与传输函数未指定（由运行时包的 ffprobe 独立核实）：
    ///     量程逐字段取自标签，其余三个字段按默认策略取值（可见高度 180 &lt; 720，取 Bt601 与 Bt1886），来源为 Default。</para>
    ///     <para>The S02 file v.mkv carries only a range tag (color_range=tv) while matrix, primaries and transfer are unspecified (independently confirmed with the packaged ffprobe): the range is read from the tag field by field and the other three take the default policy (visible height 180 &lt; 720, so Bt601 and Bt1886), sourced as Default.</para>
    /// </summary>
    [Test]
    public void S02_UntaggedFieldsUseDefaultPolicyAndRangeTagIsRead()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S02Video();
        using var reader = new MediaVideoReader();
        Open(reader, path);
        DecodedVideoFrame frame = ReadFrame(reader, 0);

        Assert.That(frame.Color.Matrix, Is.EqualTo(new MediaColorField(MediaColorValue.Bt601, null, MediaColorFieldSource.Default, null)));
        Assert.That(frame.Color.Primaries, Is.EqualTo(new MediaColorField(MediaColorValue.Bt601, null, MediaColorFieldSource.Default, null)));
        Assert.That(frame.Color.Transfer, Is.EqualTo(new MediaColorField(MediaColorValue.Bt1886, null, MediaColorFieldSource.Default, null)));
        AssertTagged(frame.Color.Range, MediaColorValue.Limited, "mpeg");
        Assert.That(frame.Diagnostic, Is.Null, "未指定的字段走默认策略不是错误，不产生诊断。");
        Assert.That(frame.Hdr, Is.EqualTo(MediaHdrMetadata.None));
        Assert.That((frame.NominalRateNumerator, frame.NominalRateDenominator), Is.EqualTo((25, 1)));
        Assert.That(frame.Duration, Is.EqualTo(40), "时间基 1/1000 下每帧 40 个刻度。");
        frame.Dispose();
        reader.Dispose();
        AssertReleased(reader, baseline, path, disposeCount: 1);
    }

    /// <summary>
    ///     <para>显式写入 bt709 / bt709 / bt709 / tv 的样本，四个字段都取自标签（由运行时包的 ffprobe 独立核实）：
    ///     矩阵 Bt709、原色 Bt709、传输按 bt709 归一为 Bt1886、量程 Limited，逐字段来源为帧或流，且无诊断。</para>
    ///     <para>Every field of the sample tagged bt709 / bt709 / bt709 / tv is read from the tags (independently confirmed with the packaged ffprobe): matrix Bt709, primaries Bt709, transfer normalised from bt709 to Bt1886 and range Limited, each sourced from the frame or the stream, with no diagnostic.</para>
    /// </summary>
    [Test]
    public void S02_ContainerColorTagsAreReadPerField()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S08Bt709();
        using var reader = new MediaVideoReader();
        Open(reader, path);
        DecodedVideoFrame frame = ReadFrame(reader, 0);

        AssertTagged(frame.Color.Matrix, MediaColorValue.Bt709, "bt709");
        AssertTagged(frame.Color.Primaries, MediaColorValue.Bt709, "bt709");
        AssertTagged(frame.Color.Transfer, MediaColorValue.Bt1886, "bt709");
        AssertTagged(frame.Color.Range, MediaColorValue.Limited, "mpeg");
        Assert.That(frame.Diagnostic, Is.Null);
        Assert.That(frame.Hdr, Is.EqualTo(MediaHdrMetadata.None));
        frame.Dispose();
        reader.Dispose();
        AssertReleased(reader, baseline, path, disposeCount: 1);
    }

    /// <summary>
    ///     <para>S04 变帧率样本的真实 PTS 为 0 / 40 / 100 / 120 ms：流时间基 1/1000，毫秒 = PTS × 1 / 1000 × 1000。</para>
    ///     <para>The real PTS of the S04 variable-frame-rate sample is 0 / 40 / 100 / 120 ms: with a stream time base of 1/1000, milliseconds = PTS × 1 / 1000 × 1000.</para>
    /// </summary>
    [Test]
    public void S04_VariableFrameRateKeepsRealTimestamps()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S04Vfr();
        using var reader = new MediaVideoReader();
        MediaTrackSnapshot tracks = Open(reader, path).Tracks!;
        MediaTrackInfo stream = tracks.Tracks[tracks.SelectedVideoIndex];
        Assert.That((stream.TimeBaseNumerator, stream.TimeBaseDenominator), Is.EqualTo((1, 1000)));

        var timestamps = new List<(long RawPts, double Milliseconds, long Duration)>();
        MediaReadResult result;
        while ((result = reader.ReadNext(CancellationToken.None)).Status == MediaReadStatus.Frame)
        {
            timestamps.Add((result.Frame!.RawPts, Milliseconds(result.Frame), result.Frame.Duration));
            result.Frame.Dispose();
        }

        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.EndOfStream), result.Error.Message);
        Assert.That(timestamps.Select(item => item.RawPts), Is.EqualTo(new long[] { 0, 40, 100, 120 }), "50 fps 源第 0、2、5、6 帧。");
        Assert.That(timestamps.Select(item => item.Milliseconds), Is.EqualTo(new double[] { 0, 40, 100, 120 }).Within(1e-9));
        TestContext.Out.WriteLine($"S04 pts={string.Join("/", timestamps.Select(item => item.RawPts))} duration={string.Join("/", timestamps.Select(item => item.Duration))}");
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    /// <summary>
    ///     <para>S05 的解码器报告延迟帧（证明有 B 帧）；输出帧数完整且按显示顺序，首末帧 PTS 与画面标记符合定义，并记录排空信号发出前后的输出帧数。</para>
    ///     <para>The S05 decoder reports delayed frames (proving B-frames); the output frame count is complete and in display order, first and last PTS and the picture marker match the definition, and the frame counts before and after the drain signal are recorded.</para>
    /// </summary>
    [Test]
    public void S05_BFramesDrainFullyAndKeepTheEndMarker()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S05BFrames();
        using var reader = new MediaVideoReader();
        int framesBeforeDrain = -1;
        reader.SetStageHook(stage =>
        {
            if (stage == MediaDecodeStage.DrainRequested) framesBeforeDrain = (int)reader.DecodedFrameCount;
        });
        MediaTrackSnapshot tracks = Open(reader, path).Tracks!;
        MediaVideoTrackInfo video = tracks.Tracks[0].Video!;
        Assert.That(tracks.FormatName, Is.EqualTo("mov,mp4,m4a,3gp,3g2,mj2"));
        Assert.That(video.CodecFrameDelay, Is.GreaterThan(0), "mpeg4 -bf 2 需要重排缓冲。");
        Assert.That((tracks.Tracks[0].TimeBaseNumerator, tracks.Tracks[0].TimeBaseDenominator), Is.EqualTo((1, 12800)));

        var frames = new List<DecodedVideoFrame>();
        MediaReadResult result;
        while ((result = reader.ReadNext(CancellationToken.None)).Status == MediaReadStatus.Frame) frames.Add(result.Frame!);
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.EndOfStream), result.Error.Message);
        Assert.That(frames, Has.Count.EqualTo(M8MediaSamples.S05Frames));
        Assert.That(framesBeforeDrain, Is.InRange(0, M8MediaSamples.S05Frames - 1));
        TestContext.Out.WriteLine($"S05 delay={video.CodecFrameDelay} framesBeforeDrain={framesBeforeDrain} framesAfterDrain={M8MediaSamples.S05Frames - framesBeforeDrain}");

        DecodedVideoFrame first = frames[0], last = frames[^1];
        Assert.That(first.RawPts, Is.Zero, "首帧 PTS。");
        Assert.That(last.RawPts, Is.EqualTo(25088), "末帧 PTS：49 × 512（时间基 1/12800）。");
        Assert.That(Milliseconds(last), Is.EqualTo(1960.0).Within(1e-9));
        Assert.That(frames.Select(frame => frame.RawPts), Is.EqualTo(Enumerable.Range(0, M8MediaSamples.S05Frames).Select(index => (long)index * 512)), "输出按显示顺序。");
        Assert.That(frames.Select(frame => frame.Duration), Is.All.EqualTo(512));

        Assert.That(LumaMean(last, 0, 0, M8MediaSamples.S05MarkerSize, M8MediaSamples.S05MarkerSize), Is.GreaterThan(180), "末帧左上标记块为白。");
        Assert.That(LumaMean(last, 128, 64, 64, 64), Is.LessThan(48), "末帧标记块之外为黑底。");
        for (int index = 0; index < M8MediaSamples.S05Frames - 1; index++)
            Assert.That(LumaMean(frames[index], 0, 0, M8MediaSamples.S05MarkerSize, M8MediaSamples.S05MarkerSize), Is.LessThan(48), $"帧 {index} 不应带标记块。");

        foreach (DecodedVideoFrame frame in frames) frame.Dispose();
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    /// <summary>
    ///     <para>S03a 的 10-bit 低 10 位逐字节正确（0、1、64、512、940、1023），U / V 通道不互换，颜色标签与样本定义一致。</para>
    ///     <para>The S03a 10-bit low bits are byte-exact (0, 1, 64, 512, 940, 1023), the U / V channels are not swapped, and the colour tags match the sample definition.</para>
    /// </summary>
    [Test]
    public void S03a_TenBitSamplesMatchTheDefinition()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S03aTenBit();
        using var reader = new MediaVideoReader();
        MediaTrackSnapshot tracks = Open(reader, path).Tracks!;
        MediaVideoTrackInfo video = tracks.Tracks[tracks.SelectedVideoIndex].Video!;
        Assert.That((video.Width, video.Height, video.PixelFormatName), Is.EqualTo((96, 64, "yuv420p10le")));
        Assert.That(video.PixelFormat, Is.EqualTo(MediaPixelFormat.Yuv420P10Le));

        byte[] expected = M8MediaSamples.BuildS03aFrame();
        var geometry = new MediaPlaneGeometry(96, 64, MediaPixelFormat.Yuv420P10Le);
        for (int index = 0; index < M8MediaSamples.S03aFrames; index++)
        {
            DecodedVideoFrame frame = ReadFrame(reader, index);
            Assert.That((frame.Width, frame.Height, frame.PixelFormat, frame.PlaneCount), Is.EqualTo((96, 64, MediaPixelFormat.Yuv420P10Le, 3)));
            AssertRowByRow(frame, expected);
            Assert.That(M8MediaSamples.EffectivePixelHash(frame), Is.EqualTo(M8MediaSamples.EffectivePixelHash(geometry, expected)));

            ReadOnlySpan<byte> luma = frame.GetPlane(0);
            for (int bar = 0; bar < M8MediaSamples.S03aLumaLevels.Length; bar++)
            {
                // 第 bar 条占据亮度列 bar×16 … bar×16+15，取其中心列 bar×16+8 的 16 位小端样本。
                int sample = BinaryPrimitives.ReadUInt16LittleEndian(luma.Slice((bar * 16 + 8) * 2, 2));
                Assert.That(sample, Is.EqualTo(M8MediaSamples.S03aLumaLevels[bar]), $"亮度条 {bar} 取低 10 位。");
            }

            int chromaWidth = 48, chromaHeight = 32, chromaStride = frame.GetPlaneStride(1);
            ReadOnlySpan<byte> u = frame.GetPlane(1), v = frame.GetPlane(2);
            for (int y = 0; y < chromaHeight; y++)
            {
                for (int x = 0; x < chromaWidth; x++)
                {
                    int expectedU = x < chromaWidth / 2 ? M8MediaSamples.S03aLeftChroma : M8MediaSamples.S03aRightChroma;
                    int expectedV = x < chromaWidth / 2 ? M8MediaSamples.S03aRightChroma : M8MediaSamples.S03aLeftChroma;
                    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(u.Slice(y * chromaStride + x * 2, 2)), Is.EqualTo(expectedU), $"U({x},{y})");
                    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(y * chromaStride + x * 2, 2)), Is.EqualTo(expectedV), $"V({x},{y})");
                }
            }

            AssertTagged(frame.Color.Matrix, MediaColorValue.Bt2020, "bt2020nc");
            AssertTagged(frame.Color.Primaries, MediaColorValue.Bt2020, "bt2020");
            AssertTagged(frame.Color.Transfer, MediaColorValue.Pq, "smpte2084");
            AssertTagged(frame.Color.Range, MediaColorValue.Limited, "mpeg");
            Assert.That(frame.Hdr, Is.EqualTo(MediaHdrMetadata.None), "样本没有静态元数据。");
            Assert.That(frame.Diagnostic, Is.Null);
            Assert.That((frame.SarNumerator, frame.SarDenominator), Is.EqualTo((1, 1)), "Y4M 头部 A1:1。");
            frame.Dispose();
        }

        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.EndOfStream));
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    /// <summary>
    ///     <para>S03b 的 HDR 静态元数据四个字段与生成参数一致（母版最大 1000 cd/m²、最小 0.1 cd/m²、MaxCLL 1000、MaxFALL 400），证明容器静态元数据读取成立。</para>
    ///     <para>The four HDR static metadata fields of S03b equal the generation parameters (mastering max 1000 cd/m², min 0.1 cd/m², MaxCLL 1000, MaxFALL 400), proving that container static metadata is read.</para>
    /// </summary>
    [Test]
    public void S03b_HdrStaticMetadataMatchesGenerationParameters()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S03bHdr();
        using var reader = new MediaVideoReader();
        MediaTrackSnapshot tracks = Open(reader, path).Tracks!;
        Assert.That(tracks.FormatName, Is.EqualTo("mov,mp4,m4a,3gp,3g2,mj2"));
        MediaVideoTrackInfo video = tracks.Tracks[tracks.SelectedVideoIndex].Video!;
        Assert.That((video.Width, video.Height, video.PixelFormat), Is.EqualTo((320, 180, MediaPixelFormat.Yuv420P10Le)));

        int count = 0;
        MediaReadResult result;
        while ((result = reader.ReadNext(CancellationToken.None)).Status == MediaReadStatus.Frame)
        {
            DecodedVideoFrame frame = result.Frame!;
            Assert.That((frame.Width, frame.Height, frame.PixelFormat), Is.EqualTo((320, 180, MediaPixelFormat.Yuv420P10Le)));
            AssertTagged(frame.Color.Transfer, MediaColorValue.Pq, "smpte2084");
            AssertTagged(frame.Color.Matrix, MediaColorValue.Bt2020, "bt2020nc");
            AssertTagged(frame.Color.Primaries, MediaColorValue.Bt2020, "bt2020");
            Assert.That(frame.Hdr.MasteringDisplayMaxLuminance, Is.EqualTo(1000).Within(0.001f), "母版最大亮度：mdcv 以 0.0001 cd/m² 为单位写入 10000000。");
            Assert.That(frame.Hdr.MasteringDisplayMinLuminance, Is.EqualTo(M8MediaSamples.S03bMinLuminance).Within(0.0001f), "母版最小亮度：mdcv 写入 1000。");
            Assert.That(frame.Hdr.MaxContentLightLevel, Is.EqualTo(M8MediaSamples.S03bMaxContentLightLevel).Within(0.001f), "MaxCLL。");
            Assert.That(frame.Hdr.MaxFrameAverageLightLevel, Is.EqualTo(M8MediaSamples.S03bMaxFrameAverageLightLevel).Within(0.001f), "MaxFALL。");
            Assert.That(frame.Diagnostic, Is.Null, "有效元数据不产生诊断。");
            if (count == 0)
                TestContext.Out.WriteLine($"S03b hdr max={frame.Hdr.MasteringDisplayMaxLuminance} min={frame.Hdr.MasteringDisplayMinLuminance} MaxCLL={frame.Hdr.MaxContentLightLevel} MaxFALL={frame.Hdr.MaxFrameAverageLightLevel} diagnostic={frame.Diagnostic ?? "<null>"}");
            count++;
            frame.Dispose();
        }

        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.EndOfStream), result.Error.Message);
        Assert.That(count, Is.EqualTo(25));
        TestContext.Out.WriteLine($"S03b frames={count}");
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    /// <summary>
    ///     <para>S06 的像素宽高比分别为 16/15 与 1/1（流与帧一致）；未标记色彩时按高度取默认策略：576 与 640 行都是标清，取 Bt601 / Bt1886。</para>
    ///     <para>The sample aspect ratios of S06 are 16/15 and 1/1 (identical on stream and frame); without colour tags the default policy follows the height: both 576 and 640 lines are standard definition and take Bt601 / Bt1886.</para>
    /// </summary>
    [Test]
    public void S06_SampleAspectRatioIsReadFromTheContainer()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        foreach (var (path, width, height, numerator, denominator) in new[]
                 {
                     (M8MediaSamples.S06WideSar(), 720, 576, 16, 15), (M8MediaSamples.S06Square(), 360, 640, 1, 1)
                 })
        {
            using var reader = new MediaVideoReader();
            MediaVideoTrackInfo video = Open(reader, path).Tracks!.Tracks[0].Video!;
            Assert.That((video.Width, video.Height), Is.EqualTo((width, height)));
            Assert.That((video.SampleAspectRatioNumerator, video.SampleAspectRatioDenominator), Is.EqualTo((numerator, denominator)));

            DecodedVideoFrame frame = ReadFrame(reader, 0);
            Assert.That((frame.SarNumerator, frame.SarDenominator), Is.EqualTo((numerator, denominator)), path);
            Assert.That((frame.Width, frame.Height), Is.EqualTo((width, height)));
            Assert.That(frame.Color.Matrix, Is.EqualTo(new MediaColorField(MediaColorValue.Bt601, null, MediaColorFieldSource.Default, null)), path);
            Assert.That(frame.Color.Transfer, Is.EqualTo(new MediaColorField(MediaColorValue.Bt1886, null, MediaColorFieldSource.Default, null)), path);
            AssertTagged(frame.Color.Range, MediaColorValue.Limited, "mpeg");
            frame.Dispose();
            reader.Dispose();
            AssertReleased(reader, baseline, path, disposeCount: 1);
        }
    }

    /// <summary>
    ///     <para>验证各类无效输入的错误细节、资源释放和再次打开的结果。</para>
    ///     <para>Checks diagnostics, cleanup and repeated rejection for each invalid input.</para>
    /// </summary>
    [TestCase(nameof(MediaErrorKind.NoVideo), TestName = "S07_AudioOnly_IsNoVideo")]
    [TestCase(nameof(MediaErrorKind.OnlyCoverArt), TestName = "S07_CoverArtWithAudio_IsOnlyCoverArt")]
    [TestCase(nameof(MediaErrorKind.InvalidData), TestName = "S07_EmptyFile_IsInvalidData")]
    [TestCase(nameof(MediaErrorKind.RejectedInput), TestName = "S07_Playlist_IsRejectedInput")]
    [TestCase(nameof(MediaErrorKind.UnsupportedPixelFormat), TestName = "S07_UnsupportedPixelFormat_IsRejectedWithFormatName")]
    public void S07_RejectedFile_ReportsReasonAndReleasesResources(string errorKind)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var expected = Enum.Parse<MediaErrorKind>(errorKind);
        string path = expected switch
        {
            MediaErrorKind.NoVideo => M8MediaSamples.S07AudioOnly(),
            MediaErrorKind.OnlyCoverArt => M8MediaSamples.S07CoverAudio(),
            MediaErrorKind.InvalidData => M8MediaSamples.S07Empty(),
            MediaErrorKind.RejectedInput => M8MediaSamples.S07Playlist(),
            MediaErrorKind.UnsupportedPixelFormat => M8MediaSamples.S07Yuv444(),
            _ => throw new ArgumentOutOfRangeException(nameof(errorKind))
        };
        using var reader = new MediaVideoReader();
        MediaOpenResult opened = reader.Open(path, CancellationToken.None);
        if (expected == MediaErrorKind.RejectedInput)
            TestContext.Out.WriteLine($"S07 playlist: kind={opened.Error.Kind} message={opened.Error.Message} detail={opened.Error.Detail}");

        Assert.That(opened.Succeeded, Is.False, path);
        Assert.That(opened.Error.Kind, Is.EqualTo(expected), opened.Error.Message);
        switch (expected)
        {
            case MediaErrorKind.NoVideo:
                Assert.That(opened.Tracks, Is.Null);
                Assert.That(reader.OpenedDecoderCount, Is.Zero);
                break;
            case MediaErrorKind.OnlyCoverArt:
                Assert.That(opened.Error.Detail, Does.Contain("CoverArt").And.Contain("attached_pic"));
                Assert.That(reader.OpenedDecoderCount, Is.Zero, "不为封面打开解码器。");
                break;
            case MediaErrorKind.InvalidData:
                Assert.That(opened.Error.NativeErrorCode, Is.EqualTo(ffmpeg.AVERROR_INVALIDDATA), "返回码原样保留，供调用方区分。");
                Assert.That(opened.Error.Detail, Does.Contain("Invalid data found when processing input"),
                            "细节带 av_strerror 原文，不被「选项未消费」掩盖。");
                break;
            case MediaErrorKind.RejectedInput:
                Assert.That(opened.Error.Detail ?? opened.Error.Message, Does.Contain("hls"));
                break;
            case MediaErrorKind.UnsupportedPixelFormat:
                Assert.That(opened.Error.Message + opened.Error.Detail, Does.Contain("yuv444p"));
                Assert.That(reader.OpenedDecoderCount, Is.Zero, "像素格式不可表示时不打开解码器。");
                break;
        }

        AssertRejectedAndReleased(reader, baseline, path, expected);
    }

    /// <summary>
    ///     <para>双视频轨：有默认轨时选默认轨，没有默认轨时选索引最小的轨。</para>
    ///     <para>With two video tracks the default track is selected when there is one, otherwise the track with the lowest index.</para>
    /// </summary>
    [Test]
    public void S07_DualVideoTracks_SelectDefaultOrLowestIndex()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string withDefault = M8MediaSamples.S07DualDefault(), withoutDefault = M8MediaSamples.S07DualNoDefault();

        using (var reader = new MediaVideoReader())
        {
            MediaTrackSnapshot tracks = Open(reader, withDefault).Tracks!;
            Assert.That(tracks.Tracks.Select(track => (track.Index, track.Kind, track.IsDefault, track.Video!.Width)), Is.EqualTo(new[]
            {
                (0, MediaTrackKind.Video, false, 320), (1, MediaTrackKind.Video, true, 720)
            }));
            Assert.That(tracks.SelectedVideoIndex, Is.EqualTo(1));
            DecodedVideoFrame frame = ReadFrame(reader, 0);
            Assert.That((frame.Width, frame.Height), Is.EqualTo((720, 576)), "选中的是索引 1 的默认轨。");
            frame.Dispose();
            reader.Dispose();
            AssertReleased(reader, baseline, withDefault, disposeCount: 1);
        }

        using (var reader = new MediaVideoReader())
        {
            MediaTrackSnapshot tracks = Open(reader, withoutDefault).Tracks!;
            Assert.That(tracks.Tracks.All(track => !track.IsDefault), Is.True);
            Assert.That(tracks.SelectedVideoIndex, Is.Zero);
            DecodedVideoFrame frame = ReadFrame(reader, 0);
            Assert.That((frame.Width, frame.Height), Is.EqualTo((320, 180)), "选中的是索引最小的轨。");
            frame.Dispose();
            reader.Dispose();
            AssertReleased(reader, baseline, withoutDefault, disposeCount: 1);
        }
    }

    /// <summary>
    ///     <para>截断文件被识别为短读：解出的帧数少于已知的 50 帧，并记录实际返回的是失败还是提前的流结束。</para>
    ///     <para>A truncated file is detected as a short read: fewer than the known 50 frames are decoded, and whether the result is a failure or an early end of stream is recorded.</para>
    /// </summary>
    [Test]
    public void S07_TruncatedFile_IsDetectedAsShortRead()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S07Truncated();
        using var reader = new MediaVideoReader();
        Open(reader, path);
        int count = 0;
        MediaReadResult result;
        while ((result = reader.ReadNext(CancellationToken.None)).Status == MediaReadStatus.Frame)
        {
            result.Frame!.Dispose();
            count++;
        }

        TestContext.Out.WriteLine($"S07 truncated {new FileInfo(path).Length} bytes: status={result.Status} kind={result.Error.Kind} frames={count} error={result.Error.Message} detail={result.Error.Detail}");
        Assert.That(result.Status, Is.AnyOf(MediaReadStatus.Failed, MediaReadStatus.EndOfStream), "不假定所有封装的行为相同。");
        Assert.That(count, Is.LessThan(M8MediaSamples.S02Frames), "已知完整文件为 50 帧，短读必须被发现。");
        Assert.That(reader.CleanupFault, Is.Null);
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    /// <summary>
    ///     <para>路径含空格与中文时正常打开，解出的帧与同内容的 ASCII 路径样本逐帧相同。</para>
    ///     <para>A path with spaces and Chinese characters opens normally, and the decoded frames equal those of the byte-identical sample at an ASCII path.</para>
    /// </summary>
    [Test]
    public void S07_PathWithSpacesAndChinese_OpensNormally()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S07SpacedPath();
        Assert.That(Path.GetFileName(path), Is.EqualTo("视频 文件.mkv"));
        using var reader = new MediaVideoReader();
        Open(reader, path);

        var hashes = new List<string>();
        var pts = new List<long>();
        MediaReadResult result;
        while ((result = Read(reader, hashes, pts)).Status == MediaReadStatus.Frame) { }

        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.EndOfStream), result.Error.Message);
        Assert.That(hashes, Has.Count.EqualTo(M8MediaSamples.S02Frames));
        Assert.That(reader.DecodedFrameCount, Is.EqualTo(M8MediaSamples.S02Frames));
        AssertReleased(reader, baseline, path, disposeCount: 0);

        using (var reference = new MediaVideoReader())
        {
            Open(reference, M8MediaSamples.S02Video());
            for (int index = 0; index < hashes.Count; index++)
            {
                DecodedVideoFrame frame = ReadFrame(reference, index);
                Assert.That(M8MediaSamples.EffectivePixelHash(frame), Is.EqualTo(hashes[index]), $"frame {index}");
                frame.Dispose();
            }
        }
    }

    /// <summary>
    ///     <para>奇数尺寸（63×47）的 4:2:0 视频按现有规则整体拒绝，而不是静默裁边：返回 InvalidParameters，原因写明实际尺寸，且不打开解码器。</para>
    ///     <para>A 4:2:0 video with odd dimensions (63×47) is rejected as a whole by the existing rule instead of being silently cropped: the result is InvalidParameters, the reason states the actual dimensions, and no decoder is opened.</para>
    /// </summary>
    [Test]
    public void S07_OddDimensions_AreRejectedWithoutCropping()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S07OddDimensions();
        Assert.That(new FileInfo(path).Length, Is.EqualTo(41 + 6 + (long)M8MediaSamples.S07OddWidth * M8MediaSamples.S07OddHeight +
                                                           (M8MediaSamples.S07OddWidth + 1) / 2 * ((M8MediaSamples.S07OddHeight + 1) / 2) * 2), "单帧 Y4M：头部、FRAME 标记、亮度与色度平面。");
        using var reader = new MediaVideoReader();
        MediaOpenResult opened = reader.Open(path, CancellationToken.None);

        Assert.That(opened.Succeeded, Is.False, opened.Error.Message);
        Assert.That(opened.Error.Kind, Is.EqualTo(MediaErrorKind.InvalidParameters), opened.Error.Message);
        Assert.That(opened.Error.Detail ?? opened.Error.Message, Does.Contain("63x47"), "拒绝原因写明实际尺寸。");
        Assert.That(reader.OpenedDecoderCount, Is.Zero, "尺寸无效时不打开解码器。");
        AssertRejectedAndReleased(reader, baseline, path, MediaErrorKind.InvalidParameters);
    }

    /// <summary>
    ///     <para>URL 形式、相对路径、设备与网络路径及空白输入都作为不允许的输入被拒绝，且不触碰原生库。</para>
    ///     <para>URL-style, relative, device and network paths and blank input are rejected as disallowed input without touching the native libraries.</para>
    /// </summary>
    [TestCase("file:///C:/video.mp4")]
    [TestCase("http://example.com/video.mp4")]
    [TestCase("https://example.com/video.mp4")]
    [TestCase("rtp://127.0.0.1:5004")]
    [TestCase("video.mkv")]
    [TestCase(@"C:video.mkv")]
    [TestCase(@"\\.\PhysicalDrive0")]
    [TestCase(@"\\localhost\c$\video.mkv")]
    [TestCase(@"//server/share/video.mkv")]
    [TestCase("")]
    [TestCase("   ")]
    public void S07_NonLocalOrRelativeInput_IsRejected(string path)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaVideoReader();
        MediaOpenResult opened = reader.Open(path, CancellationToken.None);

        Assert.That(opened.Succeeded, Is.False, path);
        Assert.That(opened.Error.Kind, Is.EqualTo(MediaErrorKind.RejectedInput), path);
        Assert.That(opened.Error.Message, Is.Not.Empty);
        Assert.That(reader.OpenedDecoderCount, Is.Zero);
        AssertReleased(reader, baseline, null, disposeCount: 0);
    }

    /// <summary>
    ///     <para>目录与不存在的完全限定路径同样被拒绝。</para>
    ///     <para>A directory and a missing fully qualified path are rejected as well.</para>
    /// </summary>
    [Test]
    public void S07_DirectoryOrMissingFile_IsRejected()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaVideoReader();

        MediaOpenResult directory = reader.Open(AppContext.BaseDirectory, CancellationToken.None);
        Assert.That(directory.Succeeded, Is.False);
        Assert.That(directory.Error.Kind, Is.EqualTo(MediaErrorKind.RejectedInput));

        string missing = Path.Combine(M8MediaSamples.Fixture("s07"), Guid.NewGuid().ToString("N") + ".mkv");
        MediaOpenResult absent = reader.Open(missing, CancellationToken.None);
        Assert.That(absent.Succeeded, Is.False);
        Assert.That(absent.Error.Kind, Is.EqualTo(MediaErrorKind.RejectedInput));
        Assert.That(absent.Error.Message, Does.Contain("Missing local file"));
        AssertReleased(reader, baseline, null, disposeCount: 0);
    }

    /// <summary>
    ///     <para>依次打开 8-bit、10-bit、带 HDR 的 10-bit、8-bit、不同尺寸、同尺寸不同颜色标签的文件：每个会话首帧的格式、宽高、颜色、HDR 与 SAR 等于各自样本定义（色彩与 SAR 由 ffprobe 独立核实），没有上一会话残留。
    ///     两个 8-bit 步骤用的 v.mkv 只有量程标签，矩阵与原色按默认策略取 Bt601。</para>
    ///     <para>Opening 8-bit, 10-bit, 10-bit with HDR, 8-bit, a different size and the same size with different colour tags in turn: the first frame of every session matches its own sample definition in format, size, colour, HDR and SAR (colour and SAR independently confirmed with ffprobe) with no residue from the previous session.
    ///     The two 8-bit steps use v.mkv, which carries only a range tag, so its matrix and primaries take Bt601 from the default policy.</para>
    /// </summary>
    [Test]
    public void S08_SessionsDoNotLeakStateIntoEachOther()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var steps = new (string Name, string Path, int Width, int Height, MediaPixelFormat Format, MediaColorValue Matrix, MediaColorValue Primaries, MediaColorValue Transfer, MediaColorValue Range,
                         float HdrMax, float HdrMin, float MaxCll, float MaxFall)[]
        {
            ("8-bit 320x180, range tag only", M8MediaSamples.S02Video(), 320, 180, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, 0f, 0f, 0f, 0f),
            ("10-bit PQ", M8MediaSamples.S03aTenBit(), 96, 64, MediaPixelFormat.Yuv420P10Le, MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited, 0f, 0f, 0f, 0f),
            ("10-bit PQ with HDR metadata", M8MediaSamples.S03bHdr(), 320, 180, MediaPixelFormat.Yuv420P10Le, MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited, 1000f, 0.1f, 1000f, 400f),
            ("8-bit 320x180, range tag only again", M8MediaSamples.S02Video(), 320, 180, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, 0f, 0f, 0f, 0f),
            ("portrait 360x640 untagged", M8MediaSamples.S06Square(), 360, 640, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, 0f, 0f, 0f, 0f),
            ("same size, BT.709 tags", M8MediaSamples.S08Bt709(), 320, 180, MediaPixelFormat.Yuv420P, MediaColorValue.Bt709, MediaColorValue.Bt709, MediaColorValue.Bt1886, MediaColorValue.Limited, 0f, 0f, 0f, 0f),
            ("same size, BT.601 tags", M8MediaSamples.S08Bt601(), 320, 180, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, 0f, 0f, 0f, 0f)
        };

        foreach (var step in steps)
        {
            using var reader = new MediaVideoReader();
            Open(reader, step.Path);
            DecodedVideoFrame frame = ReadFrame(reader, 0);
            string actual = $"{step.Name}: {frame.Width}x{frame.Height} {frame.PixelFormat} matrix={frame.Color.Matrix.Value}({frame.Color.Matrix.Source}) primaries={frame.Color.Primaries.Value}({frame.Color.Primaries.Source}) " +
                             $"transfer={frame.Color.Transfer.Value} range={frame.Color.Range.Value} hdr={frame.Hdr} sar={frame.SarNumerator}/{frame.SarDenominator} chroma={frame.Color.ChromaLocation ?? "<unspecified>"}";
            TestContext.Out.WriteLine($"S08 {actual}");
            Assert.That((frame.Width, frame.Height, frame.PixelFormat), Is.EqualTo((step.Width, step.Height, step.Format)), step.Name);
            Assert.That((frame.Color.Matrix.Value, frame.Color.Primaries.Value, frame.Color.Transfer.Value, frame.Color.Range.Value), Is.EqualTo((step.Matrix, step.Primaries, step.Transfer, step.Range)), step.Name);
            Assert.That(frame.Hdr.MasteringDisplayMaxLuminance, Is.EqualTo(step.HdrMax).Within(0.001f), $"{step.Name} HDR max");
            Assert.That(frame.Hdr.MasteringDisplayMinLuminance, Is.EqualTo(step.HdrMin).Within(0.0001f), $"{step.Name} HDR min");
            Assert.That(frame.Hdr.MaxContentLightLevel, Is.EqualTo(step.MaxCll).Within(0.001f), $"{step.Name} MaxCLL");
            Assert.That(frame.Hdr.MaxFrameAverageLightLevel, Is.EqualTo(step.MaxFall).Within(0.001f), $"{step.Name} MaxFALL");
            Assert.That((frame.SarNumerator, frame.SarDenominator), Is.EqualTo((1, 1)), step.Name);
            frame.Dispose();
            reader.Dispose();
            AssertReleased(reader, baseline, step.Path, disposeCount: 1);
        }
    }

    /// <summary>
    ///     <para>打开后立即释放：原生对象全部归还，文件可独占打开并再次解码；释放后的会话不可再使用。</para>
    ///     <para>Disposing right after the open returns every native object; the file can be opened exclusively and decoded again, and the released session is no longer usable.</para>
    /// </summary>
    [Test]
    public void Fault_DisposeImmediatelyAfterOpen_ReleasesEverything()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S02Video();
        var reader = new MediaVideoReader();
        Open(reader, path);
        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline + 4), "输入上下文、解码器上下文、包与接收帧。");

        reader.Dispose();
        reader.Dispose();
        reader.Dispose();

        AssertReleased(reader, baseline, path, disposeCount: 1);
        Assert.That(() => reader.ReadNext(CancellationToken.None), Throws.TypeOf<ObjectDisposedException>());
        Assert.That(() => reader.Open(path, CancellationToken.None), Throws.TypeOf<ObjectDisposedException>());
    }

    /// <summary>
    ///     <para>从未成功打开的会话读取时给出明确异常，不触碰原生库。</para>
    ///     <para>Reading on a session that was never opened throws an explicit exception without touching the native libraries.</para>
    /// </summary>
    [Test]
    public void Fault_ReadBeforeOpen_Throws()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaVideoReader();
        Assert.That(() => reader.ReadNext(CancellationToken.None), Throws.TypeOf<InvalidOperationException>());
        AssertReleased(reader, baseline, null, disposeCount: 0);
    }

    /// <summary>
    ///     <para>预取消时不加载原生库，直接返回取消。</para>
    ///     <para>A pre-canceled token returns canceled without loading the native libraries.</para>
    /// </summary>
    [Test]
    public void Fault_PreCanceledOpen_ReturnsCanceled()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaVideoReader();
        MediaOpenResult opened = reader.Open(M8MediaSamples.S01EightFrames(), new CancellationToken(true));

        Assert.That(opened.Succeeded, Is.False);
        Assert.That(opened.Error.Kind, Is.EqualTo(MediaErrorKind.Canceled));
        AssertReleased(reader, baseline, null, disposeCount: 0);
    }

    /// <summary>
    ///     <para>打开之后取消：读取返回取消而不是流结束，随后保持终态。</para>
    ///     <para>Canceling after the open makes the read return canceled rather than end of stream, and the terminal state is kept.</para>
    /// </summary>
    [Test]
    public void Fault_CancelAfterOpen_ReturnsCanceled()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S02Video();
        using var source = new CancellationTokenSource();
        using var reader = new MediaVideoReader();
        Open(reader, path);
        source.Cancel();

        MediaReadResult result = reader.ReadNext(source.Token);

        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Canceled));
        Assert.That(result.Frame, Is.Null);
        Assert.That(result.Error.Kind, Is.EqualTo(MediaErrorKind.Canceled));
        Assert.That(reader.ReadNext(source.Token).Status, Is.EqualTo(MediaReadStatus.Canceled));
        Assert.That(reader.DecodedFrameCount, Is.Zero);
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    /// <summary>
    ///     <para>在读包、送包或收帧后暂停读取并取消，确认首帧未交付。</para>
    ///     <para>Pauses after packet read, packet submission or frame receipt and cancels before the first handoff.</para>
    /// </summary>
    [TestCase(nameof(MediaDecodeStage.TargetPacketRead), TestName = "Fault_CancelAfterFirstTargetPacket_ReturnsCanceled")]
    [TestCase(nameof(MediaDecodeStage.TargetPacketSent), TestName = "Fault_CancelAfterTargetPacketIsSent_ReturnsCanceled")]
    [TestCase(nameof(MediaDecodeStage.FrameReceived), TestName = "Fault_CancelBeforeFrameIsHandedOver_ReturnsCanceled")]
    public void Fault_CancelBeforeFirstHandoff_ReturnsCanceled(string stageName)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var stage = Enum.Parse<MediaDecodeStage>(stageName);
        string path = stage == MediaDecodeStage.TargetPacketRead ? M8MediaSamples.S02LongAudio() : M8MediaSamples.S01EightFrames();
        using var source = new CancellationTokenSource();
        using var reader = new MediaVideoReader();
        Open(reader, path);
        using var gate = StageGate.Read(reader, stage, source.Token);

        gate.WaitUntilReached();
        if (stage == MediaDecodeStage.FrameReceived)
            Assert.That(reader.OutstandingFrameCount, Is.Zero, "竞争点：首帧尚未入队。");
        else
            Assert.That(reader.DecodedFrameCount, Is.Zero, stage == MediaDecodeStage.TargetPacketRead
                ? "竞争点：目标包刚读入，还没有帧交付。"
                : "竞争点：包刚被接受，还没有帧交付。");

        source.Cancel();
        gate.Proceed();

        MediaReadResult result = gate.Complete();
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Canceled), $"{result.Error.Kind} {result.Error.Message}");
        Assert.That(result.Frame, Is.Null);
        Assert.That(reader.DecodedFrameCount, Is.Zero, stage == MediaDecodeStage.TargetPacketSent
            ? "包虽已送入，取输出之前先检查取消，帧不交付。"
            : stageName);
        if (stage == MediaDecodeStage.TargetPacketRead)
            Assert.That(result.Error.Kind, Is.EqualTo(MediaErrorKind.Canceled));
        else
            Assert.That(reader.OutstandingFrameCount, Is.Zero, "首帧未入队：没有池槽被占用。");

        if (stage == MediaDecodeStage.FrameReceived)
            Assert.That(reader.PoolSlotCount, Is.Zero, "取消发生在取池槽之前，不分配槽。");

        Assert.That(gate.Hits, Is.EqualTo(1), "阶段门只到达一次。");
        reader.Dispose();
        AssertReleased(reader, baseline, path, disposeCount: 1);
    }

    /// <summary>
    ///     <para>帧已交给调用方（已入队）后取消：下一次读取返回取消，在途帧的数据不受会话状态影响仍可读取，用完后可正常归还，终态不再改写。</para>
    ///     <para>Canceling after a frame has been handed to the caller (already queued): the next read returns canceled, the outstanding frame stays readable because its data is independent of the session state, it can still be returned, and the terminal state is never rewritten.</para>
    /// </summary>
    [Test]
    public void Fault_CancelAfterFrameIsHandedOver_KeepsFrameReadable()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S01EightFrames();
        using var source = new CancellationTokenSource();
        using var reader = new MediaVideoReader();
        Open(reader, path);

        // 竞争点由读取结果本身确认：首帧已交给调用方、尚未归还。
        DecodedVideoFrame outstanding = ReadFrame(reader, 0);
        Assert.That(reader.OutstandingFrameCount, Is.EqualTo(1));
        source.Cancel();

        MediaReadResult result = reader.ReadNext(source.Token);
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Canceled), $"{result.Error.Kind} {result.Error.Message}");
        Assert.That(result.Frame, Is.Null);
        Assert.That(reader.DecodedFrameCount, Is.EqualTo(1), "取消之后没有帧再交付。");
        Assert.That(PlaneHash(outstanding, 0), Is.EqualTo(S01LumaHashes[0]), "在途帧数据独立于会话状态。");
        Assert.That(reader.OutstandingFrameCount, Is.EqualTo(1), "在途帧仍由调用方持有，不因取消被回收。");
        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.Canceled), "终态不再改写。");

        outstanding.Dispose();
        Assert.That(reader.OutstandingFrameCount, Is.Zero);
        reader.Dispose();
        AssertReleased(reader, baseline, path, disposeCount: 1);
    }

    /// <summary>
    ///     <para>排空过程中取消：读取线程一直读到排空信号被解码器接受（此时仍有延迟帧未交付），阶段门让它停在那里再取消；返回取消，绝不冒充流结束，终态不再改写。</para>
    ///     <para>Canceling during the drain: the reading thread reads until the decoder accepts the drain signal (with delayed frames still undelivered), the stage gate parks it there and then cancels; the result is canceled and never masquerades as end of stream, and the terminal state is never rewritten.</para>
    /// </summary>
    [Test]
    public void Fault_CancelDuringDrain_NeverReportsEndOfStream()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S05BFrames();
        using var source = new CancellationTokenSource();
        using var reader = new MediaVideoReader();
        Open(reader, path);
        using var gate = StageGate.ReadToEnd(reader, MediaDecodeStage.DrainRequested, source.Token);

        gate.WaitUntilReached();
        long beforeDrain = reader.DecodedFrameCount;
        Assert.That(beforeDrain, Is.InRange(1, M8MediaSamples.S05Frames - 1), "竞争点：排空信号已被接受，解码器里仍有延迟帧未交付。");
        source.Cancel();
        gate.Proceed();

        MediaReadResult result = gate.Complete();
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Canceled), $"{result.Error.Kind} {result.Error.Message}");
        Assert.That(result.Status, Is.Not.EqualTo(MediaReadStatus.EndOfStream), "排空中取消不得冒充流结束。");
        Assert.That(reader.DecodedFrameCount, Is.EqualTo(beforeDrain), "取消之后没有延迟帧再交付。");
        Assert.That(reader.DecodedFrameCount, Is.LessThan(M8MediaSamples.S05Frames), "排空信号之后仍有延迟帧未交付。");
        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.Canceled), "终态不再改写。");
        Assert.That(gate.Hits, Is.EqualTo(1), "阶段门只到达一次。");
        reader.Dispose();
        AssertReleased(reader, baseline, path, disposeCount: 1);
    }

    /// <summary>
    ///     <para>把帧交给调用方时提交抛错：阶段门确认解码器已交出首帧，再让钩子在该点抛出异常；按故障处理——保留首个原因、报告阶段、按所有权清理，之后不再被取消改写。</para>
    ///     <para>A throwing submission while handing the frame to the caller: a stage gate confirms the decoder has produced the first frame, then the hook throws at that point; it is treated as a fault: the first cause is kept, the stage is reported, cleanup follows ownership, and the result is never rewritten by a later cancellation.</para>
    /// </summary>
    [Test]
    public void Fault_HookException_BecomesFailureAndReleasesNativeObjects()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S02Video();
        using var source = new CancellationTokenSource();
        using var reader = new MediaVideoReader();
        Open(reader, path);
        using var gate = StageGate.Read(reader, MediaDecodeStage.FrameReceived, source.Token);

        gate.WaitUntilReached();
        gate.Proceed(new InvalidOperationException("injected hook failure"));

        MediaReadResult result = gate.Complete();
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Failed));
        Assert.That(result.Frame, Is.Null);
        Assert.That(result.Error.Kind, Is.EqualTo(MediaErrorKind.Unknown));
        Assert.That(result.Error.Message, Does.Contain("injected hook failure").And.Contain("FrameReceived"));
        Assert.That(reader.DecodedFrameCount, Is.Zero);

        // 首个故障先于之后的取消，终态不被改写。
        source.Cancel();
        MediaReadResult again = reader.ReadNext(source.Token);
        Assert.That(again.Status, Is.EqualTo(MediaReadStatus.Failed));
        Assert.That(again.Error, Is.EqualTo(result.Error), "首个故障优先于之后的取消。");
        Assert.That(reader.CleanupFault, Is.Null);
        reader.Dispose();
        AssertReleased(reader, baseline, path, disposeCount: 1);
    }

    /// <summary>
    ///     <para>同一受控样本连续打开与释放 20 轮（奇数轮读完、偶数轮读到一帧后提前释放）：每轮原生对象归零、首帧内容一致；句柄与托管内存不单调增长。</para>
    ///     <para>Opening and releasing the same controlled sample 20 times (odd rounds read to the end, even rounds are released after one frame): native objects return to zero and the first frame is identical every round; handles and managed memory do not grow monotonically.</para>
    /// </summary>
    [Test]
    public void Repeat_TwentyOpenCycles_DoNotAccumulateHandlesOrMemory()
    {
        const int Rounds = 20;
        string path = M8MediaSamples.S02Video();
        int baseline = MediaNativeObjectTracker.LiveCount;
        var handles = new int[Rounds];
        var memory = new long[Rounds];
        string[] firstFrames = new string[Rounds];
        using var process = Process.GetCurrentProcess();

        for (int round = 0; round < Rounds; round++)
        {
            var reader = new MediaVideoReader();
            Open(reader, path);
            DecodedVideoFrame frame = ReadFrame(reader, round);
            firstFrames[round] = M8MediaSamples.EffectivePixelHash(frame);
            frame.Dispose();
            if (round % 2 == 0)
            {
                // 偶数轮读完整个文件，奇数轮只读到一帧就提前释放。
                MediaReadResult result;
                while ((result = reader.ReadNext(CancellationToken.None)).Status == MediaReadStatus.Frame) result.Frame!.Dispose();
                Assert.That(result.Status, Is.EqualTo(MediaReadStatus.EndOfStream), result.Error.Message);
            }

            reader.Dispose();
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline), $"第 {round} 轮之后原生对象应全部归还。");
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            handles[round] = process.HandleCount;
            memory[round] = GC.GetTotalMemory(true);
        }

        TestContext.Out.WriteLine("REPEAT handles=" + string.Join(",", handles));
        TestContext.Out.WriteLine("REPEAT managedBytes=" + string.Join(",", memory));
        Assert.That(firstFrames, Is.All.EqualTo(firstFrames[0]));

        // 阈值依据：首轮包含首次加载原生库，故以第 2 轮为基线；每轮原生对象已由计数归零与独占打开严格证明，
        // 余下只有运行时线程池、计时器等句柄的正常波动，上限取 4 个；托管内存每轮的新对象都可回收，余量取 4 MB。
        Assert.That(handles[^1], Is.LessThanOrEqualTo(handles[1] + 4), "末轮句柄数不应高于第 2 轮加 4。");
        Assert.That(handles[10..].Max(), Is.LessThanOrEqualTo(handles[1..10].Min() + 4), "后半程句柄数不应高于前半程最小值加 4。");
        Assert.That(memory[^1], Is.LessThanOrEqualTo(memory[1] + 4 * 1024 * 1024), "末轮托管内存不应高于第 2 轮加 4 MB。");
        Assert.That(memory[10..].Average(), Is.LessThanOrEqualTo(memory[1..10].Average() + 4 * 1024 * 1024), "后半程平均托管内存不应高于前半程加 4 MB。");
    }

    /// <summary>
    ///     <para>帧池只在没有空闲槽时分配新槽：归还后的槽被后续帧复用，同时持有的两帧数据互不覆盖。</para>
    ///     <para>The frame pool allocates only when no slot is free: a returned slot is reused by later frames, and two frames held at once never overwrite each other.</para>
    /// </summary>
    [Test]
    public void Pool_SlotsAreReusedAfterFramesAreReturned()
    {
        using var reader = new MediaVideoReader();
        Open(reader, M8MediaSamples.S01EightFrames());

        DecodedVideoFrame first = ReadFrame(reader, 0), second = ReadFrame(reader, 1);
        Assert.That(reader.PoolSlotCount, Is.EqualTo(2));
        Assert.That(reader.OutstandingFrameCount, Is.EqualTo(2));
        Assert.That(PlaneHash(second, 0), Is.EqualTo(S01LumaHashes[1]), "第二帧不得覆盖第一帧的池槽。");
        Assert.That(PlaneHash(first, 0), Is.EqualTo(S01LumaHashes[0]));

        first.Dispose();
        first.Dispose();
        Assert.That(first.IsDisposed, Is.True);
        Assert.That(reader.OutstandingFrameCount, Is.EqualTo(1), "重复释放只归还一次。");
        second.Dispose();

        DecodedVideoFrame third = ReadFrame(reader, 2), fourth = ReadFrame(reader, 3);
        Assert.That(reader.PoolSlotCount, Is.EqualTo(2), "归还的槽被复用，不分配新槽。");
        Assert.That(PlaneHash(third, 0), Is.EqualTo(S01LumaHashes[2]));
        Assert.That(PlaneHash(fourth, 0), Is.EqualTo(S01LumaHashes[3]));
        third.Dispose();
        fourth.Dispose();
        Assert.That(reader.OutstandingFrameCount, Is.Zero);
    }

    /// <summary>
    ///     <para>会话释放后在途帧仍可读取与释放，读取则抛出异常。</para>
    ///     <para>Outstanding frames can still be read and disposed after the session is released, while reading throws.</para>
    /// </summary>
    [Test]
    public void Frame_SurvivesSessionDisposalAndIsStillDisposable()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        var reader = new MediaVideoReader();
        Open(reader, M8MediaSamples.S01EightFrames());
        DecodedVideoFrame frame = ReadFrame(reader, 0);

        reader.Dispose();

        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline));
        Assert.That(PlaneHash(frame, 0), Is.EqualTo(S01LumaHashes[0]), "帧数据独立于原生接收对象。");
        frame.Dispose();
        frame.Dispose();
        Assert.That(frame.IsDisposed, Is.True);
        Assert.That(reader.OutstandingFrameCount, Is.Zero);
        Assert.That(() => reader.ReadNext(CancellationToken.None), Throws.TypeOf<ObjectDisposedException>());
    }

    /// <summary>
    ///     <para>同一个会话对象依次打开三个定义不同的文件（64×48 8-bit → 96×64 10-bit PQ → 720×576 SAR 16:15）：每次重新打开都清空上一输入的状态，
    ///     尺寸、位深、颜色、HDR 与像素宽高比等于各自样本定义，上一输入读到流结束的终态不再保留，上一输入尚未归还的帧仍可读取，最后原生对象全部归还。</para>
    ///     <para>The same session object opens three files with different definitions in turn (64×48 8-bit → 96×64 10-bit PQ → 720×576 SAR 16:15): every reopen clears the state of the previous input, so size, bit depth, colour, HDR and sample aspect ratio equal each sample's definition, the end-of-stream terminal state of the previous input is not kept, a frame of the previous input that was not returned yet stays readable, and every native object is released at the end.</para>
    /// </summary>
    [Test]
    public void Session_ReopenOnTheSameReaderStartsClean()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        using var reader = new MediaVideoReader();

        // 第一个输入：读到流结束，但首帧仍由调用方持有。
        Assert.That(Open(reader, M8MediaSamples.S01EightFrames()).Tracks!.FormatName, Is.EqualTo("yuv4mpegpipe"));
        DecodedVideoFrame stale = ReadFrame(reader, 0);
        MediaReadResult result;
        while ((result = reader.ReadNext(CancellationToken.None)).Status == MediaReadStatus.Frame) result.Frame!.Dispose();
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.EndOfStream), result.Error.Message);
        Assert.That(reader.ReadNext(CancellationToken.None).Status, Is.EqualTo(MediaReadStatus.EndOfStream), "上一个输入已到终态。");
        Assert.That(reader.OutstandingFrameCount, Is.EqualTo(1));

        // 第二个输入：位深、尺寸与颜色都不同，重新打开后终态必须已清除。
        MediaTrackSnapshot tenBit = Open(reader, M8MediaSamples.S03aTenBit()).Tracks!;
        Assert.That((tenBit.FormatName, reader.DecodedFrameCount), Is.EqualTo(("matroska,webm", 0L)));
        DecodedVideoFrame pq = ReadFrame(reader, 0);
        Assert.That((pq.Width, pq.Height, pq.PixelFormat), Is.EqualTo((96, 64, MediaPixelFormat.Yuv420P10Le)));
        Assert.That((pq.Color.Matrix.Value, pq.Color.Primaries.Value, pq.Color.Transfer.Value), Is.EqualTo((MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq)));
        Assert.That(pq.Hdr, Is.EqualTo(MediaHdrMetadata.None));
        Assert.That((pq.SarNumerator, pq.SarDenominator), Is.EqualTo((1, 1)));
        pq.Dispose();

        // 第三个输入：像素宽高比非方形，上一输入的帧仍按原几何可读。
        MediaTrackSnapshot wide = Open(reader, M8MediaSamples.S06WideSar()).Tracks!;
        MediaVideoTrackInfo wideVideo = wide.Tracks[0].Video!;
        Assert.That((wideVideo.SampleAspectRatioNumerator, wideVideo.SampleAspectRatioDenominator), Is.EqualTo((16, 15)));
        DecodedVideoFrame anamorphic = ReadFrame(reader, 0);
        Assert.That((anamorphic.Width, anamorphic.Height), Is.EqualTo((720, 576)));
        Assert.That((anamorphic.SarNumerator, anamorphic.SarDenominator), Is.EqualTo((16, 15)));
        Assert.That(anamorphic.Color.Transfer.Value, Is.EqualTo(MediaColorValue.Bt1886), "10-bit PQ 会话的传输函数不得残留。");
        anamorphic.Dispose();

        Assert.That((stale.Width, stale.Height, stale.PixelFormat), Is.EqualTo((64, 48, MediaPixelFormat.Yuv420P)));
        Assert.That(PlaneHash(stale, 0), Is.EqualTo(S01LumaHashes[0]), "上一输入尚未归还的帧数据不被新输入覆盖。");
        stale.Dispose();
        Assert.That(reader.OutstandingFrameCount, Is.Zero);
        reader.Dispose();
        AssertReleased(reader, baseline, M8MediaSamples.S06WideSar(), disposeCount: 1);
    }

    /// <summary>
    ///     <para>真实解码帧的平面查询与核心层描述符逐项一致，平面存储覆盖全部图像行。</para>
    ///     <para>Plane queries of real decoded frames match the core descriptor item by item, and each plane's storage covers every image row.</para>
    /// </summary>
    [Test]
    public void DecodedFrames_PlaneQueriesMirrorCoreDescriptor()
    {
        foreach (var (path, format) in new[] { (M8MediaSamples.S01EightFrames(), PixelFormat.Yuv420P), (M8MediaSamples.S03aTenBit(), PixelFormat.Yuv420P10Le) })
        {
            using var reader = new MediaVideoReader();
            Open(reader, path);
            DecodedVideoFrame frame = ReadFrame(reader, 0);
            var core = new VideoFrameDescriptor(frame.Width, frame.Height, format, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited);

            Assert.That(frame.PlaneCount, Is.EqualTo(core.PlaneCount));
            for (int plane = 0; plane < core.PlaneCount; plane++)
            {
                Assert.That(frame.GetPlaneWidth(plane), Is.EqualTo(core.GetPlaneWidth(plane)), $"{format} plane {plane}");
                Assert.That(frame.GetPlaneHeight(plane), Is.EqualTo(core.GetPlaneHeight(plane)), $"{format} plane {plane}");
                Assert.That(frame.GetPlaneRowBytes(plane), Is.EqualTo(core.GetPlaneRowBytes(plane)), $"{format} plane {plane}");
                int stride = frame.GetPlaneStride(plane);
                Assert.That(stride, Is.GreaterThanOrEqualTo(core.GetPlaneRowBytes(plane)), $"{format} plane {plane} 步长不小于行字节数");
                Assert.That(frame.GetPlane(plane).Length, Is.GreaterThanOrEqualTo((core.GetPlaneHeight(plane) - 1) * stride + core.GetPlaneRowBytes(plane)), $"{format} plane {plane}");
            }

            frame.Dispose();
        }
    }

    /// <summary>
    ///     <para>打开后切换到不可取消的读取，旧令牌不能再触发原生中断。</para>
    ///     <para>Switching to a noncancelable read prevents the opening token from interrupting native calls.</para>
    /// </summary>
    [Test]
    public void ReadNext_NoneIgnoresCancellationOfOpeningToken()
    {
        using var source = new CancellationTokenSource();
        using var reader = new MediaVideoReader();
        Assert.That(reader.Open(M8MediaSamples.S02Video(), source.Token).Succeeded, Is.True);
        int interrupt = -1;
        reader.SetStageHook(stage =>
        {
            if (stage != MediaDecodeStage.TargetPacketRead) return;
            source.Cancel();
            interrupt = reader.Interrupt(0);
        });

        using var frame = ReadFrame(reader, 0);
        Assert.That(interrupt, Is.Zero);
    }

    /// <summary>
    ///     <para>在打开完成的检查点取消，核对中断回调、清理及重开。</para>
    ///     <para>Cancels at the opened checkpoint and verifies the interrupt callback, cleanup and reopening.</para>
    /// </summary>
    [Test]
    public void Open_CancellationAtOpenedInterruptsAndReleases()
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        string path = M8MediaSamples.S02Video();
        using var source = new CancellationTokenSource();
        using var reader = new MediaVideoReader();
        int interrupt = -1;
        reader.SetStageHook(stage =>
        {
            if (stage != MediaDecodeStage.Opened) return;
            source.Cancel();
            interrupt = reader.Interrupt(0);
        });

        MediaOpenResult result = reader.Open(path, source.Token);
        Assert.That(result.Error.Kind, Is.EqualTo(MediaErrorKind.Canceled));
        Assert.That(interrupt, Is.EqualTo(1));
        Assert.That(reader.Interrupt(0), Is.Zero);
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    /// <summary>
    ///     <para>在打开钩子注入原生错误，核对返回码、错误文本和释放。</para>
    ///     <para>Injects a native error at the open hook and verifies its code, description and cleanup.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void Open_InjectedNativeFailurePreservesCode(bool interrupted)
    {
        int baseline = MediaNativeObjectTracker.LiveCount;
        int code = interrupted ? ffmpeg.AVERROR_EXIT : ffmpeg.AVERROR_INVALIDDATA;
        string path = M8MediaSamples.S02Video();
        using var reader = new MediaVideoReader();
        reader.SetStageHook(_ => MediaVideoReader.Check(code, "injected_probe"));

        MediaOpenResult result = reader.Open(path, CancellationToken.None);
        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Error.Kind, Is.EqualTo(interrupted ? MediaErrorKind.Canceled : MediaErrorKind.InvalidData));
        Assert.That(result.Error.NativeErrorCode, Is.EqualTo(code));
        Assert.That(result.Error.Message, Does.Contain("injected_probe"));
        Assert.That(result.Error.Detail, Is.Not.Null.And.Not.Empty);
        AssertReleased(reader, baseline, path, disposeCount: 0);
    }

    private static MediaOpenResult Open(MediaVideoReader reader, string path)
    {
        MediaOpenResult opened = reader.Open(path, CancellationToken.None);
        Assert.That(opened.Succeeded, Is.True, $"open failed: {opened.Error.Kind} {opened.Error.Message} {opened.Error.Detail}");
        Assert.That(opened.Tracks, Is.Not.Null);
        Assert.That(opened.Tracks!.SelectedVideoIndex, Is.GreaterThanOrEqualTo(0));
        return opened;
    }

    private static DecodedVideoFrame ReadFrame(MediaVideoReader reader, int index)
    {
        MediaReadResult result = reader.ReadNext(CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Frame), $"frame {index}: {result.Error.Kind} {result.Error.Message} {result.Error.Detail}");
        return result.Frame!;
    }

    private static MediaReadResult Read(MediaVideoReader reader, List<string> hashes, List<long> pts)
    {
        MediaReadResult result = reader.ReadNext(CancellationToken.None);
        if (result.Status != MediaReadStatus.Frame) return result;
        hashes.Add(M8MediaSamples.EffectivePixelHash(result.Frame!));
        pts.Add(result.Frame!.RawPts);
        result.Frame.Dispose();
        return result;
    }

    private static void AssertTagged(MediaColorField field, MediaColorValue value, string rawName)
    {
        Assert.That(field.Value, Is.EqualTo(value), field.ToString());
        Assert.That(field.RawName, Is.EqualTo(rawName), field.ToString());
        Assert.That(field.Source, Is.AnyOf(MediaColorFieldSource.Frame, MediaColorFieldSource.Stream), "带标签的值来自帧或流，不得来自默认策略。");
        Assert.That(field.Diagnostic, Is.Null, field.ToString());
    }

    private static string PlaneHash(DecodedVideoFrame frame, int plane)
    {
        int rows = frame.GetPlaneHeight(plane), rowBytes = frame.GetPlaneRowBytes(plane), stride = frame.GetPlaneStride(plane);
        var compact = new byte[rows * rowBytes];
        for (int row = 0; row < rows; row++) frame.GetPlane(plane).Slice(row * stride, rowBytes).CopyTo(compact.AsSpan(row * rowBytes));
        return M8MediaSamples.Sha256Hex(compact);
    }

    private static void AssertRowByRow(DecodedVideoFrame frame, ReadOnlySpan<byte> compactPlanes)
    {
        int offset = 0;
        for (int plane = 0; plane < frame.PlaneCount; plane++)
        {
            int rows = frame.GetPlaneHeight(plane), rowBytes = frame.GetPlaneRowBytes(plane), stride = frame.GetPlaneStride(plane);
            ReadOnlySpan<byte> data = frame.GetPlane(plane);
            for (int row = 0; row < rows; row++)
            {
                Assert.That(data.Slice(row * stride, rowBytes).SequenceEqual(compactPlanes.Slice(offset, rowBytes)), Is.True, $"plane {plane} row {row}");
                offset += rowBytes;
            }
        }

        Assert.That(offset, Is.EqualTo(compactPlanes.Length));
    }

    private static double Milliseconds(DecodedVideoFrame frame) =>
        frame.RawPts * frame.TimeBaseNumerator * 1000.0 / frame.TimeBaseDenominator;

    private static double LumaMean(DecodedVideoFrame frame, int x, int y, int width, int height)
    {
        int stride = frame.GetPlaneStride(planeIndex: 0);
        ReadOnlySpan<byte> luma = frame.GetPlane(0);
        long sum = 0;
        for (int row = y; row < y + height; row++)
            for (int column = x; column < x + width; column++)
                sum += luma[row * stride + column];
        return (double)sum / (width * height);
    }

    // 释放核对：会话的原生对象全部归还、未归还引用为零、关闭次数符合预期，文件已放手可独占打开，且同一文件可再次打开并解码。
    private static void AssertReleased(MediaVideoReader reader, int baseline, string? path, int disposeCount)
    {
        AssertSessionReleased(reader, baseline, disposeCount);
        if (path is null) return;

        AssertFileIsFree(path);
        using var again = new MediaVideoReader();
        Open(again, path);
        ReadFrame(again, 0).Dispose();
    }

    // 预期打开失败的输入同样核对释放：原生对象全部归还、文件已放手，且同一输入再次打开得到同样的拒绝结果，
    // 而不是要求它必须能解码。
    private static void AssertRejectedAndReleased(MediaVideoReader reader, int baseline, string path, MediaErrorKind expected)
    {
        AssertSessionReleased(reader, baseline, disposeCount: 0);
        AssertFileIsFree(path);

        using var again = new MediaVideoReader();
        MediaOpenResult reopened = again.Open(path, CancellationToken.None);
        Assert.That(reopened.Succeeded, Is.False, "预期打开失败的输入再次打开不应变为成功。");
        Assert.That(reopened.Error.Kind, Is.EqualTo(expected), reopened.Error.Message);
        AssertSessionReleased(again, baseline, disposeCount: 0);
    }

    private static void AssertSessionReleased(MediaVideoReader reader, int baseline, int disposeCount)
    {
        Assert.Multiple(() =>
        {
            Assert.That(reader.DisposeCount, Is.EqualTo(disposeCount));
            Assert.That(reader.OutstandingFrameCount, Is.Zero, "未归还引用为零。");
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(baseline), "原生对象净存活数回到打开前的值。");
            Assert.That(reader.CleanupFault, Is.Null);
        });
    }

    // 会话已放手：文件可被独占打开（读写、不共享）。
    private static void AssertFileIsFree(string path)
    {
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    // 阶段门：读取在工作线程上运行，钩子在目标阶段发出「已到达」并等待放行，使测试线程确定性地站在竞争点上
    // 再触发下一动作。释放时先放行并等读取线程退出，保证会话不会在读取仍在进行时被释放。两侧的等待都只是
    // 防挂起保护，超时即报告当前阶段、最后进度与在手引用。
    private sealed class StageGate : IDisposable
    {
        private readonly ManualResetEventSlim _reached = new(false);
        private readonly ManualResetEventSlim _proceed = new(false);
        private readonly MediaVideoReader _reader;
        private readonly MediaDecodeStage _stage;
        private readonly Task<MediaReadResult> _reading;
        private Exception? _fault;
        private int _hits;

        private StageGate(MediaVideoReader reader, MediaDecodeStage stage, CancellationToken token, bool readToEnd)
        {
            _reader = reader;
            _stage = stage;
            reader.SetStageHook(reached =>
            {
                if (reached != stage) return;
                Interlocked.Increment(ref _hits);
                _reached.Set();
                if (!_proceed.Wait(GateTimeout)) throw new TimeoutException($"The stage gate for {stage} was never released.");
                if (_fault is not null) throw _fault;
            });

            _reading = Task.Run(() =>
            {
                MediaReadResult result = reader.ReadNext(token);
                while (readToEnd && result.Status == MediaReadStatus.Frame)
                {
                    result.Frame!.Dispose();
                    result = reader.ReadNext(token);
                }

                return result;
            });
        }

        /// <summary>
        ///     <para>读一帧：第一次读取停在目标阶段。</para>
        ///     <para>Reads one frame; the first read parks at the target stage.</para>
        /// </summary>
        internal static StageGate Read(MediaVideoReader reader, MediaDecodeStage stage, CancellationToken token) => new(reader, stage, token, readToEnd: false);

        /// <summary>
        ///     <para>读到结束：沿途释放每一帧，直到目标阶段（例如排空信号被接受）或流结束。</para>
        ///     <para>Reads to the end; every frame is released along the way until the target stage (such as the accepted drain signal) or the end of stream.</para>
        /// </summary>
        internal static StageGate ReadToEnd(MediaVideoReader reader, MediaDecodeStage stage, CancellationToken token) => new(reader, stage, token, readToEnd: true);

        /// <summary>
        ///     <para>读取线程到达目标阶段的次数。</para>
        ///     <para>How many times the reading thread reached the target stage.</para>
        /// </summary>
        internal int Hits => Volatile.Read(ref _hits);

        // 等待读取线程报告已到达竞争点。
        internal void WaitUntilReached()
        {
            bool reached = _reached.Wait(GateTimeout);
            Assert.That(reached, Is.True,
                        $"没有到达阶段 {_stage}：decoded={_reader.DecodedFrameCount} outstanding={_reader.OutstandingFrameCount} live={MediaNativeObjectTracker.LiveCount}");
        }

        // 放行；传入异常时由钩子在该阶段抛出，用于注入提交故障。
        internal void Proceed(Exception? fault = null)
        {
            _fault = fault;
            _proceed.Set();
        }

        // 等待读取线程结束并取回结果；超时只作防挂起保护，并报告当前进度。
        internal MediaReadResult Complete()
        {
            bool finished = _reading.Wait(GateTimeout);
            Assert.That(finished, Is.True,
                        $"读取线程没有在 {GateTimeout.TotalSeconds:F0} s 内结束：decoded={_reader.DecodedFrameCount} outstanding={_reader.OutstandingFrameCount} live={MediaNativeObjectTracker.LiveCount}");
            return _reading.Result;
        }

        // 断言失败提前离开测试时同样成立：先放行并等读取线程退出，再轮到会话释放。
        public void Dispose()
        {
            _proceed.Set();
            try { _reading.Wait(GateTimeout); }
            catch (AggregateException) { }
            _reached.Dispose();
            _proceed.Dispose();
        }
    }
}
