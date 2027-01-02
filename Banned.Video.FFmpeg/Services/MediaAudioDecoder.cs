using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;
using System.Runtime.InteropServices;
using static Banned.Video.FFmpeg.MediaDemuxer;
using static Banned.Video.FFmpeg.Utils.FFmpegNative;

namespace Banned.Video.FFmpeg.Services;

/// <summary>
///     <para>单轨串行解码器，借用当前包，同步交付独占 PCM。回调不得重入，失败后须释放。</para>
///     <para>Serial single-track decoder borrowing the current packet and delivering owned PCM synchronously. Never reenter callbacks and dispose on failure.</para>
/// </summary>
internal sealed class MediaAudioDecoder : IDisposable
{
    private sealed class DecodedFormatState(AudioSourceInfo first, AudioSourceInfo latest, long changeCount)
    {
        public readonly AudioSourceInfo First = first;
        public readonly AudioSourceInfo Latest = latest;
        public readonly long ChangeCount = changeCount;
    }

    private static readonly int Again = ffmpeg.AVERROR(ffmpeg.EAGAIN);
    private readonly MediaDemuxer _owner;
    private readonly AudioSegmentWriter _writer;
    private volatile DecodedFormatState? _decodedFormat;
    private nint _context, _frame;
    private bool _draining, _finished;

    /// <summary>
    ///     <para>从流参数建立解码器，将包时间基传给解码器以保留裁剪后的时间。</para>
    ///     <para>Builds from stream parameters and supplies packet timing for trimmed timestamps.</para>
    /// </summary>
    private MediaAudioDecoder(MediaDemuxer owner, MediaTrackInfo track, PcmFormat target, nint codec)
    {
        _owner = owner;
        StreamIndex = track.Index;
        nint stream = owner.StreamAt(track.Index);
        nint parameters = Marshal.ReadIntPtr(stream, OffsetOf<AVStream>(nameof(AVStream.codecpar)));
        long start = Marshal.ReadInt64(stream, OffsetOf<AVStream>(nameof(AVStream.start_time)));
        _writer = new AudioSegmentWriter(target, track.TimeBaseNumerator, track.TimeBaseDenominator, start);
        try
        {
            _context = Required(avcodec_alloc_context3(codec), nameof(avcodec_alloc_context3));
            MediaNativeObjectTracker.Added();
            Check(avcodec_parameters_to_context(_context, parameters), nameof(avcodec_parameters_to_context));
            int offset = OffsetOf<AVCodecContext>(nameof(AVCodecContext.pkt_timebase));
            Marshal.WriteInt32(_context, offset + OffsetOf<AVRational>(nameof(AVRational.num)), track.TimeBaseNumerator);
            Marshal.WriteInt32(_context, offset + OffsetOf<AVRational>(nameof(AVRational.den)), track.TimeBaseDenominator);
            Check(avcodec_open2(_context, codec, 0), nameof(avcodec_open2));
            _frame = Required(av_frame_alloc(), nameof(av_frame_alloc));
            MediaNativeObjectTracker.Added();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>尝试实际打开候选音轨并返回可供选流回退的原因。</para>
    ///     <para>Attempts to open a candidate and returns a rejection reason for fallback.</para>
    /// </summary>
    internal static MediaTrackRejectionReason? TryOpen(
        MediaDemuxer owner, MediaTrackInfo track, PcmFormat target, out MediaAudioDecoder? decoder)
    {
        decoder = null;
        if (track.Kind != MediaTrackKind.Audio || track.TimeBaseNumerator <= 0 || track.TimeBaseDenominator <= 0)
            return MediaTrackRejectionReason.InvalidParameters;
        nint codec = avcodec_find_decoder((AVCodecID)track.CodecId);
        if (codec == 0) return MediaTrackRejectionReason.NoDecoder;
        try
        {
            decoder = new MediaAudioDecoder(owner, track, target, codec);
            return null;
        }
        catch (MediaNativeException)
        {
            return MediaTrackRejectionReason.DecoderOpenFailed;
        }
    }

    /// <summary>
    ///     <para>所选音轨索引。</para>
    ///     <para>Selected audio stream index.</para>
    /// </summary>
    internal int StreamIndex { get; }

    /// <summary>
    ///     <para>首个实际解码音频帧记录的源音频格式；尚未解码出帧时为空。</para>
    ///     <para>Source audio format observed on the first actually decoded audio frame, or null before any frame is decoded.</para>
    /// </summary>
    internal AudioSourceInfo? FirstDecodedSourceInfo => _decodedFormat?.First;

    /// <summary>
    ///     <para>解码过程中观察到的音频源格式动态变化次数。</para>
    ///     <para>Count of dynamic source audio format changes observed during decoding.</para>
    /// </summary>
    internal long FormatChangeCount => _decodedFormat?.ChangeCount ?? 0;

    /// <summary>
    ///     <para>排除首次建锚与格式变化后的纯时间戳重锚次数。</para>
    ///     <para>Count of pure timestamp discontinuity reanchors excluding initial anchoring and format changes.</para>
    /// </summary>
    internal long TimestampReanchorCount => _writer.TimestampReanchorCount;

    /// <summary>
    ///     <para>有效输入时间戳相对累计样本期望时间的最大绝对残差（百纳秒刻度）。</para>
    ///     <para>Maximum absolute residual in 100 ns ticks between valid input timestamps and cumulative sample-based expected time.</para>
    /// </summary>
    internal long MaxTimestampResidualTicks => _writer.MaxTimestampResidualTicks;

    /// <summary>
    ///     <para>因损坏标志或送包失败而跳过的包数。</para>
    ///     <para>Packets skipped due to corruption flags or invalid input on send.</para>
    /// </summary>
    internal long CorruptPackets { get; private set; }

    /// <summary>
    ///     <para>接收阶段丢弃的损坏帧或无效数据次数。</para>
    ///     <para>Corrupt frames or invalid data encountered while receiving.</para>
    /// </summary>
    internal long CorruptFrames { get; private set; }

    /// <summary>
    ///     <para>同步消费当前包，调用方始终负责在返回或异常后归还包。</para>
    ///     <para>Consumes the current packet synchronously, leaving its return to the caller even on failure.</para>
    /// </summary>
    internal void DecodePacket(Action<DecodedAudioBlock> emit, MediaPacket? packet = null)
    {
        ObjectDisposedException.ThrowIf(_context == 0, this);
        ArgumentNullException.ThrowIfNull(emit);
        if (_draining || (packet?.Index ?? _owner.PacketIndex) != StreamIndex) throw new InvalidOperationException("Unexpected audio packet.");
        if (((packet?.Flags ?? _owner.Flags) & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0)
        {
            CorruptPackets++;
            return;
        }
        Send(false, emit, packet);
    }

    /// <summary>
    ///     <para>先排空解码器再冲洗重采样器，完成后重复调用不产生输出。</para>
    ///     <para>Drains the decoder before the resampler and produces nothing on repeated completion.</para>
    /// </summary>
    internal void Drain(Action<DecodedAudioBlock> emit)
    {
        ObjectDisposedException.ThrowIf(_context == 0, this);
        ArgumentNullException.ThrowIfNull(emit);
        if (_finished) return;
        _draining = true;
        Send(true, emit);
        _writer.Flush(emit);
        _finished = true;
    }

    /// <summary>
    ///     <para>遇到背压先接收再重送原包，空包只成功发送一次。</para>
    ///     <para>Receives before retrying the same packet on backpressure and accepts the drain signal once.</para>
    /// </summary>
    private void Send(bool drain, Action<DecodedAudioBlock> emit, MediaPacket? packet = null)
    {
        while (true)
        {
            int status = drain ? avcodec_send_packet(_context, 0) : packet?.Send(_context) ?? _owner.SendPacket(_context);
            if (status == Again)
            {
                if (!Receive(false, emit)) throw new InvalidDataException("Audio decoder stalled.");
                continue;
            }
            if (!drain && status == ffmpeg.AVERROR_INVALIDDATA)
            {
                CorruptPackets++;
                return;
            }
            if (drain && status == ffmpeg.AVERROR_EOF) return;
            Check(status, nameof(avcodec_send_packet));
            Receive(drain, emit);
            return;
        }
    }

    /// <summary>
    ///     <para>接收所有可用帧，对连续无效数据设置停滞上限。</para>
    ///     <para>Receives all available frames with a limit on consecutive invalid data errors.</para>
    /// </summary>
    private bool Receive(bool drain, Action<DecodedAudioBlock> emit)
    {
        bool progress = false;
        int failures = 0;
        while (true)
        {
            int status = avcodec_receive_frame(_context, _frame);
            if (status == Again && !drain) return progress;
            if (status == ffmpeg.AVERROR_EOF && drain) return progress;
            if (status == ffmpeg.AVERROR_INVALIDDATA)
            {
                CorruptFrames++;
                if (++failures < 16) continue;
            }
            Check(status, nameof(avcodec_receive_frame));
            progress = true;
            failures = 0;
            try
            {
                int flags = Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.flags)));
                if ((flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0 ||
                    Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.decode_error_flags))) != 0)
                {
                    CorruptFrames++;
                    continue;
                }
                CopyFrame(emit);
            }
            finally
            {
                av_frame_unref(_frame);
            }
        }
    }

    /// <summary>
    ///     <para>复制解码器返回的有效区间，已处理的预留及填充不重复裁剪。</para>
    ///     <para>Copies only the decoded interval without trimming priming or padding twice.</para>
    /// </summary>
    private void CopyFrame(Action<DecodedAudioBlock> emit)
    {
        int count = Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.nb_samples)));
        if (count == 0) return;
        int rate = Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.sample_rate)));
        var sample = (AVSampleFormat)Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.format)));
        var layout = ReadLayout(_frame + OffsetOf<AVFrame>(nameof(AVFrame.ch_layout)));
        var (encoding, planar) = sample switch
        {
            AVSampleFormat.AV_SAMPLE_FMT_S16 => (PcmEncoding.Int16, false),
            AVSampleFormat.AV_SAMPLE_FMT_S16P => (PcmEncoding.Int16, true),
            AVSampleFormat.AV_SAMPLE_FMT_S32 => (PcmEncoding.Int32, false),
            AVSampleFormat.AV_SAMPLE_FMT_S32P => (PcmEncoding.Int32, true),
            AVSampleFormat.AV_SAMPLE_FMT_FLT => (PcmEncoding.Float32, false),
            AVSampleFormat.AV_SAMPLE_FMT_FLTP => (PcmEncoding.Float32, true),
            _ => throw new NotSupportedException($"Unsupported decoded audio format {sample}.")
        };
        var format = new PcmFormat(rate, layout, encoding, planar);
        RecordDecodedFormat(rate, layout, sample, encoding, planar);
        int bytes = checked(count * format.Stride);
        if (count < 0 || rate <= 0 || Marshal.ReadInt32(_frame, OffsetOf<AVFrame>(nameof(AVFrame.linesize))) < bytes)
            throw new InvalidDataException("Invalid audio frame extent.");
        nint table = Required(Marshal.ReadIntPtr(_frame, OffsetOf<AVFrame>(nameof(AVFrame.extended_data))), "extended_data");
        var planes = new byte[format.Planes][];
        for (int i = 0; i < planes.Length; i++)
        {
            nint data = Required(Marshal.ReadIntPtr(table, i * IntPtr.Size), "audio plane");
            planes[i] = new byte[bytes];
            Marshal.Copy(data, planes[i], 0, bytes);
        }
        long pts = Marshal.ReadInt64(_frame, OffsetOf<AVFrame>(nameof(AVFrame.pts)));
        _writer.Write(format, planes, count, pts, emit);
    }

    /// <summary>
    ///     <para>仅对未知布局的单声道或立体声推断顺序。</para>
    ///     <para>Infers unspecified ordering only for mono or stereo.</para>
    /// </summary>
    private static PcmLayout ReadLayout(nint address)
    {
        int channels = Marshal.ReadInt32(address, OffsetOf<AVChannelLayout>(nameof(AVChannelLayout.nb_channels)));
        var order = (AVChannelOrder)Marshal.ReadInt32(address, OffsetOf<AVChannelLayout>(nameof(AVChannelLayout.order)));
        if (order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC && channels is 1 or 2)
            return channels == 1 ? PcmLayout.Mono : PcmLayout.Stereo;
        if (order != AVChannelOrder.AV_CHANNEL_ORDER_NATIVE) throw new NotSupportedException($"Channel order {order}.");
        long mask = Marshal.ReadInt64(address, OffsetOf<AVChannelLayout>(nameof(AVChannelLayout.u)));
        return (channels, mask) switch
        {
            (1, 4) => PcmLayout.Mono,
            (2, 3) => PcmLayout.Stereo,
            (6, 0x60f) => PcmLayout.Surround51Side,
            (6, 0x3f) => PcmLayout.Surround51Back,
            _ => throw new NotSupportedException($"Unsupported channel mask {mask:X}.")
        };
    }

    /// <summary>
    ///     <para>记录首个实际解码音频帧的源格式并统计后续动态格式变更次数。</para>
    ///     <para>Records the actual source format on the first decoded audio frame and counts subsequent dynamic format changes.</para>
    /// </summary>
    private void RecordDecodedFormat(int rate, PcmLayout layout, AVSampleFormat sample, PcmEncoding encoding, bool planar)
    {
        int channels = layout switch
        {
            PcmLayout.Mono => 1,
            PcmLayout.Stereo => 2,
            PcmLayout.Surround51Side or PcmLayout.Surround51Back => 6,
            _ => 0
        };
        var current = new AudioSourceInfo(
            rate > 0 ? rate : null,
            channels > 0 ? channels : null,
            layout.ToString(),
            sample.ToString(),
            encoding.ToString(),
            planar);
        DecodedFormatState? existing = _decodedFormat;
        if (existing is null)
        {
            _decodedFormat = new DecodedFormatState(current, current, 0);
            return;
        }
        if (existing.Latest != current)
            _decodedFormat = new DecodedFormatState(existing.First, current, existing.ChangeCount + 1);
    }

    /// <summary>
    ///     <para>释放转换器、接收帧和解码上下文，保留解复用器所有权。</para>
    ///     <para>Releases converter, receive frame and decoder context without disposing the demuxer.</para>
    /// </summary>
    public void Dispose()
    {
        _writer.Dispose();
        if (_frame != 0)
        {
            av_frame_free(ref _frame);
            MediaNativeObjectTracker.Released();
        }
        if (_context != 0)
        {
            avcodec_free_context(ref _context);
            MediaNativeObjectTracker.Released();
        }
    }
}
