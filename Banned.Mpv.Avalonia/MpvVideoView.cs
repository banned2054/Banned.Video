using Avalonia.Controls;
using Banned.Mpv.Core;

namespace Banned.Mpv.Avalonia;

/// <summary>
///     <para>基于 <see cref="NativeControlHost" /> 的 Avalonia 视频渲染宿主控件，负责向底层渲染引擎桥接原生表面与物理像素尺寸。</para>
///     <para>Avalonia video rendering host control based on <see cref="NativeControlHost" />, bridging native surfaces and physical pixel dimensions to the underlying render engine.</para>
/// </summary>
public sealed class MpvVideoView : NativeControlHost
{
    /// <summary>
    ///     <para>获取或设置绑定的视频渲染引擎实例。</para>
    ///     <para>Gets or sets the bound video rendering engine instance.</para>
    /// </summary>
    public IVideoRenderEngine? Engine { get; set; }
}
