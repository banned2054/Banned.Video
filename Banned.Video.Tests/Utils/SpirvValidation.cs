using System.Diagnostics;

namespace Banned.Video.Tests.Utils;

/// <summary>
///     <para>用本机 Vulkan SDK 校验测试编译的 SPIR-V。</para>
///     <para>Validates SPIR-V compiled by tests using the local Vulkan SDK.</para>
/// </summary>
internal static class SpirvValidation
{
    /// <summary>
    ///     <para>定位校验器，缺少工具时跳过当前测试。</para>
    ///     <para>Locates the validator or skips the current test when unavailable.</para>
    /// </summary>
    internal static string RequireValidator(string description)
    {
        string? spirvVal = LocateSpirvVal();
        if (spirvVal is null) Assert.Ignore($"未找到 spirv-val，跳过 {description} 的 SPIR-V 校验（需要 Vulkan SDK）。");
        return spirvVal;
    }

    /// <summary>
    ///     <para>用 Vulkan 1.1 目标环境校验单个模块，并清理临时文件。</para>
    ///     <para>Validates one module against Vulkan 1.1 and cleans up the temporary file.</para>
    /// </summary>
    internal static void AssertValid(ReadOnlyMemory<byte> spirv, string description, string? spirvVal = null)
    {
        spirvVal ??= RequireValidator(description);
        string temporaryPath = Path.Combine(Path.GetTempPath(), $"banned-video-{Guid.NewGuid():N}.spv");
        try
        {
            File.WriteAllBytes(temporaryPath, spirv.ToArray());

            ProcessStartInfo startInfo = new(spirvVal)
            {
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
            };
            startInfo.ArgumentList.Add("--target-env");
            startInfo.ArgumentList.Add("vulkan1.1");
            startInfo.ArgumentList.Add(temporaryPath);

            using Process process = Process.Start(startInfo)!;
            string standardOutput = process.StandardOutput.ReadToEnd();
            string standardError  = process.StandardError.ReadToEnd();
            process.WaitForExit();

            Assert.That(process.ExitCode, Is.Zero,
                        $"{description} 的 SPIR-V 校验失败：{standardOutput}{standardError}");
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
                // 删除失败不影响校验结论。
            }
        }
    }

    // spirv-val 属 Vulkan SDK：优先环境变量，再回退 Windows 默认安装根目录的最高版本。
    private static string? LocateSpirvVal()
    {
        string fileName = OperatingSystem.IsWindows() ? "spirv-val.exe" : "spirv-val";

        foreach (string variable in new[] { "VULKAN_SDK", "VK_SDK_PATH" })
        {
            string? root = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(root)) continue;

            string candidate = Path.Combine(root.TrimEnd(Path.DirectorySeparatorChar), "Bin", fileName);
            if (File.Exists(candidate)) return candidate;
        }

        if (!OperatingSystem.IsWindows()) return null;

        const string sdkRoot = @"C:\VulkanSDK";
        if (!Directory.Exists(sdkRoot)) return null;

        string? best = null;
        Version? bestVersion = null;

        foreach (string directory in Directory.EnumerateDirectories(sdkRoot))
        {
            if (!Version.TryParse(Path.GetFileName(directory), out Version? version)) continue;

            string candidate = Path.Combine(directory, "Bin", fileName);
            if (!File.Exists(candidate)) continue;

            if (bestVersion is null || version.CompareTo(bestVersion) > 0)
            {
                best         = candidate;
                bestVersion  = version;
            }
        }

        return best;
    }
}
