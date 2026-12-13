using System.Runtime.InteropServices;

namespace Banned.Video.FFmpeg.Utils;

/// <summary>
///     <para>单个视频平面归一后的布局：行步长恒为非负，可逐行查询图像行在跨度缓冲内的位置。</para>
///     <para>Normalized layout of one video plane: the row stride is never negative and every image row can be located inside the span buffer.</para>
/// </summary>
/// <param name="Data">
///     <para>图像第 0 行的地址，即 FFmpeg 的 <c>data</c> 指针。</para>
///     <para>Address of image row 0, i.e. the FFmpeg <c>data</c> pointer.</para>
/// </param>
/// <param name="Rows">
///     <para>图像行数。</para>
///     <para>Number of image rows.</para>
/// </param>
/// <param name="RowBytes">
///     <para>每行不含行尾填充的有效字节数。</para>
///     <para>Active bytes per row, excluding trailing padding.</para>
/// </param>
/// <param name="Stride">
///     <para>归一后的非负行步长，等于原步长的绝对值。</para>
///     <para>Normalized non-negative row stride, equal to the absolute value of the original stride.</para>
/// </param>
/// <param name="BottomUp">
///     <para>原步长为负：图像第 0 行位于跨度缓冲的最高地址，行号递增时地址递减。</para>
///     <para>The original stride was negative: image row 0 sits at the highest address of the span buffer and addresses decrease as the row number grows.</para>
/// </param>
/// <param name="SpanStart">
///     <para>跨度缓冲的最低地址。</para>
///     <para>Lowest address of the span buffer.</para>
/// </param>
/// <param name="EffectiveBytes">
///     <para>有效跨度，即 <c>(Rows − 1) × Stride + RowBytes</c>。</para>
///     <para>Effective span, i.e. <c>(Rows − 1) × Stride + RowBytes</c>.</para>
/// </param>
/// <remarks>
///     <para>
///         FFmpeg 公开头文件约定：负步长时 <c>data</c> 指向图像数据末尾，图像第 <c>y</c> 行的地址恒为
///         <c>data + y × linesize</c>。归一时以最低地址行作为连续读取的起点，并按行号反查，绝不把绝对值步长
///         套用到原地址上连续读取。
///     </para>
///     <para>
///         The public FFmpeg headers define that with a negative stride <c>data</c> points to the end of the image data and
///         image row <c>y</c> always lives at <c>data + y × linesize</c>. Normalization starts continuous reading at the
///         lowest-address row and maps rows by index; the absolute stride is never applied to the original address for a
///         contiguous read.
///     </para>
/// </remarks>
internal readonly record struct MediaPlaneLayout(
    long Data,
    int Rows,
    int RowBytes,
    int Stride,
    bool BottomUp,
    long SpanStart,
    int EffectiveBytes)
{
    /// <summary>
    ///     <para>由指针数值、原始步长、行数与行字节数计算归一布局，并拒绝空指针、步长不足、非正行数与指针算术溢出。</para>
    ///     <para>Computes the normalized layout from the pointer value, raw stride, row count and row bytes, rejecting null pointers, short strides, non-positive row counts and pointer arithmetic overflow.</para>
    /// </summary>
    /// <param name="data">
    ///     <para>图像第 0 行的地址数值。</para>
    ///     <para>Address value of image row 0.</para>
    /// </param>
    /// <param name="linesize">
    ///     <para>原始有符号行步长。</para>
    ///     <para>Raw signed row stride.</para>
    /// </param>
    /// <param name="rows">
    ///     <para>图像行数，必须为正。</para>
    ///     <para>Number of image rows; must be positive.</para>
    /// </param>
    /// <param name="rowBytes">
    ///     <para>每行有效字节数，必须为正。</para>
    ///     <para>Active bytes per row; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>归一后的布局。</para>
    ///     <para>The normalized layout.</para>
    /// </returns>
    /// <exception cref="InvalidDataException">
    ///     <para>指针为零、行数或行字节数非正、步长为零或其绝对值小于行字节数。</para>
    ///     <para>The pointer is zero, rows or row bytes are non-positive, or the stride is zero or smaller in magnitude than the row bytes.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>步长或跨度超出整数范围，或平面超出原生地址范围。</para>
    ///     <para>The stride or span exceeds the integer range, or the plane exceeds the native address range.</para>
    /// </exception>
    internal static MediaPlaneLayout Create(long data, int linesize, int rows, int rowBytes)
    {
        if (data == 0) throw new InvalidDataException("Plane data pointer is null.");
        // 保留原生指针的标签位，按平台地址宽度检查整个跨度。
        nuint address = unchecked((nuint)checked((nint)data));
        MediaPlaneLayout layout = Compute(address, linesize, rows, rowBytes);
        if (layout.SpanStart == 0) throw new InvalidDataException("Plane span starts at a null pointer.");
        return layout;
    }

    /// <summary>
    ///     <para>由托管缓冲内的非负偏移计算归一布局。</para>
    ///     <para>Computes the normalized layout from a non-negative managed buffer offset.</para>
    /// </summary>
    /// <param name="dataOffset">
    ///     <para>图像第 0 行在缓冲内的偏移，即 FFmpeg <c>data</c> 指针相对缓冲起点的距离。</para>
    ///     <para>Offset of image row 0 inside the buffer, i.e. the distance from the buffer start to the FFmpeg <c>data</c> pointer.</para>
    /// </param>
    /// <param name="linesize">
    ///     <para>原始有符号行步长。</para>
    ///     <para>Raw signed row stride.</para>
    /// </param>
    /// <param name="rows">
    ///     <para>图像行数，必须为正。</para>
    ///     <para>Number of image rows; must be positive.</para>
    /// </param>
    /// <param name="rowBytes">
    ///     <para>每行有效字节数，必须为正。</para>
    ///     <para>Active bytes per row; must be positive.</para>
    /// </param>
    /// <returns>
    ///     <para>归一后的布局。</para>
    ///     <para>The normalized layout.</para>
    /// </returns>
    /// <exception cref="InvalidDataException">
    ///     <para>偏移为负、行数或行字节数非正、步长为零或其绝对值小于行字节数。</para>
    ///     <para>The offset is negative, rows or row bytes are non-positive, or the stride is zero or smaller in magnitude than the row bytes.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>步长的绝对值超出 <see cref="int" /> 范围、有效跨度超出 <see cref="int" /> 范围，或跨度缓冲起始偏移下溢为负。</para>
    ///     <para>The magnitude of the stride or the effective span exceeds the <see cref="int" /> range, or the span buffer start offset underflows below zero.</para>
    /// </exception>
    internal static MediaPlaneLayout FromBufferOffset(int dataOffset, int linesize, int rows, int rowBytes)
    {
        if (dataOffset < 0) throw new InvalidDataException($"Plane data offset ({dataOffset}) is negative.");
        return Compute((nuint)dataOffset, linesize, rows, rowBytes);
    }

    /// <summary>
    ///     <para>按无符号地址或偏移计算平面跨度。</para>
    ///     <para>Computes the plane span from an unsigned address or offset.</para>
    /// </summary>
    private static MediaPlaneLayout Compute(nuint data, int linesize, int rows, int rowBytes)
    {
        if (rows <= 0) throw new InvalidDataException($"Plane row count must be positive, got {rows}.");
        if (rowBytes <= 0) throw new InvalidDataException($"Plane row bytes must be positive, got {rowBytes}.");

        // 绝对值在 64 位计算：int.MinValue 的绝对值超出 int 范围，属于整数溢出，而不是「步长不足」。
        long stride = linesize < 0 ? -(long)linesize : linesize;
        if (stride == 0 || stride < rowBytes)
            throw new InvalidDataException($"Plane stride ({linesize}) is shorter than the row bytes ({rowBytes}).");
        if (stride > int.MaxValue)
            throw new OverflowException($"Plane stride ({linesize}) cannot be represented as a non-negative {nameof(Int32)}.");

        long distance = checked((rows - 1) * stride);
        long span = checked(distance + rowBytes);
        if (span > int.MaxValue)
            throw new OverflowException($"Plane effective span ({span} bytes) exceeds the int range.");

        nuint spanStart = linesize < 0 ? checked(data - (nuint)distance) : data;
        _ = checked(spanStart + (nuint)(span - 1));
        return new MediaPlaneLayout(unchecked((long)data), rows, rowBytes, (int)stride, linesize < 0, unchecked((long)spanStart), (int)span);
    }

    /// <summary>
    ///     <para>获取指定图像行相对跨度缓冲最低地址的字节偏移。</para>
    ///     <para>Gets the byte offset of the given image row relative to the lowest address of the span buffer.</para>
    /// </summary>
    /// <param name="row">
    ///     <para>图像行号，0 为图像首行。</para>
    ///     <para>Image row index, 0 being the first image row.</para>
    /// </param>
    /// <returns>
    ///     <para>该行在跨度缓冲内的字节偏移。</para>
    ///     <para>Byte offset of the row inside the span buffer.</para>
    /// </returns>
    internal int GetRowOffset(int row) => ((BottomUp ? Rows - 1 - row : row) * Stride);

    /// <summary>
    ///     <para>获取指定图像行的内存地址。</para>
    ///     <para>Gets the memory address of the given image row.</para>
    /// </summary>
    /// <param name="row">
    ///     <para>图像行号，0 为图像首行。</para>
    ///     <para>Image row index, 0 being the first image row.</para>
    /// </param>
    /// <returns>
    ///     <para>该行的内存地址。</para>
    ///     <para>Memory address of the row.</para>
    /// </returns>
    internal long GetRowAddress(int row) => unchecked(SpanStart + GetRowOffset(row));
}

/// <summary>
///     <para>按归一布局逐行复制单个视频平面；托管与原生两个重载共用同一套步长与偏移计算。</para>
///     <para>Copies one video plane row by row according to the normalized layout; the managed and native overloads share the same stride and offset computation.</para>
/// </summary>
internal static class MediaPlaneCopy
{
    /// <summary>
    ///     <para>从托管缓冲逐行复制到目标步长布局，行尾填充字节保持不变。</para>
    ///     <para>Copies row by row from a managed buffer into the destination stride layout, leaving row padding bytes untouched.</para>
    /// </summary>
    /// <param name="source">
    ///     <para>自跨度缓冲最低地址起的源数据。</para>
    ///     <para>Source data starting at the lowest address of the span buffer.</para>
    /// </param>
    /// <param name="dataOffset">
    ///     <para>图像第 0 行在 <paramref name="source" /> 内的偏移，即 FFmpeg <c>data</c> 指针相对缓冲起点的距离。</para>
    ///     <para>Offset of image row 0 inside <paramref name="source" />, i.e. the distance from the buffer start to the FFmpeg <c>data</c> pointer.</para>
    /// </param>
    /// <param name="linesize">
    ///     <para>原始有符号行步长，负值表示图像自底向上存储。</para>
    ///     <para>Raw signed row stride; a negative value means the image is stored bottom-up.</para>
    /// </param>
    /// <param name="rows">
    ///     <para>图像行数。</para>
    ///     <para>Number of image rows.</para>
    /// </param>
    /// <param name="rowBytes">
    ///     <para>每行有效字节数。</para>
    ///     <para>Active bytes per row.</para>
    /// </param>
    /// <param name="destination">
    ///     <para>目标缓冲，步长为原步长的绝对值，长度不小于有效跨度。</para>
    ///     <para>Destination buffer with a stride equal to the absolute stride; its length must cover the effective span.</para>
    /// </param>
    /// <exception cref="InvalidDataException">
    ///     <para>布局非法、源缓冲未覆盖全部图像行，或目标缓冲小于有效跨度。</para>
    ///     <para>The layout is invalid, the source buffer does not cover every image row, or the destination is shorter than the effective span.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>有效跨度或起始偏移的计算溢出。</para>
    ///     <para>Computation of the effective span or the start offset overflowed.</para>
    /// </exception>
    internal static void Copy(ReadOnlySpan<byte> source, int dataOffset, int linesize, int rows, int rowBytes, Span<byte> destination)
    {
        MediaPlaneLayout layout = MediaPlaneLayout.FromBufferOffset(dataOffset, linesize, rows, rowBytes);
        if (layout.SpanStart + layout.EffectiveBytes > source.Length)
            throw new InvalidDataException($"Plane span ({layout.SpanStart}+{layout.EffectiveBytes}) exceeds the source buffer ({source.Length}).");
        if (destination.Length < layout.EffectiveBytes)
            throw new InvalidDataException($"Destination buffer ({destination.Length}) is shorter than the plane span ({layout.EffectiveBytes}).");

        for (int row = 0; row < layout.Rows; row++)
        {
            int offset = layout.GetRowOffset(row);
            source.Slice((int)layout.SpanStart + offset, layout.RowBytes)
                  .CopyTo(destination.Slice(row * layout.Stride, layout.RowBytes));
        }
    }

    /// <summary>
    ///     <para>从原生内存逐行复制到目标步长布局，行尾填充字节保持不变。</para>
    ///     <para>Copies row by row from native memory into the destination stride layout, leaving row padding bytes untouched.</para>
    /// </summary>
    /// <param name="data">
    ///     <para>图像第 0 行的原生地址。</para>
    ///     <para>Native address of image row 0.</para>
    /// </param>
    /// <param name="linesize">
    ///     <para>原始有符号行步长，负值表示图像自底向上存储。</para>
    ///     <para>Raw signed row stride; a negative value means the image is stored bottom-up.</para>
    /// </param>
    /// <param name="rows">
    ///     <para>图像行数。</para>
    ///     <para>Number of image rows.</para>
    /// </param>
    /// <param name="rowBytes">
    ///     <para>每行有效字节数。</para>
    ///     <para>Active bytes per row.</para>
    /// </param>
    /// <param name="destination">
    ///     <para>目标缓冲，步长为原步长的绝对值，长度不小于有效跨度。</para>
    ///     <para>Destination buffer with a stride equal to the absolute stride; its length must cover the effective span.</para>
    /// </param>
    /// <exception cref="InvalidDataException">
    ///     <para>布局非法或目标缓冲小于有效跨度。</para>
    ///     <para>The layout is invalid or the destination is shorter than the effective span.</para>
    /// </exception>
    /// <exception cref="OverflowException">
    ///     <para>有效跨度或起始地址的计算溢出。</para>
    ///     <para>Computation of the effective span or the start address overflowed.</para>
    /// </exception>
    internal static void Copy(nint data, int linesize, int rows, int rowBytes, byte[] destination) =>
        Copy(MediaPlaneLayout.Create(data, linesize, rows, rowBytes), destination);

    /// <summary>
    ///     <para>按已校验的原生布局逐行复制有效字节。</para>
    ///     <para>Copies active bytes row by row using a validated native layout.</para>
    /// </summary>
    internal static void Copy(in MediaPlaneLayout layout, byte[] destination)
    {
        if (destination.Length < layout.EffectiveBytes)
            throw new InvalidDataException($"Destination buffer ({destination.Length}) is shorter than the plane span ({layout.EffectiveBytes}).");

        for (int row = 0; row < layout.Rows; row++)
            Marshal.Copy(unchecked((nint)layout.GetRowAddress(row)), destination, row * layout.Stride, layout.RowBytes);
    }
}
