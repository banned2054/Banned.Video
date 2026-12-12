namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>解析沙盒外部着色器参数，拒绝无法验证脚本的自检模式。</para>
///     <para>Parses sandbox shader arguments and rejects modes that cannot verify external scripts.</para>
/// </summary>
internal static class HookArguments
{
    /// <summary>
    ///     <para>仅合成模式不接受外部脚本。其他模式保留缺参错误供界面和自检报告使用。</para>
    ///     <para>Rejects external scripts in composition-only mode. Other modes keep missing arguments for UI and test reporting.</para>
    /// </summary>
    internal static bool TryParse(string[] args, bool compositionOnly, out (string? Path, string? Error) hook)
    {
        const string name = "--hook";
        const string prefix = "--hook=";
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            bool separate = arg.Equals(name, StringComparison.OrdinalIgnoreCase);
            if (!separate && !arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (compositionOnly)
            {
                hook = (null, "仅合成自检不支持 --hook / Composition-only self-tests do not support --hook.");
                return false;
            }

            string? path = separate ? args.ElementAtOrDefault(i + 1) : arg[prefix.Length..];
            string option = separate ? name : prefix;
            hook = string.IsNullOrWhiteSpace(path)
                ? (null, $"命令行参数 {option} 缺少脚本路径 / The {option} command-line argument is missing its script path.")
                : (path, null);
            return true;
        }

        hook = default;
        return true;
    }
}
