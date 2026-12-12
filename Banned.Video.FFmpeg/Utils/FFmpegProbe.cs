using Banned.Video.FFmpeg.Models;
using FFmpeg.AutoGen.Abstractions;
using System.Runtime.InteropServices;
using static Banned.Video.FFmpeg.Utils.FFmpegNative;

namespace Banned.Video.FFmpeg.Utils;

/// <summary>
///     <para>探测本地、单视频流的 YUV4MPEG2 样本，解码首个 8 位 4:2:0 帧。</para>
///     <para>Probes a local single-stream YUV4MPEG2 sample and decodes its first 8-bit 4:2:0 frame.</para>
/// </summary>
internal static class FFmpegProbe
{
    /// <summary>
    ///     <para>同步探测首帧。在各原生调用之间检查取消，返回前释放本次探测的全部对象。</para>
    ///     <para>Probes synchronously, checking cancellation between native calls and freeing all per-probe objects before returning.</para>
    /// </summary>
    internal static FFmpegProbeResult ReadFirstFrame(string path, CancellationToken cancellationToken = default) =>
        ReadFirstFrame(path, cancellationToken, null);

    /// <summary>
    ///     <para>允许观察首包读入完成的时刻，便于在解码前确定性地取消。</para>
    ///     <para>Reports the first packet read so callers can cancel deterministically before decoding.</para>
    /// </summary>
    internal static FFmpegProbeResult ReadFirstFrame(string path, CancellationToken cancellationToken, Action? packetRead)
    {
        IReadOnlyList<FFmpegLibraryInfo> libraries = [];
        var stage = "Binding";
        nint input = 0, context = 0, packet = 0, frame = 0;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            libraries = FFmpegLibraries.Load();

            stage = "OpenInput";
            cancellationToken.ThrowIfCancellationRequested();
            var localPath = Path.GetFullPath(path);
            if (!File.Exists(localPath)) throw new FileNotFoundException($"Missing sample: {localPath}");

            // 强制使用自制样本的解复用器，避免对其他格式或播放列表进行自动探测。
            var format = Required(av_find_input_format("yuv4mpegpipe"), nameof(av_find_input_format));
            Check(avformat_open_input(ref input, localPath, format, 0), nameof(avformat_open_input));

            stage = "StreamInfo";
            cancellationToken.ThrowIfCancellationRequested();
            Check(avformat_find_stream_info(input, 0), nameof(avformat_find_stream_info));
            var index = av_find_best_stream(input, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, out var decoder, 0);
            Check(index, nameof(av_find_best_stream));

            var count = Marshal.ReadInt32(input, (int)Marshal.OffsetOf<AVFormatContext>(nameof(AVFormatContext.nb_streams)));
            if (count != 1 || index != 0) throw new InvalidDataException("Expected one Y4M video stream.");

            var streams = Marshal.ReadIntPtr(input, (int)Marshal.OffsetOf<AVFormatContext>(nameof(AVFormatContext.streams)));
            var stream = Marshal.ReadIntPtr(Required(streams, "streams"));
            var parameters =
                Marshal.ReadIntPtr(Required(stream, "stream"), (int)Marshal.OffsetOf<AVStream>(nameof(AVStream.codecpar)));

            stage = "OpenDecoder";
            cancellationToken.ThrowIfCancellationRequested();
            context = Required(avcodec_alloc_context3(Required(decoder, "decoder")), nameof(avcodec_alloc_context3));
            Check(avcodec_parameters_to_context(context, Required(parameters, "codecpar")), nameof(avcodec_parameters_to_context));
            Check(avcodec_open2(context, decoder, 0), nameof(avcodec_open2));

            // 单流 Y4M 的每个包都是完整原始帧，无需处理跨包延迟或其他流。
            stage = "ReadPacket";
            cancellationToken.ThrowIfCancellationRequested();
            packet = Required(av_packet_alloc(), nameof(av_packet_alloc));
            frame = Required(av_frame_alloc(), nameof(av_frame_alloc));
            Check(av_read_frame(input, packet), nameof(av_read_frame));
            packetRead?.Invoke();

            stage = "Decode";
            cancellationToken.ThrowIfCancellationRequested();
            Check(avcodec_send_packet(context, packet), nameof(avcodec_send_packet));
            Check(avcodec_receive_frame(context, frame), nameof(avcodec_receive_frame));
            return ReadFrame(frame, cancellationToken) with { Libraries = libraries, StreamCount = count, StreamIndex = index };
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidDataException or
                                      NotSupportedException or InvalidOperationException or ArgumentException or
                                      DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or
                                      KeyNotFoundException or TypeInitializationException or MarshalDirectiveException or
                                      OverflowException or UnauthorizedAccessException)
        {
            return new FFmpegProbeResult
            {
                Libraries = libraries,
                Stage = error switch
                {
                    OperationCanceledException => "Cancelled",
                    FileNotFoundException when stage == "Binding" => "MissingLibrary",
                    DllNotFoundException => "LibraryLoad",
                    BadImageFormatException => "Architecture",
                    EntryPointNotFoundException => "MissingSymbol",
                    InvalidDataException when stage == "Binding" => "Compatibility",
                    _ => stage
                },
                Error = error.Message
            };
        }
        finally
        {
            if (frame != 0) av_frame_free(ref frame);
            if (packet != 0) av_packet_free(ref packet);
            if (context != 0) avcodec_free_context(ref context);
            if (input != 0) avformat_close_input(ref input);
        }
    }

    /// <summary>
    ///     <para>通过绑定定义的字段布局读取首帧，只累计有效行宽内的亮度。</para>
    ///     <para>Uses the binding layout to inspect the first frame and sum only visible luma samples.</para>
    /// </summary>
    private static FFmpegProbeResult ReadFrame(nint frame, CancellationToken cancellationToken)
    {
        var width = Marshal.ReadInt32(frame, (int)Marshal.OffsetOf<AVFrame>(nameof(AVFrame.width)));
        var height = Marshal.ReadInt32(frame, (int)Marshal.OffsetOf<AVFrame>(nameof(AVFrame.height)));
        var format = Marshal.ReadInt32(frame, (int)Marshal.OffsetOf<AVFrame>(nameof(AVFrame.format)));
        var stride = Marshal.ReadInt32(frame, (int)Marshal.OffsetOf<AVFrame>(nameof(AVFrame.linesize)));
        var luma = Marshal.ReadIntPtr(frame, (int)Marshal.OffsetOf<AVFrame>(nameof(AVFrame.data)));
        if (format != (int)AVPixelFormat.AV_PIX_FMT_YUV420P ||
            width <= 0 ||
            height <= 0 ||
            stride < width ||
            luma == 0)
            throw new InvalidDataException($"Unsupported frame: {width}x{height}, format={format}, stride={stride}.");

        var row = new byte[width];
        long sum = 0;
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Marshal.Copy(luma + checked(y * stride), row, 0, width);
            foreach (var sample in row) sum += sample;
        }

        return new FFmpegProbeResult
        {
            Success = true,
            Stage = "Complete",
            Width = width,
            Height = height,
            PixelFormat = "yuv420p",
            Timestamp = Marshal.ReadInt64(frame, (int)Marshal.OffsetOf<AVFrame>(nameof(AVFrame.pts))),
            LumaChecksum = sum
        };
    }

    /// <summary>
    ///     <para>为原生空句柄保留出错位置。</para>
    ///     <para>Identifies the source of a null native handle.</para>
    /// </summary>
    private static nint Required(nint handle, string source) =>
        handle != 0 ? handle : throw new InvalidDataException($"{source} returned null.");

    /// <summary>
    ///     <para>保留本次失败的 FFmpeg 函数名和原始负错误码。</para>
    ///     <para>Preserves the failing FFmpeg function name and negative error code.</para>
    /// </summary>
    private static void Check(int code, string function)
    {
        if (code < 0) throw new InvalidDataException($"{function} failed ({code}).");
    }
}
