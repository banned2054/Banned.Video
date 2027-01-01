using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;
using System.Runtime.InteropServices;
using static Banned.Video.FFmpeg.Utils.FFmpegNative;

namespace Banned.Video.FFmpeg.Services;

/// <summary>
///     <para>单线程拥有的 PCM 转换器，转换、排空与释放必须串行。</para>
///     <para>Single-owner PCM converter requiring serialized conversion, draining and disposal.</para>
/// </summary>
internal sealed class AudioResampler : IDisposable
{
    private readonly PcmFormat _input;
    private readonly PcmFormat _output;
    private readonly nint[] _source;
    private readonly nint[] _destination;
    private nint _context;
    private bool _draining;
    private bool _finished;

    /// <summary>
    ///     <para>校验格式并初始化独立上下文，初始化失败时释放部分资源。</para>
    ///     <para>Validates formats and initializes a private context with cleanup on failure.</para>
    /// </summary>
    internal AudioResampler(PcmFormat input, PcmFormat output)
    {
        var source = SampleFormat(input);
        var destination = SampleFormat(output);
        _input = input;
        _output = output;
        _source = new nint[input.Planes];
        _destination = new nint[output.Planes];
        FFmpegLibraries.Load();
        AVChannelLayout from = default, to = default;
        try
        {
            Check(av_channel_layout_from_mask(ref from, (ulong)input.Layout));
            Check(av_channel_layout_from_mask(ref to, (ulong)output.Layout));
            if (av_channel_layout_check(from) != 1 || av_channel_layout_check(to) != 1)
                throw new InvalidDataException("Invalid PCM channel layout.");
            Check(swr_alloc_set_opts2(ref _context, to, destination, output.Rate, from, source, input.Rate, 0, 0));
            Check(swr_init(_context));
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            av_channel_layout_uninit(ref to);
            av_channel_layout_uninit(ref from);
        }
    }

    /// <summary>
    ///     <para>按输入采样率报告当前滤波延迟，排空结束以实际产出为准。</para>
    ///     <para>Reports filter delay at the input rate, with drain completion determined by actual output.</para>
    /// </summary>
    internal long DelayFrames
    {
        get
        {
            ObjectDisposedException.ThrowIf(_context == 0, this);
            return swr_get_delay(_context, _input.Rate);
        }
    }

    /// <summary>
    ///     <para>返回包含延迟的输出帧容量，排空时至少预留一帧以探测结束。</para>
    ///     <para>Returns output capacity including delay, reserving at least one frame to detect drain completion.</para>
    /// </summary>
    internal int Capacity(int frames)
    {
        ObjectDisposedException.ThrowIf(_context == 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(frames);
        // 两种采样率的公倍数可精确表示分数帧，最后一次性向上取整。
        long delay = swr_get_delay(_context, (long)_input.Rate * _output.Rate);
        Int128 total = delay + (Int128)frames * _output.Rate;
        return Math.Max(1, checked((int)((total + _input.Rate - 1) / _input.Rate)));
    }

    /// <summary>
    ///     <para>同步借用互不重叠的平面，消费指定输入帧并返回实际输出帧数。</para>
    ///     <para>Borrows disjoint planes synchronously, consuming the specified input and returning actual output frames.</para>
    /// </summary>
    internal int Convert(byte[][] input, int frames, byte[][] output)
    {
        ObjectDisposedException.ThrowIf(_context == 0, this);
        if (_draining) throw new InvalidOperationException("Resampler is draining.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frames);
        Validate(input, _input, frames);
        return Process(input, frames, output);
    }

    /// <summary>
    ///     <para>以空输入反复排空直至返回零，之后不能再提交输入。</para>
    ///     <para>Drains with null input until zero is returned, permanently ending input.</para>
    /// </summary>
    internal int Flush(byte[][] output)
    {
        ObjectDisposedException.ThrowIf(_context == 0, this);
        if (_finished) return 0;
        return Process(null, 0, output);
    }

    /// <summary>
    ///     <para>只在同步转换期间固定托管数组。</para>
    ///     <para>Pins managed arrays only during synchronous conversion.</para>
    /// </summary>
    private int Process(byte[][]? input, int frames, byte[][] output)
    {
        int capacity = Capacity(frames);
        Validate(output, _output, capacity);
        if (input != null)
            foreach (byte[] plane in output)
                if (Array.IndexOf(input, plane) >= 0) throw new ArgumentException("Overlapping PCM planes.");

        Span<GCHandle> pins = stackalloc GCHandle[12];
        int count = 0;
        try
        {
            if (input != null) Pin(input, _source, pins, ref count);
            Pin(output, _destination, pins, ref count);
            _draining = input == null;
            int written = swr_convert(_context, _destination, capacity, _draining ? null : _source, frames);
            Check(written);
            _finished = _draining && written == 0;
            return written;
        }
        finally
        {
            while (count > 0) pins[--count].Free();
            Array.Clear(_source);
            Array.Clear(_destination);
        }
    }

    /// <summary>
    ///     <para>记录每个已固定平面以便部分失败时也能解锁。</para>
    ///     <para>Tracks each pinned plane for cleanup even on partial failure.</para>
    /// </summary>
    private static void Pin(byte[][] planes, nint[] addresses, Span<GCHandle> pins, ref int count)
    {
        for (int i = 0; i < planes.Length; i++)
        {
            pins[count] = GCHandle.Alloc(planes[i], GCHandleType.Pinned);
            count++;
            addresses[i] = pins[count - 1].AddrOfPinnedObject();
        }
    }

    /// <summary>
    ///     <para>检查平面数、独立性和可访问范围。</para>
    ///     <para>Checks plane count, independence and accessible extent.</para>
    /// </summary>
    private static void Validate(byte[][] planes, PcmFormat format, int frames)
    {
        ArgumentNullException.ThrowIfNull(planes);
        if (planes.Length != format.Planes) throw new ArgumentException("Invalid plane count.", nameof(planes));
        int required = checked(frames * format.Stride);
        for (int i = 0; i < planes.Length; i++)
            if (planes[i] == null || planes[i].Length < required || Array.IndexOf(planes, planes[i]) != i)
                throw new ArgumentException("Short or duplicate plane.", nameof(planes));
    }

    /// <summary>
    ///     <para>校验采样率、声道与编码并选择原生样本格式。</para>
    ///     <para>Validates rate, layout and encoding and selects the native sample format.</para>
    /// </summary>
    private static AVSampleFormat SampleFormat(PcmFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.Rate);
        _ = format.Channels;
        return format.Encoding switch
        {
            PcmEncoding.Int16 => format.Planar ? AVSampleFormat.AV_SAMPLE_FMT_S16P : AVSampleFormat.AV_SAMPLE_FMT_S16,
            PcmEncoding.Int32 => format.Planar ? AVSampleFormat.AV_SAMPLE_FMT_S32P : AVSampleFormat.AV_SAMPLE_FMT_S32,
            PcmEncoding.Float32 => format.Planar ? AVSampleFormat.AV_SAMPLE_FMT_FLTP : AVSampleFormat.AV_SAMPLE_FMT_FLT,
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }

    /// <summary>
    ///     <para>保留原生错误码。</para>
    ///     <para>Preserves native error codes.</para>
    /// </summary>
    private static void Check(int status)
    {
        if (status < 0) throw new InvalidDataException($"PCM conversion failed ({status}).");
    }

    /// <summary>
    ///     <para>幂等释放转换器，未排空的数据随之丢弃。</para>
    ///     <para>Releases the converter idempotently and discards undrained data.</para>
    /// </summary>
    public void Dispose()
    {
        if (_context != 0) swr_free(ref _context);
    }
}
