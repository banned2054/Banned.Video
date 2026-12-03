namespace Banned.Video.Core.Models;

/// <summary>
///     <para>原生窗口或图层表面的平台句柄类型。</para>
///     <para>Platform handle kind for a native window or layer surface.</para>
/// </summary>
public enum NativeSurfaceKind
{
    /// <summary>
    ///     <para>无效或未指定的表面句柄。</para>
    ///     <para>Invalid or unspecified surface handle.</para>
    /// </summary>
    None = 0,

    /// <summary>
    ///     <para>Windows Win32 表面（<c>HWND</c> + <c>HINSTANCE</c>）。</para>
    ///     <para>Windows Win32 surface (<c>HWND</c> + <c>HINSTANCE</c>).</para>
    /// </summary>
    Win32 = 1,

    /// <summary>
    ///     <para>Linux X11 / Xlib 表面（<c>Display*</c> + <c>Window</c>）。</para>
    ///     <para>Linux X11 / Xlib surface (<c>Display*</c> + <c>Window</c>).</para>
    /// </summary>
    Xlib = 2,

    /// <summary>
    ///     <para>Linux Wayland 表面（<c>wl_display*</c> + <c>wl_surface*</c>）。</para>
    ///     <para>Linux Wayland surface (<c>wl_display*</c> + <c>wl_surface*</c>).</para>
    /// </summary>
    Wayland = 3,

    /// <summary>
    ///     <para>Android 原生窗口（<c>ANativeWindow*</c>）。</para>
    ///     <para>Android native window (<c>ANativeWindow*</c>).</para>
    /// </summary>
    Android = 4,

    /// <summary>
    ///     <para>macOS / iOS Metal 图层（<c>CAMetalLayer*</c>）。</para>
    ///     <para>macOS / iOS Metal layer (<c>CAMetalLayer*</c>).</para>
    /// </summary>
    MetalLayer = 5,
}

/// <summary>
///     <para>零 UI 依赖的跨平台原生渲染表面句柄描述，用于解耦 UI 宿主层与 GPU 渲染后端。</para>
///     <para>UI-agnostic cross-platform native rendering surface handle used to decouple UI hosts from GPU rendering backends.</para>
/// </summary>
/// <param name="Kind">
///     <para>原生表面类型。</para>
///     <para>Native surface kind.</para>
/// </param>
/// <param name="PrimaryHandle">
///     <para>主句柄（如 Win32 <c>HWND</c>、Xlib <c>Display*</c>、Wayland <c>wl_display*</c>、Android <c>ANativeWindow*</c>、Apple <c>CAMetalLayer*</c>）。</para>
///     <para>Primary handle (such as Win32 <c>HWND</c>, Xlib <c>Display*</c>, Wayland <c>wl_display*</c>, Android <c>ANativeWindow*</c>, or Apple <c>CAMetalLayer*</c>).</para>
/// </param>
/// <param name="SecondaryHandle">
///     <para>次句柄（如 Win32 <c>HINSTANCE</c>、Xlib <c>Window</c>、Wayland <c>wl_surface*</c>；不需要时为 <see cref="nint.Zero" />）。</para>
///     <para>Secondary handle (such as Win32 <c>HINSTANCE</c>, Xlib <c>Window</c>, or Wayland <c>wl_surface*</c>; <see cref="nint.Zero" /> when unused).</para>
/// </param>
public readonly record struct NativeSurfaceHandle(
    NativeSurfaceKind Kind,
    nint              PrimaryHandle,
    nint              SecondaryHandle = 0)
{
    /// <summary>
    ///     <para>获取该句柄是否满足对应平台所需的非空原生句柄约束。</para>
    ///     <para>Gets whether this handle satisfies the non-zero native handle requirements for its platform kind.</para>
    /// </summary>
    public bool IsValid => Kind switch
    {
        NativeSurfaceKind.Win32      => PrimaryHandle != nint.Zero,
        NativeSurfaceKind.Xlib       => PrimaryHandle != nint.Zero && SecondaryHandle != nint.Zero,
        NativeSurfaceKind.Wayland    => PrimaryHandle != nint.Zero && SecondaryHandle != nint.Zero,
        NativeSurfaceKind.Android    => PrimaryHandle != nint.Zero,
        NativeSurfaceKind.MetalLayer => PrimaryHandle != nint.Zero,
        _                            => false,
    };

    /// <summary>
    ///     <para>创建 Win32 原生表面句柄。</para>
    ///     <para>Creates a Win32 native surface handle.</para>
    /// </summary>
    /// <param name="hwnd">
    ///     <para>窗口句柄（<c>HWND</c>）。</para>
    ///     <para>Window handle (<c>HWND</c>).</para>
    /// </param>
    /// <param name="hInstance">
    ///     <para>可选的模块实例句柄（<c>HINSTANCE</c>）。</para>
    ///     <para>Optional module instance handle (<c>HINSTANCE</c>).</para>
    /// </param>
    /// <returns>
    ///     <para>构造完成的 Win32 表面句柄。</para>
    ///     <para>The constructed Win32 surface handle.</para>
    /// </returns>
    public static NativeSurfaceHandle FromWin32(nint hwnd, nint hInstance = 0) =>
        new(NativeSurfaceKind.Win32, hwnd, hInstance);

    /// <summary>
    ///     <para>创建 Linux Xlib 原生表面句柄。</para>
    ///     <para>Creates a Linux Xlib native surface handle.</para>
    /// </summary>
    /// <param name="display">
    ///     <para>X11 <c>Display*</c> 指针。</para>
    ///     <para>X11 <c>Display*</c> pointer.</para>
    /// </param>
    /// <param name="window">
    ///     <para>X11 <c>Window</c> 标识符。</para>
    ///     <para>X11 <c>Window</c> identifier.</para>
    /// </param>
    /// <returns>
    ///     <para>构造完成的 Xlib 表面句柄。</para>
    ///     <para>The constructed Xlib surface handle.</para>
    /// </returns>
    public static NativeSurfaceHandle FromXlib(nint display, nint window) =>
        new(NativeSurfaceKind.Xlib, display, window);

    /// <summary>
    ///     <para>创建 Linux Wayland 原生表面句柄。</para>
    ///     <para>Creates a Linux Wayland native surface handle.</para>
    /// </summary>
    /// <param name="display">
    ///     <para><c>wl_display*</c> 指针。</para>
    ///     <para><c>wl_display*</c> pointer.</para>
    /// </param>
    /// <param name="surface">
    ///     <para><c>wl_surface*</c> 指针。</para>
    ///     <para><c>wl_surface*</c> pointer.</para>
    /// </param>
    /// <returns>
    ///     <para>构造完成的 Wayland 表面句柄。</para>
    ///     <para>The constructed Wayland surface handle.</para>
    /// </returns>
    public static NativeSurfaceHandle FromWayland(nint display, nint surface) =>
        new(NativeSurfaceKind.Wayland, display, surface);

    /// <summary>
    ///     <para>创建 Android 原生窗口句柄。</para>
    ///     <para>Creates an Android native window handle.</para>
    /// </summary>
    /// <param name="nativeWindow">
    ///     <para><c>ANativeWindow*</c> 指针。</para>
    ///     <para><c>ANativeWindow*</c> pointer.</para>
    /// </param>
    /// <returns>
    ///     <para>构造完成的 Android 表面句柄。</para>
    ///     <para>The constructed Android surface handle.</para>
    /// </returns>
    public static NativeSurfaceHandle FromAndroid(nint nativeWindow) =>
        new(NativeSurfaceKind.Android, nativeWindow);

    /// <summary>
    ///     <para>创建 macOS / iOS <c>CAMetalLayer</c> 表面句柄。</para>
    ///     <para>Creates a macOS / iOS <c>CAMetalLayer</c> surface handle.</para>
    /// </summary>
    /// <param name="metalLayer">
    ///     <para><c>CAMetalLayer*</c> 指针。</para>
    ///     <para><c>CAMetalLayer*</c> pointer.</para>
    /// </param>
    /// <returns>
    ///     <para>构造完成的 Metal 图层句柄。</para>
    ///     <para>The constructed Metal layer handle.</para>
    /// </returns>
    public static NativeSurfaceHandle FromMetalLayer(nint metalLayer) =>
        new(NativeSurfaceKind.MetalLayer, metalLayer);
}
