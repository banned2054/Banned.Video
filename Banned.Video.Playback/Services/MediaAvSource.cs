using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Services;
using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>调度侧单次双流源，视频沿用托管帧，音频按设备代次移交。</para>
///     <para>Single-use scheduling source delivering managed video frames and device-generation audio blocks.</para>
/// </summary>
internal sealed class MediaAvSource : IDisposable
{
    private readonly MediaAvReader _reader;

    /// <summary>
    ///     <para>创建双流源，可指定每轨压缩包上限。</para>
    ///     <para>Creates a dual-stream source with optional per-track packet limits.</para>
    /// </summary>
    internal MediaAvSource(PacketLimits? limits = null) => _reader = new MediaAvReader(limits);

    /// <summary>
    ///     <para>打开失败时保留的结构化媒体错误。</para>
    ///     <para>Structured media error retained when opening fails.</para>
    /// </summary>
    internal MediaError OpenError => _reader.OpenError;

    /// <summary>
    ///     <para>无音轨时为空，音轨选流失败时保留错误类别。</para>
    ///     <para>None when absent, otherwise retains audio track selection failure.</para>
    /// </summary>
    internal MediaErrorKind AudioFailure => _reader.AudioFailure;

    /// <summary>
    ///     <para>首个实际解码音频帧的源格式信息；尚未解码出帧时为空。</para>
    ///     <para>Source format metadata of the first actually decoded audio frame, or null before any frame is decoded.</para>
    /// </summary>
    internal AudioSourceInfo? AudioDecodedSourceInfo => _reader.AudioDecodedSourceInfo;

    /// <summary>
    ///     <para>音频解码过程中观察到的动态源格式变化次数。</para>
    ///     <para>Count of dynamic source audio format changes observed during decoding.</para>
    /// </summary>
    internal long AudioFormatChangeCount => _reader.AudioFormatChangeCount;

    /// <summary>
    ///     <para>排除首次建锚与格式变化后的纯时间戳重锚次数。</para>
    ///     <para>Count of pure timestamp discontinuity reanchors excluding initial anchoring and format changes.</para>
    /// </summary>
    internal long AudioTimestampReanchorCount => _reader.AudioTimestampReanchorCount;

    /// <summary>
    ///     <para>有效输入时间戳相对累计样本期望时间的最大绝对残差（百纳秒刻度）。</para>
    ///     <para>Maximum absolute residual in 100 ns ticks between valid input timestamps and expected sample time.</para>
    /// </summary>
    internal long AudioMaxTimestampResidualTicks => _reader.AudioMaxTimestampResidualTicks;

    /// <summary>
    ///     <para>解复用生产端当前是否阻塞在满包队列等待空间分支。</para>
    ///     <para>Whether the demux producer is currently waiting for space in a full packet queue.</para>
    /// </summary>
    internal bool IsProducerWaitingForSpace => _reader.IsProducerWaitingForSpace;

    /// <summary>
    ///     <para>向底层双轨读取器透传主动暂停状态，避免暂停期间触发包队列停滞。</para>
    ///     <para>Propagates explicit pause state to the underlying dual-track reader to prevent false packet-queue stalls while paused.</para>
    /// </summary>
    internal void SetPaused(bool paused) => _reader.SetPaused(paused);

    /// <summary>
    ///     <para>并发交付两轨，正常返回的回调取得所有权，阻塞操作须响应取消。</para>
    ///     <para>Delivers both tracks concurrently, transferring ownership on callback success and requiring cancellable waits.</para>
    /// </summary>
    internal void Run(
        string path,
        long generation,
        AudioFormat format,
        Action<DecodedVideoFrame, CancellationToken> video,
        Action<AudioBlock, CancellationToken> audio,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(audio);
        _ = ToPcmFormat(format);
        Run(path, generation, (_, _) => format, null, video, (block, _, lifetime) => audio(block, lifetime), null, null, token);
    }

    /// <summary>
    ///     <para>按协商后的音频格式建立重采样与音频块，并转发准备信息与带内部链接令牌的分轨正常结束通知。</para>
    ///     <para>Resamples and builds audio blocks with the negotiated format while forwarding open info and per-track EOF with the internal linked token.</para>
    /// </summary>
    internal void Run(
        string path,
        long generation,
        Func<MediaTrackSnapshot, CancellationToken, AudioFormat> negotiateAudio,
        Action<MediaAvOpenInfo, CancellationToken>? onPrepared,
        Action<DecodedVideoFrame, CancellationToken> video,
        Action<AudioBlock, bool, CancellationToken> audio,
        Action<CancellationToken>? onVideoEof,
        Action<CancellationToken>? onAudioEof,
        CancellationToken token,
        bool allowSilentFallback = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        ArgumentNullException.ThrowIfNull(negotiateAudio);
        ArgumentNullException.ThrowIfNull(audio);
        AudioFormat negotiated = default;
        _reader.Run(
            path,
            (tracks, lifetime) =>
            {
                negotiated = negotiateAudio(tracks, lifetime);
                return ToPcmFormat(negotiated);
            },
            onPrepared,
            video,
            (decoded, lifetime) =>
            {
                var block = new AudioBlock(generation, TimeSpan.FromTicks(decoded.PtsTicks), negotiated, decoded.Samples, lifetime);
                try
                {
                    audio(block, decoded.IsEstimated, lifetime);
                }
                catch
                {
                    block.Dispose();
                    throw;
                }
            },
            onVideoEof,
            onAudioEof,
            token,
            allowSilentFallback);
    }

    /// <summary>
    ///     <para>将交错托管音频格式映射为 FFmpeg 侧 PCM 描述。</para>
    ///     <para>Maps an interleaved managed audio format to an FFmpeg PCM format.</para>
    /// </summary>
    internal static PcmFormat ToPcmFormat(AudioFormat format)
    {
        if (!format.IsInterleaved) throw new ArgumentException("Expected interleaved PCM.", nameof(format));
        var layout = format.ChannelLayout switch
        {
            AudioChannelLayout.Mono => PcmLayout.Mono,
            AudioChannelLayout.Stereo => PcmLayout.Stereo,
            AudioChannelLayout.Surround51Side => PcmLayout.Surround51Side,
            AudioChannelLayout.Surround51Back => PcmLayout.Surround51Back,
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
        var encoding = format.SampleFormat switch
        {
            AudioSampleFormat.Float32 => PcmEncoding.Float32,
            AudioSampleFormat.Int16 => PcmEncoding.Int16,
            AudioSampleFormat.Int32 => PcmEncoding.Int32,
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
        return new PcmFormat(format.SampleRate, layout, encoding);
    }

    /// <summary>
    ///     <para>取消生产并按读取器的线程约定清理。</para>
    ///     <para>Cancels production and follows reader thread ownership during cleanup.</para>
    /// </summary>
    public void Dispose() => _reader.Dispose();
}
