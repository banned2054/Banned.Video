using System.Reflection;

namespace Banned.Video.Vulkan.Utils;

/// <summary>
///     <para>从程序集嵌入资源读取构建期编译的内置 GLSL 450 SPIR-V 字节码，并在类型初始化时缓存。</para>
///     <para>Reads the built-in GLSL 450 SPIR-V bytecode compiled at build time from assembly embedded resources and caches it during type initialization.</para>
/// </summary>
/// <remarks>
///     <para>
///         资源逻辑名固定为 <c>Banned.Video.Vulkan.Shaders.&lt;源文件名&gt;.spv</c>，由项目文件的着色器编译目标写入。
///         资源缺失或长度非法时抛出包含逻辑名与程序集现有资源列表的异常，便于定位构建配置问题。
///         本类型只用于初始化路径，不参与每帧渲染热路径。
///     </para>
///     <para>
///         Resource logical names are fixed as <c>Banned.Video.Vulkan.Shaders.&lt;source file name&gt;.spv</c>, emitted by the
///         project's shader compilation target. A missing or malformed resource throws an exception that includes the
///         logical name and the assembly's existing resource names to aid build configuration diagnosis. This type is
///         used only on initialization paths and never on the per-frame rendering hot path.
///     </para>
/// </remarks>
internal static class BuiltInShaders
{
    private const string ResourcePrefix = "Banned.Video.Vulkan.Shaders.";
    private const int SpirVMagicNumber = 0x07230203;

    private static readonly byte[] s_fullscreenVertex = ReadResource(ResourcePrefix + "fullscreen.vert.spv");
    private static readonly byte[] s_yuvToRgbFragment = ReadResource(ResourcePrefix + "yuv_to_rgb.frag.spv");
    private static readonly byte[] s_hdrToneMapFragment = ReadResource(ResourcePrefix + "hdr_tonemap.frag.spv");
    private static readonly byte[] s_debandFragment = ReadResource(ResourcePrefix + "deband.frag.spv");
    private static readonly byte[] s_scaleFragment = ReadResource(ResourcePrefix + "scale.frag.spv");
    private static readonly byte[] s_presentVideoFragment = ReadResource(ResourcePrefix + "present_video.frag.spv");
    private static readonly byte[] s_lumaNormalizeFragment = ReadResource(ResourcePrefix + "luma_normalize.frag.spv");

    /// <summary>
    ///     <para>获取全屏三角形顶点着色器的 SPIR-V 字节码。</para>
    ///     <para>Gets the SPIR-V bytecode of the fullscreen-triangle vertex shader.</para>
    /// </summary>
    internal static ReadOnlySpan<byte> FullscreenVertex => s_fullscreenVertex;

    /// <summary>
    ///     <para>获取 YUV 转 RGB 色彩矩阵片元着色器的 SPIR-V 字节码。</para>
    ///     <para>Gets the SPIR-V bytecode of the YUV-to-RGB color matrix fragment shader.</para>
    /// </summary>
    internal static ReadOnlySpan<byte> YuvToRgbFragment => s_yuvToRgbFragment;

    /// <summary>
    ///     <para>获取 HDR 转 SDR 色调映射片元着色器的 SPIR-V 字节码。</para>
    ///     <para>Gets the SPIR-V bytecode of the HDR-to-SDR tone mapping fragment shader.</para>
    /// </summary>
    internal static ReadOnlySpan<byte> HdrToneMapFragment => s_hdrToneMapFragment;

    /// <summary>
    ///     <para>获取去色带片元着色器的 SPIR-V 字节码。</para>
    ///     <para>Gets the SPIR-V bytecode of the Deband fragment shader.</para>
    /// </summary>
    internal static ReadOnlySpan<byte> DebandFragment => s_debandFragment;

    /// <summary>
    ///     <para>获取视频缩放片元着色器的 SPIR-V 字节码。</para>
    ///     <para>Gets the SPIR-V bytecode of the video scaling fragment shader.</para>
    /// </summary>
    internal static ReadOnlySpan<byte> ScaleFragment => s_scaleFragment;

    /// <summary>
    ///     <para>获取最终视频呈现片元着色器（含蓝噪声抖动）的 SPIR-V 字节码。</para>
    ///     <para>Gets the SPIR-V bytecode of the final video presentation fragment shader (with blue-noise dithering).</para>
    /// </summary>
    internal static ReadOnlySpan<byte> PresentVideoFragment => s_presentVideoFragment;

    /// <summary>
    ///     <para>获取亮度平面归一化片元着色器的 SPIR-V 字节码；仅在存在激活的 <c>LUMA</c> hook 时使用。</para>
    ///     <para>Gets the SPIR-V bytecode of the luma-plane normalization fragment shader, used only when an active <c>LUMA</c> hook exists.</para>
    /// </summary>
    internal static ReadOnlySpan<byte> LumaNormalizeFragment => s_lumaNormalizeFragment;

    // 只读取一次嵌入资源；资源名与长度校验都在类型初始化路径完成，失败信息直接指出缺失的资源。
    private static byte[] ReadResource(string resourceName)
    {
        Assembly assembly = typeof(BuiltInShaders).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);

        if (stream is null)
        {
            string[] available = assembly.GetManifestResourceNames();
            Array.Sort(available, StringComparer.Ordinal);

            throw new InvalidOperationException(
                $"未找到嵌入着色器资源 {resourceName}；程序集现有资源：{string.Join(", ", available)}。");
        }

        byte[] bytecode = new byte[stream.Length];
        stream.ReadExactly(bytecode);

        if (bytecode.Length < sizeof(uint) || (bytecode.Length & 3) != 0)
        {
            throw new InvalidOperationException($"嵌入着色器资源 {resourceName} 的长度 {bytecode.Length} 不是有效的 SPIR-V 字长。");
        }

        uint magicNumber = BitConverter.ToUInt32(bytecode, 0);
        if (magicNumber != SpirVMagicNumber)
        {
            throw new InvalidOperationException(
                $"嵌入着色器资源 {resourceName} 不是有效的 SPIR-V 模块：魔数为 0x{magicNumber:X8}，应为 0x{SpirVMagicNumber:X8}。");
        }

        return bytecode;
    }
}
