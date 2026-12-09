namespace Banned.Video.Core.Models;

/// <summary>
///     <para>在阶段开始前已存在、可被 <c>//!BIND</c> 引用的外部纹理槽：名称与像素尺寸。</para>
///     <para>An external texture slot that already exists before the stage runs and can be referenced by <c>//!BIND</c>: its name and pixel size.</para>
/// </summary>
/// <param name="Name">
///     <para>脚本中用于 <c>//!BIND</c> 与尺寸变量的纹理名，按大小写不敏感匹配；不得为空。</para>
///     <para>The texture name used by <c>//!BIND</c> and size variables in scripts, matched case-insensitively; must not be empty.</para>
/// </param>
/// <param name="Width">
///     <para>该纹理的宽度（像素），必须为正。</para>
///     <para>The texture width in pixels; must be positive.</para>
/// </param>
/// <param name="Height">
///     <para>该纹理的高度（像素），必须为正。</para>
///     <para>The texture height in pixels; must be positive.</para>
/// </param>
public readonly record struct HookExternalSlot(string Name, int Width, int Height);