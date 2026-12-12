using Avalonia;
using Avalonia.Controls;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Screen = Avalonia.Platform.Screen;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>按自检参数选择显示器并描述其物理边界。</para>
///     <para>Selects a display for self-tests and describes its physical bounds.</para>
/// </summary>
internal static class SelfTestScreens
{
    private const string PrimaryScreenSelector = "primary";

    /// <summary>
    ///     <para>按选择器在当前显示器列表中解析自检目标屏：<c>primary</c> 取主屏，<c>WxH</c> 按 <see cref="Screen.Bounds" /> 像素宽高精确匹配且必须唯一。</para>
    ///     <para>Resolves the self-test target display from the current display list by selector: <c>primary</c> picks the primary screen, and <c>WxH</c> matches the <see cref="Screen.Bounds" /> pixel dimensions exactly and must be unique.</para>
    /// </summary>
    /// <param name="screens">
    ///     <para>当前显示器列表。</para>
    ///     <para>The current display list.</para>
    /// </param>
    /// <param name="selector">
    ///     <para>命令行给出的原始选择器。</para>
    ///     <para>The raw selector given on the command line.</para>
    /// </param>
    /// <param name="screen">
    ///     <para>成功时返回唯一匹配的目标屏。</para>
    ///     <para>Receives the uniquely matched target display on success.</para>
    /// </param>
    /// <param name="failure">
    ///     <para>失败时返回失败原因，并逐一列出全部可用屏的矩形与缩放。</para>
    ///     <para>Receives the failure reason on failure, listing every available display with its bounds and scaling.</para>
    /// </param>
    /// <returns>
    ///     <para>唯一匹配到目标屏时返回 <see langword="true" />；选择器为空或格式无效、无匹配、匹配到多块同尺寸屏时返回 <see langword="false" />。</para>
    ///     <para><see langword="true" /> when exactly one display matches; <see langword="false" /> when the selector is empty or malformed, matches nothing, or matches several same-sized displays.</para>
    /// </returns>
    internal static bool TrySelectScreen(Screens screens, string selector, [NotNullWhen(true)] out Screen? screen, out string failure)
    {
        screen  = null;
        failure = string.Empty;

        if (string.IsNullOrWhiteSpace(selector))
        {
            failure = "selector is empty";
        }
        else if (string.Equals(selector, PrimaryScreenSelector, StringComparison.OrdinalIgnoreCase))
        {
            screen = screens.Primary;
            if (screen is null)
                failure = "no primary screen";
        }
        else if (TryParsePixelSize(selector, out int width, out int height))
        {
            int matchCount = 0;
            foreach (Screen candidate in screens.All)
            {
                if (candidate.Bounds.Width == width && candidate.Bounds.Height == height)
                {
                    matchCount++;
                    screen = candidate;
                }
            }

            if (matchCount == 0)
                failure = $"no screen has bounds {width}x{height}";
            else if (matchCount > 1)
            {
                screen  = null;
                failure = $"{matchCount} screens have bounds {width}x{height}, selector is ambiguous";
            }
        }
        else
        {
            failure = $"invalid selector \"{selector}\" (expected \"{PrimaryScreenSelector}\" or WxH)";
        }

        if (screen is null)
            failure += $"; available screens: {DescribeScreens(screens)}";

        return screen is not null;
    }

    // 严格解析 WxH（分隔符 x 不区分大小写），不接受空白与符号，避免笔误被当成有效尺寸。
    private static bool TryParsePixelSize(string selector, out int width, out int height)
    {
        width  = 0;
        height = 0;

        int separator = selector.AsSpan().IndexOfAny('x', 'X');
        return separator > 0 &&
               separator < selector.Length - 1 &&
               int.TryParse(selector.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out width) &&
               int.TryParse(selector.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out height) &&
               width > 0 &&
               height > 0;
    }

    private static string DescribeScreens(Screens screens)
    {
        StringBuilder builder = new();
        foreach (Screen screen in screens.All)
        {
            if (builder.Length > 0)
                builder.Append(", ");

            builder.Append(FormatScreenBounds(screen.Bounds)).Append(" scale=")
                   .Append(screen.Scaling.ToString(CultureInfo.InvariantCulture));
        }

        return builder.Length > 0 ? builder.ToString() : "none";
    }

    /// <summary>
    ///     <para>格式化显示器的物理像素边界。</para>
    ///     <para>Formats physical display bounds in pixels.</para>
    /// </summary>
    internal static string FormatScreenBounds(PixelRect bounds) =>
        $"({bounds.X},{bounds.Y})-({bounds.Right},{bounds.Bottom})";
}
