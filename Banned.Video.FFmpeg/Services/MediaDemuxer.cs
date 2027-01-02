using System.Runtime.InteropServices;
using System.Text;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;
using static Banned.Video.FFmpeg.Utils.FFmpegNative;

namespace Banned.Video.FFmpeg;

/// <summary>
///     <para>单次打开的本地解复用器，所有操作包括释放均由同一所有者串行执行。</para>
///     <para>Single-open local demuxer with all operations including disposal serialized by one owner.</para>
/// </summary>
internal sealed class MediaDemuxer : IDisposable
{
    /// <inheritdoc cref="MediaVideoReader.AllowedFormats" />
    internal const string AllowedFormats = "yuv4mpegpipe,matroska,webm,mov,mp4,m4a,m4v,3gp,3g2,mj2";

    /// <inheritdoc cref="MediaVideoReader.AllowedProtocols" />
    internal const string AllowedProtocols = "file";

    private const int ErrorTextCapacity = 128;
    private const int ProbeBufferBytes = 64 * 1024;
    private nint _input, _packet;
    private MediaTrackSnapshot? _snapshot;
    private bool _attempted, _disposed, _interruptInstalled, _borrowed;
    private CancellationToken _activeToken;
    private readonly MediaInterruptCallback _interruptCallback;
    /// <summary><para>首次清理失败的诊断。</para>
    /// <para>First cleanup failure diagnostic.</para></summary>
    public string? CleanupFault { get; private set; }

    /// <summary><para>保留原生中断委托。</para>
    /// <para>Roots the native interrupt delegate.</para></summary>
    internal MediaDemuxer() => _interruptCallback = Interrupt;
    /// <summary><para>验证本地输入并枚举全部轨道，失败时释放资源。</para>
    /// <para>Validates local input and enumerates all streams, releasing resources on failure.</para></summary>
    internal MediaOpenResult Open(string path, CancellationToken cancellationToken)
    {
        if (_attempted) throw new InvalidOperationException("Only one open attempt is allowed.");
        ObjectDisposedException.ThrowIf(_disposed, this);
        _attempted = true;
        var stage = "ValidateInput";
        try
        {
            if (cancellationToken.IsCancellationRequested)
                return FailOpen(MediaErrorKind.Canceled, "Open was canceled.", stage);
            if (ValidateLocalPath(path, out var fullPath) is { } reason)
                return FailOpen(MediaErrorKind.RejectedInput, reason, stage);

            stage = "Binding";
            FFmpegLibraries.Load();

            stage = "OpenInput";
            cancellationToken.ThrowIfCancellationRequested();
            _activeToken = cancellationToken;
            _input = Required(avformat_alloc_context(), nameof(avformat_alloc_context));
            MediaNativeObjectTracker.Added();
            InstallInterruptCallback();

            nint options = 0;
            string? leftover = null;
            int code;
            try
            {
                Check(av_dict_set(ref options, "protocol_whitelist", AllowedProtocols, 0), nameof(av_dict_set));
                Check(av_dict_set(ref options, "format_whitelist", AllowedFormats, 0), nameof(av_dict_set));
                code = avformat_open_input(ref _input, fullPath, 0, ref options);
                // 只有打开成功时字典才只剩未被消费的选项；打开失败时调用方传入的字典原样保留，
                // 此时不能把字典非空当作选项无效，真实原因由返回码给出。
                if (code >= 0)
                {
                    nint entry = av_dict_get(options, string.Empty, 0, ffmpeg.AV_DICT_IGNORE_SUFFIX);
                    if (entry != 0) leftover = ReadString(Marshal.ReadIntPtr(entry, OffsetOf<AVDictionaryEntry>(nameof(AVDictionaryEntry.key))));
                }
            }
            finally
            {
                if (options != 0) av_dict_free(ref options);
            }

            // 打开失败时原生侧已释放格式上下文并把句柄清零，计数必须同步回落。
            if (code < 0 && _input == 0) MediaNativeObjectTracker.Released();
            if (code < 0)
            {
                (MediaErrorKind kind, string? detail) = DescribeOpenFailure(code, fullPath);
                return FailOpen(kind, $"{nameof(avformat_open_input)} failed ({code}).", stage, code, detail);
            }

            if (leftover is not null)
                return FailOpen(MediaErrorKind.RejectedInput, $"Option '{leftover}' was not consumed by the demuxer.", stage);

            stage = "StreamInfo";
            cancellationToken.ThrowIfCancellationRequested();
            int info = avformat_find_stream_info(_input, 0);
            Check(info, nameof(avformat_find_stream_info));
            cancellationToken.ThrowIfCancellationRequested();

            stage = "SelectTrack";
            MediaTrackSnapshot snapshot = ReadSnapshot();
            stage = "Allocate";
            _packet = Required(av_packet_alloc(), nameof(av_packet_alloc));
            MediaNativeObjectTracker.Added();
            _snapshot = snapshot;
            return new MediaOpenResult(true, snapshot, MediaError.None);
        }
        catch (MediaNativeException error)
        {
            return FailOpen(error.Kind, error.Message, stage, error.Code, DescribeError(error.Code));
        }
        catch (Exception error) when (IsExpected(error))
        {
            return FailOpen(ClassifyException(error, stage), error.Message, stage);
        }
        finally
        {
            _activeToken = default;
        }
    }

    /// <summary>
    ///     <para>按默认优先规则试开音轨，调用方独占成功的解码器。无音轨时不分配解码器。</para>
    ///     <para>Tries default audio first and transfers the decoder to the caller. No audio allocates no decoder.</para>
    /// </summary>
    internal MediaAudioDecoder? OpenAudio(PcmFormat target, out MediaTrackSelectionResult selection)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_snapshot == null) throw new InvalidOperationException("Open the input first.");
        MediaAudioDecoder? decoder = null;
        selection = MediaTrackSelection.SelectAudio(_snapshot.Tracks,
            track => avcodec_find_decoder((AVCodecID)track.CodecId) != 0,
            track => MediaAudioDecoder.TryOpen(this, track, target, out decoder));
        return decoder;
    }

    /// <summary><para>当前借用包的流索引。</para>
    /// <para>Stream index of the currently borrowed packet.</para></summary>
    internal int PacketIndex => Marshal.ReadInt32(Packet, OffsetOf<AVPacket>(nameof(AVPacket.stream_index)));

    /// <summary>
    ///     <para>读取容器有效起始时间（百纳秒刻度），未知返回空，允许负值。</para>
    ///     <para>Reads the valid container start time in 100 ns ticks, returning null when unknown and preserving negative values.</para>
    /// </summary>
    internal long? TryReadContainerStartTicks()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_input == 0) return null;
        long start = Marshal.ReadInt64(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.start_time)));
        return ToStartTicks(start, 1, ffmpeg.AV_TIME_BASE);
    }

    /// <summary>
    ///     <para>读取指定流有效起始时间（百纳秒刻度），未知返回空，允许负值。</para>
    ///     <para>Reads the valid stream start time in 100 ns ticks, returning null when unknown and preserving negative values.</para>
    /// </summary>
    internal long? TryReadStreamStartTicks(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_input == 0 || index < 0) return null;
        nint stream = StreamAt(index);
        long start = Marshal.ReadInt64(stream, OffsetOf<AVStream>(nameof(AVStream.start_time)));
        (int num, int den) = ReadRational(stream, OffsetOf<AVStream>(nameof(AVStream.time_base)));
        return ToStartTicks(start, num, den);
    }

    /// <summary>
    ///     <para>按有理时间基将有效起始时间换算为百纳秒刻度。</para>
    ///     <para>Converts a valid start time to 100 ns ticks using a rational time base.</para>
    /// </summary>
    private static long? ToStartTicks(long value, int num, int den)
    {
        if (value == ffmpeg.AV_NOPTS_VALUE || num <= 0 || den <= 0) return null;
        Int128 scaled = (Int128)value * num * TimeSpan.TicksPerSecond;
        return checked((long)((scaled + Int128.Sign(scaled) * (den / 2)) / den));
    }

    /// <summary><para>借用指定流的元数据直至关闭。</para>
    /// <para>Borrows stream metadata until close.</para></summary>
    internal nint StreamAt(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_input == 0) throw new InvalidOperationException();
        int count = Marshal.ReadInt32(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.nb_streams)));
        if ((uint)index >= (uint)count) throw new ArgumentOutOfRangeException(nameof(index));
        return Marshal.ReadIntPtr(Marshal.ReadIntPtr(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.streams))), index * IntPtr.Size);
    }

    /// <summary><para>读任意流并返回索引，文件尾返回空，中断和错误抛出分类异常。成功后调用方须在下次读取前归还包。</para>
    /// <para>Reads any stream index, returns null at EOF and throws classified errors on interruption or failure. Return each packet before reading again.</para></summary>
    internal int? ReadPacket(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_packet == 0 || _borrowed) throw new InvalidOperationException("Open and return the previous packet first.");
        cancellationToken.ThrowIfCancellationRequested();
        _activeToken = cancellationToken;
        try
        {
            int read = av_read_frame(_input, _packet);
            if (read == ffmpeg.AVERROR_EOF) return null;
            Check(read, nameof(av_read_frame));
            _borrowed = true;
            return Marshal.ReadInt32(_packet, OffsetOf<AVPacket>(nameof(AVPacket.stream_index)));
        }
        finally
        {
            _activeToken = default;
        }
    }

    /// <summary><para>当前包的标志。</para>
    /// <para>Current packet flags.</para></summary>
    internal int Flags => Marshal.ReadInt32(Packet, OffsetOf<AVPacket>(nameof(AVPacket.flags)));

    /// <summary>
    ///     <para>将当前包完整移交给队列，分配下一次读取的空包，失败时保留原借用。</para>
    ///     <para>Transfers the current packet intact and allocates a fresh read slot, retaining the loan on failure.</para>
    /// </summary>
    internal MediaPacket DetachPacket()
    {
        var packet = new MediaPacket(Packet);
        _packet = Required(av_packet_alloc(), nameof(av_packet_alloc));
        MediaNativeObjectTracker.Added();
        _borrowed = false;
        return packet;
    }
    /// <summary><para>借用包仅用于同步送入解码器。</para>
    /// <para>Borrows the packet for synchronous decoder submission only.</para></summary>
    internal int SendPacket(nint decoder) => avcodec_send_packet(decoder, Packet);
    /// <summary><para>借用有效期内的包句柄。</para>
    /// <para>Packet handle during an active loan.</para></summary>
    private nint Packet => _borrowed ? _packet : throw new InvalidOperationException("No active packet.");
    /// <summary><para>调用方完成分派或放弃包后解除引用。</para>
    /// <para>Unreferences the packet after dispatch or rejection.</para></summary>
    internal void UnrefPacket()
    {
        av_packet_unref(Packet);
        _borrowed = false;
    }

    /// <summary><para>中断回调只查询当前原生调用所属的令牌。</para>
    /// <para>The interrupt callback checks only the token for the current native call.</para></summary>
    internal int Interrupt(nint opaque) => _activeToken.IsCancellationRequested ? 1 : 0;
    /// <summary><para>在打开前安装中断回调。</para>
    /// <para>Installs interruption before opening.</para></summary>
    private void InstallInterruptCallback()
    {
        int offset = OffsetOf<AVFormatContext>(nameof(AVFormatContext.interrupt_callback));
        nint callback = Marshal.GetFunctionPointerForDelegate(_interruptCallback);
        Marshal.WriteIntPtr(_input, offset + OffsetOf<AVIOInterruptCB>(nameof(AVIOInterruptCB.callback)), callback);
        Marshal.WriteIntPtr(_input, offset + OffsetOf<AVIOInterruptCB>(nameof(AVIOInterruptCB.opaque)), 0);
        _interruptInstalled = true;
    }

    /// <summary><para>释放当前包及输入，关闭前解绑回调。</para>
    /// <para>Frees packet and input, removing the callback before close.</para></summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _borrowed = false;
        Release(ref _packet, "packet", av_packet_free);
        if (_input != 0 && _interruptInstalled)
        {
            int offset = OffsetOf<AVFormatContext>(nameof(AVFormatContext.interrupt_callback));
            Marshal.WriteIntPtr(_input, offset + OffsetOf<AVIOInterruptCB>(nameof(AVIOInterruptCB.callback)), 0);
            Marshal.WriteIntPtr(_input, offset + OffsetOf<AVIOInterruptCB>(nameof(AVIOInterruptCB.opaque)), 0);
        }

        _interruptInstalled = false;
        Release(ref _input, "input context", avformat_close_input);
        GC.KeepAlive(_interruptCallback);
    }

    /// <summary><para>隔离清理故障。</para>
    /// <para>Isolates cleanup failures.</para></summary>
    private void Release(ref nint handle, string name, RefReleaser releaser)
    {
        if (handle == 0) return;
        try
        {
            releaser(ref handle);
            MediaNativeObjectTracker.Released();
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or InvalidDataException)
        {
            CleanupFault ??= $"Releasing the {name} failed: {error.Message}";
        }
    }

    /// <summary><para>关闭失败输入。</para>
    /// <para>Closes failed input.</para></summary>
    private MediaOpenResult FailOpen(MediaErrorKind kind, string message, string stage, int code = 0, string? detail = null)
    {
        Dispose();
        return new MediaOpenResult(false, null, new MediaError(kind, $"{message} (stage: {stage})", code, detail));
    }

    /// <summary><para>枚举容器轨道。</para>
    /// <para>Enumerates container streams.</para></summary>
    private MediaTrackSnapshot ReadSnapshot()
    {
        nint format = Marshal.ReadIntPtr(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.iformat)));
        string formatName = ReadString(Marshal.ReadIntPtr(format, OffsetOf<AVInputFormat>(nameof(AVInputFormat.name)))) ?? "unknown";
        long containerDuration = Marshal.ReadInt64(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.duration)));

        nint streams = Marshal.ReadIntPtr(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.streams)));
        int count = checked((int)(uint)Marshal.ReadInt32(_input, OffsetOf<AVFormatContext>(nameof(AVFormatContext.nb_streams))));
        var tracks = new MediaTrackInfo[count];
        for (int i = 0; i < count; i++) tracks[i] = ReadTrack(Marshal.ReadIntPtr(streams, i * IntPtr.Size));
        return new MediaTrackSnapshot(formatName, ReadString(Marshal.ReadIntPtr(format, OffsetOf<AVInputFormat>(nameof(AVInputFormat.long_name)))),
                                      containerDuration == ffmpeg.AV_NOPTS_VALUE || containerDuration < 0 ? null : containerDuration, tracks, -1, []);
    }

    /// <summary><para>复制单轨元数据。</para>
    /// <para>Copies stream metadata.</para></summary>
    private MediaTrackInfo ReadTrack(nint stream)
    {
        nint parameters = Marshal.ReadIntPtr(stream, OffsetOf<AVStream>(nameof(AVStream.codecpar)));
        var type = (AVMediaType)Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.codec_type)));
        var codecId = (AVCodecID)Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.codec_id)));
        int disposition = Marshal.ReadInt32(stream, OffsetOf<AVStream>(nameof(AVStream.disposition)));
        long duration = Marshal.ReadInt64(stream, OffsetOf<AVStream>(nameof(AVStream.duration)));

        string? language = null;
        nint entry = av_dict_get(Marshal.ReadIntPtr(stream, OffsetOf<AVStream>(nameof(AVStream.metadata))), "language", 0, 0);
        if (entry != 0) language = ReadString(Marshal.ReadIntPtr(entry, OffsetOf<AVDictionaryEntry>(nameof(AVDictionaryEntry.value))));

        // 封面以 attached_pic 声明位为准；个别容器只填充 attached_pic 包而不置位，此时以包数据非空补充判定。
        nint attachedPic = Marshal.ReadIntPtr(stream, OffsetOf<AVStream>(nameof(AVStream.attached_pic)) + OffsetOf<AVPacket>(nameof(AVPacket.data)));
        bool coverArt = (disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) != 0 || attachedPic != 0;

        MediaVideoTrackInfo? video = null;
        if (type == AVMediaType.AVMEDIA_TYPE_VIDEO)
        {
            int pixelFormat = Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.format)));
            string pixelFormatName = pixelFormat < 0 ? "none" : ReadString(av_get_pix_fmt_name((AVPixelFormat)pixelFormat)) ?? $"format({pixelFormat})";
            (int Numerator, int Denominator) sampleAspect = ReadSampleAspect(stream);
            (int Numerator, int Denominator) nominal = ReadRational(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.framerate)));
            if (nominal.Numerator <= 0 || nominal.Denominator <= 0) nominal = ReadRational(stream, OffsetOf<AVStream>(nameof(AVStream.avg_frame_rate)));

            // 容器的零延迟无法与「未知」区分，一律记为 -1；选中轨在解码器打开后回填确认值。
            int delay = Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.video_delay)));
            video = new MediaVideoTrackInfo(
                Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.width))),
                Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.height))),
                pixelFormatName,
                MediaPixelFormatMapping.TryMap(pixelFormatName, out MediaPixelFormat mapped, out _) ? mapped : null,
                sampleAspect.Numerator, sampleAspect.Denominator, nominal.Numerator, nominal.Denominator, delay > 0 ? delay : -1,
                MediaColorMapping.ImplyFullRange(ReadColor(parameters), pixelFormatName, MediaColorFieldSource.Stream));
        }

        return new MediaTrackInfo(
            Marshal.ReadInt32(stream, OffsetOf<AVStream>(nameof(AVStream.index))), MapKind(type),
            ReadString(avcodec_get_name(codecId)) ?? $"codec({(int)codecId})", (int)codecId,
            (disposition & ffmpeg.AV_DISPOSITION_DEFAULT) != 0, coverArt, language,
            Marshal.ReadInt32(stream, OffsetOf<AVStream>(nameof(AVStream.time_base)) + OffsetOf<AVRational>(nameof(AVRational.num))),
            Marshal.ReadInt32(stream, OffsetOf<AVStream>(nameof(AVStream.time_base)) + OffsetOf<AVRational>(nameof(AVRational.den))),
            duration == ffmpeg.AV_NOPTS_VALUE || duration < 0 ? null : duration, video);
    }

    /// <summary><para>映射轨道类型。</para>
    /// <para>Maps stream type.</para></summary>
    private static MediaTrackKind MapKind(AVMediaType type) => type switch
    {
        AVMediaType.AVMEDIA_TYPE_VIDEO       => MediaTrackKind.Video,
        AVMediaType.AVMEDIA_TYPE_AUDIO      => MediaTrackKind.Audio,
        AVMediaType.AVMEDIA_TYPE_SUBTITLE   => MediaTrackKind.Subtitle,
        AVMediaType.AVMEDIA_TYPE_DATA       => MediaTrackKind.Data,
        AVMediaType.AVMEDIA_TYPE_ATTACHMENT => MediaTrackKind.Attachment,
        _                                   => MediaTrackKind.Other
    };
    /// <summary><para>读取流色彩。</para>
    /// <para>Reads stream color.</para></summary>
    internal static MediaColorInfo ReadColor(nint parameters) => new(
        MediaColorMapping.MapMatrix(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.color_space))), MediaColorFieldSource.Stream),
        MediaColorMapping.MapPrimaries(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.color_primaries))), MediaColorFieldSource.Stream),
        MediaColorMapping.MapTransfer(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.color_trc))), MediaColorFieldSource.Stream),
        MediaColorMapping.MapRange(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.color_range))), MediaColorFieldSource.Stream),
        MediaColorMapping.ChromaLocationName(Marshal.ReadInt32(parameters, OffsetOf<AVCodecParameters>(nameof(AVCodecParameters.chroma_location)))));
    /// <summary><para>读取有理数。</para>
    /// <para>Reads a rational.</para></summary>
    internal static (int Numerator, int Denominator) ReadRational(nint structure, int offset) => (
        Marshal.ReadInt32(structure, offset + OffsetOf<AVRational>(nameof(AVRational.num))),
        Marshal.ReadInt32(structure, offset + OffsetOf<AVRational>(nameof(AVRational.den))));
    /// <summary><para>读取像素宽高比。</para>
    /// <para>Reads sample aspect ratio.</para></summary>
    internal static (int Numerator, int Denominator) ReadSampleAspect(nint stream)
    {
        (int numerator, int denominator) = ReadRational(stream, OffsetOf<AVStream>(nameof(AVStream.sample_aspect_ratio)));
        return MediaColorMapping.Reduce(numerator, denominator);
    }

    /// <summary><para>计算字段偏移。</para>
    /// <para>Computes field offset.</para></summary>
    internal static int OffsetOf<T>(string field) where T : struct => (int)Marshal.OffsetOf<T>(field);
    /// <summary><para>复制原生文本。</para>
    /// <para>Copies native text.</para></summary>
    internal static string? ReadString(nint pointer) => pointer == 0 ? null : Marshal.PtrToStringUTF8(pointer);
    /// <summary><para>验证句柄。</para>
    /// <para>Validates a handle.</para></summary>
    internal static nint Required(nint handle, string source) => handle != 0 ? handle : throw new InvalidDataException($"{source} returned null.");
    /// <summary><para>原生调用失败时保留函数名和返回码。</para>
    /// <para>Preserves the function name and return code when a native call fails.</para></summary>
    internal static void Check(int code, string function)
    {
        if (code < 0) throw new MediaNativeException(code, function);
    }

    /// <summary><para>判断可报告异常。</para>
    /// <para>Identifies reportable exceptions.</para></summary>
    internal static bool IsExpected(Exception error) =>
        error is MediaFrameFormatException or MediaNativeException or
               IOException or OperationCanceledException or InvalidDataException or NotSupportedException or InvalidOperationException or
               ArgumentException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or KeyNotFoundException or
               TypeInitializationException or MarshalDirectiveException or OverflowException or UnauthorizedAccessException;
    /// <summary><para>分类输入故障。</para>
    /// <para>Classifies input failures.</para></summary>
    private static (MediaErrorKind Kind, string? Detail) DescribeOpenFailure(int code, string fullPath)
    {
        string text = DescribeError(code);
        if (code == ffmpeg.AVERROR_EXIT) return (MediaErrorKind.Canceled, text);

        string? name = ProbeFormatName(fullPath);
        if (name is not null && !IsAllowedFormat(name))
            return (MediaErrorKind.RejectedInput, $"Container format '{name}' is not in the allowed list. {text}");
        return code == ffmpeg.AVERROR_INVALIDDATA ? (MediaErrorKind.InvalidData, text) : (MediaErrorKind.IoError, text);
    }

    /// <summary><para>按阶段分类异常。</para>
    /// <para>Classifies exceptions by stage.</para></summary>
    internal static MediaErrorKind ClassifyException(Exception error, string stage) => error switch
    {
        OperationCanceledException => MediaErrorKind.Canceled,
        FileNotFoundException or InvalidDataException when stage == "Binding" => MediaErrorKind.NativeLibraryUnavailable,
        DllNotFoundException or BadImageFormatException or EntryPointNotFoundException => MediaErrorKind.NativeLibraryUnavailable,
        IOException or UnauthorizedAccessException => MediaErrorKind.IoError,
        InvalidDataException => MediaErrorKind.InvalidData,
        ArgumentOutOfRangeException or OverflowException => MediaErrorKind.InvalidParameters,
        _ => MediaErrorKind.Unknown
    };
    /// <summary><para>读取原生错误描述。</para>
    /// <para>Reads native error text.</para></summary>
    internal static string DescribeError(int code)
    {
        nint buffer = Marshal.AllocHGlobal(ErrorTextCapacity);
        try
        {
            for (int i = 0; i < ErrorTextCapacity; i++) Marshal.WriteByte(buffer, i, 0);
            if (av_strerror(code, buffer, (nuint)ErrorTextCapacity) < 0) return $"error {code}";
            return Marshal.PtrToStringUTF8(buffer) ?? $"error {code}";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary><para>判断探测到的容器格式是否在允许清单内；格式的公开名称可含逗号分隔的别名，任一别名命中即视为允许。</para>
    /// <para>Decides whether a probed container format is in the allowed list; a public format name may list comma separated aliases and any matching alias counts as allowed.</para></summary>
    private static bool IsAllowedFormat(string probedName)
    {
        foreach (string alias in probedName.Split(','))
            if (AllowedFormats.Split(',').Contains(alias, StringComparer.Ordinal)) return true;
        return false;
    }

    /// <summary><para>只做格式探测而不执行解复用器的打开流程，用于在打开失败时报告实际探测到的容器格式。</para>
    /// <para>Probes the format without running the demuxer open sequence, to report the actual container format when an open fails.</para></summary>
    private static string? ProbeFormatName(string fullPath)
    {
        try
        {
            using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[ProbeBufferBytes + ffmpeg.AVPROBE_PADDING_SIZE];
            int read = file.Read(buffer.AsSpan(0, ProbeBufferBytes));
            nint probe = Marshal.AllocHGlobal(Marshal.SizeOf<AVProbeData>());
            nint data = Marshal.AllocHGlobal(buffer.Length);
            nint name = 0;
            try
            {
                // 探测接口按 UTF-8 读取文件名，自行写入以零结尾的原生字符串。
                byte[] nameBytes = Encoding.UTF8.GetBytes(fullPath);
                name = Marshal.AllocHGlobal(nameBytes.Length + 1);
                Marshal.Copy(nameBytes, 0, name, nameBytes.Length);
                Marshal.WriteByte(name, nameBytes.Length, 0);
                Marshal.Copy(buffer, 0, data, buffer.Length);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.filename)), name);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.buf)), data);
                Marshal.WriteInt32(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.buf_size)), read);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.mime_type)), 0);
                // 播放列表可能依赖内容或文件名识别，分别探测且不打开外部资源。
                return NameOf(av_probe_input_format(probe, 1)) ?? NameOf(av_probe_input_format(probe, 0));
            }
            finally
            {
                if (name != 0) Marshal.FreeHGlobal(name);
                Marshal.FreeHGlobal(data);
                Marshal.FreeHGlobal(probe);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        static string? NameOf(nint format) =>
            format == 0 ? null : ReadString(Marshal.ReadIntPtr(format, OffsetOf<AVInputFormat>(nameof(AVInputFormat.name))));
    }

    /// <summary><para>校验本地文件路径，返回拒绝原因，成功时返回 null。</para>
    /// <para>Validates a local file path and returns the rejection reason or null on success.</para></summary>
    private static string? ValidateLocalPath(string path, out string fullPath)
    {
        // 播放列表与间接外部资源由协议和格式白名单拦截。
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return "The input path is empty.";
        if (path.Contains("://", StringComparison.Ordinal)) return "URL-style input is not allowed.";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return "UNC and device paths are not allowed.";
        if (path.StartsWith("/dev/", StringComparison.Ordinal) || path.StartsWith("/proc/", StringComparison.Ordinal))
            return "Device and pseudo-filesystem paths are not allowed.";
        if (!Path.IsPathFullyQualified(path)) return "The input path must be fully qualified.";

        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return $"The input path is invalid: {error.Message}";
        }

        return File.Exists(fullPath) ? null : $"Missing local file: {fullPath}";
    }

    /// <summary><para>按引用释放句柄。</para>
    /// <para>Releases a handle by reference.</para></summary>
    private delegate void RefReleaser(ref nint handle);
    /// <summary><para>打开输入或读取数据包时的原生失败，保留 FFmpeg 的错误码以便映射为具体错误类别。</para>
    /// <para>Native failure while opening input or reading a packet, keeping the FFmpeg error code so it can be mapped to a specific error category.</para></summary>
    internal sealed class MediaNativeException(int code, string function) : Exception($"{function} failed ({code}).")
    {
        /// <summary><para>原生返回码对应的错误类别。</para>
        /// <para>Error category corresponding to the native return code.</para></summary>
        internal MediaErrorKind Kind => Code == ffmpeg.AVERROR_EXIT ? MediaErrorKind.Canceled
            : Code == ffmpeg.AVERROR_INVALIDDATA ? MediaErrorKind.InvalidData : MediaErrorKind.IoError;

        /// <summary><para>FFmpeg 返回的原始错误码。</para>
        /// <para>Original error code returned by FFmpeg.</para></summary>
        internal int Code { get; } = code;
    }
}
