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
    private readonly MediaAvReader _reader = new();

    /// <summary>
    ///     <para>并发交付两轨，正常返回的回调取得所有权，阻塞操作须响应取消。</para>
    ///     <para>Delivers both tracks concurrently, transferring ownership on callback success and requiring cancellable waits.</para>
    /// </summary>
    internal void Run(
        string path, long generation, AudioFormat format, Action<DecodedVideoFrame, CancellationToken> video,
        Action<AudioBlock, CancellationToken> audio, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        ArgumentNullException.ThrowIfNull(audio);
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
        var target = new PcmFormat(format.SampleRate, layout, encoding);
        _reader.Run(path, target, video, (decoded, lifetime) =>
        {
            var block = new AudioBlock(generation, TimeSpan.FromTicks(decoded.PtsTicks), format, decoded.Samples, lifetime);
            try { audio(block, lifetime); }
            catch
            {
                block.Dispose();
                throw;
            }
        }, token);
    }

    /// <summary>
    ///     <para>取消生产并按读取器的线程约定清理。</para>
    ///     <para>Cancels production and follows reader thread ownership during cleanup.</para>
    /// </summary>
    public void Dispose() => _reader.Dispose();
}
