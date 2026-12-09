using System.Diagnostics;
using Banned.Video.Vulkan.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 <see cref="ShadercCompiler" />：最小片元着色器编译出合法 SPIR-V 头与四字节对齐长度、
///         SHA-256 内存缓存命中与未命中计数、语法错误时携带 shaderc 错误全文的异常、实际加载的原生库路径，
///         以及编译产物通过 <c>spirv-val --target-env vulkan1.1</c> 校验。</para>
///     <para>Verifies <see cref="ShadercCompiler" />: a minimal fragment shader yields a valid SPIR-V header and 4-byte aligned
///         length, the SHA-256 in-memory cache hit/miss counters, the exception carrying shaderc's full error text for a syntax
///         error, the actually loaded native library path, and that the compiled output passes
///         <c>spirv-val --target-env vulkan1.1</c>.</para>
/// </summary>
/// <remarks>
///     <para>
///         本组测试需要本机提供 <c>shaderc_shared</c> 原生库与 <c>spirv-val</c>，即安装 Vulkan SDK。
///         编译器按应用目录、<c>VULKAN_SDK</c> / <c>VK_SDK_PATH</c>、<c>C:\VulkanSDK</c> 最高版本、系统搜索路径的顺序探测，
///         因此未设置环境变量时仍应能找到 SDK 安装；<c>spirv-val</c> 用例在找不到该工具时跳过。
///     </para>
///     <para>
///         This fixture requires the <c>shaderc_shared</c> native library and <c>spirv-val</c>, that is, an installed Vulkan SDK.
///         The compiler probes the application directory, the <c>VULKAN_SDK</c> / <c>VK_SDK_PATH</c> variables, the
///         highest-versioned SDK under <c>C:\VulkanSDK</c>, and finally the system search path, so an SDK is still found without
///         the environment variables; the <c>spirv-val</c> case is skipped when that tool is absent.
///     </para>
/// </remarks>
[TestFixture]
public sealed class ShadercCompilerTests
{
    private const string MinimalFragment =
        """
        #version 450
        layout(location = 0) in vec2 vUv;
        layout(location = 0) out vec4 oFragColor;
        void main()
        {
            oFragColor = vec4(vUv, 0.0, 1.0);
        }
        """;

    private const string BrokenFragment =
        """
        #version 450
        layout(location = 0) out vec4 oFragColor;
        void main()
        {
            oFragColor = undefined_symbol_xyz;
        }
        """;

    private const uint SpirvMagicNumber = 0x07230203;

    /// <summary>
    ///     <para>验证最小合法片元着色器编译结果以 SPIR-V magic number 开头且长度按 4 字节对齐。</para>
    ///     <para>Verifies a minimal valid fragment shader compiles to a module starting with the SPIR-V magic number and a 4-byte aligned length.</para>
    /// </summary>
    [Test]
    public void CompileFragment_MinimalShader_ReturnsSpirvMagicAndAlignedLength()
    {
        using ShadercCompiler compiler = new();

        ReadOnlyMemory<byte> spirv = compiler.CompileFragment(MinimalFragment, "minimal.frag");

        Assert.Multiple(() =>
        {
            Assert.That(spirv.Length, Is.GreaterThan(0));
            Assert.That(spirv.Length % 4, Is.Zero, "SPIR-V 长度必须是 4 字节的倍数。");
            Assert.That(BitConverter.ToUInt32(spirv.Span), Is.EqualTo(SpirvMagicNumber));
            Assert.That(compiler.CompileCount, Is.EqualTo(1));
        });
    }

    /// <summary>
    ///     <para>验证同一份 GLSL 第二次编译命中内存缓存：只有一次未命中、一次命中，且不再调用 shaderc。</para>
    ///     <para>Verifies compiling the same GLSL twice hits the in-memory cache: one miss, one hit, and no further shaderc call.</para>
    /// </summary>
    [Test]
    public void CompileFragment_SameSourceTwice_ServesSecondCallFromCache()
    {
        using ShadercCompiler compiler = new();

        ReadOnlyMemory<byte> first  = compiler.CompileFragment(MinimalFragment, "cached.frag");
        ReadOnlyMemory<byte> second = compiler.CompileFragment(MinimalFragment, "cached.frag");

        Assert.Multiple(() =>
        {
            Assert.That(compiler.CacheMissCount, Is.EqualTo(1));
            Assert.That(compiler.CacheHitCount, Is.EqualTo(1));
            Assert.That(compiler.CompileCount, Is.EqualTo(1));
            Assert.That(second.Span.SequenceEqual(first.Span), Is.True);
        });
    }

    /// <summary>
    ///     <para>验证语法错误抛出 <see cref="InvalidOperationException" />，且消息包含 shaderc 返回的非空错误文本。</para>
    ///     <para>Verifies a syntax error throws <see cref="InvalidOperationException" /> whose message contains shaderc's non-empty error text.</para>
    /// </summary>
    [Test]
    public void CompileFragment_SyntaxError_ThrowsWithShadercErrorMessage()
    {
        using ShadercCompiler compiler = new();

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => compiler.CompileFragment(BrokenFragment, "broken.frag"))!;

        Assert.Multiple(() =>
        {
            Assert.That(exception.Message, Does.Contain("broken.frag"));
            Assert.That(exception.Message, Does.Contain("undefined_symbol_xyz"));
            Assert.That(compiler.CompileCount, Is.EqualTo(1));
            Assert.That(compiler.CacheHitCount, Is.Zero);
        });
    }

    /// <summary>
    ///     <para>验证 <see cref="ShadercCompiler.LoadedLibraryPath" /> 非空且指向实际存在的文件，供旁路库部署自检断言。</para>
    ///     <para>Verifies <see cref="ShadercCompiler.LoadedLibraryPath" /> is non-empty and points to an existing file, supporting self-test assertions about side-by-side library deployment.</para>
    /// </summary>
    [Test]
    public void LoadedLibraryPath_PointsToExistingFile()
    {
        using ShadercCompiler compiler = new();

        // 先编译一次，确保原生库已按探测顺序加载并记录路径。
        compiler.CompileFragment(MinimalFragment, "probe.frag");

        string? path = compiler.LoadedLibraryPath;

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.Not.Null.And.Not.Empty);
            Assert.That(File.Exists(path), Is.True, $"实际加载的原生库路径不存在：{path}");
        });
    }

    /// <summary>
    ///     <para>把编译产物写入临时文件并调用 <c>spirv-val --target-env vulkan1.1</c> 校验；工具缺失时跳过该用例。</para>
    ///     <para>Writes the compiled module to a temporary file and validates it with <c>spirv-val --target-env vulkan1.1</c>; the case is skipped when the tool is missing.</para>
    /// </summary>
    [Test]
    public void CompileFragment_ProducesSpirvAcceptedBySpirvVal()
    {
        string? spirvVal = LocateSpirvVal();
        if (spirvVal is null) Assert.Ignore("未找到 spirv-val，跳过 SPIR-V 校验用例（需要 Vulkan SDK）。");

        using ShadercCompiler compiler = new();
        ReadOnlyMemory<byte> spirv = compiler.CompileFragment(MinimalFragment, "validated.frag");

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
                        $"spirv-val 校验失败：{standardOutput}{standardError}");
        }
        finally
        {
            // 不把验证用的临时文件留在仓库或系统临时目录。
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

    // spirv-val 与 shaderc 同属 Vulkan SDK：优先环境变量，再回退 Windows 默认安装根目录的最高版本。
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
                best        = candidate;
                bestVersion = version;
            }
        }

        return best;
    }
}
