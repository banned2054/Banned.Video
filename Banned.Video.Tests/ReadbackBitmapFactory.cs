using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>为无窗口控件测试提供可追踪释放次数及可选像素存储的位图。</para>
///     <para>Supplies tracked bitmaps with optional pixel storage for windowless control tests.</para>
/// </summary>
internal sealed class ReadbackBitmapFactory : IPlatformRenderInterface
{
    /// <summary>
    ///     <para>为需要检查复制结果的测试分配固定像素存储。</para>
    ///     <para>Allocates pinned pixel storage for tests that inspect copy results.</para>
    /// </summary>
    internal bool StorePixels { get; init; }

    /// <summary>
    ///     <para>按创建顺序保存各目标的位图。</para>
    ///     <para>Tracks each target's bitmap in creation order.</para>
    /// </summary>
    internal List<TrackedBitmap> Bitmaps { get; } = [];

    /// <inheritdoc />
    public bool IsSupportedBitmapPixelFormat(PixelFormat format) => format == PixelFormat.Bgra8888;

    /// <inheritdoc />
    public IWriteableBitmapImpl CreateWriteableBitmap(PixelSize size, Vector dpi, PixelFormat format, AlphaFormat alphaFormat)
    {
        var bitmap = new TrackedBitmap(size, dpi, format, alphaFormat, StorePixels);
        Bitmaps.Add(bitmap);
        return bitmap;
    }

    /// <summary>
    ///     <para>模拟锁定带行尾填充的回读位图。</para>
    ///     <para>Simulates locking a readback bitmap with padded rows.</para>
    /// </summary>
    internal sealed class TrackedBitmap(
        PixelSize size, Vector dpi, PixelFormat format, AlphaFormat alphaFormat, bool storePixels) : IWriteableBitmapImpl
    {
        private readonly byte[]? _pixels = storePixels ? GC.AllocateArray<byte>((size.Width * 4 + 16) * size.Height, pinned: true) : null;

        /// <summary>
        ///     <para>平台位图的释放次数。</para>
        ///     <para>Number of times the platform bitmap was disposed.</para>
        /// </summary>
        internal int DisposeCalls { get; private set; }

        /// <inheritdoc />
        public Vector Dpi => dpi;
        /// <inheritdoc />
        public PixelSize PixelSize => size;
        /// <inheritdoc />
        public int Version => 0;
        /// <inheritdoc />
        public PixelFormat? Format => format;
        /// <inheritdoc />
        public AlphaFormat? AlphaFormat => alphaFormat;
        /// <inheritdoc />
        public void Dispose() => DisposeCalls++;
        /// <inheritdoc />
        public void Save(Stream stream, BitmapEncoderOptions options) => throw new NotSupportedException();
        /// <inheritdoc />
        public ILockedFramebuffer Lock()
        {
            ObjectDisposedException.ThrowIf(DisposeCalls != 0, this);
            nint address = _pixels is null ? 0 : Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0);
            return new LockedFramebuffer(address, size, size.Width * 4 + 16, dpi, format, alphaFormat, null);
        }
    }

    /// <inheritdoc />
    public bool SupportsIndividualRoundRects => false;
    /// <inheritdoc />
    public bool SupportsRegions => false;
    /// <inheritdoc />
    public AlphaFormat DefaultAlphaFormat => AlphaFormat.Opaque;
    /// <inheritdoc />
    public PixelFormat DefaultPixelFormat => PixelFormat.Bgra8888;
    /// <inheritdoc />
    public IGeometryImpl CreateEllipseGeometry(Rect rect) => throw new NotSupportedException();
    /// <inheritdoc />
    public IGeometryImpl CreateLineGeometry(Point p1, Point p2) => throw new NotSupportedException();
    /// <inheritdoc />
    public IGeometryImpl CreateRectangleGeometry(Rect rect) => throw new NotSupportedException();
    /// <inheritdoc />
    public IStreamGeometryBuilder CreateStreamGeometryBuilder(IGeometryImpl? source) => throw new NotSupportedException();
    /// <inheritdoc />
    public IGeometryImpl CreateGeometryGroup(FillRule rule, IReadOnlyList<IGeometryImpl> children) => throw new NotSupportedException();
    /// <inheritdoc />
    public IGeometryImpl CreateCombinedGeometry(GeometryCombineMode mode, IGeometryImpl a, IGeometryImpl b) => throw new NotSupportedException();
    /// <inheritdoc />
    public IGeometryImpl BuildGlyphRunGeometry(GlyphRun run) => throw new NotSupportedException();
    /// <inheritdoc />
    public IRenderTargetBitmapImpl CreateRenderTargetBitmap(PixelSize size, Vector dpi) => throw new NotSupportedException();
    /// <inheritdoc />
    public IBitmapImpl LoadBitmap(string fileName) => throw new NotSupportedException();
    /// <inheritdoc />
    public IBitmapImpl LoadBitmap(Stream stream) => throw new NotSupportedException();
    /// <inheritdoc />
    public IWriteableBitmapImpl LoadWriteableBitmapToWidth(Stream stream, int width, BitmapInterpolationMode mode) => throw new NotSupportedException();
    /// <inheritdoc />
    public IWriteableBitmapImpl LoadWriteableBitmapToHeight(Stream stream, int height, BitmapInterpolationMode mode) => throw new NotSupportedException();
    /// <inheritdoc />
    public IWriteableBitmapImpl LoadWriteableBitmap(string fileName) => throw new NotSupportedException();
    /// <inheritdoc />
    public IWriteableBitmapImpl LoadWriteableBitmap(Stream stream) => throw new NotSupportedException();
    /// <inheritdoc />
    public IBitmapImpl LoadBitmapToWidth(Stream stream, int width, BitmapInterpolationMode mode) => throw new NotSupportedException();
    /// <inheritdoc />
    public IBitmapImpl LoadBitmapToHeight(Stream stream, int height, BitmapInterpolationMode mode) => throw new NotSupportedException();
    /// <inheritdoc />
    public IBitmapImpl ResizeBitmap(IBitmapImpl input, PixelSize size, BitmapInterpolationMode mode) => throw new NotSupportedException();
    /// <inheritdoc />
    public IBitmapImpl LoadBitmap(PixelFormat format, AlphaFormat alpha, nint data, PixelSize size, Vector dpi, int stride) =>
        throw new NotSupportedException();
    /// <inheritdoc />
    public IGlyphRunImpl CreateGlyphRun(GlyphTypeface typeface, double size, IReadOnlyList<GlyphInfo> glyphs, Point origin) =>
        throw new NotSupportedException();
    /// <inheritdoc />
    public IPlatformRenderInterfaceContext CreateBackendContext(IPlatformGraphicsContext? context) => throw new NotSupportedException();
    /// <inheritdoc />
    public IPlatformRenderInterfaceRegion CreateRegion() => throw new NotSupportedException();
}
