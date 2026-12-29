using Avalonia;
using Avalonia.OpenGL;
using Avalonia.Rendering.Composition;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using System.Runtime.InteropServices;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>持有一代 Android 共享目标及其独立的合成上下文，仅在 UI 线程调用。</para>
///     <para>Owns one Android target generation and its dedicated composition context on the UI thread.</para>
/// </summary>
internal sealed class AndroidCompositionHost(VideoView owner, IAndroidSharedTextureEngine engine, Compositor compositor) : AndroidPresentationHost
{
    internal const int Count = 3;
    private const int Texture = 0x0DE1;
    private const int Framebuffer = 0x8D40;
    private const int Color = 0x8CE0;
    private readonly Task<ICompositionGlContext?> _creation = compositor.TryCreateCompatibleGlContextAsync().AsTask();
    private readonly AndroidEglImage?[] _images = new AndroidEglImage[Count];
    private readonly int[] _textures = new int[Count];
    private readonly ICompositionGlTexture?[] _outputs = new ICompositionGlTexture[Count];
    private static readonly List<AndroidEglImage> RetiredImages = [];
    private long _started = Environment.TickCount64;
    private readonly long[] _retiredAt = new long[Count];
    private readonly Task[] _retiring = [Task.CompletedTask, Task.CompletedTask, Task.CompletedTask];
    private ICompositionGlTextureLease? _pendingLease;
    private nint _writeFence;
    private int _output;
    private Task? _present;
    private VideoFrameStamp? _stamp;
    private bool _redraw;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _visual;
    private ICompositionGlContext? _context;
    private int _program;
    private int _fbo;
    private int _next;
    private long _serial;
    private bool _ownsTarget;

    /// <summary>
    ///     <para>等待兼容上下文，按最新尺寸导入三槽。</para>
    ///     <para>Waits for a compatible context and imports three slots at the latest size.</para>
    /// </summary>
    internal override bool TryAttach(PixelSize size)
    {
        if (!CheckCompletion(_creation, _started, Environment.TickCount64, "EGL context creation")) return false;
        _context = _creation.GetAwaiter().GetResult() ?? throw new NotSupportedException("No compatible EGL context");
        if (!_context.IsValidForInterop) throw new InvalidOperationException("Lost EGL context");
        if (engine.IsSharedTargetAttached || engine is IReadbackRenderEngine { IsReadbackTargetAttached: true })
            throw new InvalidOperationException("Existing presentation target");

        using var current = _context.GlContext.EnsureCurrent();
        RetryImages();
        var gl = _context.GlContext.GlInterface;
        int limit = AndroidGl.Validate(gl, _context.GlContext.Version);
        if (size.Width > limit || size.Height > limit) throw new NotSupportedException($"GL_MAX_TEXTURE_SIZE={limit}");
        using var state = new AndroidGl.DrawState(gl);
        state.Prepare();
        for (int i = 0; i < Count; i++) _images[i] = new AndroidEglImage(gl);
        if (!engine.ProbeAndroidSharedTexture(out var error)) throw new NotSupportedException(error ?? "Missing AHB/SyncFD");
        _ownsTarget = true;
        engine.AttachAndroidSharedTarget(size.Width, size.Height, Count);
        var slots = engine.GetSharedTextureSlots();
        if (slots.Count != Count) throw new InvalidOperationException("Expected three shared buffers");
        AndroidGl.CreateProgram(gl, out _program);
        _fbo = gl.GenFramebuffer();
        if (_fbo == 0) throw new InvalidOperationException("glGenFramebuffers");
        _surface = compositor.CreateDrawingSurface();
        for (int i = 0; i < Count; i++)
        {
            var slot = slots[i];
            if (!slot.IsValid ||
                slot.SlotIndex != i ||
                slot.HandleKind != SharedTextureHandleKind.AHardwareBuffer ||
                slot.Format != SharedTexturePixelFormat.R8G8B8A8UNorm ||
                slot.PixelWidth != size.Width ||
                slot.PixelHeight != size.Height)
                throw new InvalidOperationException($"Invalid AHB slot {i}");

            _textures[i] = gl.GenTexture();
            gl.ActiveTexture(0x84C0);
            gl.BindTexture(Texture, _textures[i]);
            _images[i]!.Import(gl, slot.TextureHandle);
            gl.TexParameteri(Texture, 0x2801, 0x2600);
            gl.TexParameteri(Texture, 0x2800, 0x2600);
            gl.TexParameteri(Texture, 0x2802, 0x812F);
            gl.TexParameteri(Texture, 0x2803, 0x812F);
            gl.BindTexture(Texture, 0);
            AndroidGl.Check(gl, "AHB import");
            _outputs[i] = _context.CreateTexture(_surface, size);
        }
        _visual = compositor.CreateSurfaceVisual();
        _visual.Surface = _surface;
        Size = size;
        return true;
    }

    /// <summary>
    ///     <para>先检查上轮合成结果和可写纹理，避免占用无法消费的源槽。</para>
    ///     <para>Checks presentation results and writable textures before reserving an input slot.</para>
    /// </summary>
    internal override int FindOutput()
    {
        if (!_context!.IsValidForInterop || !ReferenceEquals(compositor, ElementComposition.GetElementVisual(owner)?.Compositor))
            throw new InvalidOperationException("Lost EGL compositor");
        _visual!.Size = new Vector(owner.Bounds.Width, owner.Bounds.Height);
        int result = -1;
        for (int offset = 0; offset < Count; offset++)
        {
            int i = (_next + offset) % Count;
            if (_retiring[i] is { IsCompletedSuccessfully: false } retirement)
            {
                if (!CheckCompletion(retirement, _retiredAt[i], Environment.TickCount64, "GL texture disposal")) continue;
                retirement.GetAwaiter().GetResult();
            }
            if (result < 0 && (_outputs[i]?.IsReadyForDraw ?? true)) result = i;
        }
        return result;
    }

    /// <summary>
    ///     <para>领取并归还输入，保留输出租约直至写入完成。</para>
    ///     <para>Returns the input and retains the output lease until writes complete.</para>
    /// </summary>
    internal override void Present(SharedTextureFrameToken token, int output, bool redraw, ref long draws)
    {
        if (!engine.TryTakeAndroidFence(token, out long serial, out int ready))
            throw new InvalidOperationException("TryTakeAndroidFence");
        int done = -1;
        bool sampled = false;
        try
        {
            if ((uint)token.SlotIndex >= Count || serial <= _serial)
                throw new InvalidOperationException("Invalid Android frame serial");
            _serial = serial;
            using var current = _context!.GlContext.EnsureCurrent();
            var gl = _context.GlContext.GlInterface;
            using var state = new AndroidGl.DrawState(gl);
            state.Prepare();
            _outputs[output] ??= _context.CreateTexture(_surface!, Size!.Value);
            _pendingLease = _outputs[output]!.BeginDraw();
            _output = output;
            var lease = _pendingLease;
            var info = lease.TextureInfo;
            gl.BindFramebuffer(Framebuffer, _fbo);
            gl.FramebufferTexture2D(Framebuffer, Color, info.Target, info.TextureId, 0);
            try
            {
                if (gl.CheckFramebufferStatus(Framebuffer) != 0x8CD5) throw new InvalidOperationException("Incomplete FBO");
                var image = _images[token.SlotIndex]!;
                image.Wait(ref ready);
                gl.Viewport(0, 0, Size!.Value.Width, Size.Value.Height);
                gl.ActiveTexture(0x84C0);
                gl.BindTexture(Texture, _textures[token.SlotIndex]);
                gl.UseProgram(_program);
                sampled = true;
                gl.DrawArrays(4, 0, 3);
                image.Signal(gl, ref done);
                AndroidGl.Check(gl, "GLES draw");
                draws++;
            }
            finally
            {
                gl.FramebufferTexture2D(Framebuffer, Color, info.Target, 0, 0);
            }
            AndroidGl.Check(gl, "FBO detach");
            _stamp = owner.PendingFrame;
            _redraw = redraw;
            _started = Environment.TickCount64;
            // 输入 AHB 的消费栅栏属于 Vulkan。另建写栅栏，确认输出可见后才允许合成器复制。
            _writeFence = glFenceSync(0x9117, 0);
            if (_writeFence == 0) throw new InvalidOperationException("glFenceSync");
            gl.Flush();
            AndroidGl.Check(gl, "Output fence");
            _next = (output + 1) % Count;
        }
        finally
        {
            if (ready >= 0) AndroidEglImage.close(ready);
            engine.ReturnAndroidFrame(token, serial, sampled, done);
        }
    }

    /// <summary>
    ///     <para>仅在合成器完成本帧快照后确认交付，不同步等待渲染线程。</para>
    ///     <para>Confirms delivery after the compositor snapshots this frame without blocking the render thread.</para>
    /// </summary>
    internal override bool Poll(out bool delivered, out bool redraw)
    {
        delivered = redraw = false;
        if (_pendingLease is { } lease)
        {
            if (!_context!.IsValidForInterop) throw new InvalidOperationException("Lost EGL context");
            using var current = _context.GlContext.EnsureCurrent();
            uint status = glClientWaitSync(_writeFence, 0, 0);
            if (status == 0x911B)
            {
                if (Environment.TickCount64 - _started >= 2000) throw new TimeoutException("Output fence timed out");
                return false;
            }
            if (status is not (0x911A or 0x911C)) throw new InvalidOperationException("glClientWaitSync");
            glDeleteSync(_writeFence);
            _writeFence = 0;
            _present = lease.PresentAsync();
            _pendingLease = null;
            if (!Presented) ElementComposition.SetElementChildVisual(owner, _visual);
        }
        if (_present is not { } present) return true;
        if (!CheckCompletion(present, _started, Environment.TickCount64, "PresentAsync")) return false;
        _present = null;
        present.GetAwaiter().GetResult();
        // 快照任务只证明复制命令已提交。删除旧纹理由驱动保留在途存储，绝不重新写入同一对象。
        _retiredAt[_output] = Environment.TickCount64;
        _retiring[_output] = _outputs[_output]!.DisposeAsync().AsTask();
        _outputs[_output] = null;
        Presented = true;
        if (owner.PendingFrame != _stamp) return true;
        redraw = _redraw;
        delivered = !redraw;
        return true;
    }

    /// <summary>
    ///     <para>仅重试旧 EGLImage 自己持有的缓冲引用，不再访问旧引擎。</para>
    ///     <para>Retries only buffer references owned by retired EGL images without accessing the old engine.</para>
    /// </summary>
    private static void RetryImages()
    {
        lock (RetiredImages)
        {
            for (int i = RetiredImages.Count - 1; i >= 0; i--)
            {
                try { RetiredImages[i].Release(); }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceError(ex.ToString());
                    continue;
                }
                RetiredImages.RemoveAt(i);
            }
        }
    }

    /// <summary>
    ///     <para>撤下视觉对象，释放本代资源。回退时由控件跟踪输出清理。</para>
    ///     <para>Removes the visual and releases this generation. The view tracks output cleanup during fallback.</para>
    /// </summary>
    internal override async Task DrainAsync(bool fallback)
    {
        Exception? failure = null;
        try
        {
            if (_visual is not null && ReferenceEquals(ElementComposition.GetElementChildVisual(owner), _visual))
                ElementComposition.SetElementChildVisual(owner, null);
            if (_visual is not null) _visual.Surface = null;
            _ = compositor.RequestCommitAsync();
            if (_context is { IsValidForInterop: true, GlContext: { IsLost: false } context })
            {
                using var current = context.EnsureCurrent();
                _pendingLease?.Dispose();
                _pendingLease = null;
                if (_writeFence != 0) glDeleteSync(_writeFence);
                _writeFence = 0;
                var gl = context.GlInterface;
                foreach (int texture in _textures)
                    if (texture != 0) gl.DeleteTexture(texture);
                if (_program != 0) gl.DeleteProgram(_program);
                if (_fbo != 0) gl.DeleteFramebuffer(_fbo);
            }
        }
        catch (Exception ex) { failure = ex; }

        foreach (var image in _images)
        {
            if (image is null) continue;
            try { image.Release(); }
            catch (Exception ex)
            {
                lock (RetiredImages) RetiredImages.Add(image);
                System.Diagnostics.Trace.TraceError(ex.ToString());
            }
        }
        try { _surface?.Dispose(); }
        catch (Exception ex) { failure ??= ex; }
        // 合成输出是独立的 GL 纹理。后台挂起时由原上下文继续回收，输入槽仍须完成双向同步。
        Task cleanup = DisposeOutputsAsync(_creation);
        // 回读只依赖引擎分离，最终解绑仍须确认独立的合成器资源已释放。
        if (fallback) owner.TrackAndroidCleanup(cleanup);
        else
        {
            try { await cleanup; }
            catch (Exception ex) { failure ??= ex; }
        }
        if (_ownsTarget && engine.IsSharedTargetAttached) await engine.DetachSharedTargetAsync();
        RetryImages();
        if (failure is not null) throw new InvalidOperationException("Android composition cleanup failed", failure);
    }

    /// <summary>
    ///     <para>上下文负责依次释放所属输出纹理，包括尚未完成导入的纹理。</para>
    ///     <para>The context disposes its output textures in order, including pending imports.</para>
    /// </summary>
    private async Task DisposeOutputsAsync(Task<ICompositionGlContext?> creation)
    {
        ICompositionGlContext? context;
        try { context = await creation; }
        catch { return; }
        try
        {
            await Task.WhenAll(_retiring);
        }
        finally
        {
            if (context is not null) await context.DisposeAsync();
        }
    }

    /// <summary>
    ///     <para>轮询异步操作，超过两秒仍未完成时触发回退。</para>
    ///     <para>Polls an operation and triggers fallback if still pending after two seconds.</para>
    /// </summary>
    internal static bool CheckCompletion(Task operation, long started, long now, string stage)
    {
        if (operation.IsCompleted) return true;
        if (now - started < 2000) return false;
        throw new TimeoutException($"{stage} timed out");
    }

    /// <summary>
    ///     <para>插入输出写入栅栏。</para>
    ///     <para>Inserts an output write fence.</para>
    /// </summary>
    [DllImport("libGLESv3.so")]
    private static extern nint glFenceSync(uint condition, uint flags);

    /// <summary>
    ///     <para>查询栅栏状态。</para>
    ///     <para>Queries fence status.</para>
    /// </summary>
    [DllImport("libGLESv3.so")]
    private static extern uint glClientWaitSync(nint sync, uint flags, ulong timeout);

    /// <summary>
    ///     <para>释放栅栏。</para>
    ///     <para>Releases a fence.</para>
    /// </summary>
    [DllImport("libGLESv3.so")]
    private static extern void glDeleteSync(nint sync);
}
