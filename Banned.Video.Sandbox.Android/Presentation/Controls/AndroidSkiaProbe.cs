#if ANDROID_SKIA_PROBE
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.OpenGL;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Services;
using SkiaSharp;
using System;
using System.Runtime.InteropServices;

namespace Banned.Video.Sandbox.Android.Presentation.Controls;

/// <summary>
///     <para>在实际合成画布内验证单槽 AHB 直采，不创建另一个 GL 上下文。</para>
///     <para>Tests direct single-slot AHB sampling on the actual compositor canvas without a second GL context.</para>
/// </summary>
internal sealed class AndroidSkiaProbe(IVideoRenderEngine engine, Action<string> log) : Control
{
    private readonly AndroidProbeSession _session = new(engine, log);
    private CompositionCustomVisual? _visual;

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loaded += Start;
    }

    /// <summary>
    ///     <para>布局确定后向合成线程交接固定尺寸。</para>
    ///     <para>Transfers a fixed size to the compositor after layout.</para>
    /// </summary>
    private void Start(object? sender, EventArgs args)
    {
        Loaded -= Start;
        try
        {
            var compositor = ElementComposition.GetElementVisual(this)!.Compositor;
            var pixels = PixelSize.FromSize(Bounds.Size, TopLevel.GetTopLevel(this)!.RenderScaling);
            _visual = compositor.CreateCustomVisual(new Handler(_session, pixels, log));
            _visual.Size = new Vector(Bounds.Width, Bounds.Height);
            ElementComposition.SetElementChildVisual(this, _visual);
        }
        catch (Exception ex)
        {
            _session.Fail(ex);
            _session.Release(null);
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loaded -= Start;
        if (_visual == null) _session.Release(null);
        else _visual.SendHandlerMessage(_session);
        ElementComposition.SetElementChildVisual(this, null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    ///     <para>按一次绘制一次归还的规则验证合成命令流。</para>
    ///     <para>Verifies the compositor command stream with one return per draw.</para>
    /// </summary>
    private sealed class Handler(AndroidProbeSession session, PixelSize pixels, Action<string> report) : CompositionCustomVisualHandler
    {
        private nint _display;
        private nint _context;
        private nint _gr;
        private static readonly ImmutableSolidColorBrush Overlay = new(Color.FromArgb(128, 255, 255, 255));
        private IGlContext? _owner;
        private bool _ready;
        private bool _stopped;

        [DllImport("libEGL.so")]
        private static extern nint eglGetCurrentDisplay();

        [DllImport("libEGL.so")]
        private static extern nint eglGetCurrentContext();

        [DllImport("libGLESv3.so")]
        private static extern void glGetIntegerv(int name, out Viewport viewport);

        /// <summary>
        ///     <para>当前 GLES 视口的物理像素区域。</para>
        ///     <para>Physical pixel bounds of the current GLES viewport.</para>
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Viewport(int X, int Y, int Width, int Height);

        /// <inheritdoc />
        public override void OnAnimationFrameUpdate()
        {
            if (!_stopped) Invalidate();
        }

        /// <inheritdoc />
        public override void OnMessage(object message)
        {
            if (ReferenceEquals(message, session)) Stop();
        }

        /// <inheritdoc />
        public override void OnRender(ImmediateDrawingContext drawingContext)
        {
            if (_stopped) return;
            try
            {
                var feature = drawingContext.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) as ISkiaSharpApiLeaseFeature
                              ?? throw new NotSupportedException("Skia lease unavailable");
                if (Draw(feature, out var bounds))
                {
                    // 半透明白色覆盖第一条的左侧，裁剪外的颜色应保持不变。
                    double width = EffectiveSize.X / 10;
                    using (drawingContext.PushClip(new Rect(0, 0, width * 0.4, EffectiveSize.Y)))
                        drawingContext.FillRectangle(Overlay, new Rect(0, 0, width, EffectiveSize.Y));

                    Capture(feature, bounds);
                }

                if (session.Complete) Stop();
                else RegisterForNextAnimationFrameUpdate();
            }
            catch (Exception ex)
            {
                session.Fail(ex);
                Stop();
            }
        }

        /// <summary>
        ///     <para>分开平台与画布租约，提交最后一次采样后发出消费栅栏。</para>
        ///     <para>Separates platform and canvas leases and fences the last submitted sample.</para>
        /// </summary>
        private bool Draw(ISkiaSharpApiLeaseFeature feature, out SKRect bounds)
        {
            bounds = default;
            using var lease = feature.Lease();
            var gr = lease.GrContext ?? throw new NotSupportedException("CPU canvas");
            if (lease.SkSurface == null || gr.Backend != GRBackend.OpenGL) throw new NotSupportedException("No GL surface");
            try
            {
                int texture;
                using (var platform = lease.TryLeasePlatformGraphicsApi())
                {
                    var context = Validate(platform, gr);
                    var gl = context.GlInterface;
                    if (_owner == null)
                    {
                        _owner = context;
                        using var state = new AndroidGl.DrawState(gl);
                        state.Prepare();
                        session.Initialize(gl, context.Version);
                        gl.GetIntegerv(0x8CA6, out int target);
                        session.Prepare(gl, target, pixels);
                    }
                    if (!session.TryAcquire(out texture)) return false;
                }

                // SKImage 表示不可变内容，借用期仅限本次 Vulkan 写入对应的帧。
                var info = new GRGlTextureInfo(0x0DE1, (uint)texture, 0x8058);
                using (var backend = new GRBackendTexture(pixels.Width, pixels.Height, false, info))
                using (var image = SKImage.FromTexture(gr, backend, GRSurfaceOrigin.TopLeft, SKColorType.Rgba8888, SKAlphaType.Opaque))
                {
                    if (image is not { IsTextureBacked: true }) throw new InvalidOperationException("No GPU-backed SKImage");
                    if (!_ready)
                    {
                        report($"SKIA_READY thread={Environment.CurrentManagedThreadId} backend={gr.Backend} texture={texture}");
                        _ready = true;
                    }

                    var canvas = lease.SkCanvas;
                    var rect = SKRect.Create((float)EffectiveSize.X, (float)EffectiveSize.Y);
                    bounds = canvas.TotalMatrix.MapRect(rect);
                    canvas.DrawImage(image, rect, new SKSamplingOptions(SKFilterMode.Nearest));
                    gr.Flush(submit: true, synchronous: false);
                }

                using var after = lease.TryLeasePlatformGraphicsApi();
                session.Signal(Validate(after, gr).GlInterface);
                return true;
            }
            finally
            {
                session.Abort();
            }
        }

        /// <summary>
        ///     <para>在 Avalonia 绘制裁剪叠加层后采集实际画布的分区扫描线。</para>
        ///     <para>Captures scanlines from the real canvas after Avalonia draws the clipped overlay.</para>
        /// </summary>
        private void Capture(ISkiaSharpApiLeaseFeature feature, SKRect bounds)
        {
            using var lease = feature.Lease();
            var gr = lease.GrContext ?? throw new NotSupportedException("Lost GPU canvas");
            using var platform = lease.TryLeasePlatformGraphicsApi();
            var api = Validate(platform, gr).GlInterface;
            using var capture = new AndroidGl.DrawState(api);
            capture.Prepare();
            api.GetIntegerv(0x8CA6, out int fb);
            glGetIntegerv(0x0BA2, out var viewport);
            int left = (int)MathF.Round(bounds.Left);
            int bottom = viewport.Height - (int)MathF.Round(bounds.Bottom);
            if (left < 0 ||
                bottom < 0 ||
                left + pixels.Width > viewport.Width ||
                bottom + pixels.Height > viewport.Height)
                throw new InvalidOperationException($"Out of bounds {bounds} viewport={viewport}");
            api.BindFramebuffer(0x8D40, fb);
            session.Capture(api, fb, viewport.X + left, viewport.Y + bottom, overlay: true);
        }

        /// <summary>
        ///     <para>拒绝在不同 EGL 或 Skia 上下文上复用纹理名称。</para>
        ///     <para>Rejects texture name reuse across EGL or Skia contexts.</para>
        /// </summary>
        private IGlContext Validate(ISkiaSharpPlatformGraphicsApiLease? platform, GRContext gr)
        {
            if (platform?.Context is not IGlContext gl || gl.IsLost) throw new NotSupportedException("No live GL lease");
            nint display = eglGetCurrentDisplay(), context = eglGetCurrentContext();
            if (display == 0 || context == 0) throw new InvalidOperationException("No current EGL context");
            if (_context == 0)
            {
                _display = display;
                _context = context;
                _gr = gr.Handle;
            }
            if (_display != display || _context != context || _gr != gr.Handle)
                throw new InvalidOperationException("Compositor context changed");
            return gl;
        }

        /// <summary>
        ///     <para>在合成线程串行排空，失去所属上下文时不再操作 GL 名称。</para>
        ///     <para>Drains serially on the compositor thread and skips GL names if their context was lost.</para>
        /// </summary>
        private void Stop()
        {
            if (_stopped) return;
            _stopped = true;
            try
            {
                if (_owner is { IsLost: false })
                {
                    using var current = _owner.EnsureCurrent();
                    if (_display == eglGetCurrentDisplay() && _context == eglGetCurrentContext())
                    {
                        session.Release(_owner.GlInterface);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                session.Fail(ex);
            }
            session.Release(null);
        }
    }
}
#endif
