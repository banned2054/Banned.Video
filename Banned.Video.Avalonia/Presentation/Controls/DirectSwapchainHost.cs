using Avalonia.Controls;
using Avalonia.Platform;
using System.Runtime.InteropServices;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>直出交换链模式的原生子控件宿主：只负责创建与跟踪 Win32 子窗口句柄，并在窗口销毁前通知所属 <see cref="VideoView" />。</para>
///     <para>Native child control host for the direct swapchain mode; it only creates and tracks the Win32 child window handle and notifies the owning <see cref="VideoView" /> before the window is destroyed.</para>
/// </summary>
/// <remarks>
///     <para>
///         渲染节拍、DPI 换算与帧统计全部由 <see cref="VideoView" /> 负责，本类型不参与测量与渲染决策，
///         因此可以随呈现模式切换整体加入或移出视觉树。
///     </para>
///     <para>
///         Frame pacing, DPI conversion, and frame accounting all belong to <see cref="VideoView" />; this type makes no measurement or
///         rendering decisions, so it can be attached to or removed from the visual tree as a whole when the presentation mode changes.
///     </para>
/// </remarks>
internal sealed class DirectSwapchainHost : NativeControlHost
{
    /// <summary>
    ///     <para>获取当前原生子窗口句柄；尚未创建时为 <see cref="nint.Zero" />。</para>
    ///     <para>Gets the current native child window handle, or <see cref="nint.Zero" /> while no window exists.</para>
    /// </summary>
    internal nint Hwnd { get; private set; }

    /// <summary>
    ///     <para>获取创建原生表面时使用的模块实例句柄（<c>HINSTANCE</c>）。</para>
    ///     <para>Gets the module instance handle (<c>HINSTANCE</c>) used when creating the native surface.</para>
    /// </summary>
    internal nint HInstance { get; private set; }

    /// <summary>
    ///     <para>获取当前是否存在有效的原生子窗口句柄。</para>
    ///     <para>Gets whether a valid native child window handle currently exists.</para>
    /// </summary>
    internal bool HasHandle => Hwnd != nint.Zero;

    /// <summary>
    ///     <para>获取或设置原生子窗口销毁前的通知回调；由所有者在构造时赋值一次，帧热路径不再产生委托分配。</para>
    ///     <para>Gets or sets the callback raised before the native child window is destroyed; the owner assigns it once at construction so the frame hot path allocates no delegates.</para>
    /// </summary>
    internal Action? HandleDestroyed { get; set; }

    /// <summary>
    ///     <para>创建原生子窗口并缓存句柄与模块实例。</para>
    ///     <para>Creates the native child window and caches its handle together with the module instance.</para>
    /// </summary>
    /// <param name="parent">
    ///     <para>宿主父级平台句柄。</para>
    ///     <para>The host parent platform handle.</para>
    /// </param>
    /// <returns>
    ///     <para>原生子窗口的平台句柄。</para>
    ///     <para>The platform handle of the native child window.</para>
    /// </returns>
    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        IPlatformHandle control = base.CreateNativeControlCore(parent);
        Hwnd      = control.Handle;
        HInstance = GetModuleHandle(nint.Zero);
        return control;
    }

    /// <summary>
    ///     <para>先清空缓存的句柄状态并通知所有者分离呈现表面，再销毁原生子窗口：图形后端持有的表面依赖该句柄，必须在句柄失效前释放。</para>
    ///     <para>Clears the cached handle state and notifies the owner to detach the presentation surface before destroying the native child window, because the graphics backend surface depends on that handle and must be released while it is still valid.</para>
    /// </summary>
    /// <param name="control">
    ///     <para>即将销毁的原生控件句柄。</para>
    ///     <para>The native control handle being destroyed.</para>
    /// </param>
    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Hwnd      = nint.Zero;
        HInstance = nint.Zero;
        HandleDestroyed?.Invoke();
        base.DestroyNativeControlCore(control);
    }

    // LibraryImport 需要项目级 AllowUnsafeBlocks，而 unsafe 只允许出现在 Vulkan 互操作层，故此小内核调用使用 DllImport。
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", ExactSpelling = true)]
    private static extern nint GetModuleHandle(nint moduleName);
}