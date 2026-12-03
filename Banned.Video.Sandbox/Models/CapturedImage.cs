namespace Banned.Video.Sandbox.Models;

/// <summary>
///     <para>从屏幕捕获的 32-bit 自顶向下 BGRA 像素图像快照。</para>
///     <para>Snapshot of a 32-bit top-down BGRA pixel image captured from the screen.</para>
/// </summary>
/// <param name="Width">
///     <para>图像像素宽度。</para>
///     <para>Image width in pixels.</para>
/// </param>
/// <param name="Height">
///     <para>图像像素高度。</para>
///     <para>Image height in pixels.</para>
/// </param>
/// <param name="BgraPixels">
///     <para>按行主序存储的 BGRA 字节数组（每像素 4 字节，长度等于 <c>Width * Height * 4</c>）。</para>
///     <para>Row-major BGRA byte array (4 bytes per pixel, length equal to <c>Width * Height * 4</c>).</para>
/// </param>
internal readonly record struct CapturedImage(int Width, int Height, byte[] BgraPixels);
