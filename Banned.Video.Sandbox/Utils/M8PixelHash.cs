using System.Buffers.Binary;
using System.Security.Cryptography;
using Banned.Video.FFmpeg;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>有效像素哈希的固定算法定义，供解码、回读与窗口验收报告共用：按平面 0..N−1 依次拼接「LE32(行字节数) ‖ LE32(行数) ‖ 行主序的有效像素字节（不含行尾填充）」，整体取 SHA-256，输出小写十六进制。</para>
///     <para>Fixed effective pixel hash algorithm shared by the decode, readback and window reports: for each plane 0..N−1 concatenate "LE32(row bytes) ‖ LE32(rows) ‖ row-major active pixel bytes without row padding)", hash the whole stream with SHA-256 and emit lowercase hex.</para>
/// </summary>
/// <remarks>
///     <para>定义一旦固定不得改动；解码报告与回读报告比对的是同一算法下的取值。</para>
///     <para>The definition is frozen once published; decode and readback reports compare values produced by this same algorithm.</para>
/// </remarks>
internal static class M8PixelHash
{
    /// <summary>
    ///     <para>计算一帧解码视频的有效像素哈希。</para>
    ///     <para>Computes the effective pixel hash of one decoded video frame.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>尚未释放的解码帧。</para>
    ///     <para>A decoded frame that has not been disposed.</para>
    /// </param>
    /// <returns>
    ///     <para>SHA-256 的小写十六进制。</para>
    ///     <para>Lowercase hex of the SHA-256.</para>
    /// </returns>
    /// <exception cref="ObjectDisposedException">
    ///     <para>帧已释放。</para>
    ///     <para>The frame has been disposed.</para>
    /// </exception>
    internal static string Compute(DecodedVideoFrame frame)
    {
        Span<byte> digest = stackalloc byte[M8PixelHasher.DigestBytes];
        using var hasher = new M8PixelHasher();
        hasher.ComputeDigest(frame, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    ///     <para>把一个平面按固定定义追加到哈希：行字节数与行数各写 4 字节小端，随后逐行追加有效字节，跳过行尾填充。</para>
    ///     <para>Appends one plane to the hash per the fixed definition: row bytes and rows as 4-byte little-endian values, then the active bytes row by row, skipping row padding.</para>
    /// </summary>
    /// <param name="hash">
    ///     <para>调用方持有的 SHA-256 增量哈希。</para>
    ///     <para>The caller-owned incremental SHA-256.</para>
    /// </param>
    /// <param name="data">
    ///     <para>平面数据。</para>
    ///     <para>Plane data.</para>
    /// </param>
    /// <param name="rowBytes">
    ///     <para>每行不含行尾填充的有效字节数。</para>
    ///     <para>Active bytes per row without padding.</para>
    /// </param>
    /// <param name="rows">
    ///     <para>行数。</para>
    ///     <para>Number of rows.</para>
    /// </param>
    /// <param name="stride">
    ///     <para>步长字节数，不小于行字节数。</para>
    ///     <para>Stride in bytes, never smaller than the row byte count.</para>
    /// </param>
    internal static void AppendPlane(IncrementalHash hash, ReadOnlySpan<byte> data, int rowBytes, int rows, int stride)
    {
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentOutOfRangeException.ThrowIfNegative(rowBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, rowBytes);

        Span<byte> header = stackalloc byte[sizeof(uint) * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)rowBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(header[sizeof(uint)..], (uint)rows);
        hash.AppendData(header);
        for (int row = 0; row < rows; row++) hash.AppendData(data.Slice(row * stride, rowBytes));
    }
}

/// <summary>
///     <para>可复用的有效像素哈希器：增量哈希对象只创建一次，摘要直接写入调用方给的缓冲，稳态调用零堆分配，供渲染热路径内的提交前回调使用。算法与 <see cref="M8PixelHash.Compute" /> 完全相同。</para>
///     <para>Reusable effective pixel hasher: the incremental hash object is created once and the digest is written straight into a caller-provided buffer, so steady-state calls allocate nothing; it serves the pre-submit hook inside the render hot path. The algorithm is exactly that of <see cref="M8PixelHash.Compute" />.</para>
/// </summary>
internal sealed class M8PixelHasher : IDisposable
{
    /// <summary>
    ///     <para>SHA-256 摘要的字节数。</para>
    ///     <para>Byte length of a SHA-256 digest.</para>
    /// </summary>
    internal const int DigestBytes = 32;

    private IncrementalHash? _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    /// <summary>
    ///     <para>计算一帧解码视频的有效像素哈希，摘要写入 <paramref name="destination" /> 的前 32 字节。</para>
    ///     <para>Computes the effective pixel hash of one decoded video frame and writes the digest into the first 32 bytes of <paramref name="destination" />.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>尚未释放的解码帧。</para>
    ///     <para>A decoded video frame that has not been disposed.</para>
    /// </param>
    /// <param name="destination">
    ///     <para>至少 32 字节的目标跨度。</para>
    ///     <para>Destination span of at least 32 bytes.</para>
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <para><paramref name="frame" /> 为 <see langword="null" />。</para>
    ///     <para><paramref name="frame" /> is <see langword="null" />.</para>
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="destination" /> 短于 32 字节。</para>
    ///     <para><paramref name="destination" /> is shorter than 32 bytes.</para>
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    ///     <para>帧或本哈希器已释放。</para>
    ///     <para>The frame or this hasher has been disposed.</para>
    /// </exception>
    internal void ComputeDigest(DecodedVideoFrame frame, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, DigestBytes);
        IncrementalHash hash = _hash ?? throw new ObjectDisposedException(nameof(M8PixelHasher));
        for (int plane = 0; plane < frame.PlaneCount; plane++)
        {
            M8PixelHash.AppendPlane(hash, frame.GetPlane(plane), frame.GetPlaneRowBytes(plane), frame.GetPlaneHeight(plane), frame.GetPlaneStride(plane));
        }

        hash.GetHashAndReset(destination[..DigestBytes]);
    }

    /// <summary>
    ///     <para>释放哈希器；释放后不得再调用 <see cref="ComputeDigest" />。</para>
    ///     <para>Releases the hasher; <see cref="ComputeDigest" /> must not be called afterwards.</para>
    /// </summary>
    public void Dispose()
    {
        _hash?.Dispose();
        _hash = null;
    }
}
