using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using Banned.Video.Playback;
using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>渲染引擎替身：每次 <c>SubmitFrame</c> 先校验 <see cref="VideoFrameData" />，再按步长把各平面的有效像素复制进自己的缓冲并记录描述符；返回后不再引用调用方内存。</para>
///     <para>Render engine stand-in: each <c>SubmitFrame</c> first validates the <see cref="VideoFrameData" />, then copies the active pixels of every plane row by row into its own buffers and records the descriptor; caller memory is never referenced after it returns.</para>
/// </summary>
/// <remarks>
///     <para>
///         关闭平面复制时提交路径不产生任何托管分配（只计数并保存描述符），用于在提交线程上测量稳态分配；
///         两种模式下每次提交都会先调用 <c>VideoFrameData.Validate</c>，非法的帧视图在替身这里就会失败。
///     </para>
///     <para>
///         With plane copying switched off the submission path does not allocate at all (it only counts and stores the descriptor), which is
///         used to measure steady-state allocation on the submitting thread; in both modes every submission first calls
///         <c>VideoFrameData.Validate</c>, so an invalid frame view fails right here in the stand-in.
///     </para>
/// </remarks>
internal sealed class RecordingEngine : IVideoRenderEngine
{
    private readonly VideoFrameDescriptor[] _descriptors;
    private readonly byte[][][]? _copies;
    private readonly int[][]? _strides;
    private int _calls;

    /// <summary>
    ///     <para>创建替身。</para>
    ///     <para>Creates the stand-in.</para>
    /// </summary>
    /// <param name="capacity">
    ///     <para>最多记录的提交次数；超过即失败，防止用例意外提交了比预期更多的帧。</para>
    ///     <para>The maximum number of submissions to record; exceeding it fails, so a test cannot accidentally submit more frames than expected.</para>
    /// </param>
    /// <param name="copyPlanes">
    ///     <para>是否复制各平面像素并记录步长；测量分配时关闭。</para>
    ///     <para>Whether to copy the plane pixels and record the strides; switched off when measuring allocations.</para>
    /// </param>
    internal RecordingEngine(int capacity, bool copyPlanes = true)
    {
        _descriptors = new VideoFrameDescriptor[capacity];
        if (!copyPlanes) return;
        _copies = new byte[capacity][][];
        _strides = new int[capacity][];
    }

    /// <summary>
    ///     <para>在第几次调用（从 0 起）抛出 <see cref="ExceptionToThrow" />；-1 表示不抛出。</para>
    ///     <para>The zero-based call that throws <see cref="ExceptionToThrow" />; -1 never throws.</para>
    /// </summary>
    internal int ThrowOnCall { get; init; } = -1;

    /// <summary>
    ///     <para><see cref="ThrowOnCall" /> 那一次调用抛出的异常。</para>
    ///     <para>The exception thrown by the <see cref="ThrowOnCall" /> call.</para>
    /// </summary>
    internal Exception? ExceptionToThrow { get; init; }

    /// <summary>
    ///     <para><c>SubmitFrame</c> 被调用的总次数（含抛出异常的那次）。</para>
    ///     <para>Total number of <c>SubmitFrame</c> calls, including one that threw.</para>
    /// </summary>
    internal int Calls => Volatile.Read(ref _calls);

    /// <summary>
    ///     <para>第 <paramref name="call" /> 次调用收到的帧描述符。</para>
    ///     <para>The frame descriptor received by call <paramref name="call" />.</para>
    /// </summary>
    internal VideoFrameDescriptor Descriptor(int call) => _descriptors[call];

    /// <summary>
    ///     <para>第 <paramref name="call" /> 次调用收到的全部平面紧凑拷贝，按平面索引排列。</para>
    ///     <para>All compact plane copies received by call <paramref name="call" />, indexed by plane.</para>
    /// </summary>
    internal byte[][] Copies(int call) => _copies![call];

    /// <summary>
    ///     <para>第 <paramref name="call" /> 次调用收到的第 <paramref name="plane" /> 个平面的步长。</para>
    ///     <para>The stride of plane <paramref name="plane" /> received by call <paramref name="call" />.</para>
    /// </summary>
    internal int Stride(int call, int plane) => _strides![call][plane];

    /// <summary>
    ///     <para>第 <paramref name="call" /> 次调用收到的第 <paramref name="plane" /> 个平面的紧凑拷贝（不含行尾填充）。</para>
    ///     <para>The compact copy (without row padding) of plane <paramref name="plane" /> received by call <paramref name="call" />.</para>
    /// </summary>
    internal byte[] Copy(int call, int plane) => _copies![call][plane];

    /// <inheritdoc />
    public string BackendName => "recording-test-double";

    /// <inheritdoc />
    public bool IsInitialized => true;

    /// <inheritdoc />
    public VideoRenderOptions RenderOptions { get; set; } = VideoRenderOptions.Default;

    /// <inheritdoc />
    public void SetHookShaders(IReadOnlyList<MpvHookShader> shaders) { }

    /// <inheritdoc />
    public void Initialize() { }

    /// <inheritdoc />
    public void AttachSurface(NativeSurfaceHandle surface, int pixelWidth, int pixelHeight) => throw new NotSupportedException("测试替身不附着呈现表面。");

    /// <inheritdoc />
    public void DetachSurface() { }

    /// <inheritdoc />
    public void RenderFrame() { }

    /// <inheritdoc />
    public void Resize(int pixelWidth, int pixelHeight) { }

    /// <inheritdoc />
    public void Dispose() { }

    /// <inheritdoc />
    public void SubmitFrame(VideoFrameData frame)
    {
        int call = Interlocked.Increment(ref _calls) - 1;
        if (call == ThrowOnCall) throw ExceptionToThrow ?? new InvalidOperationException("测试：引擎抛出异常。");
        frame.Validate();
        if ((uint)call >= (uint)_descriptors.Length)
            throw new InvalidOperationException($"测试：提交次数超过替身容量 {_descriptors.Length}。");

        _descriptors[call] = frame.Descriptor;
        if (_copies is null || _strides is null) return;

        VideoFrameDescriptor descriptor = frame.Descriptor;
        int planeCount = descriptor.PlaneCount;
        var strides = new int[planeCount];
        var copies = new byte[planeCount][];
        for (int plane = 0; plane < planeCount; plane++)
        {
            VideoFramePlane view = frame.GetPlane(plane);
            int rows = descriptor.GetPlaneHeight(plane), rowBytes = descriptor.GetPlaneRowBytes(plane);
            // 逐行按步长取有效字节：行间与行尾的填充不进入拷贝。
            var copy = new byte[rows * rowBytes];
            for (int row = 0; row < rows; row++) view.Data.Slice(row * view.Stride, rowBytes).CopyTo(copy.AsSpan(row * rowBytes, rowBytes));
            strides[plane] = view.Stride;
            copies[plane] = copy;
        }

        _strides[call] = strides;
        _copies[call] = copies;
    }
}

/// <summary>
///     <para>包在真实提交端外面的记录层：按调用次序记录帧序号，开头几次按脚本返回 Busy，其余原样转交内层提交端。</para>
///     <para>A recording layer wrapped around the real submitter: it records the frame index of every call, returns Busy for the first calls as scripted and forwards everything else to the inner submitter unchanged.</para>
/// </summary>
/// <remarks>
///     <para>
///         GPU 暂忙由提交端之外的路径负责，本类就是那条路径：返回 Busy 时不进入内层，因此内层的 <c>beforeSubmit</c> 与
///         <c>SubmitFrame</c> 只在真正转交时才发生。
///     </para>
///     <para>
///         A busy GPU is handled by a path outside the submitter, and this class is that path: a Busy result never reaches the inner layer,
///         so the inner <c>beforeSubmit</c> and <c>SubmitFrame</c> happen only when the call is really forwarded.
///     </para>
/// </remarks>
internal sealed class DelegatingSubmitter : IFrameSubmitter<DecodedVideoFrame>
{
    private readonly IFrameSubmitter<DecodedVideoFrame> _inner;
    private readonly FrameSubmitStatus[] _script;
    private readonly long[] _indexes;
    private int _calls;

    /// <summary>
    ///     <para>创建记录层。</para>
    ///     <para>Creates the recording layer.</para>
    /// </summary>
    /// <param name="inner">
    ///     <para>被转交的内层提交端。</para>
    ///     <para>The inner submitter that receives the forwarded calls.</para>
    /// </param>
    /// <param name="capacity">
    ///     <para>最多记录的调用次数。</para>
    ///     <para>The maximum number of calls to record.</para>
    /// </param>
    /// <param name="script">
    ///     <para>开头几次调用各自返回的结果；用尽后的调用一律转交。</para>
    ///     <para>The result returned by each of the first calls; later calls are all forwarded.</para>
    /// </param>
    internal DelegatingSubmitter(IFrameSubmitter<DecodedVideoFrame> inner, int capacity, params FrameSubmitStatus[] script)
    {
        _inner = inner;
        _script = script;
        _indexes = new long[capacity];
    }

    /// <summary>
    ///     <para>提交调用的总次数。</para>
    ///     <para>Total number of submit calls.</para>
    /// </summary>
    internal int Calls => Volatile.Read(ref _calls);

    /// <summary>
    ///     <para>每次调用得到的帧序号，按调用次序。</para>
    ///     <para>The frame index received by each call, in call order.</para>
    /// </summary>
    internal long[] Indexes => _indexes.AsSpan(0, Math.Min(Calls, _indexes.Length)).ToArray();

    /// <inheritdoc />
    public FrameSubmitResult Submit(DecodedVideoFrame frame, long frameIndex)
    {
        int call = Interlocked.Increment(ref _calls) - 1;
        if ((uint)call < (uint)_indexes.Length) _indexes[call] = frameIndex;
        if ((uint)call < (uint)_script.Length && _script[call] == FrameSubmitStatus.Busy)
            return new FrameSubmitResult { Status = FrameSubmitStatus.Busy };
        return _inner.Submit(frame, frameIndex);
    }
}

/// <summary>
///     <para><c>beforeSubmit</c> 记录器：每次回调记下当前帧的时间戳、时间基、像素宽高比，以及此刻引擎已被调用的次数。</para>
///     <para>A <c>beforeSubmit</c> recorder: each call records the current frame's timestamp, time base and sample aspect ratio, plus how many engine calls have happened so far.</para>
/// </summary>
/// <remarks>
///     <para>
///         「此刻引擎已被调用的次数」恰好等于此前完成的提交数，用来证明回调发生在每一次 <c>SubmitFrame</c> 之前且每次只调用一次。
///     </para>
///     <para>
///         The number of engine calls so far equals exactly the number of submissions completed before, which proves that the hook runs
///         before every <c>SubmitFrame</c> and only once each time.
///     </para>
/// </remarks>
internal sealed class SubmitRecorder
{
    private readonly RecordingEngine _engine;
    private readonly long[] _rawPts;
    private readonly int[] _timeBaseNumerators;
    private readonly int[] _timeBaseDenominators;
    private readonly int[] _sarNumerators;
    private readonly int[] _sarDenominators;
    private readonly int[] _engineCallsBefore;
    private int _calls;

    /// <summary>
    ///     <para>创建记录器。</para>
    ///     <para>Creates the recorder.</para>
    /// </summary>
    /// <param name="engine">
    ///     <para>同一链路上的引擎替身，用于读取已有的提交次数。</para>
    ///     <para>The engine stand-in of the same chain, used to read the number of submissions so far.</para>
    /// </param>
    /// <param name="capacity">
    ///     <para>最多记录的回调次数。</para>
    ///     <para>The maximum number of calls to record.</para>
    /// </param>
    internal SubmitRecorder(RecordingEngine engine, int capacity)
    {
        _engine = engine;
        _rawPts = new long[capacity];
        _timeBaseNumerators = new int[capacity];
        _timeBaseDenominators = new int[capacity];
        _sarNumerators = new int[capacity];
        _sarDenominators = new int[capacity];
        _engineCallsBefore = new int[capacity];
    }

    /// <summary>
    ///     <para>回调被调用的总次数。</para>
    ///     <para>Total number of hook calls.</para>
    /// </summary>
    internal int Calls => Volatile.Read(ref _calls);

    /// <summary>
    ///     <para>每次回调看到的原始时间戳（流时间基单位）。</para>
    ///     <para>The raw timestamp, in stream time base units, seen by each call.</para>
    /// </summary>
    internal long[] RawPts => _rawPts;

    /// <summary>
    ///     <para>每次回调看到的时间基分子。</para>
    ///     <para>The time base numerator seen by each call.</para>
    /// </summary>
    internal int[] TimeBaseNumerators => _timeBaseNumerators;

    /// <summary>
    ///     <para>每次回调看到的时间基分母。</para>
    ///     <para>The time base denominator seen by each call.</para>
    /// </summary>
    internal int[] TimeBaseDenominators => _timeBaseDenominators;

    /// <summary>
    ///     <para>每次回调看到的像素宽高比分子。</para>
    ///     <para>The sample aspect ratio numerator seen by each call.</para>
    /// </summary>
    internal int[] SarNumerators => _sarNumerators;

    /// <summary>
    ///     <para>每次回调看到的像素宽高比分母。</para>
    ///     <para>The sample aspect ratio denominator seen by each call.</para>
    /// </summary>
    internal int[] SarDenominators => _sarDenominators;

    /// <summary>
    ///     <para>每次回调时引擎已被调用的次数。</para>
    ///     <para>The number of engine calls made before each hook call.</para>
    /// </summary>
    internal int[] EngineCallsBefore => _engineCallsBefore;

    /// <summary>
    ///     <para>交给 <c>DecodedFrameSubmitter</c> 构造函数的回调。</para>
    ///     <para>The callback handed to the <c>DecodedFrameSubmitter</c> constructor.</para>
    /// </summary>
    internal void Record(DecodedVideoFrame frame)
    {
        int call = Interlocked.Increment(ref _calls) - 1;
        if ((uint)call >= (uint)_rawPts.Length)
            throw new InvalidOperationException($"测试：beforeSubmit 调用次数超过记录容量 {_rawPts.Length}。");

        _rawPts[call] = frame.RawPts;
        _timeBaseNumerators[call] = frame.TimeBaseNumerator;
        _timeBaseDenominators[call] = frame.TimeBaseDenominator;
        _sarNumerators[call] = frame.SarNumerator;
        _sarDenominators[call] = frame.SarDenominator;
        _engineCallsBefore[call] = _engine.Calls;
    }
}

/// <summary>
///     <para>合成解码帧的定义：几何、像素格式、四个颜色字段、HDR 静态元数据、像素宽高比与像素填充值。</para>
///     <para>Definition of a synthetic decoded frame: geometry, pixel format, the four color fields, HDR static metadata, sample aspect ratio and the pixel fill value.</para>
/// </summary>
/// <param name="Fill">
///     <para>写入每个平面每个有效字节的值，用来核对平面内容是否逐字节到达提交端。</para>
///     <para>The value written to every active byte of every plane, used to check that the plane content reaches the submitter byte for byte.</para>
/// </param>
internal readonly record struct SyntheticFrameDefinition(
    int Width,
    int Height,
    MediaPixelFormat PixelFormat,
    MediaColorValue Matrix,
    MediaColorValue Primaries,
    MediaColorValue Transfer,
    MediaColorValue Range,
    MediaHdrMetadata Hdr,
    int SarNumerator,
    int SarDenominator,
    byte Fill);

/// <summary>
///     <para>合成解码帧的构造：直接从解码层的会话帧池取槽并填充像素，不经真实解码，用于给描述符工厂与提交端提供定义完全可控的帧。</para>
///     <para>Construction of synthetic decoded frames: it rents slots from the decoding layer's frame pool and fills the pixels directly, without real decoding, to give the descriptor factory and the submitter frames whose definition is fully controlled.</para>
/// </summary>
internal static class SyntheticFrames
{
    /// <summary>
    ///     <para>每个平面的步长比行字节数多出的填充字节数：合成帧一律带行尾填充，用来验证各处都按步长取行。</para>
    ///     <para>Padding bytes by which each plane's stride exceeds its row byte count: synthetic frames always carry row padding, which verifies that rows are taken by stride everywhere.</para>
    /// </summary>
    internal const int RowPadding = 32;

    /// <summary>合成帧的时间基分母，时间基固定为 1/1000。Denominator of the synthetic time base, which is fixed at 1/1000.</summary>
    internal const int TimeBaseDenominator = 1000;

    /// <summary>合成帧的间隔与时长：每帧 40 个刻度（时间基 1/1000 下即 25 fps）。Interval and duration of synthetic frames: 40 ticks per frame (25 fps at a 1/1000 time base).</summary>
    internal const long FrameInterval = 40;

    /// <summary>
    ///     <para>按合成帧的固定时间定义给出第 <paramref name="frameIndex" /> 帧的帧计时输入：时间基 1/1000，PTS 与时长均为 40 × 帧号相关。</para>
    ///     <para>The timing input of synthetic frame <paramref name="frameIndex" /> under the fixed synthetic timing: time base 1/1000 with the PTS and duration derived from 40 × frame index.</para>
    /// </summary>
    internal static FrameTimingInput Timing(long frameIndex) => new(frameIndex * FrameInterval, 1, TimeBaseDenominator, FrameInterval, 25, 1);

    /// <summary>
    ///     <para>由四个颜色取值构造逐字段标注为「帧级来源」的颜色信息。</para>
    ///     <para>Builds color information from four color values, each tagged as sourced from the frame.</para>
    /// </summary>
    internal static MediaColorInfo Color(MediaColorValue matrix, MediaColorValue primaries, MediaColorValue transfer, MediaColorValue range) => new(
        new MediaColorField(matrix, "synthetic", MediaColorFieldSource.Frame, null),
        new MediaColorField(primaries, "synthetic", MediaColorFieldSource.Frame, null),
        new MediaColorField(transfer, "synthetic", MediaColorFieldSource.Frame, null),
        new MediaColorField(range, "synthetic", MediaColorFieldSource.Frame, null),
        null);

    /// <summary>
    ///     <para>按定义创建合成帧，时间信息取自 <see cref="Timing" />。</para>
    ///     <para>Creates a synthetic frame from its definition, with the timing taken from <see cref="Timing" />.</para>
    /// </summary>
    internal static DecodedVideoFrame Create(MediaFramePool pool, SyntheticFrameDefinition definition, long frameIndex) =>
        Create(pool, new MediaPlaneGeometry(definition.Width, definition.Height, definition.PixelFormat),
               Color(definition.Matrix, definition.Primaries, definition.Transfer, definition.Range), definition.Hdr,
               definition.SarNumerator, definition.SarDenominator, definition.Fill, frameIndex, out _);

    /// <summary>
    ///     <para>按任意几何、颜色与 HDR 元数据创建合成帧，时间信息取自 <see cref="Timing" />，并交出帧所持有的池槽。</para>
    ///     <para>Creates a synthetic frame from arbitrary geometry, color and HDR metadata with the timing taken from <see cref="Timing" />, and hands out the pool slot the frame holds.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>帧持有的池槽；帧释放前可经它的数组直接改写像素。</para>
    ///     <para>The pool slot the frame holds; until the frame is disposed its arrays give direct write access to the pixels.</para>
    /// </param>
    internal static DecodedVideoFrame Create(MediaFramePool pool, MediaPlaneGeometry geometry, MediaColorInfo color, MediaHdrMetadata hdr, int sarNumerator, int sarDenominator, byte fill, long frameIndex, out MediaFrameSlot slot)
    {
        int planeCount = geometry.PlaneCount;
        Span<int> strides = stackalloc int[planeCount];
        for (int plane = 0; plane < planeCount; plane++) strides[plane] = geometry.GetPlaneRowBytes(plane) + RowPadding;

        slot = pool.Rent(geometry, strides);
        for (int plane = 0; plane < planeCount; plane++)
        {
            // 只写有效像素，行尾保留独立哨兵，误按紧凑布局读取时会混入哨兵。
            int rows = geometry.GetPlaneHeight(plane), rowBytes = geometry.GetPlaneRowBytes(plane);
            for (int row = 0; row < rows; row++)
                slot.Planes[plane].AsSpan(row * strides[plane], rowBytes).Fill(fill);
        }

        return new DecodedVideoFrame(slot, hdr, frameIndex * FrameInterval, 1, TimeBaseDenominator, FrameInterval, 25, 1, sarNumerator, sarDenominator, color, null);
    }

    /// <summary>
    ///     <para>按解码层的固定算法计算紧凑平面序列的有效像素哈希：逐平面拼接 LE32(行字节数) ‖ LE32(行数) ‖ 行主序的有效字节。</para>
    ///     <para>Computes the effective pixel hash of compact planes with the decoding layer's fixed algorithm: per plane concatenate LE32(rowBytes) ‖ LE32(rows) ‖ the row-major active bytes.</para>
    /// </summary>
    internal static string EffectivePixelHash(in VideoFrameDescriptor descriptor, byte[][] planes)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        for (int plane = 0; plane < descriptor.PlaneCount; plane++)
        {
            int rows = descriptor.GetPlaneHeight(plane), rowBytes = descriptor.GetPlaneRowBytes(plane);
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)rowBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)rows);
            hash.AppendData(header);
            hash.AppendData(planes[plane].AsSpan(0, rows * rowBytes));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

/// <summary>
///     <para>可控的合成帧源：按定义逐帧返回合成解码帧，随后报告流结束；帧来自自己的会话帧池，释放时关闭帧池。</para>
///     <para>A controllable synthetic frame source: it returns synthetic decoded frames one by one as defined and then reports the end of the stream; frames come from its own session frame pool, which is closed on disposal.</para>
/// </summary>
internal sealed class SyntheticFrameSource : IFrameSource<DecodedVideoFrame>
{
    private readonly SyntheticFrameDefinition[] _definitions;
    private readonly MediaFramePool _pool = new();
    private int _next;

    /// <summary>
    ///     <para>创建合成帧源。</para>
    ///     <para>Creates the synthetic frame source.</para>
    /// </summary>
    /// <param name="definitions">
    ///     <para>按播放顺序排列的逐帧定义。</para>
    ///     <para>The per-frame definitions in playback order.</para>
    /// </param>
    internal SyntheticFrameSource(params SyntheticFrameDefinition[] definitions) => _definitions = definitions;

    /// <summary>
    ///     <para>已交给调用方的全部帧，用于在会话结束后核对每一帧都已释放。</para>
    ///     <para>Every frame handed to the caller, used to verify after the session that each one has been disposed.</para>
    /// </summary>
    internal List<DecodedVideoFrame> Created { get; } = [];

    /// <inheritdoc />
    public FrameSourceOpenResult Open(CancellationToken cancellationToken) => new() { Succeeded = true };

    /// <inheritdoc />
    public FrameSourceReadResult<DecodedVideoFrame> ReadNext(CancellationToken cancellationToken)
    {
        // 只由生产者线程调用，因此 _next 与 Created 不需要同步。
        int index = _next;
        if ((uint)index >= (uint)_definitions.Length)
            return new FrameSourceReadResult<DecodedVideoFrame> { Status = FrameSourceStatus.EndOfStream };

        _next = index + 1;
        DecodedVideoFrame frame = SyntheticFrames.Create(_pool, _definitions[index], index);
        Created.Add(frame);

        return new FrameSourceReadResult<DecodedVideoFrame>
        {
            Status = FrameSourceStatus.Frame,
            Frame = frame,
            Timing = SyntheticFrames.Timing(index),
            FrameBytes = frame.TotalBytes
        };
    }

    /// <inheritdoc />
    public void Dispose() => _pool.Close();
}

/// <summary>
///     <para>解码会话的阶段闸门：在指定阶段的第 <paramref name="hitToBlock" /> 次命中处让生产者线程停住，直到用例放行，使测试线程确定性地站在竞争点上。</para>
///     <para>A stage gate on the decoding session: on the <paramref name="hitToBlock" />-th hit of the given stage it parks the producer thread until the test case releases it, so that the test thread stands on the race point deterministically.</para>
/// </summary>
/// <remarks>
///     <para>
///         钩子安装在被注入的解码会话上，因此生产者线程停住期间解码会话不会推进。用例必须先释放闸门并等会话清理完成，
///         再离开闸门的作用域（把闸门声明在会话之前即可）。两侧的等待都只是防挂起保护。
///     </para>
///     <para>
///         The hook is installed on the injected decoding session, so the session makes no progress while the producer thread is parked.
///         The test case must release the gate and wait for the session's cleanup before leaving the gate's scope (declaring the gate
///         before the session achieves that). The waits on both sides only guard against hangs.
///     </para>
/// </remarks>
internal sealed class StageGate : IDisposable
{
    private readonly ManualResetEventSlim _reached = new(false);
    private readonly ManualResetEventSlim _proceed = new(false);
    private readonly MediaDecodeStage _stage;
    private int _hits;

    /// <summary>
    ///     <para>在解码会话上安装闸门。</para>
    ///     <para>Installs the gate on a decoding session.</para>
    /// </summary>
    /// <param name="reader">
    ///     <para>将被注入帧源的解码会话；安装发生在任何打开之前。</para>
    ///     <para>The decoding session that will be injected into a frame source; it is installed before any open.</para>
    /// </param>
    /// <param name="stage">
    ///     <para>要停住的阶段。</para>
    ///     <para>The stage to park at.</para>
    /// </param>
    /// <param name="hitToBlock">
    ///     <para>第几次命中（从 1 起）时停住；默认第一次。</para>
    ///     <para>Which hit, counting from 1, parks the thread; the first one by default.</para>
    /// </param>
    internal StageGate(MediaVideoReader reader, MediaDecodeStage stage, int hitToBlock = 1)
    {
        _stage = stage;
        reader.SetStageHook(reached =>
        {
            if (reached != stage || Interlocked.Increment(ref _hits) != hitToBlock) return;
            _reached.Set();
            if (!_proceed.Wait(PlaybackIntegrationCheck.GuardTimeout)) throw new TimeoutException($"测试：阶段 {stage} 的闸门在防护时限内未放行。");
        });
    }

    /// <summary>
    ///     <para>等待生产者线程停在闸门上。</para>
    ///     <para>Waits until the producer thread is parked at the gate.</para>
    /// </summary>
    internal void WaitUntilReached(string stage) =>
        Assert.That(_reached.Wait(PlaybackIntegrationCheck.GuardTimeout), Is.True, $"{stage}：生产者线程未在防护时限内到达阶段 {_stage} 的闸门。");

    /// <summary>
    ///     <para>放行生产者线程。</para>
    ///     <para>Releases the producer thread.</para>
    /// </summary>
    internal void Proceed() => _proceed.Set();

    /// <summary>
    ///     <para>断言失败提前离开用例时同样成立：先放行，再释放事件。</para>
    ///     <para>Also holds when an assertion fails early: release first, then free the events.</para>
    /// </summary>
    public void Dispose()
    {
        _proceed.Set();
        _reached.Dispose();
        _proceed.Dispose();
    }
}

/// <summary>
///     <para>Playback 集成测试的等待与核对辅助。等待只作防挂起保护，超时消息包含当前阶段与统计全字段快照。</para>
///     <para>Wait and verification helpers for the playback integration tests. Waits only guard against hangs, and a timeout message contains the current stage and a full statistics snapshot.</para>
/// </summary>
internal static class PlaybackIntegrationCheck
{
    /// <summary>
    ///     <para>一毫秒的滴答数。</para>
    ///     <para>Ticks in one millisecond.</para>
    /// </summary>
    internal const long MsTicks = PlaybackTimingSamples.MsTicks;

    /// <summary>
    ///     <para>防挂起保护的时限。</para>
    ///     <para>The hang-protection limit.</para>
    /// </summary>
    internal static readonly TimeSpan GuardTimeout = PlaybackTestWait.Timeout;

    /// <summary>
    ///     <para>等待第 <paramref name="frameIndex" /> 帧入队；会话提前进入终态时立即失败并给出统计快照。</para>
    ///     <para>Waits until frame <paramref name="frameIndex" /> has been enqueued; fails at once with a statistics snapshot if the session reaches a terminal state first.</para>
    /// </summary>
    internal static void WaitEnqueued(PlaybackCore<DecodedVideoFrame> core, long frameIndex, string stage)
    {
        if (WaitEnqueuedQuiet(core, frameIndex))
            return;
        Assert.Fail(PlaybackTestWait.Describe($"{stage}：第 {frameIndex} 帧未在防护时限内入队，或会话已提前进入终态", core.Statistics));
    }

    /// <summary>
    ///     <para>与 <see cref="WaitEnqueued" /> 相同的等待，但不产生任何托管分配，也不在失败时抛出；供零分配测量窗口内使用。</para>
    ///     <para>The same wait as <see cref="WaitEnqueued" /> but without any managed allocation and without throwing on failure; for use inside a zero-allocation measurement window.</para>
    /// </summary>
    /// <returns>
    ///     <para>帧已入队为 true；超时或会话已进入终态为 false。</para>
    ///     <para>True once the frame is enqueued; false on a timeout or when the session has already reached a terminal state.</para>
    /// </returns>
    internal static bool WaitEnqueuedQuiet(PlaybackCore<DecodedVideoFrame> core, long frameIndex)
    {
        var spin = new SpinWait();
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            PlaybackStatistics statistics = core.Statistics;
            if (statistics.FramesEnqueued > frameIndex) return true;
            if (statistics.ProducerCompleted || core.Completion.IsCompleted) return false;
            if (Stopwatch.GetElapsedTime(start) > GuardTimeout) return false;
            spin.SpinOnce();
        }
    }

    /// <summary>
    ///     <para>等待竞争点：生产者持帧阻塞在队满等待上。</para>
    ///     <para>Waits for the race point where the producer holds a frame and blocks waiting for space.</para>
    /// </summary>
    internal static void WaitProducerBlockedOnFullQueue(PlaybackCore<DecodedVideoFrame> core, string stage) => PlaybackTestWait.Until(
        () => core.Statistics.WaitingProducers == 1,
        stage,
        () => PlaybackTestWait.Describe($"{stage}：等待生产者持帧等待入队", core.Statistics));

    /// <summary>
    ///     <para>同步等待会话打开完成并返回轨道快照；打不开时失败并给出错误原文与统计快照。</para>
    ///     <para>Waits synchronously for the session to open and returns the track snapshot; fails with the error text and a statistics snapshot when it cannot be opened.</para>
    /// </summary>
    internal static MediaTrackSnapshot Open(VideoPlaybackSession session, string stage)
    {
        MediaTrackSnapshot tracks;
        try
        {
            tracks = session.OpeningAsync(CancellationToken.None).WaitAsync(GuardTimeout).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is MediaPlaybackOpenException or TimeoutException)
        {
            MediaError detail = error is MediaPlaybackOpenException open ? open.Error : default;
            throw new AssertionException($"{stage}：打开失败 {detail.Kind} {detail.Message} {detail.Detail}（{error.GetType().Name}）" +
                                         PlaybackTestWait.Describe(stage, session.Core.Statistics));
        }

        return tracks;
    }

    /// <summary>
    ///     <para>释放会话并在防护时限内等待清理完成；超时消息带统计全字段快照。</para>
    ///     <para>Releases the session and waits for cleanup within the hang-protection limit; a timeout message carries a full statistics snapshot.</para>
    /// </summary>
    internal static void Dispose(VideoPlaybackSession session, string stage) =>
        PlaybackTestWait.WaitForDisposal(session.DisposeAsync(), session.Core, stage);

    /// <summary>
    ///     <para>释放由测试直接持有的调度核心并在防护时限内等待清理完成。</para>
    ///     <para>Releases a scheduling core held directly by the test and waits for cleanup within the hang-protection limit.</para>
    /// </summary>
    internal static void Dispose(PlaybackCore<DecodedVideoFrame> core, string stage) =>
        PlaybackTestWait.DisposeAndWait(core, stage);

    /// <summary>
    ///     <para>核对会话结束后的释放：调度统计的未归还引用为零、终态通知恰好一次、解码会话的原生对象全部归还、文件已放手。</para>
    ///     <para>Verifies the release after a session: zero outstanding references in the scheduling statistics, exactly one terminal notification, every native object of the decoding session returned and the file let go.</para>
    /// </summary>
    internal static void AssertSessionReleased(PlaybackCore<DecodedVideoFrame> core, MediaVideoReader reader, int nativeBaseline, string? path, string stage)
    {
        PlaybackStatistics statistics = core.Statistics;
        Assert.Multiple(() =>
        {
            Assert.That(statistics.TerminalNotifications, Is.EqualTo(1), $"{stage}：终态通知恰好一次。");
            Assert.That(statistics.OutstandingReferences, Is.Zero, $"{stage}：未归还引用为零。");
            Assert.That(statistics.ProducerHeldReferences, Is.Zero, $"{stage}：生产者手中没有帧。");
            Assert.That(statistics.ConsumerHeldReferences, Is.Zero, $"{stage}：消费者手中没有帧。");
            Assert.That(statistics.QueueDepth, Is.Zero, $"{stage}：队列为空。");
            Assert.That(reader.OutstandingFrameCount, Is.Zero, $"{stage}：解码会话没有在途帧。");
            Assert.That(reader.CleanupFault, Is.Null, $"{stage}：释放原生对象时没有故障。");
            Assert.That(MediaNativeObjectTracker.LiveCount, Is.EqualTo(nativeBaseline), $"{stage}：原生对象净存活数回到打开前的值。");
        });
        if (path is not null) AssertFileIsFree(path, stage);
    }

    /// <summary>
    ///     <para>会话已放手：文件可被独占打开（读写、不共享）。</para>
    ///     <para>The file has been let go: it can be opened exclusively (read-write, no sharing).</para>
    /// </summary>
    internal static void AssertFileIsFree(string path, string stage)
    {
        FileStream? stream = null;
        try
        {
            stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Assert.Fail($"{stage}：文件 {path} 仍被占用，无法独占打开：{error.Message}");
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>
    ///     <para>用独立的解码会话读完文件，返回逐帧的有效像素哈希。</para>
    ///     <para>Reads the whole file with an independent decoding session and returns the effective pixel hash of every frame.</para>
    /// </summary>
    internal static string[] ReferenceHashes(string path, string stage)
    {
        using var reader = new MediaVideoReader();
        MediaOpenResult opened = reader.Open(path, CancellationToken.None);
        Assert.That(opened.Succeeded, Is.True, $"{stage}：参考解码打开失败 {opened.Error.Kind} {opened.Error.Message} {opened.Error.Detail}");
        var hashes = new List<string>();
        MediaReadResult result;
        while ((result = reader.ReadNext(CancellationToken.None)).Status == MediaReadStatus.Frame)
        {
            using DecodedVideoFrame frame = result.Frame!;
            hashes.Add(M8MediaSamples.EffectivePixelHash(frame));
        }

        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.EndOfStream), $"{stage}：参考解码 {result.Status} {result.Error.Message}");
        return hashes.ToArray();
    }

    /// <summary>
    ///     <para>用独立的解码会话打开文件并返回首帧的有效像素哈希，随后释放。</para>
    ///     <para>Opens the file with an independent decoding session, returns the effective pixel hash of its first frame and releases it.</para>
    /// </summary>
    internal static string ReferenceFirstFrameHash(string path, string stage)
    {
        using var reader = new MediaVideoReader();
        MediaOpenResult opened = reader.Open(path, CancellationToken.None);
        Assert.That(opened.Succeeded, Is.True, $"{stage}：再次打开失败 {opened.Error.Kind} {opened.Error.Message} {opened.Error.Detail}");
        using DecodedVideoFrame frame = ReadFrame(reader, stage);
        return M8MediaSamples.EffectivePixelHash(frame);
    }

    /// <summary>
    ///     <para>返回「打不开」的测试输入路径。期望的类别来自各自的样本定义与解码层的公开规则，见调用它的用例。</para>
    ///     <para>Returns the path of an input that cannot be opened. The expected category of each comes from its sample definition and the decoding layer's documented rules; see the cases that call this.</para>
    /// </summary>
    internal static string UnopenableInput(string input) => input switch
    {
        // 不存在的完全限定路径：只拼出路径，不创建该文件。
        "missing" => Path.Combine(M8MediaSamples.Fixture("playback-integration"), Guid.NewGuid().ToString("N") + ".mkv"),
        "directory" => AppContext.BaseDirectory,
        "audio-only" => M8MediaSamples.S07AudioOnly(),
        "cover-art" => M8MediaSamples.S07CoverAudio(),
        "yuv444" => M8MediaSamples.S07Yuv444(),
        "empty" => M8MediaSamples.S07Empty(),
        _ => throw new ArgumentOutOfRangeException(nameof(input), input, "Unknown test input.")
    };

    /// <summary>
    ///     <para>读取下一帧并断言确实取得一帧。</para>
    ///     <para>Reads the next frame and asserts that a frame was really produced.</para>
    /// </summary>
    internal static DecodedVideoFrame ReadFrame(MediaVideoReader reader, string stage)
    {
        MediaReadResult result = reader.ReadNext(CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(MediaReadStatus.Frame), $"{stage}：期望取得一帧，实际 {result.Status} {result.Error.Kind} {result.Error.Message} {result.Error.Detail}");
        return result.Frame!;
    }
}
