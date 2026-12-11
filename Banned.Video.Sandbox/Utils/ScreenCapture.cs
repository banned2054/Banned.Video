using Avalonia;
using Banned.Video.Sandbox.Models;
using System;
using System.Runtime.InteropServices;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>基于 Win32 GDI 的无 unsafe 屏幕区域截图工具，用于自动化画质验收采点。</para>
///     <para>Unsafe-free Win32 GDI screen region capture utility used for automated visual quality verification sampling.</para>
/// </summary>
internal static class ScreenCapture
{
    private const uint SrcCopy = 0x00CC0020;
    private const uint DibRgbColors = 0;
    private const uint BiRgb = 0;
    private const uint BitmapInfoHeaderSize = 40;

    /// <summary>
    ///     <para>尝试获取 Win32 客户区在物理屏幕坐标中的矩形。</para>
    ///     <para>Attempts to get the Win32 client rectangle in physical screen coordinates.</para>
    /// </summary>
    internal static bool TryGetClientScreenRect(nint hwnd, out PixelRect rect)
    {
        rect = default;
        NativePoint origin = default;
        if (hwnd == nint.Zero ||
            !GetClientRect(hwnd, out NativeRect client) ||
            client.Right <= 0 ||
            client.Bottom <= 0 ||
            !ClientToScreen(hwnd, ref origin))
        {
            return false;
        }

        rect = new PixelRect(origin.X, origin.Y, client.Right, client.Bottom);
        return true;
    }

    /// <summary>
    ///     <para>按物理屏幕像素坐标捕获指定矩形区域并读取为 32-bit 自顶向下 BGRA 像素数组。</para>
    ///     <para>Captures the specified physical screen rectangle and reads it as a 32-bit top-down BGRA pixel array.</para>
    /// </summary>
    /// <param name="x">
    ///     <para>目标区域左上角的物理屏幕 X 坐标。</para>
    ///     <para>Physical screen X coordinate of the top-left corner.</para>
    /// </param>
    /// <param name="y">
    ///     <para>目标区域左上角的物理屏幕 Y 坐标。</para>
    ///     <para>Physical screen Y coordinate of the top-left corner.</para>
    /// </param>
    /// <param name="width">
    ///     <para>目标区域物理像素宽度，必须大于 0。</para>
    ///     <para>Physical pixel width of the target region; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>目标区域物理像素高度，必须大于 0。</para>
    ///     <para>Physical pixel height of the target region; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>包含捕获尺寸与 BGRA 像素数据的 <see cref="CapturedImage" />。</para>
    ///     <para>A <see cref="CapturedImage" /> containing the captured dimensions and BGRA pixel data.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="width" /> 或 <paramref name="height" /> 小于或等于 0。</para>
    ///     <para><paramref name="width" /> or <paramref name="height" /> is less than or equal to zero.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>GDI 屏幕 DC、兼容位图创建、位块传输或像素回读失败。</para>
    ///     <para>GDI screen DC acquisition, compatible bitmap creation, bit-block transfer, or pixel readback failed.</para>
    /// </exception>
    public static CapturedImage CaptureRegion(int x, int y, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        nint screenDc = 0;
        nint memoryDc = 0;
        nint bitmap = 0;
        nint previousObject = 0;

        try
        {
            screenDc = GetDC(0);
            if (screenDc == 0)
                throw new InvalidOperationException("Failed to acquire screen device context.");

            memoryDc = CreateCompatibleDC(screenDc);
            if (memoryDc == 0)
                throw new InvalidOperationException("Failed to create compatible memory device context.");

            bitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (bitmap == 0)
                throw new InvalidOperationException("Failed to create compatible bitmap.");

            previousObject = SelectObject(memoryDc, bitmap);
            if (previousObject == 0)
                throw new InvalidOperationException("Failed to select compatible bitmap into memory DC.");

            if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, x, y, SrcCopy))
                throw new InvalidOperationException("BitBlt screen capture failed.");

            // GetDIBits 要求目标位图当前未被选入任何 DC，先恢复旧对象再读取像素。
            SelectObject(memoryDc, previousObject);
            previousObject = 0;

            BitmapInfo bitmapInfo = new()
            {
                Header = new BitmapInfoHeader
                {
                    Size          = BitmapInfoHeaderSize,
                    Width         = width,
                    Height        = -height,
                    Planes        = 1,
                    BitCount      = 32,
                    Compression   = BiRgb,
                    SizeImage     = (uint)checked(width * height * 4),
                    XPelsPerMeter = 0,
                    YPelsPerMeter = 0,
                    ClrUsed       = 0,
                    ClrImportant  = 0,
                },
            };

            byte[] pixels = new byte[checked(width * height * 4)];
            int scanLines = GetDIBits(memoryDc, bitmap, 0, (uint)height, pixels, ref bitmapInfo, DibRgbColors);
            if (scanLines != height)
                throw new InvalidOperationException("GetDIBits pixel readback failed.");

            return new CapturedImage(width, height, pixels);
        }
        finally
        {
            if (previousObject != 0 && memoryDc != 0) SelectObject(memoryDc, previousObject);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memoryDc != 0) DeleteDC(memoryDc);
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    // LibraryImport 需要项目级 AllowUnsafeBlocks，而 unsafe 只允许出现在 Vulkan 互操作层，故此处使用 DllImport。
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hwnd, ref NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(nint hWnd, nint hDc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateCompatibleDC(nint hDc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hDc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateCompatibleBitmap(nint hDc, int width, int height);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint SelectObject(nint hDc, nint hGdiObj);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        nint hDcDest, int xDest, int yDest, int width, int height,
        nint hDcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetDIBits(
        nint hDc, nint hBmp, uint start, uint cLines,
        [Out] byte[] lpvBits, ref BitmapInfo lpbmi, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint FirstColor;
    }
}
