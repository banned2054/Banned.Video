using FFmpeg.AutoGen.Abstractions;
using System.Runtime.InteropServices;

namespace Banned.Video.FFmpeg.Utils;

/// <summary>
///     <para>以不透明句柄调用 AutoGen 中仅提供指针签名的函数。</para>
///     <para>Calls functions exposed by AutoGen only as pointer signatures using opaque handles.</para>
/// </summary>
internal static class FFmpegNative
{
    /// <summary>
    ///     <para>分配对象前检查所有入口，包括异常清理函数。</para>
    ///     <para>Checks every entry point before allocation, including cleanup functions.</para>
    /// </summary>
    internal static void CheckExports(IReadOnlyDictionary<string, nint> modules)
    {
        Check("avformat", nameof(av_find_input_format), nameof(avformat_open_input), nameof(avformat_find_stream_info),
              nameof(av_find_best_stream), nameof(av_read_frame), nameof(avformat_close_input));
        Check("avcodec", nameof(avcodec_alloc_context3), nameof(avcodec_parameters_to_context), nameof(avcodec_open2),
              nameof(av_packet_alloc), nameof(avcodec_send_packet), nameof(avcodec_receive_frame), nameof(av_packet_free),
              nameof(avcodec_free_context));
        Check("avutil", nameof(av_frame_alloc), nameof(av_frame_free));

        void Check(string name, params ReadOnlySpan<string> symbols)
        {
            foreach (var symbol in symbols)
                if (!NativeLibrary.TryGetExport(modules[name], symbol, out _))
                    throw new EntryPointNotFoundException($"{name}: missing {symbol}.");
        }
    }

    /// <summary>
    ///     <para>选择受控输入格式。</para>
    ///     <para>Selects the controlled demuxer.</para>
    /// </summary>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint av_find_input_format([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>
    ///     <para>打开 UTF-8 本地路径。</para>
    ///     <para>Opens a UTF-8 local path.</para>
    /// </summary>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int avformat_open_input(
        ref nint input, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint format, nint options);

    /// <summary>
    ///     <para>探测流信息。</para>
    ///     <para>Probes stream information.</para>
    /// </summary>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int avformat_find_stream_info(nint input, nint options);

    /// <summary>
    ///     <para>选择视频流和解码器。</para>
    ///     <para>Selects a video stream and decoder.</para>
    /// </summary>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int av_find_best_stream(
        nint input, AVMediaType type, int wanted, int related, out nint decoder, int flags);

    /// <summary>
    ///     <para>读入压缩包或原始数据包。</para>
    ///     <para>Reads a compressed or raw packet.</para>
    /// </summary>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int av_read_frame(nint input, nint packet);

    /// <summary>
    ///     <para>关闭输入并释放格式上下文。</para>
    ///     <para>Closes the input and frees the format context.</para>
    /// </summary>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void avformat_close_input(ref nint input);

    /// <summary>
    ///     <para>分配解码上下文。</para>
    ///     <para>Allocates the decoder context.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint avcodec_alloc_context3(nint decoder);

    /// <summary>
    ///     <para>复制所选流的解码参数。</para>
    ///     <para>Copies the selected stream parameters.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int avcodec_parameters_to_context(nint context, nint parameters);

    /// <summary>
    ///     <para>打开解码器。</para>
    ///     <para>Opens the decoder.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int avcodec_open2(nint context, nint decoder, nint options);

    /// <summary>
    ///     <para>分配空包。</para>
    ///     <para>Allocates an empty packet.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint av_packet_alloc();

    /// <summary>
    ///     <para>提交一个包。</para>
    ///     <para>Submits a packet.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int avcodec_send_packet(nint context, nint packet);

    /// <summary>
    ///     <para>接收解码帧。</para>
    ///     <para>Receives a decoded frame.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int avcodec_receive_frame(nint context, nint frame);

    /// <summary>
    ///     <para>释放包及其引用。</para>
    ///     <para>Frees the packet and its references.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void av_packet_free(ref nint packet);

    /// <summary>
    ///     <para>释放解码上下文。</para>
    ///     <para>Frees the decoder context.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void avcodec_free_context(ref nint context);

    /// <summary>
    ///     <para>分配空帧。</para>
    ///     <para>Allocates an empty frame.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint av_frame_alloc();

    /// <summary>
    ///     <para>释放帧及其引用。</para>
    ///     <para>Frees the frame and its references.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void av_frame_free(ref nint frame);
}
