using Avalonia.OpenGL;
using System.Runtime.InteropServices;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>在当前 EGL 显示连接上导入一个借用的 Android 缓冲区并交接原生栅栏。</para>
///     <para>Imports a borrowed Android buffer and exchanges native fences on the current EGL display.</para>
/// </summary>
internal sealed class AndroidEglImage
{
    private const int NativeFence = 0x3144;
    private const int NativeFenceFd = 0x3145;
    private const int None = 0x3038;

    private delegate nint ClientBuffer(nint buffer);
    private delegate nint CreateImage(nint display, nint context, int target, nint buffer, nint attributes);
    private delegate int Destroy(nint display, nint handle);
    private delegate nint CreateSync(nint display, int type, in FenceAttributes attributes);
    private delegate int WaitSync(nint display, nint sync, int flags);
    private delegate int Duplicate(nint display, nint sync);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FenceAttributes(int Key, int Value, int End);

    private readonly nint _display = eglGetCurrentDisplay();
    private readonly Destroy _destroyImage = Resolve<Destroy>("eglDestroyImageKHR");
    private readonly CreateSync _createSync = Resolve<CreateSync>("eglCreateSyncKHR");
    private readonly Destroy _destroySync = Resolve<Destroy>("eglDestroySyncKHR");
    private readonly WaitSync _waitSync = Resolve<WaitSync>("eglWaitSyncKHR");
    private readonly Duplicate _duplicate = Resolve<Duplicate>("eglDupNativeFenceFDANDROID");
    private nint _image;

    /// <summary>
    ///     <para>检查当前上下文所需的扩展和入口。</para>
    ///     <para>Checks required extensions and entry points for the current context.</para>
    /// </summary>
    internal AndroidEglImage(GlInterface gl)
    {
        if (_display == 0) throw Failure("eglGetCurrentDisplay");
        string extensions = " " + Marshal.PtrToStringAnsi(eglQueryString(_display, 0x3055)) + " ";
        foreach (string name in new[] { "EGL_ANDROID_get_native_client_buffer", "EGL_ANDROID_image_native_buffer",
                                        "EGL_KHR_image_base", "EGL_KHR_fence_sync", "EGL_KHR_wait_sync" })
            if (!extensions.Contains($" {name} ", StringComparison.Ordinal)) throw new NotSupportedException(name);

        if (!extensions.Contains(" EGL_ANDROID_native_fence_sync ", StringComparison.Ordinal))
            ProbeNativeFenceSync(gl);

        if (!gl.IsEGLImageTargetTexture2DOESAvailable || !gl.GetExtensions().Contains("GL_OES_EGL_image"))
            throw new NotSupportedException("GL_OES_EGL_image");
    }

    /// <summary>
    ///     <para>当扩展字符串未列出原生栅栏时，通过一次真实创建与导出验证驱动支持。</para>
    ///     <para>Verifies native fence sync with a real create-and-dup probe when omitted from the extension string.</para>
    /// </summary>
    private void ProbeNativeFenceSync(GlInterface gl)
    {
        var attributes = new FenceAttributes(NativeFenceFd, -1, None);
        nint sync = _createSync(_display, NativeFence, in attributes);
        if (sync == 0) throw new NotSupportedException($"EGL_ANDROID_native_fence_sync (create=0x{eglGetError():X})");
        int fd = -1;
        try
        {
            gl.Flush();
            fd = _duplicate(_display, sync);
            if (fd < 0) throw new NotSupportedException($"EGL_ANDROID_native_fence_sync (dup=0x{eglGetError():X})");
        }
        finally
        {
            if (fd >= 0) close(fd);
            _ = _destroySync(_display, sync);
        }
    }

    /// <summary>
    ///     <para>将图像绑定到当前二维纹理，仅在附着时调用。</para>
    ///     <para>Binds the image to the current 2D texture once at attachment.</para>
    /// </summary>
    internal void Import(GlInterface gl, nint hardwareBuffer)
    {
        nint buffer = Resolve<ClientBuffer>("eglGetNativeClientBufferANDROID")(hardwareBuffer);
        if (buffer == 0) throw Failure("eglGetNativeClientBufferANDROID");
        _image = Resolve<CreateImage>("eglCreateImageKHR")(_display, 0, 0x3140, buffer, 0);
        if (_image == 0) throw Failure("eglCreateImageKHR");
        gl.EGLImageTargetTexture2DOES(0x0DE1, _image);
    }

    /// <summary>
    ///     <para>调用创建函数时将描述符交给 EGL，随后在 GPU 上等待。</para>
    ///     <para>Transfers the descriptor to EGL at creation and queues a GPU wait.</para>
    /// </summary>
    internal void Wait(ref int readyFd)
    {
        if (readyFd == -1) return;
        ArgumentOutOfRangeException.ThrowIfNegative(readyFd);
        var attributes = new FenceAttributes(NativeFenceFd, readyFd, None);
        readyFd = -1;
        nint sync = _createSync(_display, NativeFence, in attributes);
        if (sync == 0) throw Failure("eglCreateSyncKHR(ready)");
        try
        {
            if (_waitSync(_display, sync, 0) != 1) throw Failure("eglWaitSyncKHR");
        }
        finally
        {
            if (_destroySync(_display, sync) != 1) throw Failure("eglDestroySyncKHR(ready)");
        }
    }

    /// <summary>
    ///     <para>插入消费完成栅栏，将复制出的描述符交给调用方。</para>
    ///     <para>Inserts the consumption fence and transfers the duplicated descriptor to the caller.</para>
    /// </summary>
    internal void Signal(GlInterface gl, ref int doneFd)
    {
        var attributes = new FenceAttributes(NativeFenceFd, -1, None);
        nint sync = _createSync(_display, NativeFence, in attributes);
        if (sync == 0) throw Failure("eglCreateSyncKHR(done)");
        try
        {
            gl.Flush();
            doneFd = _duplicate(_display, sync);
            if (doneFd < 0) throw Failure("eglDupNativeFenceFDANDROID");
        }
        finally
        {
            if (_destroySync(_display, sync) != 1) throw Failure("eglDestroySyncKHR(done)");
        }
    }

    /// <summary>
    ///     <para>释放显示连接上的图像引用，失败时保留句柄供重试。</para>
    ///     <para>Releases the display image reference, retaining the handle for retry on failure.</para>
    /// </summary>
    internal void Release()
    {
        if (_image == 0) return;
        if (_destroyImage(_display, _image) != 1) throw Failure("eglDestroyImageKHR");
        _image = 0;
    }

    /// <summary>
    ///     <para>解析并缓存时验证扩展地址。</para>
    ///     <para>Validates an extension address at resolution time.</para>
    /// </summary>
    private static T Resolve<T>(string name) where T : Delegate =>
        eglGetProcAddress(name) is var address && address != 0
            ? Marshal.GetDelegateForFunctionPointer<T>(address)
            : throw new EntryPointNotFoundException(name);

    /// <summary>
    ///     <para>在下一次 EGL 调用前读取错误。</para>
    ///     <para>Reads the error before the next EGL call.</para>
    /// </summary>
    private static Exception Failure(string operation) => new InvalidOperationException($"{operation}: EGL 0x{eglGetError():X}");

    [DllImport("libEGL.so")]
    private static extern nint eglGetCurrentDisplay();

    [DllImport("libEGL.so")]
    private static extern nint eglGetProcAddress([MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport("libEGL.so")]
    private static extern nint eglQueryString(nint display, int name);

    [DllImport("libEGL.so")]
    private static extern int eglGetError();

    [DllImport("libc.so")]
    internal static extern int close(int fd);
}
