namespace Banned.Video.Playback.Models;

/// <summary>
///     <para>PCM 样本编码。</para>
///     <para>PCM sample encoding.</para>
/// </summary>
internal enum AudioSampleFormat
{
    /// <summary>
    ///     <para>单精度浮点。</para>
    ///     <para>Single-precision floating point.</para>
    /// </summary>
    Float32,
    /// <summary>
    ///     <para>有符号 16 位整数。</para>
    ///     <para>Signed 16-bit integer.</para>
    /// </summary>
    Int16,
    /// <summary>
    ///     <para>有符号 32 位整数。</para>
    ///     <para>Signed 32-bit integer.</para>
    /// </summary>
    Int32
}

/// <summary>
///     <para>与解码器无关的 PCM 声道顺序。</para>
///     <para>Decoder-independent PCM channel order.</para>
/// </summary>
internal enum AudioChannelLayout
{
    /// <summary>
    ///     <para>单声道居中。</para>
    ///     <para>Mono center.</para>
    /// </summary>
    Mono,
    /// <summary>
    ///     <para>前左、前右。</para>
    ///     <para>Front left and right.</para>
    /// </summary>
    Stereo,
    /// <summary>
    ///     <para>前左、前右、中置、低频、侧左、侧右。</para>
    ///     <para>Front left, front right, center, LFE, side left, side right.</para>
    /// </summary>
    Surround51Side,
    /// <summary>
    ///     <para>前左、前右、中置、低频、后左、后右。</para>
    ///     <para>Front left, front right, center, LFE, back left, back right.</para>
    /// </summary>
    Surround51Back
}

/// <summary>
///     <para>每帧包含各声道的一个样本。</para>
///     <para>Each frame contains one sample per channel.</para>
/// </summary>
internal readonly record struct AudioFormat
{
    /// <summary>
    ///     <para>校验格式，仅单声道和立体声可省略布局。</para>
    ///     <para>Validates the format, inferring layout only for mono and stereo.</para>
    /// </summary>
    public AudioFormat(
        int sampleRate, int channels, AudioSampleFormat sampleFormat, bool isInterleaved = true,
        AudioChannelLayout? channelLayout = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        int bytes = sampleFormat switch
        {
            AudioSampleFormat.Int16 => 2,
            AudioSampleFormat.Float32 or AudioSampleFormat.Int32 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(sampleFormat))
        };

        BytesPerFrame = checked(channels * bytes);
        ChannelLayout = channelLayout ?? (channels switch
        {
            1 => AudioChannelLayout.Mono,
            2 => AudioChannelLayout.Stereo,
            _ => throw new ArgumentException("Explicit channel layout required.", nameof(channelLayout))
        });
        int expectedChannels = ChannelLayout switch
        {
            AudioChannelLayout.Mono => 1,
            AudioChannelLayout.Stereo => 2,
            AudioChannelLayout.Surround51Side or AudioChannelLayout.Surround51Back => 6,
            _ => throw new ArgumentOutOfRangeException(nameof(channelLayout))
        };
        if (channels != expectedChannels)
            throw new ArgumentException("Channel count does not match layout.", nameof(channelLayout));

        SampleRate = sampleRate;
        Channels = channels;
        SampleFormat = sampleFormat;
        IsInterleaved = isInterleaved;
    }

    /// <summary>
    ///     <para>每秒帧数。</para>
    ///     <para>Frames per second.</para>
    /// </summary>
    public int SampleRate { get; }

    /// <summary>
    ///     <para>声道数。</para>
    ///     <para>Channel count.</para>
    /// </summary>
    public int Channels { get; }

    /// <summary>
    ///     <para>帧内声道布局。</para>
    ///     <para>Channel layout within a frame.</para>
    /// </summary>
    public AudioChannelLayout ChannelLayout { get; }

    /// <summary>
    ///     <para>样本编码。</para>
    ///     <para>Sample encoding.</para>
    /// </summary>
    public AudioSampleFormat SampleFormat { get; }

    /// <summary>
    ///     <para>是否按帧交错。</para>
    ///     <para>Whether samples are interleaved by frame.</para>
    /// </summary>
    public bool IsInterleaved { get; }

    /// <summary>
    ///     <para>一帧的总字节数。</para>
    ///     <para>Total bytes per frame.</para>
    /// </summary>
    public int BytesPerFrame { get; }
}

/// <summary>
///     <para>设备位置可信度。</para>
///     <para>Device position reliability.</para>
/// </summary>
internal enum AudioClockReliability
{
    /// <summary>
    ///     <para>没有可信位置。</para>
    ///     <para>No trustworthy position.</para>
    /// </summary>
    Unavailable,
    /// <summary>
    ///     <para>同一设备流的时间戳。</para>
    ///     <para>Timestamp from the same device stream.</para>
    /// </summary>
    DeviceTimestamp,
    /// <summary>
    ///     <para>经校准的估计值。</para>
    ///     <para>Calibrated estimate.</para>
    /// </summary>
    CalibratedEstimate
}

/// <summary>
///     <para>独占交错 PCM 副本，块实例标识所有权，切片仅供同步借用。</para>
///     <para>Owns a private interleaved PCM copy identified by this instance, with synchronous slice loans only.</para>
/// </summary>
internal sealed class AudioBlock : IDisposable
{
    private readonly CancellationToken _lifetime;
    private byte[]? _data;

    /// <summary>
    ///     <para>复制完整帧，令牌取消后禁止继续借用。</para>
    ///     <para>Copies whole frames and rejects new loans after cancellation.</para>
    /// </summary>
    public AudioBlock(
        long generation, TimeSpan startMediaTime, AudioFormat format, ReadOnlySpan<byte> data,
        CancellationToken lifetime = default)
    {
        lifetime.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        if (!format.IsInterleaved || format.BytesPerFrame <= 0)
            throw new ArgumentException("Expected interleaved PCM.", nameof(format));
        if (data.IsEmpty || data.Length % format.BytesPerFrame != 0)
            throw new ArgumentException("Expected whole frames.", nameof(data));

        Generation = generation;
        StartMediaTime = startMediaTime;
        Format = format;
        FrameCount = data.Length / format.BytesPerFrame;
        _lifetime = lifetime;
        _data = data.ToArray();
    }

    /// <summary>
    ///     <para>目标设备代次。</para>
    ///     <para>Target device generation.</para>
    /// </summary>
    public long Generation { get; }

    /// <summary>
    ///     <para>首帧媒体时间。</para>
    ///     <para>Media time of the first frame.</para>
    /// </summary>
    public TimeSpan StartMediaTime { get; }

    /// <summary>
    ///     <para>有效帧数。</para>
    ///     <para>Valid frame count.</para>
    /// </summary>
    public int FrameCount { get; }

    /// <summary>
    ///     <para>缓冲格式。</para>
    ///     <para>Buffer format.</para>
    /// </summary>
    public AudioFormat Format { get; }

    /// <summary>
    ///     <para>从帧偏移借用剩余数据，调用结束前归还。</para>
    ///     <para>Borrows remaining data at a frame offset for the duration of the call.</para>
    /// </summary>
    public ReadOnlySpan<byte> GetFrames(int offset)
    {
        _lifetime.ThrowIfCancellationRequested();
        byte[] data = Volatile.Read(ref _data) ?? throw new ObjectDisposedException(nameof(AudioBlock));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, FrameCount);
        return data.AsSpan(offset * Format.BytesPerFrame);
    }

    /// <summary>
    ///     <para>永久撤销后续借用。</para>
    ///     <para>Permanently revokes future loans.</para>
    /// </summary>
    public void Dispose() => Interlocked.Exchange(ref _data, null);
}

/// <summary>
///     <para>位置以每秒 Frequency 个单位计，采样时刻为单调 100 ns 刻度，欠载按帧累计。</para>
///     <para>Position uses Frequency units per second, sampling uses monotonic 100 ns ticks and underruns accumulate in frames.</para>
/// </summary>
internal readonly record struct AudioPositionSnapshot(
    long DeviceGeneration, long Position, long Frequency, long SampledAtClockTicks,
    bool IsValid, AudioClockReliability Reliability, string Source,
    TimeSpan EstimatedLatency, bool DownstreamLatencyDeducted, long UnderrunFrames);

/// <summary>
///     <para>本次同步复制的帧数。</para>
///     <para>Frames copied synchronously by this write.</para>
/// </summary>
internal readonly record struct AudioWriteResult(int AcceptedFrames);
