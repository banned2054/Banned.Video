using Banned.Video.Playback.Models;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Banned.Video.Sandbox.Android.Services.M9;

/// <summary>
///     <para>AAudio 返回码的设备恢复分类。</para>
///     <para>Device recovery classification for AAudio result codes.</para>
/// </summary>
internal enum AAudioFailureKind
{
    /// <summary>
    ///     <para>成功。</para>
    ///     <para>Success.</para>
    /// </summary>
    None,
    /// <summary>
    ///     <para>输出设备断开，须停流并按新代次重开。</para>
    ///     <para>Device disconnected; stop and reopen a new generation.</para>
    /// </summary>
    DeviceDisconnected,
    /// <summary>
    ///     <para>服务不可用或句柄失效，可重开恢复。</para>
    ///     <para>Service unavailable or invalid handle; reopening can recover.</para>
    /// </summary>
    DeviceUnavailable,
    /// <summary>
    ///     <para>采样率或格式不匹配，须转换后重开。</para>
    ///     <para>Rate or format mismatch; conversion and reopening are required.</para>
    /// </summary>
    FormatMismatch,
    /// <summary>
    ///     <para>可重试的临时错误。</para>
    ///     <para>Retryable transient error.</para>
    /// </summary>
    Transient,
    /// <summary>
    ///     <para>未分类错误。</para>
    ///     <para>Unclassified error.</para>
    /// </summary>
    Other
}

/// <summary>
///     <para>依据公开 AAudio NDK 错误与流状态常量分类结果码，不加载原生库。</para>
///     <para>Classifies result codes from public AAudio NDK error and stream-state constants without loading the native library.</para>
/// </summary>
internal static class AAudioErrors
{
    /// <summary>
    ///     <para>AAUDIO_OK。</para>
    ///     <para>AAUDIO_OK.</para>
    /// </summary>
    internal const int Ok = 0;
    /// <summary>
    ///     <para>AAUDIO_ERROR_BASE。</para>
    ///     <para>AAUDIO_ERROR_BASE.</para>
    /// </summary>
    internal const int ErrorBase = -900;
    /// <summary>
    ///     <para>AAUDIO_ERROR_DISCONNECTED。</para>
    ///     <para>AAUDIO_ERROR_DISCONNECTED.</para>
    /// </summary>
    internal const int Disconnected = ErrorBase + 1;
    /// <summary>
    ///     <para>AAUDIO_ERROR_ILLEGAL_ARGUMENT。</para>
    ///     <para>AAUDIO_ERROR_ILLEGAL_ARGUMENT.</para>
    /// </summary>
    internal const int IllegalArgument = ErrorBase + 2;
    /// <summary>
    ///     <para>AAUDIO_ERROR_INTERNAL。</para>
    ///     <para>AAUDIO_ERROR_INTERNAL.</para>
    /// </summary>
    internal const int Internal = ErrorBase + 4;
    /// <summary>
    ///     <para>AAUDIO_ERROR_INVALID_STATE。</para>
    ///     <para>AAUDIO_ERROR_INVALID_STATE.</para>
    /// </summary>
    internal const int InvalidState = ErrorBase + 5;
    /// <summary>
    ///     <para>AAUDIO_ERROR_INVALID_HANDLE。</para>
    ///     <para>AAUDIO_ERROR_INVALID_HANDLE.</para>
    /// </summary>
    internal const int InvalidHandle = ErrorBase + 8;
    /// <summary>
    ///     <para>AAUDIO_ERROR_UNIMPLEMENTED。</para>
    ///     <para>AAUDIO_ERROR_UNIMPLEMENTED.</para>
    /// </summary>
    internal const int Unimplemented = ErrorBase + 10;
    /// <summary>
    ///     <para>AAUDIO_ERROR_UNAVAILABLE。</para>
    ///     <para>AAUDIO_ERROR_UNAVAILABLE.</para>
    /// </summary>
    internal const int Unavailable = ErrorBase + 11;
    /// <summary>
    ///     <para>AAUDIO_ERROR_NO_FREE_HANDLES。</para>
    ///     <para>AAUDIO_ERROR_NO_FREE_HANDLES.</para>
    /// </summary>
    internal const int NoFreeHandles = ErrorBase + 12;
    /// <summary>
    ///     <para>AAUDIO_ERROR_NO_MEMORY。</para>
    ///     <para>AAUDIO_ERROR_NO_MEMORY.</para>
    /// </summary>
    internal const int NoMemory = ErrorBase + 13;
    /// <summary>
    ///     <para>AAUDIO_ERROR_NULL。</para>
    ///     <para>AAUDIO_ERROR_NULL.</para>
    /// </summary>
    internal const int Null = ErrorBase + 14;
    /// <summary>
    ///     <para>AAUDIO_ERROR_TIMEOUT。</para>
    ///     <para>AAUDIO_ERROR_TIMEOUT.</para>
    /// </summary>
    internal const int Timeout = ErrorBase + 15;
    /// <summary>
    ///     <para>AAUDIO_ERROR_WOULD_BLOCK。</para>
    ///     <para>AAUDIO_ERROR_WOULD_BLOCK.</para>
    /// </summary>
    internal const int WouldBlock = ErrorBase + 16;
    /// <summary>
    ///     <para>AAUDIO_ERROR_INVALID_FORMAT。</para>
    ///     <para>AAUDIO_ERROR_INVALID_FORMAT.</para>
    /// </summary>
    internal const int InvalidFormat = ErrorBase + 17;
    /// <summary>
    ///     <para>AAUDIO_ERROR_OUT_OF_RANGE。</para>
    ///     <para>AAUDIO_ERROR_OUT_OF_RANGE.</para>
    /// </summary>
    internal const int OutOfRange = ErrorBase + 18;
    /// <summary>
    ///     <para>AAUDIO_ERROR_NO_SERVICE。</para>
    ///     <para>AAUDIO_ERROR_NO_SERVICE.</para>
    /// </summary>
    internal const int NoService = ErrorBase + 19;
    /// <summary>
    ///     <para>AAUDIO_ERROR_INVALID_RATE。</para>
    ///     <para>AAUDIO_ERROR_INVALID_RATE.</para>
    /// </summary>
    internal const int InvalidRate = ErrorBase + 20;

    /// <summary>
    ///     <para>AAUDIO_STREAM_STATE_PAUSED。</para>
    ///     <para>AAUDIO_STREAM_STATE_PAUSED.</para>
    /// </summary>
    internal const int StatePaused = 6;
    /// <summary>
    ///     <para>已打开、尚未启动的流。</para>
    ///     <para>An open stream before startup.</para>
    /// </summary>
    internal const int StateOpen = 2;
    /// <summary>
    ///     <para>AAUDIO_STREAM_STATE_FLUSHED。</para>
    ///     <para>AAUDIO_STREAM_STATE_FLUSHED.</para>
    /// </summary>
    internal const int StateFlushed = 8;
    /// <summary>
    ///     <para>AAUDIO_STREAM_STATE_STOPPED。</para>
    ///     <para>AAUDIO_STREAM_STATE_STOPPED.</para>
    /// </summary>
    internal const int StateStopped = 10;
    /// <summary>
    ///     <para>AAUDIO_STREAM_STATE_DISCONNECTED。</para>
    ///     <para>AAUDIO_STREAM_STATE_DISCONNECTED.</para>
    /// </summary>
    internal const int StateDisconnected = 13;

    /// <summary>
    ///     <para>把 AAudio 结果码映射到恢复分类。</para>
    ///     <para>Maps an AAudio result code to a recovery category.</para>
    /// </summary>
    internal static AAudioFailureKind Classify(int result) => result switch
    {
        Ok => AAudioFailureKind.None,
        Disconnected => AAudioFailureKind.DeviceDisconnected,
        Unavailable or NoService or InvalidHandle or NoFreeHandles => AAudioFailureKind.DeviceUnavailable,
        InvalidFormat or InvalidRate or OutOfRange => AAudioFailureKind.FormatMismatch,
        Timeout or WouldBlock or Internal => AAudioFailureKind.Transient,
        _ => AAudioFailureKind.Other
    };

    /// <summary>
    ///     <para>判断错误是否可通过关闭并按新代次重开恢复。</para>
    ///     <para>Determines whether reopening a new generation can recover.</para>
    /// </summary>
    internal static bool IsRecoverable(int result) =>
        Classify(result) is AAudioFailureKind.DeviceDisconnected or AAudioFailureKind.DeviceUnavailable
            or AAudioFailureKind.Transient;

    /// <summary>
    ///     <para>生成含结果码与分类的诊断文本。</para>
    ///     <para>Produces compact diagnostics with the result code and classification.</para>
    /// </summary>
    internal static string Describe(int result) => $"{result}/{Classify(result)}";
}

/// <summary>
///     <para>携带原始 AAudio 结果码的输出异常。</para>
///     <para>Output exception carrying the original AAudio result code.</para>
/// </summary>
internal sealed class AAudioException(int result, string operation)
    : Exception($"{operation} failed with AAudio result {AAudioErrors.Describe(result)}.")
{
    /// <summary>
    ///     <para>原始 AAudio 结果码。</para>
    ///     <para>Original AAudio result code.</para>
    /// </summary>
    internal int Result { get; } = result;
}

/// <summary>
///     <para>把 AAudio 帧位置与同次单调时间戳换算为播放时钟快照，纯托管可离线测试。</para>
///     <para>Maps AAudio frame positions and monotonic timestamps to playback snapshots, testable purely in managed code.</para>
/// </summary>
internal static class AAudioPositionMath
{
    /// <summary>
    ///     <para>跨来源时限制前进速度并冻结回退，直到原始位置与采样时间都追上；修正期间只报告估计值。</para>
    ///     <para>Limits forward motion and holds regressions across sources until raw position and time catch up, reporting only estimates during correction.</para>
    /// </summary>
    internal static AudioPositionSnapshot Transition(AudioPositionSnapshot previous, AudioPositionSnapshot current)
    {
        if (!previous.IsValid || !current.IsValid ||
            previous.DeviceGeneration != current.DeviceGeneration ||
            previous.Source == current.Source) return current;

        long time = Math.Max(previous.SampledAtClockTicks, current.SampledAtClockTicks);
        long elapsed = time - previous.SampledAtClockTicks;
        // 允许以 110% 的速度消化读头领先量，避免一次跳过整个设备缓冲。
        Int128 advance = (Int128)elapsed * current.Frequency * 11 / (10 * TimeSpan.TicksPerSecond);
        long ceiling = (long)Int128.Min(long.MaxValue, previous.Position + advance);
        long position = Math.Clamp(current.Position, previous.Position, ceiling);
        if (position == current.Position && time == current.SampledAtClockTicks) return current;

        Int128 difference = Int128.Abs((Int128)position - current.Position);
        Int128 error = (difference * TimeSpan.TicksPerSecond + current.Frequency - 1) / current.Frequency;
        error += current.EstimatedLatency.Ticks + (Int128)(time - current.SampledAtClockTicks);
        return current with
        {
            Position = position,
            SampledAtClockTicks = time,
            Reliability = AudioClockReliability.CalibratedEstimate,
            Source = "AAudio.SourceTransition",
            EstimatedLatency = TimeSpan.FromTicks((long)Int128.Min(long.MaxValue, error)),
            DownstreamLatencyDeducted = false
        };
    }

    /// <summary>
    ///     <para>设备时间戳来源标识。</para>
    ///     <para>Source tag for device timestamps.</para>
    /// </summary>
    internal const string TimestampSource = "AAudioStream_getTimestamp";
    /// <summary>
    ///     <para>带缓冲误差上界的帧计数估计来源标识。</para>
    ///     <para>Source tag for frame-count estimates bounded by stream capacity.</para>
    /// </summary>
    internal const string FramesEstimateSource = "AAudioStream_getFramesRead+StreamCapacityEstimate";

    /// <summary>
    ///     <para>设备时间戳可采信的最大陈旧度（80 毫秒）；超过时回退到帧计数校准估计，避免触发 100 毫秒时钟超时。</para>
    ///     <para>Maximum trusted age of a device timestamp (80 ms); older timestamps fall back to frame-count estimates instead of tripping the 100 ms clock timeout.</para>
    /// </summary>
    internal const long MaxTimestampAgeNanos = 80_000_000L;

    /// <summary>
    ///     <para>仅在原生查询之后采单调时间；时间戳有效且未过旧时用设备时刻，否则按流容量给出有界校准估计或不可用。</para>
    ///     <para>Samples monotonic time only after native queries; uses fresh device timestamps or a capacity-bounded estimate, otherwise unavailable.</para>
    /// </summary>
    internal static AudioPositionSnapshot Sample(
        long generation, long timestampFrames, long timestampNanos, long framesRead,
        long nowMonotonicNanos, long nowClockTicks, int sampleRate, long underruns, int capacityFrames = 0)
    {
        bool usableClock = sampleRate > 0 && nowClockTicks >= 0 && framesRead >= 0;
        if (!usableClock)
            return new AudioPositionSnapshot(generation, -1, Math.Max(1, sampleRate), nowClockTicks, false,
                                             AudioClockReliability.Unavailable, FramesEstimateSource, TimeSpan.Zero,
                                             true, underruns);

        Int128 age = (Int128)nowMonotonicNanos - timestampNanos;
        bool hasTimestamp = timestampNanos > 0 && timestampFrames >= 0 &&
                            timestampNanos <= nowMonotonicNanos && age >= 0 &&
                            age <= MaxTimestampAgeNanos && age <= (Int128)nowClockTicks * 100;
        if (hasTimestamp)
            return new AudioPositionSnapshot(generation, timestampFrames, sampleRate,
                                             nowClockTicks - (long)(age / 100), true,
                                             AudioClockReliability.DeviceTimestamp, TimestampSource,
                                             TimeSpan.Zero, true, underruns);

        // 容量只估计流内缓冲误差，不包含下游混音、蓝牙或硬件延迟。
        if (capacityFrames <= 0)
            return new AudioPositionSnapshot(generation, -1, sampleRate, nowClockTicks, false,
                                             AudioClockReliability.Unavailable, FramesEstimateSource,
                                             TimeSpan.Zero, false, underruns);
        long boundTicks = (long)(((Int128)capacityFrames * TimeSpan.TicksPerSecond + sampleRate - 1) / sampleRate);
        return new AudioPositionSnapshot(generation, framesRead, sampleRate, nowClockTicks, true,
                                         AudioClockReliability.CalibratedEstimate, FramesEstimateSource,
                                         TimeSpan.FromTicks(boundTicks), false, underruns);
    }
}

/// <summary>
///     <para>AAudio 原生内核的可注入契约，供离线单测以托管替身驱动工作线程。</para>
///     <para>Injectable contract for the AAudio native surface, allowing offline tests to drive the worker with a managed double.</para>
/// </summary>
internal interface IAAudioNative
{
    /// <summary>
    ///     <para>打开共享输出流并返回句柄。</para>
    ///     <para>Opens a shared output stream and returns its handle.</para>
    /// </summary>
    nint OpenStream(AudioFormat requested);
    /// <summary>
    ///     <para>读取流容量帧数。</para>
    ///     <para>Reads the stream capacity in frames.</para>
    /// </summary>
    int Capacity(nint stream);
    /// <summary>
    ///     <para>读取原生流单次硬件突发帧数，未知时返回 0。</para>
    ///     <para>Reads the native stream burst size in frames, or 0 when unavailable.</para>
    /// </summary>
    int FramesPerBurst(nint stream) => 0;
    /// <summary>
    ///     <para>写出交错 PCM，返回写出帧数或负错误码。</para>
    ///     <para>Writes interleaved PCM, returning frames written or a negative error code.</para>
    /// </summary>
    int Write(nint stream, nint pinnedBuffer, int frames, long timeoutNanos);
    /// <summary>
    ///     <para>读取单调时间戳及对应帧位置。</para>
    ///     <para>Reads a monotonic timestamp and its corresponding frame position.</para>
    /// </summary>
    bool TryGetTimestamp(nint stream, out long framePosition, out long timeNanos);
    /// <summary>
    ///     <para>读取累计消费帧数。</para>
    ///     <para>Reads cumulative frames consumed.</para>
    /// </summary>
    long FramesRead(nint stream);
    /// <summary>
    ///     <para>读取 CLOCK_MONOTONIC 纳秒读数。</para>
    ///     <para>Reads CLOCK_MONOTONIC in nanoseconds.</para>
    /// </summary>
    long MonotonicNanos();
    /// <summary>
    ///     <para>读取当前流状态。</para>
    ///     <para>Reads the current stream state.</para>
    /// </summary>
    int State(nint stream);
    /// <summary>
    ///     <para>请求启动。</para>
    ///     <para>Requests start.</para>
    /// </summary>
    int Start(nint stream);
    /// <summary>
    ///     <para>请求暂停。</para>
    ///     <para>Requests pause.</para>
    /// </summary>
    int Pause(nint stream);
    /// <summary>
    ///     <para>请求停止。</para>
    ///     <para>Requests stop.</para>
    /// </summary>
    int Stop(nint stream);
    /// <summary>
    ///     <para>请求清空队列。</para>
    ///     <para>Requests flush.</para>
    /// </summary>
    int Flush(nint stream);
    /// <summary>
    ///     <para>有界等待流状态离开输入状态。</para>
    ///     <para>Waits with a bound for the stream state to leave the input state.</para>
    /// </summary>
    int WaitForStateChange(nint stream, int inputState, out int nextState, long timeoutNanos);
    /// <summary>
    ///     <para>关闭流句柄。</para>
    ///     <para>Closes the stream handle.</para>
    /// </summary>
    int Close(nint stream);
}

/// <summary>
///     <para>零 unsafe 的 AAudio 原生互操作，仅在 Android 上发起调用。</para>
///     <para>Zero-unsafe AAudio interop issuing native calls only on Android.</para>
/// </summary>
internal static class AAudioInterop
{
    private const CallingConvention Abi = CallingConvention.Cdecl;
    private const int ClockMonotonic = 1;
    private const int DirectionOutput = 0;
    private const int FormatPcmI16 = 1;
    private const int FormatPcmFloat = 2;
    private const int SharingModeShared = 1;
    private const int PerformanceModeNone = 10;

    /// <summary>
    ///     <para>当前平台是否提供 AAudio。</para>
    ///     <para>Whether AAudio is available on the current platform.</para>
    /// </summary>
    internal static bool IsSupported => OperatingSystem.IsAndroid();

    /// <summary>
    ///     <para>原生单调时钟的秒与纳秒字段。</para>
    ///     <para>Native monotonic seconds and nanoseconds.</para>
    /// </summary>
    private struct Timespec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    /// <summary>
    ///     <para>调用原生 clock_gettime。</para>
    ///     <para>Invokes native clock_gettime.</para>
    /// </summary>
    [DllImport("libc", EntryPoint = "clock_gettime", CallingConvention = Abi)]
    private static extern int ClockGettime(int clockId, out Timespec timespec);
    /// <summary>
    ///     <para>调用原生 AAudio_createStreamBuilder。</para>
    ///     <para>Invokes native AAudio_createStreamBuilder.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudio_createStreamBuilder", CallingConvention = Abi)]
    private static extern int CreateStreamBuilder(out nint builder);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_setDirection。</para>
    ///     <para>Invokes native AAudioStreamBuilder_setDirection.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_setDirection", CallingConvention = Abi)]
    private static extern void SetDirection(nint builder, int direction);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_setSharingMode。</para>
    ///     <para>Invokes native AAudioStreamBuilder_setSharingMode.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_setSharingMode", CallingConvention = Abi)]
    private static extern void SetSharingMode(nint builder, int mode);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_setSampleRate。</para>
    ///     <para>Invokes native AAudioStreamBuilder_setSampleRate.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_setSampleRate", CallingConvention = Abi)]
    private static extern void SetSampleRate(nint builder, int sampleRate);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_setChannelCount。</para>
    ///     <para>Invokes native AAudioStreamBuilder_setChannelCount.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_setChannelCount", CallingConvention = Abi)]
    private static extern void SetChannelCount(nint builder, int channels);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_setFormat。</para>
    ///     <para>Invokes native AAudioStreamBuilder_setFormat.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_setFormat", CallingConvention = Abi)]
    private static extern void SetFormat(nint builder, int format);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_setPerformanceMode。</para>
    ///     <para>Invokes native AAudioStreamBuilder_setPerformanceMode.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_setPerformanceMode", CallingConvention = Abi)]
    private static extern void SetPerformanceMode(nint builder, int mode);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_setBufferCapacityInFrames。</para>
    ///     <para>Invokes native AAudioStreamBuilder_setBufferCapacityInFrames.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_setBufferCapacityInFrames", CallingConvention = Abi)]
    private static extern void SetBufferCapacityInFrames(nint builder, int frames);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_openStream。</para>
    ///     <para>Invokes native AAudioStreamBuilder_openStream.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_openStream", CallingConvention = Abi)]
    private static extern int OpenStreamNative(nint builder, out nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStreamBuilder_delete。</para>
    ///     <para>Invokes native AAudioStreamBuilder_delete.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStreamBuilder_delete", CallingConvention = Abi)]
    private static extern int DeleteBuilder(nint builder);
    /// <summary>
    ///     <para>调用原生 AAudioStream_write。</para>
    ///     <para>Invokes native AAudioStream_write.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_write", CallingConvention = Abi)]
    private static extern int WriteNative(nint stream, nint buffer, int frames, long timeoutNanos);
    /// <summary>
    ///     <para>调用原生 AAudioStream_getTimestamp。</para>
    ///     <para>Invokes native AAudioStream_getTimestamp.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_getTimestamp", CallingConvention = Abi)]
    private static extern int GetTimestampNative(nint stream, int clockId, out long framePosition, out long timeNanos);
    /// <summary>
    ///     <para>调用原生 AAudioStream_getFramesRead。</para>
    ///     <para>Invokes native AAudioStream_getFramesRead.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_getFramesRead", CallingConvention = Abi)]
    private static extern long GetFramesRead(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_getSampleRate。</para>
    ///     <para>Invokes native AAudioStream_getSampleRate.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_getSampleRate", CallingConvention = Abi)]
    private static extern int GetSampleRate(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_getChannelCount。</para>
    ///     <para>Invokes native AAudioStream_getChannelCount.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_getChannelCount", CallingConvention = Abi)]
    private static extern int GetChannelCount(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_getFormat。</para>
    ///     <para>Invokes native AAudioStream_getFormat.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_getFormat", CallingConvention = Abi)]
    private static extern int GetFormat(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_getBufferCapacityInFrames。</para>
    ///     <para>Invokes native AAudioStream_getBufferCapacityInFrames.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_getBufferCapacityInFrames", CallingConvention = Abi)]
    private static extern int GetBufferCapacityInFrames(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_getFramesPerBurst。</para>
    ///     <para>Invokes native AAudioStream_getFramesPerBurst.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_getFramesPerBurst", CallingConvention = Abi)]
    private static extern int GetFramesPerBurst(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_getState。</para>
    ///     <para>Invokes native AAudioStream_getState.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_getState", CallingConvention = Abi)]
    private static extern int GetState(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_requestStart。</para>
    ///     <para>Invokes native AAudioStream_requestStart.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_requestStart", CallingConvention = Abi)]
    private static extern int RequestStart(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_requestPause。</para>
    ///     <para>Invokes native AAudioStream_requestPause.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_requestPause", CallingConvention = Abi)]
    private static extern int RequestPause(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_requestStop。</para>
    ///     <para>Invokes native AAudioStream_requestStop.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_requestStop", CallingConvention = Abi)]
    private static extern int RequestStop(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_requestFlush。</para>
    ///     <para>Invokes native AAudioStream_requestFlush.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_requestFlush", CallingConvention = Abi)]
    private static extern int RequestFlush(nint stream);
    /// <summary>
    ///     <para>调用原生 AAudioStream_waitForStateChange。</para>
    ///     <para>Invokes native AAudioStream_waitForStateChange.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_waitForStateChange", CallingConvention = Abi)]
    private static extern int WaitForStateChangeNative(nint stream, int inputState, out int nextState, long timeoutNanos);
    /// <summary>
    ///     <para>调用原生 AAudioStream_close。</para>
    ///     <para>Invokes native AAudioStream_close.</para>
    /// </summary>
    [DllImport("aaudio", EntryPoint = "AAudioStream_close", CallingConvention = Abi)]
    private static extern int CloseNative(nint stream);

    /// <summary>
    ///     <para>非 Android 平台直接拒绝，不尝试解析原生库。</para>
    ///     <para>Rejects non-Android platforms without resolving native libraries.</para>
    /// </summary>
    internal static void RequireAndroid()
    {
        if (!IsSupported) throw new PlatformNotSupportedException("AAudio output requires Android.");
    }

    /// <summary>
    ///     <para>负值结果抛出携带原始错误码的异常。</para>
    ///     <para>Throws an exception carrying the original code for negative results.</para>
    /// </summary>
    internal static void Check(int result, string operation)
    {
        if (result < 0) throw new AAudioException(result, operation);
    }

    /// <summary>
    ///     <para>读取 CLOCK_MONOTONIC 的纳秒读数。</para>
    ///     <para>Reads CLOCK_MONOTONIC in nanoseconds.</para>
    /// </summary>
    internal static long MonotonicNanos()
    {
        RequireAndroid();
        if (ClockGettime(ClockMonotonic, out Timespec ts) != 0) throw new IOException("clock_gettime failed.");
        return checked((long)ts.Seconds * 1_000_000_000L + (long)ts.Nanoseconds);
    }

    /// <summary>
    ///     <para>按共享模式打开输出流，协商失败按格式错误抛出以便上层转换。</para>
    ///     <para>Opens a shared output stream, throwing a format error on negotiation mismatch.</para>
    /// </summary>
    internal static nint OpenStream(AudioFormat requested)
    {
        RequireAndroid();
        int result = CreateStreamBuilder(out nint builder);
        Check(result, "AAudio_createStreamBuilder");
        if (builder == 0) throw new AAudioException(AAudioErrors.NoMemory, "AAudio_createStreamBuilder");
        nint stream = 0;
        try
        {
            int aaudioFormat = requested.SampleFormat == AudioSampleFormat.Int16 ? FormatPcmI16 : FormatPcmFloat;
            SetDirection(builder, DirectionOutput);
            SetSharingMode(builder, SharingModeShared);
            SetSampleRate(builder, requested.SampleRate);
            SetChannelCount(builder, requested.Channels);
            SetFormat(builder, aaudioFormat);
            SetPerformanceMode(builder, PerformanceModeNone);
            // 请求 200 ms 流容量，避免系统默认分配 40 ms 极小缓冲；实际容量仍以流打开后查询为准。
            SetBufferCapacityInFrames(builder, Math.Max(1, requested.SampleRate / 5));
            result = OpenStreamNative(builder, out stream);
            Check(result, "AAudioStreamBuilder_openStream");
            if (stream == 0) throw new AAudioException(AAudioErrors.NoMemory, "AAudioStreamBuilder_openStream");
            if (GetSampleRate(stream) != requested.SampleRate ||
                GetChannelCount(stream) != requested.Channels ||
                GetFormat(stream) != aaudioFormat)
            {
                CloseNative(stream);
                stream = 0;
                throw new AAudioException(AAudioErrors.InvalidFormat, "AAudioStream format negotiation");
            }
            return stream;
        }
        finally
        {
            int deleted = DeleteBuilder(builder);
            if (deleted < 0 && stream != 0) CloseNative(stream);
            Check(deleted, "AAudioStreamBuilder_delete");
        }
    }

    /// <summary>
    ///     <para>读取流容量帧数，不可用时返回零。</para>
    ///     <para>Reads stream capacity in frames, returning zero when unavailable.</para>
    /// </summary>
    internal static int Capacity(nint stream) => IsSupported && stream != 0 ? GetBufferCapacityInFrames(stream) : 0;
    /// <summary>
    ///     <para>读取硬件突发帧数，不可用时返回零。</para>
    ///     <para>Reads hardware burst size in frames, returning zero when unavailable.</para>
    /// </summary>
    internal static int FramesPerBurst(nint stream) => IsSupported && stream != 0 ? GetFramesPerBurst(stream) : 0;
    /// <summary>
    ///     <para>有界写出交错 PCM，返回写出帧数或负错误码。</para>
    ///     <para>Writes interleaved PCM with a bounded wait, returning frames or a negative error code.</para>
    /// </summary>
    internal static int Write(nint stream, nint pinnedBuffer, int frames, long timeoutNanos) =>
        IsSupported && stream != 0 ? WriteNative(stream, pinnedBuffer, frames, timeoutNanos) : AAudioErrors.Unavailable;
    /// <summary>
    ///     <para>读取单调时间戳及对应播放帧位置。</para>
    ///     <para>Reads a monotonic timestamp and its corresponding playback frame position.</para>
    /// </summary>
    internal static bool TryGetTimestamp(nint stream, out long framePosition, out long timeNanos)
    {
        framePosition = 0;
        timeNanos = 0;
        if (!IsSupported || stream == 0) return false;
        return GetTimestampNative(stream, ClockMonotonic, out framePosition, out timeNanos) >= 0;
    }
    /// <summary>
    ///     <para>读取消费者已消费帧数，作为时间戳不可用时的校准估计。</para>
    ///     <para>Reads frames consumed as a capacity-bounded estimate when timestamps are unavailable.</para>
    /// </summary>
    internal static long FramesRead(nint stream) => IsSupported && stream != 0 ? GetFramesRead(stream) : -1;
    /// <summary>
    ///     <para>读取当前流状态。</para>
    ///     <para>Reads the current stream state.</para>
    /// </summary>
    internal static int State(nint stream) => IsSupported && stream != 0 ? GetState(stream) : 0;
    /// <summary>
    ///     <para>启动流。</para>
    ///     <para>Starts the stream.</para>
    /// </summary>
    internal static int Start(nint stream) => IsSupported && stream != 0 ? RequestStart(stream) : AAudioErrors.Ok;
    /// <summary>
    ///     <para>暂停流并保留队列。</para>
    ///     <para>Pauses the stream while retaining its queue.</para>
    /// </summary>
    internal static int Pause(nint stream) => IsSupported && stream != 0 ? RequestPause(stream) : AAudioErrors.Ok;
    /// <summary>
    ///     <para>停止流。</para>
    ///     <para>Stops the stream.</para>
    /// </summary>
    internal static int Stop(nint stream) => IsSupported && stream != 0 ? RequestStop(stream) : AAudioErrors.Ok;
    /// <summary>
    ///     <para>清空流队列。</para>
    ///     <para>Flushes the stream queue.</para>
    /// </summary>
    internal static int Flush(nint stream) => IsSupported && stream != 0 ? RequestFlush(stream) : AAudioErrors.Ok;
    /// <summary>
    ///     <para>有界等待流状态变化。</para>
    ///     <para>Waits with a bound for a stream state change.</para>
    /// </summary>
    internal static int WaitForStateChange(nint stream, int inputState, out int nextState, long timeoutNanos)
    {
        nextState = 0;
        return IsSupported && stream != 0
            ? WaitForStateChangeNative(stream, inputState, out nextState, timeoutNanos) : AAudioErrors.Ok;
    }
    /// <summary>
    ///     <para>关闭流句柄。</para>
    ///     <para>Closes the stream handle.</para>
    /// </summary>
    internal static int Close(nint stream) => IsSupported && stream != 0 ? CloseNative(stream) : AAudioErrors.Ok;
}

/// <summary>
///     <para>默认把 <see cref="IAAudioNative" /> 转发到真实 AAudio 导入。</para>
///     <para>Default <see cref="IAAudioNative" /> forwarding to the real AAudio imports.</para>
/// </summary>
internal sealed class AAudioNative : IAAudioNative
{
    /// <summary>
    ///     <para>打开共享输出流并返回句柄。</para>
    ///     <para>Opens a shared output stream and returns its handle.</para>
    /// </summary>
    public nint OpenStream(AudioFormat requested) => AAudioInterop.OpenStream(requested);
    /// <summary>
    ///     <para>读取流容量帧数。</para>
    ///     <para>Reads the stream capacity in frames.</para>
    /// </summary>
    public int Capacity(nint stream) => AAudioInterop.Capacity(stream);
    /// <summary>
    ///     <para>读取原生流单次硬件突发帧数。</para>
    ///     <para>Reads the native stream burst size in frames.</para>
    /// </summary>
    public int FramesPerBurst(nint stream) => AAudioInterop.FramesPerBurst(stream);
    /// <summary>
    ///     <para>写出交错 PCM，返回写出帧数或负错误码。</para>
    ///     <para>Writes interleaved PCM, returning frames written or a negative error code.</para>
    /// </summary>
    public int Write(nint stream, nint pinnedBuffer, int frames, long timeoutNanos) =>
        AAudioInterop.Write(stream, pinnedBuffer, frames, timeoutNanos);
    /// <summary>
    ///     <para>读取单调时间戳及对应帧位置。</para>
    ///     <para>Reads a monotonic timestamp and its corresponding frame position.</para>
    /// </summary>
    public bool TryGetTimestamp(nint stream, out long framePosition, out long timeNanos) =>
        AAudioInterop.TryGetTimestamp(stream, out framePosition, out timeNanos);
    /// <summary>
    ///     <para>读取累计消费帧数。</para>
    ///     <para>Reads cumulative frames consumed.</para>
    /// </summary>
    public long FramesRead(nint stream) => AAudioInterop.FramesRead(stream);
    /// <summary>
    ///     <para>读取 CLOCK_MONOTONIC 纳秒读数。</para>
    ///     <para>Reads CLOCK_MONOTONIC in nanoseconds.</para>
    /// </summary>
    public long MonotonicNanos() => AAudioInterop.MonotonicNanos();
    /// <summary>
    ///     <para>读取当前流状态。</para>
    ///     <para>Reads the current stream state.</para>
    /// </summary>
    public int State(nint stream) => AAudioInterop.State(stream);
    /// <summary>
    ///     <para>请求启动。</para>
    ///     <para>Requests start.</para>
    /// </summary>
    public int Start(nint stream) => AAudioInterop.Start(stream);
    /// <summary>
    ///     <para>请求暂停。</para>
    ///     <para>Requests pause.</para>
    /// </summary>
    public int Pause(nint stream) => AAudioInterop.Pause(stream);
    /// <summary>
    ///     <para>请求停止。</para>
    ///     <para>Requests stop.</para>
    /// </summary>
    public int Stop(nint stream) => AAudioInterop.Stop(stream);
    /// <summary>
    ///     <para>请求清空队列。</para>
    ///     <para>Requests flush.</para>
    /// </summary>
    public int Flush(nint stream) => AAudioInterop.Flush(stream);
    /// <summary>
    ///     <para>有界等待流状态离开输入状态。</para>
    ///     <para>Waits with a bound for the stream state to leave the input state.</para>
    /// </summary>
    public int WaitForStateChange(nint stream, int inputState, out int nextState, long timeoutNanos) =>
        AAudioInterop.WaitForStateChange(stream, inputState, out nextState, timeoutNanos);
    /// <summary>
    ///     <para>关闭流句柄。</para>
    ///     <para>Closes the stream handle.</para>
    /// </summary>
    public int Close(nint stream) => AAudioInterop.Close(stream);
}
