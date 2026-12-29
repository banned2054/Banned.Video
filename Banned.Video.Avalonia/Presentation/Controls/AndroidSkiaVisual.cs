using Avalonia.Media;
using Avalonia.OpenGL;
using Avalonia.Skia;
using SkiaSharp;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>Android Skia 直采视觉对象的诊断快照。</para>
///     <para>Diagnostic snapshot for the Android Skia direct-sampling visual.</para>
/// </summary>
/// <param name="Backend">
///     <para>Skia 图形后端名称；未完成首次上下文验证时为 <see langword="null" />。</para>
///     <para>Skia graphics backend name, or <see langword="null" /> before first context validation.</para>
/// </param>
/// <param name="GlVersion">
///     <para>当前 OpenGL ES 版本字符串；未完成首次上下文验证时为 <see langword="null" />。</para>
///     <para>Current OpenGL ES version string, or <see langword="null" /> before first context validation.</para>
/// </param>
/// <param name="Slot0Draws">
///     <para>槽 0 的首次导入或新帧消费次数。</para>
///     <para>Number of new-frame consumptions for slot 0.</para>
/// </param>
/// <param name="Slot1Draws">
///     <para>槽 1 的首次导入或新帧消费次数。</para>
///     <para>Number of new-frame consumptions for slot 1.</para>
/// </param>
/// <param name="Slot2Draws">
///     <para>槽 2 的首次导入或新帧消费次数。</para>
///     <para>Number of new-frame consumptions for slot 2.</para>
/// </param>
/// <param name="Draws">
///     <para>累计绘制次数（含重绘）。</para>
///     <para>Cumulative draw count, including redraws.</para>
/// </param>
/// <param name="DrawCpuMilliseconds">
///     <para>累计绘制提交阶段 CPU 耗时（毫秒）。</para>
///     <para>Cumulative CPU time spent in draw submission in milliseconds.</para>
/// </param>
/// <param name="ManagedBytes">
///     <para>累计绘制提交阶段托管堆分配字节数。</para>
///     <para>Cumulative managed bytes allocated during draw submission.</para>
/// </param>
internal readonly record struct AndroidSkiaDiagnostics(
    string? Backend,
    string? GlVersion,
    int Slot0Draws,
    int Slot1Draws,
    int Slot2Draws,
    int Draws,
    double DrawCpuMilliseconds,
    long ManagedBytes);

/// <summary>
///     <para>在合成器的 GLES 上下文中借用三张 AHB，按槽缓存 <see cref="SKImage" />，不保留画布或租约。</para>
///     <para>Borrows three AHBs in the compositor GLES context, caching <see cref="SKImage" /> per slot without retaining a canvas or lease.</para>
/// </summary>
internal sealed partial class AndroidSkiaVisual : AndroidDirectVisual
{
    private static readonly SKSamplingOptions Nearest = new(SKFilterMode.Nearest);
    private readonly Action<string>? _diagnostic;
    private readonly AndroidEglImage?[] _images = new AndroidEglImage[AndroidCompositionHost.Count];
    private readonly GRBackendTexture?[] _backends = new GRBackendTexture[AndroidCompositionHost.Count];
    private readonly SKImage?[] _skImages = new SKImage[AndroidCompositionHost.Count];
    private readonly int[] _names = new int[AndroidCompositionHost.Count];
    private readonly int[] _counts = new int[AndroidCompositionHost.Count];
    private IGlContext? _owner;
    private nint _display;
    private nint _context;
    private nint _gr;
    private string? _backend;
    private string? _glVersion;
    private long _serial;
    private long _ticks;
    private long _bytes;
    private int _draws;

    /// <summary>
    ///     <para>初始化 Skia 直采视觉对象，可选接收上下文就绪与排空释放的诊断回调。</para>
    ///     <para>Initializes the Skia direct-sampling visual with an optional diagnostic callback for context setup and drain release.</para>
    /// </summary>
    /// <param name="diagnostic">
    ///     <para>仅在上下文首次验证与资源释放时调用的轻量诊断回调；热路径不会触发。</para>
    ///     <para>Lightweight diagnostic callback invoked only on initial context validation and release, never on the hot path.</para>
    /// </param>
    internal AndroidSkiaVisual(Action<string>? diagnostic = null)
    {
        _diagnostic = diagnostic;
    }

    /// <summary>
    ///     <para>获取当前累计的诊断快照。</para>
    ///     <para>Gets the current cumulative diagnostic snapshot.</para>
    /// </summary>
    internal AndroidSkiaDiagnostics Diagnostics => new(
        _backend,
        _glVersion,
        _counts[0],
        _counts[1],
        _counts[2],
        _draws,
        _ticks * 1000.0 / Stopwatch.Frequency,
        _bytes);

    [LibraryImport("libEGL.so")]
    private static partial nint eglGetCurrentDisplay();

    [LibraryImport("libEGL.so")]
    private static partial nint eglGetCurrentContext();

    /// <inheritdoc />
    protected override void Draw(ImmediateDrawingContext context, AndroidDirectFrame frame)
    {
        long start = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var feature = context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) as ISkiaSharpApiLeaseFeature
                      ?? throw new NotSupportedException("Skia lease unavailable");
        using var lease = feature.Lease();
        var gr = lease.GrContext ?? throw new NotSupportedException("CPU canvas");
        if (lease.SkSurface == null || gr.Backend != GRBackend.OpenGL) throw new NotSupportedException("No GL surface");

        int i = frame.Token.SlotIndex;
        if (_serial != frame.Serial)
        {
            using (var platform = lease.TryLeasePlatformGraphicsApi())
            {
                var gl = Validate(platform, gr);
                if (_backends[i] == null) Import(gl, frame, i);
                _images[i]!.Wait(ref frame.Ready);
            }
            if (_skImages[i] == null)
            {
                var skImage = SKImage.FromTexture(gr, _backends[i]!, GRSurfaceOrigin.TopLeft,
                                                  SKColorType.Rgba8888, SKAlphaType.Opaque);
                if (skImage is not { IsTextureBacked: true })
                {
                    skImage?.Dispose();
                    throw new InvalidOperationException("No GPU-backed SKImage");
                }
                _skImages[i] = skImage;
            }
            _serial = frame.Serial;
            _counts[i]++;
        }

        // 旧栅栏只覆盖此前的采样。新绘制开始后若无法再次发出栅栏，须隔离该槽。
        if (frame.Done >= 0) AndroidEglImage.close(frame.Done);
        frame.Done = -1;
        frame.Sampled = true;
        lease.SkCanvas.DrawImage(_skImages[i]!, SKRect.Create((float)EffectiveSize.X, (float)EffectiveSize.Y), Nearest);
        gr.Flush(submit: true, synchronous: false);
        using var after = lease.TryLeasePlatformGraphicsApi();
        _images[i]!.Signal(Validate(after, gr), ref frame.Done);
        _draws++;
        _bytes += GC.GetAllocatedBytesForCurrentThread() - before;
        _ticks += Stopwatch.GetTimestamp() - start;
    }

    /// <summary>
    ///     <para>拒绝在不同 EGL 或 Skia 上下文之间复用已绑定的纹理。</para>
    ///     <para>Prevents reusing bound textures across EGL or Skia contexts.</para>
    /// </summary>
    private GlInterface Validate(ISkiaSharpPlatformGraphicsApiLease? platform, GRContext gr)
    {
        if (platform?.Context is not IGlContext gl || gl.IsLost) throw new NotSupportedException("No live GL lease");
        nint display = eglGetCurrentDisplay(), context = eglGetCurrentContext();
        if (display == 0 || context == 0) throw new InvalidOperationException("No current EGL context");
        if (_owner == null)
        {
            _ = AndroidGl.Validate(gl.GlInterface, gl.Version);
            _owner = gl;
            _display = display;
            _context = context;
            _gr = gr.Handle;
            _backend = gr.Backend.ToString();
            _glVersion = gl.GlInterface.GetString(0x1F02);
            _diagnostic?.Invoke($"Skia backend={_backend} version={_glVersion}");
        }
        if (_display != display || _context != context || _gr != gr.Handle)
            throw new InvalidOperationException("Changed compositor context");
        return gl.GlInterface;
    }

    /// <summary>
    ///     <para>每个槽首次使用时绑定一次，归还帧后保留纹理名称。</para>
    ///     <para>Binds each slot once and keeps its texture name across frame returns.</para>
    /// </summary>
    private void Import(GlInterface gl, AndroidDirectFrame frame, int i)
    {
        using var state = new AndroidGl.DrawState(gl);
        state.Prepare();
        var image = _images[i] = new AndroidEglImage(gl);
        int name = _names[i] = gl.GenTexture();
        if (name == 0) throw new InvalidOperationException("glGenTextures");
        const int texture = 0x0DE1;
        gl.BindTexture(texture, name);
        image.Import(gl, frame.Buffer);
        gl.TexParameteri(texture, 0x2801, 0x2600);
        gl.TexParameteri(texture, 0x2800, 0x2600);
        gl.TexParameteri(texture, 0x2802, 0x812F);
        gl.TexParameteri(texture, 0x2803, 0x812F);
        AndroidGl.Check(gl, "Skia AHB import");
        var info = new GRGlTextureInfo(texture, (uint)name, 0x8058);
        _backends[i] = new GRBackendTexture(frame.Size.Width, frame.Size.Height, false, info);
    }

    /// <inheritdoc />
    protected override void Release()
    {
        try
        {
            if (_owner is { IsLost: false })
            {
                using var current = _owner.EnsureCurrent();
                if (_display != eglGetCurrentDisplay() || _context != eglGetCurrentContext())
                    throw new InvalidOperationException("Wrong context during Skia cleanup");
                DisposeWrappers();
                foreach (int name in _names)
                    if (name != 0) _owner.GlInterface.DeleteTexture(name);
            }
            else
            {
                DisposeWrappers();
            }
        }
        finally
        {
            foreach (var image in _images) image?.Release();
        }
        var d = Diagnostics;
        _diagnostic?.Invoke($"SkiaDrain slots={d.Slot0Draws},{d.Slot1Draws},{d.Slot2Draws} draws={d.Draws} " +
                            $"drawCpuMs={d.DrawCpuMilliseconds:F2} managedBytes={d.ManagedBytes}");
    }

    /// <summary>
    ///     <para>按借用顺序逆序释放 Skia 包装对象。</para>
    ///     <para>Releases Skia wrappers in reverse borrowing order.</para>
    /// </summary>
    private void DisposeWrappers()
    {
        foreach (var skImage in _skImages) skImage?.Dispose();
        foreach (var backend in _backends) backend?.Dispose();
    }
}
