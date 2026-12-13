using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证平面逐行复制的两个重载：整块、带填充、负步长逐行归一、行尾哨兵不被覆盖，以及对步长不足、空指针与溢出的拒绝。</para>
///     <para>Verifies both overloads of the row-by-row plane copy: whole block, padded, negative-stride normalization, untouched trailing sentinel, and rejection of short strides, null pointers and overflow.</para>
/// </summary>
[TestFixture]
public sealed class MediaPlaneCopyTests
{
    /// <summary>
    ///     <para>仅计算带最高位标签的行地址，不解引用模拟指针。</para>
    ///     <para>Computes tagged row addresses without dereferencing synthetic pointers.</para>
    /// </summary>
    [TestCase(8)]
    [TestCase(-8)]
    public void Layout_PreservesHighAddressBit(int stride)
    {
        long start = unchecked((long)((nuint)1 << (IntPtr.Size * 8 - 1)));
        long first = stride < 0 ? start + 16 : start;
        MediaPlaneLayout layout = MediaPlaneLayout.Create(unchecked((nint)first), stride, 3, 4);

        Assert.That(layout.SpanStart, Is.EqualTo(start));
        Assert.That(layout.GetRowAddress(0), Is.EqualTo(first));
        Assert.That(layout.GetRowAddress(2), Is.EqualTo(first + 2 * stride));
        Assert.That(layout.EffectiveBytes, Is.EqualTo(20));
    }

    /// <summary>
    ///     <para>拒绝原生地址回绕和负托管偏移。</para>
    ///     <para>Rejects native address wraparound and negative managed offsets.</para>
    /// </summary>
    [Test]
    public void Layout_RejectsAddressWrapAndNegativeOffset()
    {
        Assert.That(() => MediaPlaneLayout.Create(-4, 4, 2, 4), Throws.TypeOf<OverflowException>());
        Assert.That(() => MediaPlaneLayout.Create(-3, -4, 2, 4), Throws.TypeOf<OverflowException>());
        Assert.That(() => MediaPlaneLayout.FromBufferOffset(-1, 4, 2, 4), Throws.TypeOf<InvalidDataException>());
    }

    private const int Rows = 48, RowBytes = 64, PaddedStride = 80;
    private const byte Sentinel = 0xAA, Trap = 0x5A;

    /// <summary>
    ///     <para>正步长且无填充时整块复制，目标与源逐字节相同。</para>
    ///     <para>With a positive stride and no padding the whole block is copied and equals the source byte for byte.</para>
    /// </summary>
    [Test]
    public void Copy_PositiveStrideWithoutPadding_CopiesWholePlane()
    {
        byte[] source = BuildTopDown(Rows, RowBytes, RowBytes, out _);
        using var native = new NativeBuffer(source);
        var destination = new byte[Rows * RowBytes];

        MediaPlaneCopy.Copy(native.Pointer, RowBytes, Rows, RowBytes, destination);
        Assert.That(destination, Is.EqualTo(source));

        var managed = new byte[Rows * RowBytes];
        MediaPlaneCopy.Copy(source, 0, RowBytes, Rows, RowBytes, managed);
        Assert.That(managed, Is.EqualTo(source));
    }

    /// <summary>
    ///     <para>步长大于行字节数时逐行复制，只写有效行字节。</para>
    ///     <para>When the stride exceeds the row bytes the copy goes row by row and writes only active row bytes.</para>
    /// </summary>
    [Test]
    public void Copy_PositiveStrideWithPadding_CopiesRowByRow()
    {
        byte[] source = BuildTopDown(Rows, RowBytes, PaddedStride, out _);
        using var native = new NativeBuffer(source);
        var destination = new byte[(Rows - 1) * PaddedStride + RowBytes];

        MediaPlaneCopy.Copy(native.Pointer, PaddedStride, Rows, RowBytes, destination);

        Assert.That(destination.Length, Is.EqualTo((Rows - 1) * PaddedStride + RowBytes));
        for (int row = 0; row < Rows; row++)
            Assert.That(destination.AsSpan(row * PaddedStride, RowBytes).ToArray(), Is.EqualTo(ImageRow(row)), $"row {row}");
    }

    /// <summary>
    ///     <para>负步长逐行归一：图像第 0 行位于最高地址，按行号反查而不是从原地址取绝对值步长连续读。</para>
    ///     <para>A negative stride is normalized row by row: image row 0 sits at the highest address and rows are mapped by index instead of reading contiguously from the original address with the absolute stride.</para>
    /// </summary>
    [Test]
    public void Copy_NegativeStride_NormalizesRowByRow()
    {
        // 缓冲前后各放两行陷阱：若实现取绝对值后从 data 连续向上读，读到的是陷阱行而不是图像行。
        byte[] source = BuildBottomUp(Rows, RowBytes, PaddedStride, trapRows: 2);
        using var native = new NativeBuffer(source);
        nint data = native.Pointer + (2 + Rows - 1) * PaddedStride;
        var destination = new byte[(Rows - 1) * PaddedStride + RowBytes];

        MediaPlaneCopy.Copy(data, -PaddedStride, Rows, RowBytes, destination);

        for (int row = 0; row < Rows; row++)
            Assert.That(destination.AsSpan(row * PaddedStride, RowBytes).ToArray(), Is.EqualTo(ImageRow(row)), $"row {row}");
        Assert.That(destination.AsSpan(0, RowBytes).ToArray(), Is.Not.EqualTo(ImageRow(Rows - 1)), "首行不得是图像最后一行。");
    }

    /// <summary>
    ///     <para>托管重载与原生重载共用同一套步长与偏移计算：自顶向下与自底向上输入的结果逐字节相同。</para>
    ///     <para>The managed and native overloads share the same stride and offset computation: top-down and bottom-up inputs give byte-identical results.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void Copy_ManagedOverload_MatchesNativeOverload(bool bottomUp)
    {
        byte[] source = bottomUp ? BuildBottomUp(Rows, RowBytes, PaddedStride, trapRows: 0) : BuildTopDown(Rows, RowBytes, PaddedStride, out _);
        int dataOffset = bottomUp ? (Rows - 1) * PaddedStride : 0;
        int linesize = bottomUp ? -PaddedStride : PaddedStride;
        using var native = new NativeBuffer(source);
        var nativeResult = new byte[(Rows - 1) * PaddedStride + RowBytes];
        var managedResult = new byte[(Rows - 1) * PaddedStride + RowBytes];

        MediaPlaneCopy.Copy(native.Pointer + dataOffset, linesize, Rows, RowBytes, nativeResult);
        MediaPlaneCopy.Copy(source, dataOffset, linesize, Rows, RowBytes, managedResult);

        Assert.That(managedResult, Is.EqualTo(nativeResult));
        for (int row = 0; row < Rows; row++)
            Assert.That(managedResult.AsSpan(row * PaddedStride, RowBytes).ToArray(), Is.EqualTo(ImageRow(row)), $"row {row}");
    }

    /// <summary>
    ///     <para>带填充复制只写有效行字节，目标行尾填充的哨兵保持不变。</para>
    ///     <para>A padded copy writes only active row bytes and the sentinel in the destination row padding stays untouched.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void Copy_LeavesTrailingPaddingSentinelUntouched(bool bottomUp)
    {
        byte[] source = bottomUp ? BuildBottomUp(Rows, RowBytes, PaddedStride, trapRows: 0) : BuildTopDown(Rows, RowBytes, PaddedStride, out _);
        using var native = new NativeBuffer(source);
        var destination = new byte[(Rows - 1) * PaddedStride + RowBytes];
        Array.Fill(destination, Sentinel);

        MediaPlaneCopy.Copy(native.Pointer + (bottomUp ? (Rows - 1) * PaddedStride : 0), bottomUp ? -PaddedStride : PaddedStride, Rows, RowBytes, destination);

        for (int row = 0; row < Rows - 1; row++)
        {
            Assert.That(destination.AsSpan(row * PaddedStride, RowBytes).ToArray(), Is.EqualTo(ImageRow(row)), $"row {row}");
            Assert.That(destination.AsSpan(row * PaddedStride + RowBytes, PaddedStride - RowBytes).ToArray(), Is.All.EqualTo(Sentinel), $"padding after row {row}");
        }
    }

    /// <summary>
    ///     <para>步长的绝对值小于行字节数或步长为零时被拒绝。</para>
    ///     <para>A stride smaller in magnitude than the row bytes, or a zero stride, is rejected.</para>
    /// </summary>
    [TestCase(32)]
    [TestCase(-32)]
    [TestCase(0)]
    public void Copy_RejectsStrideShorterThanRowBytes(int linesize)
    {
        using var native = new NativeBuffer(new byte[Rows * RowBytes]);
        Assert.That(() => MediaPlaneCopy.Copy(native.Pointer, linesize, Rows, RowBytes, new byte[Rows * RowBytes]), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => MediaPlaneCopy.Copy(new byte[Rows * RowBytes], 0, linesize, Rows, RowBytes, new byte[Rows * RowBytes]), Throws.TypeOf<InvalidDataException>());
    }

    /// <summary>
    ///     <para>空平面指针被拒绝。</para>
    ///     <para>A null plane pointer is rejected.</para>
    /// </summary>
    [Test]
    public void Copy_RejectsNullPointer()
    {
        Assert.That(() => MediaPlaneCopy.Copy((nint)0, RowBytes, Rows, RowBytes, new byte[Rows * RowBytes]), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => MediaPlaneLayout.Create(0, RowBytes, Rows, RowBytes), Throws.TypeOf<InvalidDataException>());
    }

    /// <summary>
    ///     <para>非正的行数或行字节数被拒绝。</para>
    ///     <para>Non-positive row counts or row byte counts are rejected.</para>
    /// </summary>
    [TestCase(0, RowBytes)]
    [TestCase(-1, RowBytes)]
    [TestCase(Rows, 0)]
    [TestCase(Rows, -1)]
    public void Copy_RejectsNonPositiveRowsOrRowBytes(int rows, int rowBytes)
    {
        using var native = new NativeBuffer(new byte[Rows * RowBytes]);
        Assert.That(() => MediaPlaneCopy.Copy(native.Pointer, RowBytes, rows, rowBytes, new byte[Rows * RowBytes]), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => MediaPlaneCopy.Copy(new byte[Rows * RowBytes], 0, RowBytes, rows, rowBytes, new byte[Rows * RowBytes]), Throws.TypeOf<InvalidDataException>());
    }

    /// <summary>
    ///     <para>有效跨度超出 int 范围、或负步长的跨度起始地址下溢时被拒绝。</para>
    ///     <para>An effective span beyond the int range, or an underflowing span start address with a negative stride, is rejected.</para>
    /// </summary>
    [Test]
    public void Copy_RejectsOverflow()
    {
        using var native = new NativeBuffer(new byte[4096]);
        var destination = new byte[4096];

        Assert.That(() => MediaPlaneCopy.Copy(native.Pointer, 2, int.MaxValue, 2, destination), Throws.TypeOf<OverflowException>());
        Assert.That(() => MediaPlaneCopy.Copy(native.Pointer, int.MinValue, 2, RowBytes, destination), Throws.TypeOf<OverflowException>());
        Assert.That(() => MediaPlaneCopy.Copy(new byte[4096], 0, 2, int.MaxValue, 2, destination), Throws.TypeOf<OverflowException>());
        Assert.That(() => MediaPlaneLayout.Create(100, -64, 48, 64), Throws.TypeOf<OverflowException>(), "负步长的跨度起始地址不能小于零。");
        Assert.That(() => MediaPlaneCopy.Copy(new byte[4096], 100, -64, 48, 64, destination), Throws.TypeOf<OverflowException>());
    }

    /// <summary>
    ///     <para>源缓冲未覆盖有效跨度（缺少最后一行的有效字节），或目标缓冲小于有效跨度时被拒绝。</para>
    ///     <para>A source buffer that does not cover the effective span (the last row is short of active bytes), or a destination shorter than the effective span, is rejected.</para>
    /// </summary>
    [Test]
    public void Copy_RejectsUndersizedBuffers()
    {
        byte[] source = BuildTopDown(Rows, RowBytes, PaddedStride, out _);
        using var native = new NativeBuffer(source);
        int span = (Rows - 1) * PaddedStride + RowBytes;

        // 有效跨度是 (行数 − 1) × 步长 + 行字节数 = 3824：缓冲长度 3823 缺少最后一行的 1 个有效字节，必须被拒绝。
        Assert.That(source.Length - span, Is.EqualTo(PaddedStride - RowBytes), "源缓冲比有效跨度多出的只是最后一行的行尾填充。");
        Assert.That(() => MediaPlaneCopy.Copy(source.AsSpan(0, span - 1), 0, PaddedStride, Rows, RowBytes, new byte[span]), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => MediaPlaneCopy.Copy(source, 0, PaddedStride, Rows, RowBytes, new byte[span - 1]), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => MediaPlaneCopy.Copy(native.Pointer, PaddedStride, Rows, RowBytes, new byte[span - 1]), Throws.TypeOf<InvalidDataException>());

        // 只缺最后一行之后的行尾填充（长度为有效跨度加 15）仍覆盖全部有效字节，按定义可以复制且各行正确。
        var tolerant = new byte[span];
        MediaPlaneCopy.Copy(source.AsSpan(0, span + PaddedStride - RowBytes - 1), 0, PaddedStride, Rows, RowBytes, tolerant);
        for (int row = 0; row < Rows; row++)
            Assert.That(tolerant.AsSpan(row * PaddedStride, RowBytes).ToArray(), Is.EqualTo(ImageRow(row)), $"row {row}");
    }

    /// <summary>
    ///     <para>归一布局输出非负步长、正确的跨度与逐行偏移。</para>
    ///     <para>The normalized layout exposes a non-negative stride, the correct span and per-row offsets.</para>
    /// </summary>
    [Test]
    public void Layout_NormalizesStrideSpanAndRowOffsets()
    {
        const long Data = 0x100000;
        MediaPlaneLayout topDown = MediaPlaneLayout.Create(Data, PaddedStride, Rows, RowBytes);
        MediaPlaneLayout bottomUp = MediaPlaneLayout.Create(Data + (Rows - 1) * PaddedStride, -PaddedStride, Rows, RowBytes);
        int expectedSpan = (Rows - 1) * PaddedStride + RowBytes;

        Assert.That((topDown.Stride, topDown.BottomUp, topDown.SpanStart, topDown.EffectiveBytes), Is.EqualTo((PaddedStride, false, Data, expectedSpan)));
        Assert.That((topDown.GetRowOffset(0), topDown.GetRowOffset(1), topDown.GetRowOffset(Rows - 1)), Is.EqualTo((0, PaddedStride, (Rows - 1) * PaddedStride)));
        Assert.That((bottomUp.Stride, bottomUp.BottomUp, bottomUp.SpanStart, bottomUp.EffectiveBytes), Is.EqualTo((PaddedStride, true, Data, expectedSpan)));
        Assert.That((bottomUp.GetRowOffset(0), bottomUp.GetRowOffset(1), bottomUp.GetRowOffset(Rows - 1)), Is.EqualTo(((Rows - 1) * PaddedStride, (Rows - 2) * PaddedStride, 0)));
        Assert.That(bottomUp.GetRowAddress(0), Is.EqualTo(Data + (Rows - 1) * PaddedStride));
    }

    /// <summary>
    ///     <para>归一布局拒绝负步长下仍然不足的步长。</para>
    ///     <para>The normalized layout also rejects a negative stride that is too small in magnitude.</para>
    /// </summary>
    [Test]
    public void Layout_RejectsMagnitudeSmallerThanRowBytes()
    {
        Assert.That(() => MediaPlaneLayout.Create(0x100000, -(RowBytes - 1), Rows, RowBytes), Throws.TypeOf<InvalidDataException>());
    }

    /// <summary>
    ///     <para>从原生缓冲区复制 P010，验证高十位、交错 UV 顺序和行尾填充。</para>
    ///     <para>Copies native P010 planes and checks high ten bits, interleaved UV order and row padding.</para>
    /// </summary>
    [Test]
    public void Copy_P010PreservesHighBitsAndInterleavedChroma()
    {
        byte[] row = [0, 0, 64, 0, 0, 16, 0, 128, 0, 235, 192, 255];
        using var y = new NativeBuffer([.. row, 1, 2, 3, 4, .. row]);
        using var uv = new NativeBuffer([0, 16, 0, 235, 64, 0, 192, 255, 0, 128, 0, 0]);
        var pool = new MediaFramePool();
        var geometry = new MediaPlaneGeometry(6, 2, MediaPixelFormat.P010);
        MediaFrameSlot slot = pool.Rent(geometry, [16, 16]);
        MediaPlaneCopy.Copy(y.Pointer, 16, geometry.GetPlaneHeight(0), geometry.GetPlaneRowBytes(0), slot.Planes[0]);
        MediaPlaneCopy.Copy(uv.Pointer, 16, geometry.GetPlaneHeight(1), geometry.GetPlaneRowBytes(1), slot.Planes[1]);

        ushort[] expected = [0, 1 << 6, 64 << 6, 512 << 6, 940 << 6, 1023 << 6];
        Assert.That(MemoryMarshal.Cast<byte, ushort>(slot.Planes[0].AsSpan(0, 12)).ToArray(), Is.EqualTo(expected));
        Assert.That(slot.Planes[0][12..16], Is.All.EqualTo(MediaFramePool.PaddingSentinel));
        Assert.That(MemoryMarshal.Cast<byte, ushort>(slot.Planes[0].AsSpan(16)).ToArray(), Is.EqualTo(expected));
        ushort[] chroma = [64 << 6, 940 << 6, 1 << 6, 1023 << 6, 512 << 6, 0];
        Assert.That(MemoryMarshal.Cast<byte, ushort>(slot.Planes[1].AsSpan()).ToArray(), Is.EqualTo(chroma));
        pool.Return(slot);
    }

    private static byte[] ImageRow(int imageRow)
    {
        var row = new byte[RowBytes];
        for (int x = 0; x < RowBytes; x++) row[x] = (byte)(imageRow * 7 + x * 3 + 11);
        return row;
    }

    // 自顶向下：图像第 row 行位于偏移 row × stride。
    private static byte[] BuildTopDown(int rows, int rowBytes, int stride, out int imageLength)
    {
        var buffer = new byte[rows * stride];
        Array.Fill(buffer, Trap);
        for (int row = 0; row < rows; row++) ImageRow(row).CopyTo(buffer, row * stride);
        imageLength = buffer.Length;
        return buffer;
    }

    // 自底向上：图像第 0 行位于最高地址，缓冲自低到高依次是图像第 rows-1 … 0 行；两端可各放 trapRows 行陷阱。
    private static byte[] BuildBottomUp(int rows, int rowBytes, int stride, int trapRows)
    {
        var buffer = new byte[(rows + 2 * trapRows) * stride];
        Array.Fill(buffer, Trap);
        for (int row = 0; row < rows; row++) ImageRow(row).CopyTo(buffer, (trapRows + rows - 1 - row) * stride);
        return buffer;
    }

    private sealed class NativeBuffer : IDisposable
    {
        internal nint Pointer { get; }
        internal int Length { get; }

        internal NativeBuffer(byte[] data)
        {
            Pointer = Marshal.AllocHGlobal(data.Length);
            Length = data.Length;
            Marshal.Copy(data, 0, Pointer, data.Length);
        }

        public void Dispose() => Marshal.FreeHGlobal(Pointer);
    }
}
