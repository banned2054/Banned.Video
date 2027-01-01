using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static System.Runtime.InteropServices.Marshal;

namespace Banned.Video.Sandbox.Services.M9.Windows;

/// <summary><para>单线程拥有的共享端点，仅唤醒和退出后关闭事件可跨线程。</para>
/// <para>Single-threaded shared endpoint with cross-thread wake and post-exit event disposal.</para></summary>
internal interface ISharedEndpoint
{
    /// <summary><para>打开并返回混音格式和容量。</para>
    /// <para>Opens and returns mix format and capacity.</para></summary>
    (AudioFormat Format, int Frames) Open();
    /// <summary><para>等待音频或控制事件。</para>
    /// <para>Waits for an audio or control event.</para></summary>
    void Wait();
    /// <summary><para>唤醒工作线程。</para>
    /// <para>Wakes the worker.</para></summary>
    void Wake();
    /// <summary><para>启动流。</para>
    /// <para>Starts streaming.</para></summary>
    void Start();
    /// <summary><para>暂停流。</para>
    /// <para>Stops streaming.</para></summary>
    void Stop();
    /// <summary><para>清空设备。</para>
    /// <para>Resets the device.</para></summary>
    void Reset();
    /// <summary><para>查询排队帧数。</para>
    /// <para>Queries queued frames.</para></summary>
    int Padding();
    /// <summary><para>提交完整帧。</para>
    /// <para>Submits whole frames.</para></summary>
    void Submit(byte[] bytes, int frames);
    /// <summary><para>采样同一输出流。</para>
    /// <para>Samples the same output stream.</para></summary>
    AudioPositionSnapshot Position(long generation, long underruns);
    /// <summary><para>在所有者线程释放接口。</para>
    /// <para>Releases interfaces on their owner thread.</para></summary>
    void Release();
    /// <summary><para>在线程退出后关闭事件。</para>
    /// <para>Closes the event after thread exit.</para></summary>
    void CloseEvent();
}

/// <summary>
///     <para>WASAPI 共享模式错误的设备恢复分类。</para>
///     <para>Device recovery classification for shared-mode WASAPI errors.</para>
/// </summary>
internal enum WasapiFailureKind
{
    /// <summary>
    ///     <para>成功或无故障。</para>
    ///     <para>Success or no fault.</para>
    /// </summary>
    None,
    /// <summary>
    ///     <para>端点或资源失效，可按新代次重开恢复。</para>
    ///     <para>Endpoint or resources invalidated; reopening a new generation can recover.</para>
    /// </summary>
    DeviceInvalidated,
    /// <summary>
    ///     <para>设备被占用，稍后重试可恢复。</para>
    ///     <para>Device in use; a bounded retry can recover.</para>
    /// </summary>
    DeviceInUse,
    /// <summary>
    ///     <para>混音格式不受支持，须转换后重开。</para>
    ///     <para>Mix format unsupported; conversion is required before reopening.</para>
    /// </summary>
    UnsupportedFormat,
    /// <summary>
    ///     <para>未分类失败。</para>
    ///     <para>Unclassified failure.</para>
    /// </summary>
    Other
}

/// <summary>
///     <para>按公开 WASAPI / Win32 HRESULT 常量分类可恢复设备失效，零 unsafe。</para>
///     <para>Classifies recoverable device invalidation from public WASAPI and Win32 HRESULT constants without unsafe code.</para>
/// </summary>
internal static class WasapiErrors
{
    /// <summary>
    ///     <para>AUDCLNT_E_DEVICE_INVALIDATED。</para>
    ///     <para>AUDCLNT_E_DEVICE_INVALIDATED.</para>
    /// </summary>
    internal const int DeviceInvalidated = unchecked((int)0x88890004);
    /// <summary>
    ///     <para>AUDCLNT_E_UNSUPPORTED_FORMAT。</para>
    ///     <para>AUDCLNT_E_UNSUPPORTED_FORMAT.</para>
    /// </summary>
    internal const int UnsupportedFormat = unchecked((int)0x88890008);
    /// <summary>
    ///     <para>AUDCLNT_E_DEVICE_IN_USE。</para>
    ///     <para>AUDCLNT_E_DEVICE_IN_USE.</para>
    /// </summary>
    internal const int DeviceInUse = unchecked((int)0x8889000A);
    /// <summary>
    ///     <para>AUDCLNT_E_ENDPOINT_CREATE_FAILED。</para>
    ///     <para>AUDCLNT_E_ENDPOINT_CREATE_FAILED.</para>
    /// </summary>
    internal const int EndpointCreateFailed = unchecked((int)0x8889000F);
    /// <summary>
    ///     <para>AUDCLNT_E_RESOURCES_INVALIDATED。</para>
    ///     <para>AUDCLNT_E_RESOURCES_INVALIDATED.</para>
    /// </summary>
    internal const int ResourcesInvalidated = unchecked((int)0x88890026);
    /// <summary>
    ///     <para>ERROR_DEV_NOT_EXIST 的 HRESULT。</para>
    ///     <para>HRESULT for ERROR_DEV_NOT_EXIST.</para>
    /// </summary>
    internal const int ErrorDevNotExist = unchecked((int)0x80070037);
    /// <summary>
    ///     <para>ERROR_NO_SUCH_DEVICE 的 HRESULT。</para>
    ///     <para>HRESULT for ERROR_NO_SUCH_DEVICE.</para>
    /// </summary>
    internal const int ErrorNoSuchDevice = unchecked((int)0x800701B1);
    /// <summary>
    ///     <para>ERROR_DEVICE_NOT_CONNECTED 的 HRESULT。</para>
    ///     <para>HRESULT for ERROR_DEVICE_NOT_CONNECTED.</para>
    /// </summary>
    internal const int ErrorDeviceNotConnected = unchecked((int)0x8007048F);

    /// <summary>
    ///     <para>按 HRESULT 分类设备恢复类别。</para>
    ///     <para>Classifies a HRESULT into a device recovery category.</para>
    /// </summary>
    internal static WasapiFailureKind Classify(int hr) => hr switch
    {
        0 => WasapiFailureKind.None,
        DeviceInvalidated or ResourcesInvalidated or ErrorDevNotExist or ErrorNoSuchDevice or ErrorDeviceNotConnected
            => WasapiFailureKind.DeviceInvalidated,
        DeviceInUse or EndpointCreateFailed => WasapiFailureKind.DeviceInUse,
        UnsupportedFormat => WasapiFailureKind.UnsupportedFormat,
        _ => WasapiFailureKind.Other
    };

    /// <summary>
    ///     <para>沿异常链查找首个可识别的 HRESULT 分类；无异常时返回 None。</para>
    ///     <para>Walks the exception chain for the first recognizable HRESULT classification, returning None for no error.</para>
    /// </summary>
    internal static WasapiFailureKind Classify(Exception? error)
    {
        if (error is null) return WasapiFailureKind.None;
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            var kind = Classify(current.HResult);
            if (kind != WasapiFailureKind.Other) return kind;
        }
        return WasapiFailureKind.Other;
    }

    /// <summary>
    ///     <para>判断 HRESULT 是否属于可重开恢复的设备失效或占用。</para>
    ///     <para>Determines whether a HRESULT represents a recoverable device invalidation or busy state.</para>
    /// </summary>
    internal static bool IsRecoverable(int hr) =>
        Classify(hr) is WasapiFailureKind.DeviceInvalidated or WasapiFailureKind.DeviceInUse;

    /// <summary>
    ///     <para>判断异常链是否属于可重开恢复的设备失效或占用。</para>
    ///     <para>Determines whether an exception chain represents a recoverable device invalidation or busy state.</para>
    /// </summary>
    internal static bool IsRecoverable(Exception? error) =>
        Classify(error) is WasapiFailureKind.DeviceInvalidated or WasapiFailureKind.DeviceInUse;

    /// <summary>
    ///     <para>生成含十六进制失败码与分类的精简诊断文本。</para>
    ///     <para>Produces compact diagnostics containing the hexadecimal code and classification.</para>
    /// </summary>
    internal static string Describe(int hr) => $"0x{hr:X8}/{Classify(hr)}";
}

/// <summary><para>通过显式虚表槽调用 WASAPI，共享模式不使用运行时 COM 包装器。</para>
/// <para>Calls shared WASAPI through explicit vtable slots without runtime COM wrappers.</para></summary>
internal sealed class WasapiInterop(IPlaybackClock clock) : ISharedEndpoint
{
    private nint _enumerator, _device, _client, _render, _clock, _event;
    private bool _initialized;
    private int _stride;
    private long _frequency, _latency;
    private Call _start = null!, _stop = null!, _reset = null!;
    private ReadInt _padding = null!;
    private Acquire _acquire = null!;
    private Commit _commit = null!;
    private Sample _sample = null!;

    /// <summary><para>初始化线程 COM 单元。</para>
    /// <para>Initializes the COM apartment.</para></summary>
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    /// <summary><para>平衡成功的初始化。</para>
    /// <para>Balances successful initialization.</para></summary>
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    /// <summary><para>创建端点枚举器。</para>
    /// <para>Creates the endpoint enumerator.</para></summary>
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);
    /// <summary><para>释放混音格式。</para>
    /// <para>Frees the mix format.</para></summary>
    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(nint memory);
    /// <summary><para>创建匿名事件。</para>
    /// <para>Creates an unnamed event.</para></summary>
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint CreateEventW(nint security, int manual, int initial, nint name);
    /// <summary><para>有界等待事件。</para>
    /// <para>Waits for an event with a timeout.</para></summary>
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    /// <summary><para>设置事件。</para>
    /// <para>Signals an event.</para></summary>
    [DllImport("kernel32.dll")]
    private static extern int SetEvent(nint handle);
    /// <summary><para>关闭句柄。</para>
    /// <para>Closes a handle.</para></summary>
    [DllImport("kernel32.dll")]
    private static extern int CloseHandle(nint handle);

    /// <summary><para>无参数接口调用。</para>
    /// <para>Parameterless interface call.</para></summary>
    private delegate int Call(nint self);
    /// <summary><para>获取默认呈现端点。</para>
    /// <para>Gets the default render endpoint.</para></summary>
    private delegate int DefaultEndpoint(nint self, int flow, int role, out nint device);
    /// <summary><para>激活音频客户端。</para>
    /// <para>Activates the audio client.</para></summary>
    private delegate int Activate(nint self, in Guid iid, uint context, nint options, out nint client);
    /// <summary><para>获取混音格式。</para>
    /// <para>Gets the mix format.</para></summary>
    private delegate int Mix(nint self, out nint format);
    /// <summary><para>初始化共享音频流。</para>
    /// <para>Initializes the shared stream.</para></summary>
    private delegate int Initialize(nint self, int mode, uint flags, long duration, long period, nint format, nint session);
    /// <summary><para>关联事件。</para>
    /// <para>Associates an event.</para></summary>
    private delegate int Attach(nint self, nint handle);
    /// <summary><para>获取同一流的服务。</para>
    /// <para>Gets a service for the same stream.</para></summary>
    private delegate int Service(nint self, in Guid iid, out nint result);
    /// <summary><para>读取帧计数。</para>
    /// <para>Reads a frame count.</para></summary>
    private delegate int ReadInt(nint self, out int value);
    /// <summary><para>读取频率或延迟。</para>
    /// <para>Reads frequency or latency.</para></summary>
    private delegate int ReadLong(nint self, out long value);
    /// <summary><para>取得呈现缓冲。</para>
    /// <para>Acquires the render buffer.</para></summary>
    private delegate int Acquire(nint self, int frames, out nint data);
    /// <summary><para>提交呈现缓冲。</para>
    /// <para>Commits the render buffer.</para></summary>
    private delegate int Commit(nint self, int frames, uint flags);
    /// <summary><para>读取设备位置与关联时刻。</para>
    /// <para>Reads device position and associated time.</para></summary>
    private delegate int Sample(nint self, out long position, out long qpc);

    /// <summary><para>按包含 IUnknown 的槽序绑定具体委托。</para>
    /// <para>Binds a concrete delegate by slot including IUnknown.</para></summary>
    private static nint Slot(nint self, int slot) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(self), slot * IntPtr.Size);

    /// <summary><para>保留原始失败码与可恢复分类。</para>
    /// <para>Preserves the original failure code and its recovery classification.</para></summary>
    internal static void Check(int hr)
    {
        if (hr < 0) throw new COMException($"WASAPI failure {WasapiErrors.Describe(hr)}.", hr);
    }

    /// <summary><para>解析小端混音格式，仅接受有效位数等于容器位数的交错 PCM。</para>
    /// <para>Parses little-endian interleaved mix formats with matching valid and container bits.</para></summary>
    internal static AudioFormat Parse(ReadOnlySpan<byte> wave)
    {
        if (wave.Length < 18) throw new FormatException();
        int tag = BinaryPrimitives.ReadUInt16LittleEndian(wave);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(wave[2..]);
        int rate = BinaryPrimitives.ReadInt32LittleEndian(wave[4..]);
        int average = BinaryPrimitives.ReadInt32LittleEndian(wave[8..]);
        int stride = BinaryPrimitives.ReadUInt16LittleEndian(wave[12..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(wave[14..]);
        int extra = BinaryPrimitives.ReadUInt16LittleEndian(wave[16..]);
        if (rate <= 0 || wave.Length < 18 + extra) throw new FormatException();

        int mask = 0;
        if (tag == 0xfffe)
        {
            if (extra < 22 || BinaryPrimitives.ReadUInt16LittleEndian(wave[18..]) != bits)
                throw new FormatException();
            mask = BinaryPrimitives.ReadInt32LittleEndian(wave[20..]);
            var subtype = new Guid(wave[24..40]);
            if (subtype == new Guid("00000001-0000-0010-8000-00aa00389b71")) tag = 1;
            else if (subtype == new Guid("00000003-0000-0010-8000-00aa00389b71")) tag = 3;
            else throw new NotSupportedException("Unknown mix subtype.");
            if (mask == 0) throw new FormatException();
        }

        var layout = (channels, mask) switch
        {
            (1, 0 or 4) => AudioChannelLayout.Mono,
            (2, 0 or 3) => AudioChannelLayout.Stereo,
            (6, 0x60f) => AudioChannelLayout.Surround51Side,
            (6, 0x3f) => AudioChannelLayout.Surround51Back,
            _ => throw new NotSupportedException("Unsupported channel mask.")
        };
        var sample = (tag, bits) switch
        {
            (1, 16) => AudioSampleFormat.Int16,
            (1, 32) => AudioSampleFormat.Int32,
            (3, 32) => AudioSampleFormat.Float32,
            _ => throw new NotSupportedException("Unsupported mix encoding.")
        };
        var format = new AudioFormat(rate, channels, sample, channelLayout: layout);
        if (stride != format.BytesPerFrame || average != (long)rate * stride) throw new FormatException();
        return format;
    }

    /// <inheritdoc />
    public (AudioFormat Format, int Frames) Open()
    {
        Check(CoInitializeEx(0, 0));
        _initialized = true;
        // IMMDeviceEnumerator → IMMDevice → IAudioClient。
        Check(CoCreateInstance(new Guid("bcde0395-e52f-467c-8e3d-c4579291692e"), 0, 1,
                               new Guid("a95664d2-9614-4f35-a746-de8db63617e6"), out _enumerator));
        Check(GetDelegateForFunctionPointer<DefaultEndpoint>(Slot(_enumerator, 4))(_enumerator, 0, 1, out _device));
        Check(GetDelegateForFunctionPointer<Activate>(Slot(_device, 3))(_device, new Guid("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2"), 1, 0, out _client));
        Check(GetDelegateForFunctionPointer<Mix>(Slot(_client, 8))(_client, out nint wave));
        AudioFormat format;
        try
        {
            byte[] bytes = new byte[18 + (ushort)Marshal.ReadInt16(wave, 16)];
            Marshal.Copy(wave, bytes, 0, bytes.Length);
            format = Parse(bytes);
            _stride = format.BytesPerFrame;
            // AUDCLNT_SHAREMODE_SHARED 和 AUDCLNT_STREAMFLAGS_EVENTCALLBACK。
            Check(GetDelegateForFunctionPointer<Initialize>(Slot(_client, 3))(_client, 0, 0x40000, 0, 0, wave, 0));
        }
        finally
        {
            CoTaskMemFree(wave);
        }

        _event = CreateEventW(0, 0, 0, 0);
        if (_event == 0) throw new IOException("CreateEventW failed.");
        Check(GetDelegateForFunctionPointer<Attach>(Slot(_client, 13))(_client, _event));
        Check(GetDelegateForFunctionPointer<ReadInt>(Slot(_client, 4))(_client, out int frames));
        Check(GetDelegateForFunctionPointer<ReadLong>(Slot(_client, 5))(_client, out _latency));
        var service = GetDelegateForFunctionPointer<Service>(Slot(_client, 14));
        // IAudioRenderClient 与 IAudioClock 必须来自同一客户端。
        Check(service(_client, new Guid("f294acfc-3146-4483-a7bf-addca7c260e2"), out _render));
        Check(service(_client, new Guid("cd63314f-3fba-4a1b-812c-ef96358728e7"), out _clock));
        Check(GetDelegateForFunctionPointer<ReadLong>(Slot(_clock, 3))(_clock, out _frequency));
        if (_frequency <= 0 || frames <= 0) throw new InvalidDataException();
        _start = GetDelegateForFunctionPointer<Call>(Slot(_client, 10));
        _stop = GetDelegateForFunctionPointer<Call>(Slot(_client, 11));
        _reset = GetDelegateForFunctionPointer<Call>(Slot(_client, 12));
        _padding = GetDelegateForFunctionPointer<ReadInt>(Slot(_client, 6));
        _acquire = GetDelegateForFunctionPointer<Acquire>(Slot(_render, 3));
        _commit = GetDelegateForFunctionPointer<Commit>(Slot(_render, 4));
        _sample = GetDelegateForFunctionPointer<Sample>(Slot(_clock, 4));
        return (format, frames);
    }

    /// <inheritdoc />
    public void Wait()
    {
        if (WaitForSingleObject(_event, 100) == uint.MaxValue) throw new IOException("Event wait failed.");
    }

    /// <inheritdoc />
    public void Wake() => SetEvent(_event);

    /// <inheritdoc />
    public void Start() => Check(_start(_client));

    /// <inheritdoc />
    public void Stop() => Check(_stop(_client));

    /// <inheritdoc />
    public void Reset() => Check(_reset(_client));

    /// <inheritdoc />
    public int Padding()
    {
        Check(_padding(_client, out int frames));
        return frames;
    }

    /// <inheritdoc />
    public void Submit(byte[] bytes, int frames)
    {
        Check(_acquire(_render, frames, out nint data));
        try
        {
            Marshal.Copy(bytes, 0, data, frames * _stride);
        }
        finally
        {
            Check(_commit(_render, frames, 0));
        }
    }

    /// <inheritdoc />
    public AudioPositionSnapshot Position(long generation, long underruns)
    {
        int hr = _sample(_clock, out long position, out long qpc);
        Check(hr);
        long nowQpc = AudioPositionMath.Scale(Stopwatch.GetTimestamp(), Stopwatch.Frequency);
        long now = clock.Now;
        bool valid = hr == 0 && position >= 0 && qpc > 0 && qpc <= nowQpc && nowQpc - qpc <= now;
        long sampled = valid ? AudioPositionMath.SampleTime(qpc, nowQpc, now) : now;
        var reliability = valid ? AudioClockReliability.DeviceTimestamp : AudioClockReliability.Unavailable;
        return new AudioPositionSnapshot(generation, position, _frequency, sampled, valid, reliability,
                                         "IAudioClock.GetPosition", TimeSpan.FromTicks(_latency), true, underruns);
    }

    /// <inheritdoc />
    public void Release()
    {
        foreach (nint self in new[] { _clock, _render, _client, _device, _enumerator })
            if (self != 0) GetDelegateForFunctionPointer<Call>(Slot(self, 2))(self);
        if (_initialized) CoUninitialize();
    }

    /// <inheritdoc />
    public void CloseEvent()
    {
        if (_event != 0) CloseHandle(_event);
    }
}
