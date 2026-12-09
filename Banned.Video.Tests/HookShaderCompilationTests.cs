using System.Diagnostics;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Services;
using Banned.Video.Vulkan.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>端到端验证外部 <c>.hook</c> 的改写与编译接缝：解析真实脚本排版、改写成 Vulkan GLSL 450、交给
///         <see cref="ShadercCompiler" /> 编译，并用 <c>spirv-val --target-env vulkan1.1</c> 校验产出的 SPIR-V。</para>
///     <para>End-to-end verification of the external <c>.hook</c> rewrite/compile seam: parse a real script layout, rewrite it
///         to Vulkan GLSL 450, compile through <see cref="ShadercCompiler" />, and validate the resulting SPIR-V with
///         <c>spirv-val --target-env vulkan1.1</c>.</para>
/// </summary>
/// <remarks>
///     <para>
///         只断言字符串包含关系的改写测试无法发现宏重定义、重载歧义一类仅编译器可见的错误，因此这里必须真正编译。
///         本组用例需要本机安装 Vulkan SDK；<c>spirv-val</c> 缺失时该部分跳过。
///     </para>
///     <para>
///         Rewrite assertions limited to substring checks cannot catch errors that only a compiler sees, such as macro redefinition
///         or ambiguous overloads, so these cases compile for real. The fixture requires an installed Vulkan SDK; the
///         <c>spirv-val</c> part is skipped when that tool is absent.
///     </para>
/// </remarks>
[TestFixture]
public sealed class HookShaderCompilationTests
{
    // 典型 mpv MAIN 脚本骨架：两 Pass 串联（SAVE 命名纹理 → 下一 Pass BIND 该纹理并覆盖 MAIN），
    // 覆盖 //!BIND 去重、双 texOff 重载、//!WIDTH 缩放与 //!SAVE 主槽覆盖。
    private const string TwoPassMainScript =
        """
        //!DESC compile hook pass one
        //!HOOK MAIN
        //!BIND HOOKED
        //!SAVE TMP
        //!WIDTH HOOKED.w 2 *
        //!HEIGHT HOOKED.h 2 *
        vec4 hook()
        {
            vec4 c = HOOKED_texOff(0);
            return vec4(c.rgb * 0.5, c.a);
        }

        //!DESC compile hook pass two
        //!HOOK MAIN
        //!BIND HOOKED
        //!BIND TMP
        //!SAVE MAIN
        //!COMPONENTS 4
        vec4 hook()
        {
            vec4 a = HOOKED_texOff(vec2(1.0, -1.0));
            vec4 b = TMP_tex(TMP_pos);
            return a + b;
        }
        """;

    // LUMA 阶段骨架：验证亮度平面路径上的改写与编译同样成立。
    private const string LumaScript =
        """
        //!DESC compile hook luma
        //!HOOK LUMA
        //!BIND HOOKED
        //!SAVE HOOKED
        vec4 hook()
        {
            return vec4(HOOKED_texOff(0).r, 0.0, 0.0, 1.0);
        }
        """;

    /// <summary>
    ///     <para>验证两 Pass <c>MAIN</c> 脚本的每个 Pass 都能编译出通过 <c>spirv-val</c> 的 SPIR-V。</para>
    ///     <para>Verifies every pass of the two-pass <c>MAIN</c> script compiles to SPIR-V accepted by <c>spirv-val</c>.</para>
    /// </summary>
    [Test]
    public void TwoPassMainScript_RewritesAndCompiles()
    {
        MpvHookShader shader = MpvHookParser.Parse("two_pass_main.hook", TwoPassMainScript);

        Assert.Multiple(() =>
        {
            Assert.That(shader.Passes, Has.Count.EqualTo(2));
            Assert.That(shader.Diagnostics, Is.Empty);
        });

        using ShadercCompiler compiler = new();
        for (int i = 0; i < shader.Passes.Count; i++)
        {
            string glsl = VulkanGlsl450Rewriter.Rewrite(shader.Passes[i]);
            ReadOnlyMemory<byte> spirv = compiler.CompileFragment(glsl, $"two_pass_main.hook#pass{i}");

            Assert.That(spirv.Length, Is.GreaterThan(0), $"Pass {i} 编译结果为空。");
            Assert.That(BitConverter.ToUInt32(spirv.Span), Is.EqualTo(0x07230203u), $"Pass {i} 不是合法 SPIR-V。");
            AssertSpirvValid(spirv, $"two_pass_main#pass{i}");
        }
    }

    /// <summary>
    ///     <para>验证 <c>LUMA</c> 脚本改写后同样编译并通过 <c>spirv-val</c> 校验。</para>
    ///     <para>Verifies a rewritten <c>LUMA</c> script also compiles and passes <c>spirv-val</c>.</para>
    /// </summary>
    [Test]
    public void LumaScript_RewritesAndCompiles()
    {
        MpvHookShader shader = MpvHookParser.Parse("luma.hook", LumaScript);
        Assert.That(shader.Passes, Has.Count.EqualTo(1));

        string glsl = VulkanGlsl450Rewriter.Rewrite(shader.Passes[0]);

        using ShadercCompiler compiler = new();
        ReadOnlyMemory<byte> spirv = compiler.CompileFragment(glsl, "luma.hook#pass0");

        Assert.That(BitConverter.ToUInt32(spirv.Span), Is.EqualTo(0x07230203u));
        AssertSpirvValid(spirv, "luma#pass0");
    }

    /// <summary>
    ///     <para>验证改写产物是稳定输入：同一 Pass 重复改写得到完全相同的文本，因而共享同一份 SPIR-V 缓存。</para>
    ///     <para>Verifies the rewrite output is a stable input: rewriting the same pass twice yields identical text and therefore shares one SPIR-V cache entry.</para>
    /// </summary>
    [Test]
    public void Rewrite_IsDeterministic_AndHitsCompilationCache()
    {
        MpvHookShader shader = MpvHookParser.Parse("two_pass_main.hook", TwoPassMainScript);
        MpvHookPass pass = shader.Passes[0];

        string first = VulkanGlsl450Rewriter.Rewrite(pass);
        string second = VulkanGlsl450Rewriter.Rewrite(pass);

        Assert.That(second, Is.EqualTo(first));

        using ShadercCompiler compiler = new();
        compiler.CompileFragment(first, "deterministic#pass0");
        compiler.CompileFragment(second, "deterministic#pass0");

        Assert.Multiple(() =>
        {
            Assert.That(compiler.CompileCount, Is.EqualTo(1), "同一源码重复编译应命中缓存。");
            Assert.That(compiler.CacheHitCount, Is.EqualTo(1));
        });
    }

    // 把编译产物写入临时文件后交给 spirv-val；工具缺失时跳过校验部分而不让用例失败。
    private static void AssertSpirvValid(ReadOnlyMemory<byte> spirv, string description)
    {
        string? spirvVal = LocateSpirvVal();
        if (spirvVal is null) Assert.Ignore($"未找到 spirv-val，跳过 {description} 的 SPIR-V 校验（需要 Vulkan SDK）。");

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