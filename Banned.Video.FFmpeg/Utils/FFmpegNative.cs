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
              nameof(av_find_best_stream), nameof(av_read_frame), nameof(avformat_close_input), nameof(avformat_alloc_context),
              nameof(av_probe_input_format));
        Check("avcodec", nameof(avcodec_alloc_context3), nameof(avcodec_parameters_to_context), nameof(avcodec_open2),
              nameof(av_packet_alloc), nameof(avcodec_send_packet), nameof(avcodec_receive_frame), nameof(av_packet_free),
              nameof(avcodec_free_context), nameof(avcodec_find_decoder), nameof(av_packet_unref), nameof(avcodec_get_name));
        Check("avutil", nameof(av_frame_alloc), nameof(av_frame_free), nameof(av_frame_unref), nameof(av_strerror),
              nameof(av_get_pix_fmt_name), nameof(av_dict_set), nameof(av_dict_get), nameof(av_dict_free));
        Check("avutil", nameof(av_channel_layout_from_mask), nameof(av_channel_layout_check), nameof(av_channel_layout_uninit));
        Check("swresample", nameof(swr_alloc_set_opts2), nameof(swr_init), nameof(swr_get_delay), nameof(swr_convert), nameof(swr_free));

        void Check(string name, params ReadOnlySpan<string> symbols)
        {
            foreach (var symbol in symbols)
                if (!NativeLibrary.TryGetExport(modules[name], symbol, out _))
                    throw new EntryPointNotFoundException($"{name}: missing {symbol}.");
        }
    }

    /// <summary>
    ///     <para>从掩码初始化声道布局。</para>
    ///     <para>Initializes a layout from a mask.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int av_channel_layout_from_mask(ref AVChannelLayout layout, ulong mask);

    /// <summary>
    ///     <para>检查声道布局。</para>
    ///     <para>Checks a channel layout.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int av_channel_layout_check(in AVChannelLayout layout);

    /// <summary>
    ///     <para>释放声道布局。</para>
    ///     <para>Releases a channel layout.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void av_channel_layout_uninit(ref AVChannelLayout layout);

    /// <summary>
    ///     <para>配置输入输出布局与采样参数。</para>
    ///     <para>Configures input and output layouts and sampling parameters.</para>
    /// </summary>
    [DllImport("swresample", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int swr_alloc_set_opts2(
        ref nint context, in AVChannelLayout output, AVSampleFormat outputFormat, int outputRate,
        in AVChannelLayout input, AVSampleFormat inputFormat, int inputRate, int offset, nint log);

    /// <summary>
    ///     <para>初始化转换器。</para>
    ///     <para>Initializes the converter.</para>
    /// </summary>
    [DllImport("swresample", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int swr_init(nint context);

    /// <summary>
    ///     <para>按指定时基读取延迟。</para>
    ///     <para>Reads delay in the requested time base.</para>
    /// </summary>
    [DllImport("swresample", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern long swr_get_delay(nint context, long timeBase);

    /// <summary>
    ///     <para>按帧转换，空输入表触发排空。</para>
    ///     <para>Converts frames or drains with a null input table.</para>
    /// </summary>
    [DllImport("swresample", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int swr_convert(
        nint context, [In] nint[] output, int capacity, [In] nint[]? input, int frames);

    /// <summary>
    ///     <para>释放并清空上下文句柄。</para>
    ///     <para>Frees and clears the context handle.</para>
    /// </summary>
    [DllImport("swresample", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void swr_free(ref nint context);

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
    ///     <para>带选项字典的打开重载：调用前用 <see cref="av_dict_set" /> 填充白名单等选项；打开成功后字典只剩未被消费的选项，打开失败时调用方传入的字典原样保留。</para>
    ///     <para>Open overload taking an option dictionary: fill whitelists and other options with <see cref="av_dict_set" /> beforehand; after a successful open the dictionary only keeps options that were not consumed, while a failed open leaves the caller's dictionary untouched.</para>
    /// </summary>
    /// <returns>
    ///     <para>成功为零，失败为负的错误码且格式上下文已被释放。</para>
    ///     <para>Zero on success, or a negative error code on failure with the format context already freed.</para>
    /// </returns>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int avformat_open_input(
        ref nint input, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint format, ref nint options);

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

    /// <summary>
    ///     <para>供解复用器查询是否应中断当前阻塞 I/O 的回调；返回非零表示中断。</para>
    ///     <para>Callback by which the demuxer asks whether to abort the blocking I/O in progress; a non-zero return aborts.</para>
    /// </summary>
    /// <param name="opaque">
    ///     <para>注册时传入的不透明值，本层不使用。</para>
    ///     <para>The opaque value supplied at registration; unused by this layer.</para>
    /// </param>
    /// <returns>
    ///     <para>非零表示中断，零表示继续。</para>
    ///     <para>Non-zero to abort, zero to continue.</para>
    /// </returns>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int MediaInterruptCallback(nint opaque);

    /// <summary>
    ///     <para>分配未打开的格式上下文，以便在打开输入前设置中断回调。</para>
    ///     <para>Allocates an unopened format context so the interrupt callback can be installed before opening the input.</para>
    /// </summary>
    /// <returns>
    ///     <para>格式上下文句柄，失败时为零。</para>
    ///     <para>The format context handle, or zero on failure.</para>
    /// </returns>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint avformat_alloc_context();

    /// <summary>
    ///     <para>仅根据探测数据判断输入格式，不执行解复用器的打开流程。</para>
    ///     <para>Guesses the input format from probe data without running the demuxer open sequence.</para>
    /// </summary>
    /// <param name="probeData">
    ///     <para>探测数据：文件名、已读入的缓冲及其长度。</para>
    ///     <para>Probe data: the file name, the buffer already read and its length.</para>
    /// </param>
    /// <param name="isOpened">
    ///     <para>输入是否已打开：为零时只凭文件名判断无需自行 I/O 的解复用器，非零时用已读数据判断其余解复用器。</para>
    ///     <para>Whether the input is already open: zero decides only by file name for demuxers that need no I/O of their own, non-zero uses the data already read for all others.</para>
    /// </param>
    /// <returns>
    ///     <para>匹配的输入格式，无法判断时为零。</para>
    ///     <para>The matching input format, or zero when none can be determined.</para>
    /// </returns>
    [DllImport("avformat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint av_probe_input_format(nint probeData, int isOpened);

    /// <summary>
    ///     <para>向选项字典写入键值对，用于向原生接口传递白名单等选项。</para>
    ///     <para>Sets a key/value pair in an option dictionary used to pass whitelists and other options to native calls.</para>
    /// </summary>
    /// <returns>
    ///     <para>成功为零，失败为负的错误码。</para>
    ///     <para>Zero on success, or a negative error code on failure.</para>
    /// </returns>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int av_dict_set(
        ref nint dictionary, [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? value, int flags);

    /// <summary>
    ///     <para>读取选项字典中的条目；键为空串并配合忽略后缀标志时返回首个残留条目。</para>
    ///     <para>Looks up an entry of the option dictionary; an empty key with the ignore-suffix flag returns the first leftover entry.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint av_dict_get(
        nint dictionary, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, nint previous, int flags);

    /// <summary>
    ///     <para>释放选项字典及其全部条目。</para>
    ///     <para>Frees the option dictionary and all of its entries.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void av_dict_free(ref nint dictionary);

    /// <summary>
    ///     <para>按编解码器 id 查找解码器。</para>
    ///     <para>Finds a decoder by codec id.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint avcodec_find_decoder(AVCodecID id);

    /// <summary>
    ///     <para>返回编解码器 id 对应的静态名称。</para>
    ///     <para>Returns the static name of a codec id.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint avcodec_get_name(AVCodecID id);

    /// <summary>
    ///     <para>解除包对数据缓冲的引用，使包恢复为空。</para>
    ///     <para>Drops the packet's reference to its data buffer, leaving the packet empty.</para>
    /// </summary>
    [DllImport("avcodec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void av_packet_unref(nint packet);

    /// <summary>
    ///     <para>解除帧对数据缓冲的引用，使帧恢复为空。</para>
    ///     <para>Drops the frame's references to its buffers, leaving the frame empty.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void av_frame_unref(nint frame);

    /// <summary>
    ///     <para>把 FFmpeg 错误码转换为原生库自带的描述文本。</para>
    ///     <para>Writes the native library's description of an FFmpeg error code into a buffer.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int av_strerror(int errorNumber, nint buffer, nuint bufferSize);

    /// <summary>
    ///     <para>返回像素格式对应的静态名称。</para>
    ///     <para>Returns the static name of a pixel format.</para>
    /// </summary>
    [DllImport("avutil", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint av_get_pix_fmt_name(AVPixelFormat pixelFormat);
}
