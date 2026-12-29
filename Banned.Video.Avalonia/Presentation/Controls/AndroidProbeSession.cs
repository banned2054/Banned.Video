using Avalonia;
using Avalonia.OpenGL;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using System.Runtime.InteropServices;
using static Banned.Video.Avalonia.Presentation.Controls.AndroidGl;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>为独立 GL 和合成上下文共用单槽生产、同步及扫描线验证。</para>
///     <para>Shares single-slot production, fencing and scanline checks across GL and compositor probes.</para>
/// </summary>
internal sealed class AndroidProbeSession(IVideoRenderEngine? engine, Action<string> log)
{
    private const int Bands = 8;
    private const int Frames = 300;
    private const int Texture = 0x0DE1;
    private const int Framebuffer = 0x8D40;
    private const int Rgba = 0x1908;
    private const int UnsignedByte = 0x1401;
    private const int WidthY = 320;
    private const int HeightY = 180;

    private readonly byte[] _luma = new byte[WidthY * HeightY];
    private readonly byte[] _chroma = new byte[WidthY * HeightY / 2];
    private AndroidEglImage? _image;
    private PixelSize _size;
    private int _texture;
    private int _atlas;
    private int _batch;
    private int _verified;
    private int _limit;
    private int _program;
    private int _frames;
    private int _busy;
    private int _waits;
    private long _lastSerial;
    private SharedTextureFrameToken _token = SharedTextureFrameToken.Invalid;
    private static readonly HashSet<AndroidProbeSession> Quarantined = [];
    private bool _draining;
    private bool _disposed;

    /// <summary>
    ///     <para>是否已完成本轮绘制与核对。</para>
    ///     <para>Whether drawing and verification have finished.</para>
    /// </summary>
    internal bool Complete => _frames == Frames && (engine == null || _verified == Frames);

    /// <summary>
    ///     <para>记录首次失败时的帧号。</para>
    ///     <para>Reports the frame number at the first failure.</para>
    /// </summary>
    internal void Fail(Exception error) => log($"ERROR frame={_frames} {error}");

    /// <summary>
    ///     <para>记录当前上下文并计算核对批量。</para>
    ///     <para>Reports the current context and sizes the verification batch.</para>
    /// </summary>
    internal void Initialize(GlInterface gl, GlVersion version)
    {
        AndroidProbeSession[] pending;
        lock (Quarantined) pending = [.. Quarantined];
        foreach (var probe in pending) probe.Release(null);
        _limit = AndroidGl.Validate(gl, version);
        _batch = Math.Min(Frames, _limit / Bands);
        log($"GL_READY maxTexture={_limit} version={gl.GetString(0x1F02)} renderer={gl.GetString(0x1F01)}");
    }

    /// <summary>
    ///     <para>限定本轮输出尺寸，在首次采样前导入 AHB。</para>
    ///     <para>Fixes the output size and imports the AHB before the first sample.</para>
    /// </summary>
    internal void Prepare(GlInterface gl, int fb, PixelSize size)
    {
        if (_size == default)
        {
            if (size.Width > _limit || size.Height > _limit) throw new NotSupportedException($"GL_MAX_TEXTURE_SIZE={_limit}");
            _size = size;
            log($"FBO id={fb} pixels={size.Width}x{size.Height}");
            if (engine != null) Attach(gl, (IAndroidSharedTextureEngine)engine);
        }
        if (_size != size) throw new InvalidOperationException($"Resize {_size} -> {size}");
    }

    /// <summary>
    ///     <para>独立 GLES 对照使用全屏三角形采样。</para>
    ///     <para>Samples a full-screen triangle for the independent GLES baseline.</para>
    /// </summary>
    internal void DrawGl(GlInterface gl, int fb, PixelSize size)
    {
        using var state = new DrawState(gl);
        state.Prepare();
        gl.BindFramebuffer(Framebuffer, fb);
        if (gl.CheckFramebufferStatus(Framebuffer) != 0x8CD5) throw new InvalidOperationException("Incomplete FBO");
        gl.Viewport(0, 0, size.Width, size.Height);
        Prepare(gl, fb, size);
        if (engine == null)
        {
            float phase = _frames % 120 / 120f;
            gl.ClearColor(phase, 0.3f, 1 - phase, 1);
            gl.Clear(0x4000);
            Check(gl, "clear");
            if (++_frames == Frames) log($"GL_DONE frames={_frames}");
            return;
        }

        if (_program == 0) AndroidGl.CreateProgram(gl, out _program);
        if (!TryAcquire(out int texture)) return;
        try
        {
            gl.ActiveTexture(0x84C0);
            gl.BindTexture(Texture, texture);
            gl.UseProgram(_program);
            gl.DrawArrays(4, 0, 3);
            Check(gl, "draw");
            Signal(gl);
        }
        finally
        {
            Abort();
        }
        gl.UseProgram(0);
        Capture(gl, fb, 0, 0);
    }

    /// <summary>
    ///     <para>绑定单槽并分配按帧保存分区扫描线的核对纹理。</para>
    ///     <para>Binds one slot and allocates a verification texture for regional scanlines per frame.</para>
    /// </summary>
    private void Attach(GlInterface gl, IAndroidSharedTextureEngine producer)
    {
        _image = new AndroidEglImage(gl);
        if (!producer.ProbeAndroidSharedTexture(out string? error))
            throw new NotSupportedException(error ?? "Producer lacks AHB/SyncFD");
        producer.AttachAndroidSharedTarget(_size.Width, _size.Height, 1);
        var slots = producer.GetSharedTextureSlots();
        if (slots.Count != 1 ||
            slots[0] is not { IsValid: true, SlotIndex: 0, Format: SharedTexturePixelFormat.R8G8B8A8UNorm } ||
            slots[0].PixelWidth != _size.Width ||
            slots[0].PixelHeight != _size.Height)
            throw new InvalidOperationException("Invalid Android slot");

        gl.ActiveTexture(0x84C0);
        _atlas = gl.GenTexture();
        gl.BindTexture(Texture, _atlas);
        gl.TexImage2D(Texture, 0, 0x8058, _size.Width, _batch * Bands, 0, Rgba, UnsignedByte, 0);
        _texture = gl.GenTexture();
        gl.BindTexture(Texture, _texture);
        _image.Import(gl, slots[0].TextureHandle);
        gl.TexParameteri(Texture, 0x2801, 0x2600);
        gl.TexParameteri(Texture, 0x2800, 0x2600);
        gl.TexParameteri(Texture, 0x2802, 0x812F);
        gl.TexParameteri(Texture, 0x2803, 0x812F);
        gl.BindTexture(Texture, 0);
        Check(gl, "AHB import");
        log("AHB_READY slots=1 format=RGBA8 GL_OES_EGL_image EGL_ANDROID_native_fence_sync EGL_KHR_wait_sync");
    }

    /// <summary>
    ///     <para>在交替色背景上以九位条码和上下方向标编码帧号。</para>
    ///     <para>Encodes nine frame bits and an orientation marker over alternating colors.</para>
    /// </summary>
    private void Upload(IAndroidSharedTextureEngine producer)
    {
        var descriptor = new VideoFrameDescriptor(WidthY, HeightY, PixelFormat.Nv12, ColorMatrix.Bt709,
                                                  ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Full);
        for (int i = 0; i < _chroma.Length; i += 2)
        {
            _chroma[i] = (byte)(_frames % 2 == 0 ? 180 : 76);
            _chroma[i + 1] = (byte)(_frames % 2 == 0 ? 76 : 180);
        }
        for (int y = 0; y < HeightY; y++)
        {
            var row = _luma.AsSpan(y * WidthY, WidthY);
            for (int bit = 0; bit < 10; bit++)
            {
                bool light = bit == 9 ? y < HeightY / 2 : (_frames & (1 << bit)) != 0;
                row.Slice(bit * 32, 32).Fill(light ? (byte)220 : (byte)32);
            }
        }
        producer.SubmitFrame(new VideoFrameData(descriptor, new(_luma, WidthY), new(_chroma, WidthY)));
    }

    /// <summary>
    ///     <para>排入生产等待，成功后必须调用 Signal 或 Abort。</para>
    ///     <para>Queues the producer wait. Success requires Signal or Abort.</para>
    /// </summary>
    internal bool TryAcquire(out int texture)
    {
        var producer = (IAndroidSharedTextureEngine)engine!;
        texture = 0;
        if (_token.IsValid) throw new InvalidOperationException("Unreturned frame");
        Upload(producer);
        var token = producer.RenderSharedFrame(out var reason);
        if (!token.IsValid)
        {
            if (reason == SharedFrameSkipReason.GpuBusy && ++_busy < 3000) return false;
            throw new InvalidOperationException($"Submission: {reason}");
        }
        if (!producer.TryTakeAndroidFence(token, out long serial, out int readyFd))
            throw new InvalidOperationException("TryTakeAndroidFence");
        try
        {
            if (token.SlotIndex != 0 || serial <= _lastSerial) throw new InvalidOperationException($"Invalid serial {serial}");
            if (readyFd >= 0) _waits++;
            _image!.Wait(ref readyFd);
            _lastSerial = serial;
            _token = token;
            texture = _texture;
            return true;
        }
        catch
        {
            producer.ReturnAndroidFrame(token, serial, false, -1);
            throw;
        }
        finally
        {
            if (readyFd >= 0) AndroidEglImage.close(readyFd);
        }
    }

    /// <summary>
    ///     <para>在最后一次读取提交后导出消费栅栏。</para>
    ///     <para>Exports a consumer fence after submission of the last read.</para>
    /// </summary>
    internal void Signal(GlInterface gl)
    {
        int fd = -1;
        try
        {
            _image!.Signal(gl, ref fd);
        }
        finally
        {
            Return(fd);
        }
    }

    /// <summary>
    ///     <para>无法确认采样完成时隔离已领取帧。</para>
    ///     <para>Quarantines an acquired frame when sampling completion is uncertain.</para>
    /// </summary>
    internal void Abort()
    {
        if (_token.IsValid) Return(-1);
    }

    /// <summary>
    ///     <para>仅转移一次消费描述符。</para>
    ///     <para>Transfers the consumer descriptor exactly once.</para>
    /// </summary>
    private void Return(int fd)
    {
        var token = _token;
        _token = SharedTextureFrameToken.Invalid;
        ((IAndroidSharedTextureEngine)engine!).ReturnAndroidFrame(token, _lastSerial, true, fd);
    }

    /// <summary>
    ///     <para>从当前绘制目标的指定区域收集核对扫描线。</para>
    ///     <para>Collects verification scanlines from a region of the current draw target.</para>
    /// </summary>
    internal void Capture(GlInterface gl, int fb, int left, int bottom, bool overlay = false)
    {
        // 将核对延迟到批次末帧，避免 CPU 逐帧等待掩盖同步错误。
        gl.UseProgram(0);
        gl.BindTexture(Texture, _atlas);
        int height = Math.Min(_size.Height, _size.Width * HeightY / WidthY);
        for (int band = 0; band < Bands; band++)
        {
            int y = (_size.Height - height) / 2 + (2 * band + 1) * height / (2 * Bands);
            gl.CopyTexSubImage2D(Texture, 0, 0, (_frames - _verified) * Bands + band, left, bottom + y, _size.Width, 1);
        }
        gl.BindTexture(Texture, 0);
        Check(gl, "capture");
        if (++_frames % 50 == 0) log($"CHECKPOINT frames={_frames}");
        if (_frames - _verified != _batch && _frames != Frames) return;
        Verify(gl, fb, overlay);
        _verified = _frames;
        if (_frames != Frames) return;
        log($"AHB_DONE written={_frames} sampled={_frames} returned={_frames} verified={_frames} " +
            $"waits={_waits} busy={_busy} serial={_lastSerial} overlayRows={(overlay ? _verified * Bands : 0)}");
    }

    /// <summary>
    ///     <para>一次读回扫描线，逐帧核对各分区条码、色度和方向标。</para>
    ///     <para>Reads the scanlines once and checks regional barcodes, chroma and orientation per frame.</para>
    /// </summary>
    private void Verify(GlInterface gl, int fb, bool overlay)
    {
        nint pixels = Marshal.AllocHGlobal(checked(_size.Width * (_frames - _verified) * Bands * 4));
        int capture = 0;
        try
        {
            capture = gl.GenFramebuffer();
            gl.BindFramebuffer(Framebuffer, capture);
            gl.FramebufferTexture2D(Framebuffer, 0x8CE0, Texture, _atlas, 0);
            Check(gl, "readback setup");
            gl.ReadPixels(0, 0, _size.Width, (_frames - _verified) * Bands, Rgba, UnsignedByte, pixels);
            Check(gl, "verify");
            int width = Math.Min(_size.Width, _size.Height * WidthY / HeightY);
            for (int row = 0; row < (_frames - _verified) * Bands; row++)
            {
                int frame = _verified + row / Bands;
                if (overlay) VerifyOverlay(pixels + row * _size.Width * 4, width, row);
                int bits = 0;
                for (int bit = 0; bit < 10; bit++)
                {
                    int x = (_size.Width - width) / 2 + (bit * 2 + 1) * width / 20;
                    int offset = (row * _size.Width + x) * 4;
                    int red = Marshal.ReadByte(pixels, offset);
                    int green = Marshal.ReadByte(pixels, offset + 1);
                    int blue = Marshal.ReadByte(pixels, offset + 2);
                    // BT.709 全范围下，亮暗条裁切后的主色差仍超过 100 码。
                    int contrast = (frame & 1) == 0 ? blue - red : red - blue;
                    if (contrast < 64 || green is > 96 and < 160)
                        throw new InvalidOperationException($"row={row} bit={bit} RGB={red},{green},{blue}");
                    if (green > 128) bits |= 1 << bit;
                }
                int expected = frame | (row % Bands >= Bands / 2 ? 512 : 0);
                if (bits != expected) throw new InvalidOperationException($"row={row} expected={expected} actual={bits}");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pixels);
            gl.BindFramebuffer(Framebuffer, fb);
            gl.DeleteFramebuffer(capture);
        }
    }

    /// <summary>
    ///     <para>同一条码内比较半透明白色、裁剪外区域与未覆盖的参考像素。</para>
    ///     <para>Checks translucent white and clipping against an uncovered pixel of the same stripe.</para>
    /// </summary>
    private void VerifyOverlay(nint scanline, int width, int row)
    {
        int start = (_size.Width - width) / 2;
        for (int channel = 0; channel < 3; channel++)
        {
            int blended = Marshal.ReadByte(scanline, (start + width / 50) * 4 + channel);
            int clipped = Marshal.ReadByte(scanline, (start + width / 15) * 4 + channel);
            int original = Marshal.ReadByte(scanline, (start + width / 12) * 4 + channel);
            if (!MatchesOverlay(original, blended, clipped))
                throw new InvalidOperationException($"Overlay row={row} channel={channel} source={original} blend={blended} clip={clipped}");
        }
    }

    /// <summary>
    ///     <para>允许源帧抖动和八位合成的舍入误差。</para>
    ///     <para>Allows source dithering and eight-bit blend rounding.</para>
    /// </summary>
    internal static bool MatchesOverlay(int original, int blended, int clipped) =>
        Math.Abs(blended - (128 + original * 127 / 255)) <= 2 && Math.Abs(clipped - original) <= 2;

    /// <summary>
    ///     <para>先清理消费者，在确认分离完成后销毁引擎。</para>
    ///     <para>Releases the consumer before disposing the engine after successful detachment.</para>
    /// </summary>
    internal void Release(GlInterface? gl)
    {
        if (_draining || (_disposed && _image == null)) return;
        _draining = true;
        try
        {
            if (_texture != 0) gl?.DeleteTexture(_texture);
            if (_atlas != 0) gl?.DeleteTexture(_atlas);
            if (_program != 0) gl?.DeleteProgram(_program);
        }
        catch (Exception ex)
        {
            log($"ERROR GL release {ex}");
        }
        finally
        {
            _texture = _atlas = _program = 0;
            _ = DrainAsync();
        }
    }

    /// <summary>
    ///     <para>独立释放 EGL 引用并排空生产端，隔离失败的资源直至重试成功。</para>
    ///     <para>Releases EGL and drains the producer independently, retaining failed resources until retry succeeds.</para>
    /// </summary>
    private async Task DrainAsync()
    {
        try
        {
            try
            {
                _image?.Release();
                _image = null;
            }
            catch (Exception ex)
            {
                log($"ERROR EGL release {ex}");
            }

            if (!_disposed)
            {
                if (engine is ISharedTextureRenderEngine { IsSharedTargetAttached: true } producer)
                    await producer.DetachSharedTargetAsync();
                engine?.Dispose();
                _disposed = true;
            }
        }
        catch (Exception ex)
        {
            log($"ERROR detach {ex}");
        }
        finally
        {
            bool complete = _disposed && _image == null;
            lock (Quarantined)
            {
                if (complete) Quarantined.Remove(this);
                else Quarantined.Add(this);
                _draining = false;
            }
            if (complete) log($"DRAINED frames={_frames}");
            else log($"ERROR quarantined image={_image != null} engine={!_disposed}");
        }
    }
}
