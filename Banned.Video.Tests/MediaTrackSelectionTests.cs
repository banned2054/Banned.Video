using Banned.Video.Core.Models;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>用合成轨道快照逐条验证视频轨选择、像素格式可表示性，并核对本层平面几何与核心层描述符逐项一致。</para>
///     <para>Checks video track selection and pixel format representability item by item with synthetic track snapshots, and verifies that the plane geometry of this layer matches the core descriptor item by item.</para>
/// </summary>
[TestFixture]
public sealed class MediaTrackSelectionTests
{
    private static readonly MediaColorInfo Unspecified = new(new(null, null, MediaColorFieldSource.Unspecified, null),
                                                             new(null, null, MediaColorFieldSource.Unspecified, null),
                                                             new(null, null, MediaColorFieldSource.Unspecified, null),
                                                             new(null, null, MediaColorFieldSource.Unspecified, null), null);

    private const int Decodable = 33;      // AV_CODEC_ID_FFV1
    private const int Undecodable = 9999;  // 本机构建中不存在的编解码器 id

    /// <summary>
    ///     <para>没有任何视频轨时返回 NoVideo，且不产生排除记录。</para>
    ///     <para>Returns NoVideo without any rejection when there is no video track at all.</para>
    /// </summary>
    [Test]
    public void Select_WithoutVideoTrack_ReturnsNoVideo()
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select([Audio(0), Data(1)], AlwaysDecoder, MediaTrackSelection.Inspect);

        Assert.That(result.SelectedIndex, Is.EqualTo(-1));
        Assert.That(result.Failure, Is.EqualTo(MediaErrorKind.NoVideo));
        Assert.That(result.Rejected, Is.Empty);
    }

    /// <summary>
    ///     <para>只有封面图时返回 OnlyCoverArt，并逐条记录封面原因。</para>
    ///     <para>Returns OnlyCoverArt when only cover art exists, recording the cover-art reason for each track.</para>
    /// </summary>
    [Test]
    public void Select_WithOnlyCoverArt_ReturnsOnlyCoverArt()
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select([Video(0, isCoverArt: true), Video(1, isCoverArt: true), Audio(2)],
                                                                      AlwaysDecoder, MediaTrackSelection.Inspect);

        Assert.That(result.SelectedIndex, Is.EqualTo(-1));
        Assert.That(result.Failure, Is.EqualTo(MediaErrorKind.OnlyCoverArt));
        Assert.That(result.Rejected.Select(item => (item.StreamIndex, item.Reason)), Is.EqualTo(new[] { (0, MediaTrackRejectionReason.CoverArt), (1, MediaTrackRejectionReason.CoverArt) }));
    }

    /// <summary>
    ///     <para>默认轨优先于流索引更小的非默认轨。</para>
    ///     <para>A default track wins over a non-default track with a lower stream index.</para>
    /// </summary>
    [Test]
    public void Select_DefaultTrackWinsOverLowerStreamIndex()
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select([Video(0, width: 320), Video(1, isDefault: true, width: 720), Video(2, width: 1280)],
                                                                      AlwaysDecoder, MediaTrackSelection.Inspect);

        Assert.That(result.SelectedIndex, Is.EqualTo(1));
        Assert.That(result.Failure, Is.EqualTo(MediaErrorKind.None));
        Assert.That(result.Rejected, Is.Empty);
    }

    /// <summary>
    ///     <para>同优先级按流索引升序：全部默认或全部非默认时都选索引最小者。</para>
    ///     <para>Ties break by ascending stream index: the lowest index wins whether all tracks are default or none is.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void Select_EqualPriorityBreaksTieByAscendingIndex(bool allDefault)
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select([Video(2, isDefault: allDefault), Video(5, isDefault: allDefault), Video(7, isDefault: allDefault)],
                                                                      AlwaysDecoder, MediaTrackSelection.Inspect);

        Assert.That(result.SelectedIndex, Is.EqualTo(2));
    }

    /// <summary>
    ///     <para>默认轨没有解码器时回退到首条可解码轨，并记录默认轨的排除原因。</para>
    ///     <para>When the default track has no decoder, selection falls back to the first decodable track and records why the default was rejected.</para>
    /// </summary>
    [Test]
    public void Select_DefaultWithoutDecoder_FallsBackToFirstDecodableTrack()
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select(
            [Video(0, codecId: Decodable), Video(1, isDefault: true, codecId: Undecodable), Video(2, codecId: Decodable)],
            track => track.CodecId == Decodable, MediaTrackSelection.Inspect);

        Assert.That(result.SelectedIndex, Is.EqualTo(0));
        Assert.That(result.Rejected, Has.Count.EqualTo(1));
        Assert.That(result.Rejected[0].StreamIndex, Is.EqualTo(1));
        Assert.That(result.Rejected[0].Reason, Is.EqualTo(MediaTrackRejectionReason.NoDecoder));
    }

    /// <summary>
    ///     <para>全部没有解码器时返回 NoDecoder，并为每条视频轨各记一条排除原因。</para>
    ///     <para>Returns NoDecoder when no track has a decoder, with one rejection recorded per video track.</para>
    /// </summary>
    [Test]
    public void Select_WhenNoTrackHasDecoder_ReturnsNoDecoderAndRecordsEveryTrack()
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select([Video(0, codecId: Undecodable), Video(1, isDefault: true, codecId: Undecodable), Video(2, codecId: Undecodable)],
                                                                      NeverDecoder, MediaTrackSelection.Inspect);

        Assert.That(result.SelectedIndex, Is.EqualTo(-1));
        Assert.That(result.Failure, Is.EqualTo(MediaErrorKind.NoDecoder));
        Assert.That(result.Rejected.Select(item => item.StreamIndex), Is.EqualTo(new[] { 1, 0, 2 }), "默认轨先试选，组内按索引升序。");
        Assert.That(result.Rejected.Select(item => item.Reason), Is.All.EqualTo(MediaTrackRejectionReason.NoDecoder));
    }

    /// <summary>
    ///     <para>像素格式不受支持的候选被排除并记录格式名，选择继续试下一个候选。</para>
    ///     <para>A candidate with an unsupported pixel format is rejected with the format name, and selection continues with the next candidate.</para>
    /// </summary>
    [TestCase("yuv444p")]
    [TestCase("yuv422p")]
    [TestCase("rgb24")]
    [TestCase("gray8")]
    [TestCase("none")]
    public void Select_UnsupportedPixelFormat_IsSkippedAndNextCandidateTried(string pixelFormat)
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select(
            [Video(0, isDefault: true, pixelFormat: pixelFormat), Video(1, pixelFormat: pixelFormat, codecId: Undecodable), Video(2)],
            track => track.CodecId == Decodable, MediaTrackSelection.Inspect);

        Assert.That(result.SelectedIndex, Is.EqualTo(2));
        Assert.That(result.Rejected.Select(item => item.Reason), Is.EqualTo(new[] { MediaTrackRejectionReason.UnsupportedPixelFormat, MediaTrackRejectionReason.NoDecoder }));
        Assert.That(result.Rejected[0].Detail, Does.Contain(pixelFormat));
    }

    /// <summary>
    ///     <para>奇数尺寸的候选被排除而不静默裁边，选择继续试下一个候选；全部无效时返回 InvalidParameters。</para>
    ///     <para>A candidate with odd dimensions is rejected instead of being silently cropped and selection continues; when every candidate is invalid the result is InvalidParameters.</para>
    /// </summary>
    [TestCase(321, 180)]
    [TestCase(320, 181)]
    [TestCase(0, 180)]
    [TestCase(320, 0)]
    [TestCase(-2, 180)]
    public void Select_InvalidDimensions_AreRejectedWithoutCropping(int width, int height)
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select([Video(0, isDefault: true, width: width, height: height), Video(1)],
                                                                      AlwaysDecoder, MediaTrackSelection.Inspect);
        Assert.That(result.SelectedIndex, Is.EqualTo(1), $"({width}, {height})");
        Assert.That(result.Rejected[0].Reason, Is.EqualTo(MediaTrackRejectionReason.InvalidParameters));

        MediaTrackSelectionResult allInvalid = MediaTrackSelection.Select([Video(0, width: width, height: height)], AlwaysDecoder, MediaTrackSelection.Inspect);
        Assert.That(allInvalid.SelectedIndex, Is.EqualTo(-1));
        Assert.That(allInvalid.Failure, Is.EqualTo(MediaErrorKind.InvalidParameters));
    }

    /// <summary>
    ///     <para>解码器打开失败的候选被排除并继续试下一个；全部打不开时返回 DecoderError。</para>
    ///     <para>A candidate whose decoder fails to open is rejected and selection continues; when none opens the result is DecoderError.</para>
    /// </summary>
    [Test]
    public void Select_DecoderOpenFailure_TriesNextCandidateAndReportsDecoderError()
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select([Video(0, isDefault: true), Video(1)], AlwaysDecoder, MediaTrackSelection.Inspect,
                                                                      track => track.Index == 0 ? MediaTrackRejectionReason.DecoderOpenFailed : null);
        Assert.That(result.SelectedIndex, Is.EqualTo(1));
        Assert.That(result.Rejected[0].Reason, Is.EqualTo(MediaTrackRejectionReason.DecoderOpenFailed));

        MediaTrackSelectionResult allFailed = MediaTrackSelection.Select([Video(0), Video(1)], AlwaysDecoder, MediaTrackSelection.Inspect,
                                                                         _ => MediaTrackRejectionReason.DecoderOpenFailed);
        Assert.That(allFailed.SelectedIndex, Is.EqualTo(-1));
        Assert.That(allFailed.Failure, Is.EqualTo(MediaErrorKind.DecoderError));

        var setupFailed = MediaTrackSelection.Select([Video(0), Video(1)], AlwaysDecoder, MediaTrackSelection.Inspect,
                                                      _ => MediaTrackRejectionReason.OpenFailed);
        Assert.That(setupFailed.Failure, Is.EqualTo(MediaErrorKind.DecoderError));
    }

    /// <summary>
    ///     <para>更接近可解码的失败优先：像素格式可表示但参数无效的候选不会被像素格式错误掩盖。</para>
    ///     <para>The failure closest to being decodable wins: a candidate with a representable format but invalid dimensions is not masked by a pixel format error.</para>
    /// </summary>
    [Test]
    public void Select_MixedFailures_ReportsTheFailureClosestToDecoding()
    {
        MediaTrackSelectionResult result = MediaTrackSelection.Select([Video(0, pixelFormat: "yuv444p"), Video(1, width: 321)],
                                                                      AlwaysDecoder, MediaTrackSelection.Inspect);

        Assert.That(result.Failure, Is.EqualTo(MediaErrorKind.InvalidParameters));
        Assert.That(MediaTrackSelection.Select([Video(0, pixelFormat: "yuv444p")], NeverDecoder, MediaTrackSelection.Inspect).Failure,
                    Is.EqualTo(MediaErrorKind.UnsupportedPixelFormat), "无解码器与像素格式同时存在时报告像素格式。");
    }

    /// <summary>
    ///     <para>像素格式映射表逐项核对：五种可表示格式与其余常见格式。</para>
    ///     <para>Checks the pixel format mapping table item by item: the five representable formats and other common formats.</para>
    /// </summary>
    // 测试类保持 public（仓库惯例），internal 枚举以整数值传入，-1 表示不可表示。
    [TestCase("yuv420p", (int)MediaPixelFormat.Yuv420P, false)]
    [TestCase("yuvj420p", (int)MediaPixelFormat.Yuv420P, true)]
    [TestCase("nv12", (int)MediaPixelFormat.Nv12, false)]
    [TestCase("yuv420p10le", (int)MediaPixelFormat.Yuv420P10Le, false)]
    [TestCase("p010le", (int)MediaPixelFormat.P010, false)]
    [TestCase("yuv444p", -1, false)]
    [TestCase("yuv422p", -1, false)]
    [TestCase("yuv420p16le", -1, false)]
    [TestCase("p016le", -1, false)]
    [TestCase("nv21", -1, false)]
    [TestCase("rgb24", -1, false)]
    [TestCase("gray8", -1, false)]
    [TestCase("vaapi", -1, false)]
    [TestCase("d3d11", -1, false)]
    [TestCase("none", -1, false)]
    [TestCase(null, -1, false)]
    public void PixelFormat_MappingTableMatchesTheRepresentableLayouts(string? name, int expectedCode, bool fullRange)
    {
        bool mapped = MediaPixelFormatMapping.TryMap(name, out MediaPixelFormat format, out bool impliedFullRange);
        MediaPixelFormat? expected = expectedCode < 0 ? null : (MediaPixelFormat)expectedCode;

        Assert.That(mapped, Is.EqualTo(expected is not null), name ?? "<null>");
        Assert.That(format, Is.EqualTo(expected ?? default));
        Assert.That(impliedFullRange, Is.EqualTo(fullRange));
    }

    /// <summary>
    ///     <para>本层像素格式的成员名与数值与核心层像素格式一一对应。</para>
    ///     <para>Member names and values of the pixel format of this layer correspond one to one to the core pixel format.</para>
    /// </summary>
    [Test]
    public void PixelFormat_MembersMirrorCorePixelFormat()
    {
        Assert.That(Enum.GetNames<MediaPixelFormat>(), Is.EqualTo(Enum.GetNames<PixelFormat>()));
        Assert.That(Enum.GetValues<MediaPixelFormat>().Select(value => (int)value), Is.EqualTo(Enum.GetValues<PixelFormat>().Select(value => (int)value)));
    }

    /// <summary>
    ///     <para>四种格式在最小偶数尺寸到超高清尺寸之间，平面数与各平面的宽、高、行字节数逐项等于核心层描述符。</para>
    ///     <para>For the four formats from the smallest even size up to ultra-high definition, the plane count and the width, height and row bytes of every plane equal the core descriptor item by item.</para>
    /// </summary>
    [Test]
    public void PlaneGeometry_MirrorsCoreDescriptorForEveryFormatAndPlane()
    {
        (int Width, int Height)[] sizes = [(2, 2), (4, 2), (64, 48), (96, 64), (320, 180), (720, 576), (360, 640), (1918, 1080), (3840, 2160)];
        foreach (MediaPixelFormat format in Enum.GetValues<MediaPixelFormat>())
        {
            foreach (var (width, height) in sizes)
            {
                var geometry = new MediaPlaneGeometry(width, height, format);
                var core = new VideoFrameDescriptor(width, height, (PixelFormat)(int)format, ColorMatrix.Bt709, ColorPrimaries.Bt709,
                                                    TransferFunction.Bt1886, ColorRange.Limited);

                Assert.That(geometry.PlaneCount, Is.EqualTo(core.PlaneCount), $"{format} {width}x{height}");
                for (int plane = 0; plane < core.PlaneCount; plane++)
                {
                    Assert.That(geometry.GetPlaneWidth(plane), Is.EqualTo(core.GetPlaneWidth(plane)), $"{format} {width}x{height} plane {plane}");
                    Assert.That(geometry.GetPlaneHeight(plane), Is.EqualTo(core.GetPlaneHeight(plane)), $"{format} {width}x{height} plane {plane}");
                    Assert.That(geometry.GetPlaneRowBytes(plane), Is.EqualTo(core.GetPlaneRowBytes(plane)), $"{format} {width}x{height} plane {plane}");
                }
            }
        }
    }

    /// <summary>
    ///     <para>核心层描述符拒绝的输入在本层同样被拒绝，越界平面索引与未定义格式也一致。</para>
    ///     <para>Inputs rejected by the core descriptor are rejected by this layer as well, including out-of-range plane indices and undefined formats.</para>
    /// </summary>
    [Test]
    public void PlaneGeometry_RejectsWhatCoreDescriptorRejects()
    {
        (int Width, int Height)[] invalid = [(3, 180), (320, 181), (0, 180), (320, 0), (-2, 180), (320, -2)];
        foreach (var (width, height) in invalid)
        {
            var geometry = new MediaPlaneGeometry(width, height, MediaPixelFormat.Yuv420P);
            var core = new VideoFrameDescriptor(width, height, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited);

            Assert.That(() => geometry.Validate(), Throws.TypeOf<ArgumentOutOfRangeException>(), $"({width}, {height})");
            Assert.That(() => core.Validate(), Throws.TypeOf<ArgumentOutOfRangeException>(), $"core ({width}, {height})");
        }

        foreach (MediaPixelFormat format in Enum.GetValues<MediaPixelFormat>())
        {
            int planeCount = new MediaPlaneGeometry(64, 48, format).PlaneCount;
            for (int plane = -1; plane <= planeCount; plane++)
            {
                if (plane >= 0 && plane < planeCount)
                    Assert.That(() => new MediaPlaneGeometry(64, 48, format).GetPlaneRowBytes(plane), Throws.Nothing, $"{format} plane {plane}");
                else
                    Assert.That(() => new MediaPlaneGeometry(64, 48, format).GetPlaneRowBytes(plane), Throws.TypeOf<ArgumentOutOfRangeException>(), $"{format} plane {plane}");
            }
        }

        Assert.That(() => new MediaPlaneGeometry(64, 48, (MediaPixelFormat)42).Validate(), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => new VideoFrameDescriptor(64, 48, (PixelFormat)42, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited).Validate(),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    ///     <para>经帧池构造的真实帧对象上，三个平面查询方法同样等于核心层描述符。</para>
    ///     <para>On a real frame object obtained through the frame pool, the three plane query methods also equal the core descriptor.</para>
    /// </summary>
    [Test]
    public void DecodedFrame_PlaneQueriesMirrorCoreDescriptor()
    {
        var pool = new MediaFramePool();
        foreach (MediaPixelFormat format in Enum.GetValues<MediaPixelFormat>()) CheckPaddedFrame(pool, format);
        Assert.That(pool.InUseCount, Is.Zero);
    }

    /// <summary>
    ///     <para>新槽创建期间其他线程可归还旧帧，关闭后不得发布新槽。</para>
    ///     <para>Allows another thread to return a frame during creation and prevents publication after close.</para>
    /// </summary>
    [Test]
    public void Pool_ReturnAndCloseDuringCreation_PreventPublication()
    {
        MediaFrameSlot? held = null;
        var pool = new MediaFramePool
        {
            BeforeCreate = () =>
            {
                if (held is not { } slot) return;
                Task release = Task.Run(() =>
                {
                    slot.Owner.Return(slot);
                    slot.Owner.Close();
                });
                Assert.That(release.Wait(PlaybackTestWait.Timeout), Is.True);
            }
        };
        var geometry = new MediaPlaneGeometry(8, 4, MediaPixelFormat.P010);
        held = pool.Rent(geometry, [16, 16]);
        Assert.Throws<ObjectDisposedException>(() => pool.Rent(geometry, [18, 18]));
        Assert.That(pool.InUseCount, Is.Zero);
        Assert.That(pool.AllocatedCount, Is.Zero);
    }

    /// <summary>
    ///     <para>新布局分配失败时保留可复用槽及原有计数。</para>
    ///     <para>Preserves reusable slots and counts when allocation for a new layout fails.</para>
    /// </summary>
    [Test]
    public void Pool_CreateOverflow_PreservesIdleSlot()
    {
        var pool = new MediaFramePool();
        var geometry = new MediaPlaneGeometry(8, 4, MediaPixelFormat.P010);
        MediaFrameSlot slot = pool.Rent(geometry, [16, 16]);
        pool.Return(slot);
        Assert.Throws<OverflowException>(() => pool.Rent(geometry, [int.MaxValue, 16]));
        Assert.That(pool.InUseCount, Is.Zero);
        Assert.That(pool.Rent(geometry, [16, 16]), Is.SameAs(slot));
        pool.Return(slot);
        pool.Close();
    }

    /// <summary>
    ///     <para>步长连续变化时只替换空闲槽，保留在途帧的数据。</para>
    ///     <para>Changing strides replaces only idle slots and preserves outstanding frame data.</para>
    /// </summary>
    [Test]
    public void Pool_ChangingLayoutsStayWithinPeakConcurrency()
    {
        var pool = new MediaFramePool();
        var geometry = new MediaPlaneGeometry(8, 4, MediaPixelFormat.P010);
        MediaFrameSlot held = pool.Rent(geometry, [16, 16]);
        held.Planes[0][0] = 42;
        for (int stride = 18; stride <= 256; stride += 2)
        {
            MediaFrameSlot next = pool.Rent(geometry, [stride, stride]);
            Assert.That(next.Strides[0], Is.EqualTo(stride));
            pool.Return(next);
            Assert.That(pool.AllocatedCount, Is.EqualTo(2));
        }

        pool.Close();
        Assert.That(held.Planes[0][0], Is.EqualTo(42));
        pool.Return(held);
        Assert.That(pool.AllocatedCount, Is.Zero);
        Assert.That(pool.InUseCount, Is.Zero);
    }

    private static void CheckPaddedFrame(MediaFramePool pool, MediaPixelFormat format)
    {
        const int Padding = 12, Width = 1920, Height = 1080;
        var geometry = new MediaPlaneGeometry(Width, Height, format);
        Span<int> strides = stackalloc int[geometry.PlaneCount];
        for (int plane = 0; plane < strides.Length; plane++) strides[plane] = geometry.GetPlaneRowBytes(plane) + Padding;
        var frame = new DecodedVideoFrame(pool.Rent(geometry, strides), MediaHdrMetadata.None, 0, 1, 25, 1, 25, 1, 0, 0, Unspecified, null);
        var core = new VideoFrameDescriptor(Width, Height, (PixelFormat)(int)format, ColorMatrix.Bt709, ColorPrimaries.Bt709, TransferFunction.Bt1886, ColorRange.Limited);

        Assert.That((frame.Width, frame.Height, frame.PixelFormat, frame.PlaneCount), Is.EqualTo((Width, Height, format, core.PlaneCount)));
        for (int plane = 0; plane < core.PlaneCount; plane++)
        {
            Assert.That(frame.GetPlaneWidth(plane), Is.EqualTo(core.GetPlaneWidth(plane)));
            Assert.That(frame.GetPlaneHeight(plane), Is.EqualTo(core.GetPlaneHeight(plane)));
            Assert.That(frame.GetPlaneRowBytes(plane), Is.EqualTo(core.GetPlaneRowBytes(plane)));
            Assert.That(frame.GetPlaneStride(plane), Is.EqualTo(core.GetPlaneRowBytes(plane) + Padding));
            Assert.That(frame.GetPlane(plane).Length, Is.EqualTo((core.GetPlaneRowBytes(plane) + Padding) * (core.GetPlaneHeight(plane) - 1) + core.GetPlaneRowBytes(plane)));
            Assert.That(frame.TotalBytes, Is.EqualTo(core.GetCompactTotalBytes()));
        }

        frame.Dispose();
        Assert.That(frame.IsDisposed, Is.True);
        Assert.That(() => frame.GetPlane(0), Throws.TypeOf<ObjectDisposedException>());
    }

    private static bool AlwaysDecoder(MediaTrackInfo track) => true;
    private static bool NeverDecoder(MediaTrackInfo track) => false;

    private static MediaTrackInfo Video(int index, bool isDefault = false, bool isCoverArt = false, int width = 320, int height = 180,
                                        string pixelFormat = "yuv420p", int codecId = Decodable) =>
        new(index, MediaTrackKind.Video, "synthetic", codecId, isDefault, isCoverArt, null, 1, 1000, null,
            new MediaVideoTrackInfo(width, height, pixelFormat, MediaPixelFormatMapping.TryMap(pixelFormat, out MediaPixelFormat mapped, out _) ? mapped : null,
                                    1, 1, 25, 1, 0, Unspecified));

    private static MediaTrackInfo Audio(int index) =>
        new(index, MediaTrackKind.Audio, "synthetic-audio", 65536, false, false, "und", 1, 1000, null, null);

    private static MediaTrackInfo Data(int index) =>
        new(index, MediaTrackKind.Data, "synthetic-data", 98314, false, false, null, 1, 1000, null, null);
}
