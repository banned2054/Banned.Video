using Avalonia;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Core.Services;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>在独立 GL 上下文中验证动态色块或单槽双向交接，接管传入引擎。</para>
///     <para>Owns the supplied engine and tests dynamic clears or single-slot exchange in a dedicated GL context.</para>
/// </summary>
internal sealed class AndroidSharedTextureProbe(IVideoRenderEngine? engine, Action<string> log) : OpenGlControlBase
{
    private readonly AndroidProbeSession _session = new(engine, log);
    private bool _stopped;

    /// <inheritdoc />
    protected override void OnOpenGlInit(GlInterface gl)
    {
        try
        {
            _session.Initialize(gl, GlVersion);
        }
        catch (Exception ex)
        {
            _stopped = true;
            _session.Fail(ex);
        }
    }

    /// <inheritdoc />
    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_stopped) return;
        try
        {
            double scale = TopLevel.GetTopLevel(this)!.RenderScaling;
            var size = new PixelSize(Math.Max(1, (int)(Bounds.Width * scale)), Math.Max(1, (int)(Bounds.Height * scale)));
            _session.DrawGl(gl, fb, size);
            _stopped = _session.Complete;
            if (!_stopped) RequestNextFrameRendering();
        }
        catch (Exception ex)
        {
            _stopped = true;
            _session.Fail(ex);
        }
    }

    /// <inheritdoc />
    protected override void OnOpenGlLost()
    {
        _session.Fail(new InvalidOperationException("GL context lost"));
        Release(null);
    }

    /// <inheritdoc />
    protected override void OnOpenGlDeinit(GlInterface gl) => Release(gl);

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Release(null);
    }

    /// <summary>
    ///     <para>停止调度并交还本轮资源。</para>
    ///     <para>Stops scheduling and returns the session resources.</para>
    /// </summary>
    private void Release(GlInterface? gl)
    {
        _stopped = true;
        _session.Release(gl);
    }
}
