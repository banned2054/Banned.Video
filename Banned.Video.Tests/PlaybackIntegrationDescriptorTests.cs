using System.Runtime.InteropServices;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Services;
using static Banned.Video.Tests.PlaybackIntegrationCheck;

namespace Banned.Video.Tests;

/// <summary>
///     <para>描述符工厂与真实提交端的用例：真实解码帧与合成帧经 <see cref="DecodedFrameDescriptorFactory" /> 得到核心层描述符，经 <see cref="DecodedFrameSubmitter" /> 交给引擎替身；核对显式映射、平面与步长、提交结果映射与提交路径的零分配。</para>
///     <para>Cases for the descriptor factory and the real submitter: real decoded frames and synthetic frames pass through <see cref="DecodedFrameDescriptorFactory" /> to the core descriptor and through <see cref="DecodedFrameSubmitter" /> to an engine stand-in; they check the explicit mapping, planes and strides, the submit outcome mapping and the zero allocation of the submit path.</para>
/// </summary>
[TestFixture]
public sealed class PlaybackIntegrationDescriptorTests
{
    private static readonly SyntheticFrameDefinition SdrDefinition =
        new(64, 48, MediaPixelFormat.Yuv420P, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, MediaHdrMetadata.None, 1, 1, 0x5A);

    [OneTimeSetUp]
    public void RequirePackagedDesktopRuntime()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            Assert.Ignore("The packaged desktop FFmpeg libraries require win-x64.");
    }

    /// <summary>
    ///     <para>I02：真实提交端对 S01 的 8 帧逐帧调用 <c>SubmitFrame</c>。替身在校验 <see cref="VideoFrameData.Validate" /> 后记录描述符，并按步长复制平面；
    ///     描述符与平面内容等于样本定义。解码层每帧复用同一个会话池槽，帧释放后同一块平面内存即被下一帧改写，而先前记录的拷贝不受影响——
    ///     提交端不保留调用方内存引用的契约在本链路成立。</para>
    ///     <para>I02: the real submitter calls <c>SubmitFrame</c> for each of the 8 S01 frames. The stand-in records the descriptor after <see cref="VideoFrameData.Validate" /> and copies the planes by stride;
    ///     the descriptors and plane content equal the sample definition. The decoding layer reuses one session pool slot per frame, so once a frame is released the same plane memory is overwritten by the next frame
    ///     while the earlier recorded copies stay unaffected — the contract that the submitter keeps no reference to caller memory holds on this chain.</para>
    /// </summary>
    [Test]
    public void I02_RealSubmitter_HandsEveryFrameToTheEngine_AndRecordedCopiesSurviveBufferReuse()
    {
        string path = M8MediaSamples.S01EightFrames();
        int nativeBaseline = MediaNativeObjectTracker.LiveCount;
        var engine = new RecordingEngine(M8MediaSamples.S01Frames);
        var submitter = new DecodedFrameSubmitter(engine);
        using var reader = new MediaVideoReader();

        MediaOpenResult opened = reader.Open(path, CancellationToken.None);
        Assert.That(opened.Succeeded, Is.True, $"open failed: {opened.Error.Kind} {opened.Error.Message} {opened.Error.Detail}");

        // 期望值来源：S01 为未标记颜色的 SDR，解码层默认策略给出 Bt601 / Bt601 / Bt1886 / Limited（可见高度 48 &lt; 720）。
        var expected = new VideoFrameDescriptor(M8MediaSamples.S01Width, M8MediaSamples.S01Height, PixelFormat.Yuv420P,
                                              ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited);
        for (int index = 0; index < M8MediaSamples.S01Frames; index++)
        {
            using DecodedVideoFrame frame = ReadFrame(reader, $"I02 帧 {index}");

            FrameSubmitResult result = submitter.Submit(frame, index);

            Assert.That(result.Status, Is.EqualTo(FrameSubmitStatus.Accepted), $"帧 {index}");
            Assert.That(result.Fault, Is.Null, $"帧 {index}");
            Assert.That(engine.Calls, Is.EqualTo(index + 1), $"帧 {index}：每次提交恰好一次 SubmitFrame。");
            Assert.That(engine.Descriptor(index), Is.EqualTo(expected), $"帧 {index} 的描述符");
            Assert.That(engine.Descriptor(index).HdrMetadata, Is.EqualTo(HdrMetadata.None), $"帧 {index} 没有 HDR 元数据");
            for (int plane = 0; plane < 3; plane++)
                Assert.That(engine.Stride(index, plane), Is.GreaterThanOrEqualTo(expected.GetPlaneRowBytes(plane)), $"帧 {index} 平面 {plane} 的步长不小于行字节数");
            AssertPlaneCopiesEqualS01Frame(engine, index, M8MediaSamples.BuildS01Frame(index));
        }

        // 解码层只在没有空闲槽时才分配新槽：8 帧依次借还同一个池槽，因此帧 0..6 的平面内存此刻已被后续帧改写。
        Assert.That(reader.PoolSlotCount, Is.EqualTo(1), "全部 8 帧复用同一个池槽。");
        Assert.That(reader.DecodedFrameCount, Is.EqualTo(M8MediaSamples.S01Frames));
        for (int index = 0; index < M8MediaSamples.S01Frames; index++)
            AssertPlaneCopiesEqualS01Frame(engine, index, M8MediaSamples.BuildS01Frame(index));

        Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline + 4), "输入上下文、解码器上下文、包与接收帧。");
    }

    /// <summary>
    ///     <para>I02：提交返回后立刻改写源平面缓冲（帧尚未释放，同一块内存），引擎替身在提交期间记录的拷贝不变；平面带行尾填充时步长与内容同样正确。</para>
    ///     <para>I02: the source plane buffers are overwritten right after the submit returns (the frame is still alive, same memory) and the copies the stand-in recorded during the submission stay unchanged; the stride and content are also right when the planes carry row padding.</para>
    /// </summary>
    [Test]
    public void I02_PlaneBufferOverwrittenRightAfterSubmit_DoesNotAffectTheRecordedCopy()
    {
        var pool = new MediaFramePool();
        var definition = new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P10Le, MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited,
                                                      new MediaHdrMetadata(1000f, 0.1f, 1000f, 400f), 16, 15, 0x3C);
        using DecodedVideoFrame frame = SyntheticFrames.Create(pool, new MediaPlaneGeometry(64, 48, MediaPixelFormat.Yuv420P10Le), SyntheticFrames.Color(MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited),
                                                         definition.Hdr, 16, 15, 0x3C, 0, out MediaFrameSlot slot);
        var engine = new RecordingEngine(1);
        var submitter = new DecodedFrameSubmitter(engine);

        for (int plane = 0; plane < 3; plane++)
        {
            int rowBytes = frame.GetPlaneRowBytes(plane);
            Assert.That(slot.Planes[plane][rowBytes], Is.EqualTo(MediaFramePool.PaddingSentinel));
        }

        Assert.That(submitter.Submit(frame, 0).Status, Is.EqualTo(FrameSubmitStatus.Accepted));

        // 提交已返回：立刻改写源平面缓冲。引擎在提交期间记录的拷贝必须保持原样。
        foreach (byte[] plane in slot.Planes) Array.Fill(plane, (byte)0xEE);

        Assert.That(engine.Descriptor(0), Is.EqualTo(new VideoFrameDescriptor(64, 48, PixelFormat.Yuv420P10Le, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited,
                                                                         new HdrMetadata(1000f, 0.1f, 1000f, 400f))));
        for (int plane = 0; plane < 3; plane++)
        {
            int rows = engine.Descriptor(0).GetPlaneHeight(plane), rowBytes = engine.Descriptor(0).GetPlaneRowBytes(plane);
            Assert.That(engine.Stride(0, plane), Is.EqualTo(rowBytes + SyntheticFrames.RowPadding), $"平面 {plane} 的步长。");
            Assert.That(engine.Copy(0, plane), Has.Length.EqualTo(rows * rowBytes).And.All.EqualTo(0x3C), $"平面 {plane} 的拷贝保持提交时的内容，不含行尾填充。");
        }

        pool.Close();
    }

    /// <summary>
    ///     <para>I02b：四种 <see cref="MediaPixelFormat" /> 一一映射到核心层的四种 <see cref="PixelFormat" />，平面数与位深随之对应；映射覆盖核心层像素格式的全部取值。</para>
    ///     <para>I02b: the four <see cref="MediaPixelFormat" /> values map one to one onto the four core <see cref="PixelFormat" /> values with the matching plane count and bit depth, and the mapping covers every core pixel format.</para>
    /// </summary>
    [Test]
    public void I02b_PixelFormats_AreMappedOneToOne()
    {
        Assert.That(Enum.GetValues<MediaPixelFormat>(), Has.Length.EqualTo(4), "映射覆盖解码层像素布局的全部成员；新增成员时本用例必须随之更新。");

        var cases = new (MediaPixelFormat Media, PixelFormat Core, int PlaneCount, int BitDepth)[]
        {
            (MediaPixelFormat.Yuv420P, PixelFormat.Yuv420P, 3, 8),
            (MediaPixelFormat.Nv12, PixelFormat.Nv12, 2, 8),
            (MediaPixelFormat.Yuv420P10Le, PixelFormat.Yuv420P10Le, 3, 10),
            (MediaPixelFormat.P010, PixelFormat.P010, 2, 10)
        };
        Assert.That(cases.Select(item => item.Core), Is.EquivalentTo(Enum.GetValues<PixelFormat>()), "映射覆盖核心层像素格式的全部取值。");

        var pool = new MediaFramePool();
        foreach (var (media, core, planeCount, bitDepth) in cases)
        {
            using DecodedVideoFrame frame = SyntheticFrames.Create(pool,
                new SyntheticFrameDefinition(64, 48, media, MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited, MediaHdrMetadata.None, 1, 1, 0x5A), 0);
            VideoFrameDescriptor descriptor = DecodedFrameDescriptorFactory.Create(frame);
            Assert.That((descriptor.Width, descriptor.Height, descriptor.PixelFormat, descriptor.PlaneCount, descriptor.BitDepth), Is.EqualTo((64, 48, core, planeCount, bitDepth)), $"{media}");
        }

        pool.Close();
    }

    /// <summary>
    ///     <para>I02b：<see cref="MediaColorValue" /> 的全部 10 个取值在矩阵、原色、传输函数与量程四个字段上逐一断言——属于该字段合法子集的映射到对应的核心层取值，
    ///     其余取值抛 <see cref="ArgumentOutOfRangeException" /> 并指明字段；每个字段的映射都覆盖核心层对应枚举的全部取值。</para>
    ///     <para>I02b: all 10 <see cref="MediaColorValue" /> values are asserted one by one on the matrix, primaries, transfer and range fields — those inside the field's legal subset map to the matching core value,
    ///     the others throw an <see cref="ArgumentOutOfRangeException" /> naming the field, and each field's mapping covers every value of the corresponding core enum.</para>
    /// </summary>
    [Test]
    public void I02b_ColorValues_LegalSubsetsAreMappedExplicitly_AndIllegalSubsetsThrow()
    {
        MediaColorValue[] all = Enum.GetValues<MediaColorValue>();
        Assert.That(all, Has.Length.EqualTo(10), "映射覆盖解码层颜色取值的全部成员；新增成员时本用例必须随之更新。");

        // 每个字段：核心层参数名、该字段的合法子集及各自对应的核心层取值、核心层该枚举的全部取值、把取值放进该字段的构造方式、从描述符取回该字段的方式。
        // 期望值由两个枚举成员之间公开的对应关系直接写出，不经被测工厂。
        var fields = new (string ParamName, (MediaColorValue Value, object Core)[] Legal, object[] CoreValues, Func<MediaColorValue, MediaColorInfo> Build, Func<VideoFrameDescriptor, Enum> Select)[]
        {
            ("Matrix",
             [(MediaColorValue.Bt601, ColorMatrix.Bt601), (MediaColorValue.Bt709, ColorMatrix.Bt709), (MediaColorValue.Bt2020, ColorMatrix.Bt2020)],
             Enum.GetValues<ColorMatrix>().Cast<object>().ToArray(),
             value => SyntheticFrames.Color(value, MediaColorValue.Bt601, MediaColorValue.Bt1886, MediaColorValue.Limited), descriptor => descriptor.ColorMatrix),
            ("Primaries",
             [(MediaColorValue.Bt601, ColorPrimaries.Bt601), (MediaColorValue.Bt709, ColorPrimaries.Bt709), (MediaColorValue.Bt2020, ColorPrimaries.Bt2020)],
             Enum.GetValues<ColorPrimaries>().Cast<object>().ToArray(),
             value => SyntheticFrames.Color(MediaColorValue.Bt601, value, MediaColorValue.Bt1886, MediaColorValue.Limited), descriptor => descriptor.ColorPrimaries),
            ("Transfer",
             [(MediaColorValue.Srgb, TransferFunction.Srgb), (MediaColorValue.Bt1886, TransferFunction.Bt1886), (MediaColorValue.Pq, TransferFunction.Pq), (MediaColorValue.Hlg, TransferFunction.Hlg)],
             Enum.GetValues<TransferFunction>().Cast<object>().ToArray(),
             value => SyntheticFrames.Color(MediaColorValue.Bt601, MediaColorValue.Bt601, value, MediaColorValue.Limited), descriptor => descriptor.TransferFunction),
            ("Range",
             [(MediaColorValue.Limited, ColorRange.Limited), (MediaColorValue.Full, ColorRange.Full)],
             Enum.GetValues<ColorRange>().Cast<object>().ToArray(),
             value => SyntheticFrames.Color(MediaColorValue.Bt601, MediaColorValue.Bt601, MediaColorValue.Bt1886, value), descriptor => descriptor.ColorRange)
        };

        var pool = new MediaFramePool();
        foreach (var (paramName, legal, coreValues, build, select) in fields)
        {
            Assert.That(legal.Select(item => item.Core), Is.EquivalentTo(coreValues), $"{paramName} 的合法子集恰好覆盖核心层的全部取值。");
            foreach (MediaColorValue value in all)
            {
                int position = Array.FindIndex(legal, item => item.Value == value);
                if (position < 0)
                {
                    ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(() => CreateWith(pool, build(value)))!;
                    Assert.That(error.ParamName, Is.EqualTo(paramName), $"{paramName} 字段里出现 {value} 时被拒绝，并指明该字段。");
                    if (value == MediaColorValue.Bt2020ConstantLuminance && paramName == nameof(MediaColorInfo.Matrix))
                        Assert.That(error.Message, Does.Contain("bt2020c").And.Contain("unsupported"));
                    continue;
                }

                VideoFrameDescriptor descriptor = CreateWith(pool, build(value));
                Assert.That(select(descriptor), Is.EqualTo(legal[position].Core), $"{paramName} = {value}");
            }
        }

        pool.Close();
    }

    /// <summary>
    ///     <para>I02b：未指定的颜色字段（没有取值）不属于任何字段的合法子集，四个字段各自抛 <see cref="ArgumentOutOfRangeException" /> 并指明字段，不被默认值顶替。</para>
    ///     <para>I02b: an unspecified color field (no value) is outside the legal subset of every field; each of the four fields throws an <see cref="ArgumentOutOfRangeException" /> naming itself instead of being replaced by a default.</para>
    /// </summary>
    [Test]
    public void I02b_UnspecifiedColorField_IsRejectedForEveryField()
    {
        var unspecified = new MediaColorField(null, null, MediaColorFieldSource.Unspecified, null);
        var matrix = new MediaColorField(MediaColorValue.Bt601, "synthetic", MediaColorFieldSource.Frame, null);
        var primaries = new MediaColorField(MediaColorValue.Bt601, "synthetic", MediaColorFieldSource.Frame, null);
        var transfer = new MediaColorField(MediaColorValue.Bt1886, "synthetic", MediaColorFieldSource.Frame, null);
        var range = new MediaColorField(MediaColorValue.Limited, "synthetic", MediaColorFieldSource.Frame, null);
        var cases = new (string ParamName, MediaColorInfo Color)[]
        {
            ("Matrix", new(unspecified, primaries, transfer, range, null)),
            ("Primaries", new(matrix, unspecified, transfer, range, null)),
            ("Transfer", new(matrix, primaries, unspecified, range, null)),
            ("Range", new(matrix, primaries, transfer, unspecified, null))
        };

        var pool = new MediaFramePool();
        foreach (var (paramName, color) in cases)
        {
            ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(() => CreateWith(pool, color))!;
            Assert.That(error.ParamName, Is.EqualTo(paramName));
        }

        pool.Close();
    }

    /// <summary>
    ///     <para>I02b：<see cref="MediaHdrMetadata" /> 的四个字段原样透传为 <see cref="HdrMetadata" />（数值不做任何换算）；全零即 <see cref="HdrMetadata.None" />；不满足核心层约束的元数据（最小亮度不小于最大亮度）被拒绝。</para>
    ///     <para>I02b: the four <see cref="MediaHdrMetadata" /> fields pass through unchanged into <see cref="HdrMetadata" /> with no conversion at all; all zeros is <see cref="HdrMetadata.None" />, and metadata violating the core constraints (a minimum not below the maximum) is rejected.</para>
    /// </summary>
    [Test]
    public void I02b_HdrMetadata_FourFieldsPassThroughUnchanged()
    {
        var pool = new MediaFramePool();
        using DecodedVideoFrame frame = SyntheticFrames.Create(pool,
            new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P10Le, MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited,
                                         new MediaHdrMetadata(1234.5f, 0.025f, 987f, 456f), 1, 1, 0x5A), 0);
        Assert.That(DecodedFrameDescriptorFactory.Create(frame).HdrMetadata, Is.EqualTo(new HdrMetadata(1234.5f, 0.025f, 987f, 456f)));

        using DecodedVideoFrame sdr = SyntheticFrames.Create(pool, SdrDefinition, 0);
        Assert.That(DecodedFrameDescriptorFactory.Create(sdr).HdrMetadata, Is.EqualTo(HdrMetadata.None));

        using DecodedVideoFrame invalid = SyntheticFrames.Create(pool,
            new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P10Le, MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited,
                                         new MediaHdrMetadata(100f, 200f, 0f, 0f), 1, 1, 0x5A), 0);
        Assert.That(() => DecodedFrameDescriptorFactory.Create(invalid), Throws.TypeOf<ArgumentOutOfRangeException>());

        pool.Close();
    }

    /// <summary>
    ///     <para>I02b：S01、S03a 与 S06 两个样本的首帧经工厂得到的描述符，逐项等于各自样本定义的核心层描述符。</para>
    ///     <para>I02b: the descriptors the factory builds from the first frames of S01, S03a and the two S06 samples equal the sample-defined core descriptors item by item.</para>
    /// </summary>
    [Test]
    public void I02b_SampleFirstFrames_EqualTheSampleDefinedCoreDescriptors()
    {
        // 期望值来源：各样本的生成参数（尺寸、位深、颜色标签）与解码层的默认策略（未标记或仅量程标签的 SDR：可见高度低于 720 取 Bt601，传输 Bt1886，量程 Limited）。
        var cases = new (string Name, string Path, VideoFrameDescriptor Expected)[]
        {
            ("S01 64x48 8-bit", M8MediaSamples.S01EightFrames(), new VideoFrameDescriptor(64, 48, PixelFormat.Yuv420P, ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited)),
            ("S03a 96x64 10-bit PQ", M8MediaSamples.S03aTenBit(), new VideoFrameDescriptor(96, 64, PixelFormat.Yuv420P10Le, ColorMatrix.Bt2020, ColorPrimaries.Bt2020, TransferFunction.Pq, ColorRange.Limited)),
            ("S06a 720x576 SAR 16:15", M8MediaSamples.S06WideSar(), new VideoFrameDescriptor(720, 576, PixelFormat.Yuv420P, ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited)),
            ("S06b 360x640 方形像素", M8MediaSamples.S06Square(), new VideoFrameDescriptor(360, 640, PixelFormat.Yuv420P, ColorMatrix.Bt601, ColorPrimaries.Bt601, TransferFunction.Bt1886, ColorRange.Limited))
        };

        foreach (var (name, path, expected) in cases)
        {
            using var reader = new MediaVideoReader();
            MediaOpenResult opened = reader.Open(path, CancellationToken.None);
            Assert.That(opened.Succeeded, Is.True, $"{name}: open failed: {opened.Error.Kind} {opened.Error.Message} {opened.Error.Detail}");
            using DecodedVideoFrame frame = ReadFrame(reader, name);

            VideoFrameDescriptor descriptor = DecodedFrameDescriptorFactory.Create(frame);

            Assert.That(descriptor, Is.EqualTo(expected), name);
            Assert.That(descriptor.HdrMetadata, Is.EqualTo(HdrMetadata.None), name + "：没有 HDR 静态元数据。");
        }
    }

    /// <summary>
    ///     <para>I02b：已释放的帧抛 <see cref="ObjectDisposedException" />；空引用抛 <see cref="ArgumentNullException" />。</para>
    ///     <para>I02b: a disposed frame throws <see cref="ObjectDisposedException" />, and a null reference throws <see cref="ArgumentNullException" />.</para>
    /// </summary>
    [Test]
    public void I02b_DisposedFrame_ThrowsObjectDisposedException()
    {
        using var reader = new MediaVideoReader();
        MediaOpenResult opened = reader.Open(M8MediaSamples.S01EightFrames(), CancellationToken.None);
        Assert.That(opened.Succeeded, Is.True, $"open failed: {opened.Error.Kind} {opened.Error.Message} {opened.Error.Detail}");
        DecodedVideoFrame frame = ReadFrame(reader, "I02b 已释放的帧");
        frame.Dispose();

        Assert.That(() => DecodedFrameDescriptorFactory.Create(frame), Throws.TypeOf<ObjectDisposedException>());
        Assert.That(() => DecodedFrameDescriptorFactory.Create(null!), Throws.TypeOf<ArgumentNullException>());
    }

    /// <summary>
    ///     <para>I03 提交映射：引擎抛出 <see cref="ArgumentException" />（含 <see cref="ArgumentOutOfRangeException" />）或 <see cref="OverflowException" /> 为 Rejected；
    ///     其余异常（含 <see cref="ObjectDisposedException" />）为 Failed。两者都携带原异常、阶段为 Submit，提交端自身不抛出，帧仍由调用方释放。</para>
    ///     <para>I03 submit mapping: an <see cref="ArgumentException" /> (including <see cref="ArgumentOutOfRangeException" />) or an <see cref="OverflowException" /> from the engine is Rejected;
    ///     any other exception (including <see cref="ObjectDisposedException" />) is Failed. Both carry the original exception at the Submit stage, the submitter itself never throws, and the frame stays with the caller to release.</para>
    /// </summary>
    [TestCase("ArgumentException", "Rejected")]
    [TestCase("ArgumentOutOfRangeException", "Rejected")]
    [TestCase("OverflowException", "Rejected")]
    [TestCase("InvalidOperationException", "Failed")]
    [TestCase("ObjectDisposedException", "Failed")]
    [TestCase("NotSupportedException", "Failed")]
    [TestCase("IOException", "Failed")]
    public void I03_EngineExceptions_MapToRejectedOrFailed_WithTheOriginalException(string exceptionName, string expectedStatus)
    {
        Exception error = exceptionName switch
        {
            "ArgumentException" => new ArgumentException("测试：帧参数无效。"),
            "ArgumentOutOfRangeException" => new ArgumentOutOfRangeException("Width", 64, "测试：帧参数越界。"),
            "OverflowException" => new OverflowException("测试：换算溢出。"),
            "InvalidOperationException" => new InvalidOperationException("测试：引擎内部错误。"),
            "ObjectDisposedException" => new ObjectDisposedException("VulkanRenderEngine", "测试：引擎已释放。"),
            "NotSupportedException" => new NotSupportedException("测试：帧格式不受引擎支持。"),
            "IOException" => new IOException("测试：设备读写失败。"),
            _ => throw new ArgumentOutOfRangeException(nameof(exceptionName), exceptionName, "Unknown exception name.")
        };
        var expected = Enum.Parse<FrameSubmitStatus>(expectedStatus);
        var pool = new MediaFramePool();
        using DecodedVideoFrame frame = SyntheticFrames.Create(pool, SdrDefinition, 7);
        var engine = new RecordingEngine(1) { ThrowOnCall = 0, ExceptionToThrow = error };
        var submitter = new DecodedFrameSubmitter(engine);

        FrameSubmitResult result = submitter.Submit(frame, 7);

        Assert.That(result.Status, Is.EqualTo(expected), exceptionName);
        Assert.That(result.Fault, Is.Not.Null, exceptionName);
        Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Submit), exceptionName);
        Assert.That(result.Fault.Exception, Is.SameAs(error), exceptionName + "：携带原异常。");
        Assert.That(result.Fault.NativeErrorCode, Is.Zero, exceptionName);
        Assert.That(result.Fault.Message, Does.Contain("7").And.Contain(error.Message), exceptionName + "：消息写明帧号与原因。");
        Assert.That(engine.Calls, Is.EqualTo(1), exceptionName);
        Assert.That(submitter.Engine, Is.SameAs(engine));
        Assert.That(frame.IsDisposed, Is.False, "提交端不取得帧的所有权。");
        pool.Close();
    }

    /// <summary>
    ///     <para>I03：非法 HDR 元数据或不支持的矩阵在调用引擎之前被拒绝，并保留诊断。</para>
    ///     <para>I03: invalid HDR metadata or an unsupported matrix is rejected before the engine call, with the original diagnostic.</para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void I03_FrameWhoseValuesBreakTheCoreContract_IsRejectedBeforeTheEngine(bool constantLuminance)
    {
        var pool = new MediaFramePool();
        MediaColorValue matrix = constantLuminance ? MediaColorValue.Bt2020ConstantLuminance : MediaColorValue.Bt2020;
        MediaHdrMetadata hdr = constantLuminance ? MediaHdrMetadata.None : new MediaHdrMetadata(100f, 200f, 0f, 0f);
        using DecodedVideoFrame frame = SyntheticFrames.Create(pool,
            new SyntheticFrameDefinition(64, 48, MediaPixelFormat.Yuv420P10Le, matrix, MediaColorValue.Bt2020, MediaColorValue.Pq, MediaColorValue.Limited,
                                         hdr, 1, 1, 0x5A), 3);
        var engine = new RecordingEngine(1);
        var submitter = new DecodedFrameSubmitter(engine);

        FrameSubmitResult result = submitter.Submit(frame, 3);

        Assert.That(result.Status, Is.EqualTo(FrameSubmitStatus.Rejected));
        Assert.That(result.Fault, Is.Not.Null);
        Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Submit));
        Assert.That(result.Fault.Exception, Is.TypeOf<ArgumentOutOfRangeException>());
        if (constantLuminance) Assert.That(result.Fault.Message, Does.Contain("bt2020c"));
        Assert.That(engine.Calls, Is.Zero, "不合法的取值不流向引擎。");
        pool.Close();
    }

    /// <summary>
    ///     <para>I03：<c>beforeSubmit</c> 抛出的异常按 Failed 处理并携带原异常——即使它是 <see cref="ArgumentOutOfRangeException" />（派生自 <see cref="ArgumentException" />）也不算拒绝；此时引擎没有被调用。</para>
    ///     <para>I03: an exception thrown by <c>beforeSubmit</c> is treated as Failed and carried as the original exception — even when it is an <see cref="ArgumentOutOfRangeException" /> (derived from <see cref="ArgumentException" />) it does not count as a rejection — and the engine is not called.</para>
    /// </summary>
    [Test]
    public void I03_BeforeSubmitException_IsFailedWithTheOriginalException_AndTheEngineIsNotCalled()
    {
        var error = new ArgumentOutOfRangeException("sar", "测试：回调拒绝这个像素宽高比。");
        var pool = new MediaFramePool();
        using DecodedVideoFrame frame = SyntheticFrames.Create(pool, SdrDefinition, 0);
        var engine = new RecordingEngine(1);
        var submitter = new DecodedFrameSubmitter(engine, _ => throw error);

        FrameSubmitResult result = submitter.Submit(frame, 0);

        Assert.That(result.Status, Is.EqualTo(FrameSubmitStatus.Failed));
        Assert.That(result.Fault, Is.Not.Null);
        Assert.That(result.Fault!.Stage, Is.EqualTo(PlaybackFaultStage.Submit));
        Assert.That(result.Fault.Exception, Is.SameAs(error));
        Assert.That(result.Fault.Message, Does.Contain(error.Message));
        Assert.That(engine.Calls, Is.Zero, "回调失败后不再调用 SubmitFrame。");
        pool.Close();
    }

    /// <summary>
    ///     <para>提交路径的稳态零分配：预热后连续 512 次「回调 + 描述符构造 + 平面视图 + SubmitFrame」在调用线程上 <see cref="GC.GetAllocatedBytesForCurrentThread" /> 的差值为 0。</para>
    ///     <para>Zero allocation on the steady-state submit path: after warm-up, 512 consecutive rounds of hook, descriptor construction, plane views and SubmitFrame leave the <see cref="GC.GetAllocatedBytesForCurrentThread" /> delta at zero on the calling thread.</para>
    /// </summary>
    [Test]
    public void Submit_SteadyState_AllocatesNothing()
    {
        const int Warmup = 256, Measured = 512;
        var pool = new MediaFramePool();
        using DecodedVideoFrame frame = SyntheticFrames.Create(pool, SdrDefinition, 0);
        var engine = new RecordingEngine(Warmup + Measured, copyPlanes: false);
        var submitter = new DecodedFrameSubmitter(engine, static _ => { });

        for (int index = 0; index < Warmup; index++) submitter.Submit(frame, index);
        GC.GetAllocatedBytesForCurrentThread();
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < Measured; index++) submitter.Submit(frame, Warmup + index);
        long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();

        TestContext.Out.WriteLine($"Submit steady state warmup={Warmup} measured={Measured} allocatedBytes={allocatedAfter - allocatedBefore}");
        Assert.That(allocatedAfter - allocatedBefore, Is.Zero, "测量窗口内提交线程的堆分配字节数。");
        Assert.That(engine.Calls, Is.EqualTo(Warmup + Measured));
        for (int index = 0; index < Warmup + Measured; index++) Assert.That(engine.Descriptor(index), Is.EqualTo(DecodedFrameDescriptorFactory.Create(frame)));

        pool.Close();
    }

    private static VideoFrameDescriptor CreateWith(MediaFramePool pool, MediaColorInfo color)
    {
        DecodedVideoFrame frame = SyntheticFrames.Create(pool, new MediaPlaneGeometry(64, 48, MediaPixelFormat.Yuv420P), color, MediaHdrMetadata.None, 1, 1, 0x5A, 0, out _);
        try
        {
            return DecodedFrameDescriptorFactory.Create(frame);
        }
        finally
        {
            frame.Dispose();
        }
    }

    // S01 的一帧紧凑数据依次为 Y（64×48）、U（32×24）、V（32×24）：引擎替身记录的每个平面拷贝必须逐字节等于定义中的对应平面。
    private static void AssertPlaneCopiesEqualS01Frame(RecordingEngine engine, int call, byte[] compactFrame)
    {
        var geometry = new MediaPlaneGeometry(M8MediaSamples.S01Width, M8MediaSamples.S01Height, MediaPixelFormat.Yuv420P);
        int offset = 0;
        for (int plane = 0; plane < geometry.PlaneCount; plane++)
        {
            int size = geometry.GetPlaneHeight(plane) * geometry.GetPlaneRowBytes(plane);
            Assert.That(engine.Copy(call, plane), Is.EqualTo(compactFrame.AsSpan(offset, size).ToArray()), $"第 {call} 次提交的平面 {plane}");
            offset += size;
        }

        Assert.That(offset, Is.EqualTo(compactFrame.Length));
    }
}
