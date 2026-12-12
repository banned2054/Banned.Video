namespace Banned.Video.Core.Services;

/// <summary>
///     <para>直出在获取呈现图像前拒绝了不兼容的源帧。宿主可继续调度后续帧。</para>
///     <para>Direct rendering rejected an incompatible source frame before image acquisition. The host can keep scheduling frames.</para>
/// </summary>
internal sealed class FrameRejectedException : NotSupportedException
{
    /// <summary>
    ///     <para>保留源资源重建的原始错误及诊断文本。</para>
    ///     <para>Preserves the original source rebuild exception and its diagnostic message.</para>
    /// </summary>
    internal FrameRejectedException(Exception innerException) : base(innerException.Message, innerException) { }
}
