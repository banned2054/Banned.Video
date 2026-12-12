namespace Banned.Video.Core.Services;

/// <summary>
///     <para>当前共享纹理尺寸超限。尺寸变化后可重新协商共享能力。</para>
///     <para>The requested shared texture size exceeds the limits. Sharing can be renegotiated after a size change.</para>
/// </summary>
internal sealed class SharedTextureSizeUnsupportedException : NotSupportedException
{
    /// <summary>
    ///     <para>记录共享目标的请求尺寸和实际可用上限。</para>
    ///     <para>Records the requested shared target size and the applicable limits.</para>
    /// </summary>
    internal SharedTextureSizeUnsupportedException(string message) : base(message) { }
}
