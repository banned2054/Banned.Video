using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>通过 <c>shaderc</c> C API 把 Vulkan GLSL 450 源码编译为 SPIR-V，并按源码 SHA-256 摘要做内存缓存。</para>
///     <para>Compiles Vulkan GLSL 450 sources to SPIR-V through the <c>shaderc</c> C API and caches the result in memory keyed by the source SHA-256 digest.</para>
/// </summary>
/// <remarks>
///     <para>
///         原生库按固定优先级产出候选：应用目录旁路、<c>VULKAN_SDK</c> / <c>VK_SDK_PATH</c> 环境变量、Windows 下
///         <c>C:\VulkanSDK</c> 中版本号最高的 SDK，最后回退系统默认搜索路径。每个候选都实际尝试加载，第一个成功者胜出，
///         因此损坏或架构不匹配的文件会跳过而不是终止进程；实际加载路径记录在 <see cref="LoadedLibraryPath" /> 供诊断。
///         目标环境固定为 Vulkan 1.1 与性能优化等级。实例销毁后不可再用；
///         同一实例的编译调用可以并发进入，但不得与 <see cref="Dispose" /> 并发。
///     </para>
///     <para>
///         The native library is probed as an ordered candidate sequence: next to the application, under the
///         <c>VULKAN_SDK</c> / <c>VK_SDK_PATH</c> environment variables, in the highest-versioned SDK under
///         <c>C:\VulkanSDK</c> on Windows, and finally the system default search path. Every candidate is actually loaded and
///         the first success wins, so a corrupt or wrong-architecture file is skipped instead of terminating the process; the
///         actual loaded path is recorded in <see cref="LoadedLibraryPath" /> for diagnostics. The target environment is fixed
///         to Vulkan 1.1 with the performance optimization level. An instance is unusable after disposal; compilation calls on
///         the same instance may run concurrently, but must not overlap <see cref="Dispose" />.
///     </para>
/// </remarks>
internal sealed partial class ShadercCompiler : IDisposable
{
    // 以下数值逐一核对自 Vulkan SDK 1.4.363.1 的 shaderc.h / env.h：
    // shaderc_target_env_vulkan = 0、shaderc_env_version_vulkan_1_1 = (1 << 22) | (1 << 12)、
    // shaderc_fragment_shader = 1（vertex = 0 之后）、shaderc_optimization_level_performance = 2、
    // shaderc_compilation_status_success = 0。
    private const int TargetEnvironmentVulkan = 0;
    private const uint EnvironmentVersionVulkan11 = (1u << 22) | (1u << 12);
    private const int FragmentShaderKind = 1;
    private const int OptimizationLevelPerformance = 2;
    private const int CompilationStatusSuccess = 0;

    private const string LibraryName = "shaderc_shared";
    private const string WindowsLibraryFile = "shaderc_shared.dll";
    private const string UnixLibraryFile = "libshaderc_shared.so";
    private const string MacLibraryFile = "libshaderc_shared.dylib";
    private const string WindowsSdkRoot = @"C:\VulkanSDK";

    // shaderc 要求入口点名以 NUL 结尾；固定为 GLSL 默认入口 main。
    private static readonly byte[] EntryPointName = "main\0"u8.ToArray();
    private static readonly string[] WindowsSdkRelativeDirectories = ["Bin", "bin", string.Empty];
    private static readonly string[] UnixSdkRelativeDirectories = ["lib", "lib64", "bin", string.Empty];
    private static readonly string[] SdkVariables = ["VULKAN_SDK", "VK_SDK_PATH"];

    // 每个程序集只允许注册一个 DllImport 解析器，用锁保证幂等。
    private static readonly object ResolverSync = new();
    private static bool s_resolverRegistered;
    private static string? s_loadedLibraryPath;

    private readonly object _cacheSync = new();
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private nint _compiler;
    private nint _options;
    private bool _disposed;
    private int _cacheHitCount;
    private int _cacheMissCount;
    private int _compileCount;

    /// <summary>
    ///     <para>加载 <c>shaderc</c> 原生库并创建编译器与编译选项，把目标环境固定为 Vulkan 1.1 与性能优化。</para>
    ///     <para>Loads the <c>shaderc</c> native library and creates the compiler and compile options, fixing the target environment to Vulkan 1.1 with performance optimization.</para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <para>原生库无法加载，或编译器 / 编译选项初始化失败。</para>
    ///     <para>The native library cannot be loaded, or compiler / compile options initialization fails.</para>
    /// </exception>
    internal ShadercCompiler()
    {
        EnsureResolverRegistered();

        nint compiler;
        try
        {
            compiler = CompilerInitialize();
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // 把解析器与探测顺序带进消息，避免只有一个笼统的 DllNotFoundException。
            throw new InvalidOperationException(
                $"无法加载 shaderc 原生库 {LibraryName}（已探应用目录、VULKAN_SDK / VK_SDK_PATH、{WindowsSdkRoot} 与系统搜索路径）。",
                exception);
        }

        if (compiler == 0) throw new InvalidOperationException($"初始化 shaderc 编译器失败（{LibraryName}）。");
        _compiler = compiler;

        try
        {
            nint options = CompileOptionsInitialize();
            if (options == 0) throw new InvalidOperationException("初始化 shaderc 编译选项失败。");
            _options = options;

            CompileOptionsSetTargetEnvironment(options, TargetEnvironmentVulkan, EnvironmentVersionVulkan11);
            CompileOptionsSetOptimizationLevel(options, OptimizationLevelPerformance);
        }
        catch
        {
            // 构造失败时对象不会交给调用方，这里立即归还已建立的句柄。
            Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>获取实际加载的 <c>shaderc</c> 原生库路径；回退系统搜索路径时为库名本身。</para>
    ///     <para>Gets the path of the actually loaded <c>shaderc</c> native library, or the library name when the system search path was used.</para>
    /// </summary>
    internal string? LoadedLibraryPath => Volatile.Read(ref s_loadedLibraryPath);

    /// <summary>
    ///     <para>获取内存缓存命中次数。</para>
    ///     <para>Gets the number of in-memory cache hits.</para>
    /// </summary>
    internal int CacheHitCount => Volatile.Read(ref _cacheHitCount);

    /// <summary>
    ///     <para>获取内存缓存未命中次数（即需要真正编译的次数）。</para>
    ///     <para>Gets the number of in-memory cache misses, that is, the calls that required an actual compilation.</para>
    /// </summary>
    internal int CacheMissCount => Volatile.Read(ref _cacheMissCount);

    /// <summary>
    ///     <para>获取实际调用 <c>shaderc_compile_into_spv</c> 的次数。</para>
    ///     <para>Gets the number of actual <c>shaderc_compile_into_spv</c> invocations.</para>
    /// </summary>
    internal int CompileCount => Volatile.Read(ref _compileCount);

    /// <summary>
    ///     <para>把一段 Vulkan GLSL 450 片元着色器编译为 SPIR-V；相同源码命中缓存时不再调用 shaderc。</para>
    ///     <para>Compiles a Vulkan GLSL 450 fragment shader to SPIR-V; an identical source hits the cache without invoking shaderc again.</para>
    /// </summary>
    /// <param name="glsl">
    ///     <para>完整 GLSL 源码，必须自带 <c>#version 450</c>。</para>
    ///     <para>Complete GLSL source that must carry its own <c>#version 450</c>.</para>
    /// </param>
    /// <param name="sourceName">
    ///     <para>传入 shaderc 的输入文件名，仅用于诊断可读性。</para>
    ///     <para>Input file name handed to shaderc, used only for readable diagnostics.</para>
    /// </param>
    /// <returns>
    ///     <para>SPIR-V 二进制字节的内存拷贝，长度按 4 字节对齐。</para>
    ///     <para>An in-memory copy of the SPIR-V binary bytes, aligned to a 4-byte boundary.</para>
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     <para>编译失败；消息包含 shaderc 返回的错误全文。</para>
    ///     <para>Compilation failed; the message contains the full error text reported by shaderc.</para>
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    ///     <para>实例已销毁。</para>
    ///     <para>The instance has been disposed.</para>
    /// </exception>
    internal ReadOnlyMemory<byte> CompileFragment(string glsl, string sourceName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(glsl);
        ArgumentNullException.ThrowIfNull(sourceName);

        string cacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(glsl)));

        lock (_cacheSync)
        {
            if (_cache.TryGetValue(cacheKey, out byte[]? cached))
            {
                Interlocked.Increment(ref _cacheHitCount);
                return new ReadOnlyMemory<byte>(cached);
            }
        }

        // 编译可能耗时，放到锁外执行，避免阻塞其他源码的缓存查询。
        Interlocked.Increment(ref _cacheMissCount);
        byte[] spirv = CompileCore(glsl, sourceName);

        lock (_cacheSync)
        {
            _cache[cacheKey] = spirv;
        }

        return new ReadOnlyMemory<byte>(spirv);
    }

    /// <summary>
    ///     <para>释放编译器与编译选项句柄，并清空内存缓存；重复调用是幂等的。</para>
    ///     <para>Releases the compiler and compile options handles and clears the in-memory cache; repeated calls are idempotent.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_options != 0)
        {
            CompileOptionsRelease(_options);
            _options = 0;
        }

        if (_compiler != 0)
        {
            CompilerRelease(_compiler);
            _compiler = 0;
        }

        lock (_cacheSync)
        {
            _cache.Clear();
        }
    }

    private unsafe byte[] CompileCore(string glsl, string sourceName)
    {
        byte[] sourceBytes = Encoding.UTF8.GetBytes(glsl);
        // 输入文件名按 C 字符串传递；源码本身用显式长度，不需要结尾 NUL。
        byte[] fileNameBytes = Encoding.UTF8.GetBytes(sourceName + "\0");

        Interlocked.Increment(ref _compileCount);

        nint result;
        fixed (byte* sourcePointer = sourceBytes)
        fixed (byte* fileNamePointer = fileNameBytes)
        fixed (byte* entryPointPointer = EntryPointName)
        {
            result = CompileIntoSpirv(
                _compiler, sourcePointer, (nuint)sourceBytes.Length, FragmentShaderKind,
                fileNamePointer, entryPointPointer, _options);
        }

        if (result == 0) throw new InvalidOperationException($"shaderc 编译 {sourceName} 时未返回结果对象。");

        try
        {
            int status = ResultGetCompilationStatus(result);
            if (status != CompilationStatusSuccess)
            {
                string errorMessage = ReadErrorMessage(result);
                throw new InvalidOperationException($"shaderc 编译 {sourceName} 失败（状态 {status}）：{errorMessage}");
            }

            nuint length = ResultGetLength(result);
            if (length == 0 || length % 4 != 0)
                throw new InvalidOperationException($"shaderc 编译 {sourceName} 返回的 SPIR-V 长度非法：{length} 字节。");

            byte* bytes = ResultGetBytes(result);
            if (bytes is null) throw new InvalidOperationException($"shaderc 编译 {sourceName} 返回的 SPIR-V 数据为空。");

            // result 随后释放，必须先复制到托管内存；长度已由 shaderc 保证可转为 uint32_t*。
            byte[] spirv = new byte[checked((int)length)];
            Marshal.Copy((nint)bytes, spirv, 0, spirv.Length);
            return spirv;
        }
        finally
        {
            ResultRelease(result);
        }
    }

    private static unsafe string ReadErrorMessage(nint result)
    {
        byte* error = ResultGetErrorMessage(result);
        if (error is null) return "（shaderc 未提供错误信息）";

        string? text = Marshal.PtrToStringUTF8((nint)error);
        return string.IsNullOrEmpty(text) ? "（shaderc 未提供错误信息）" : text;
    }

    private static void EnsureResolverRegistered()
    {
        if (Volatile.Read(ref s_resolverRegistered)) return;

        lock (ResolverSync)
        {
            if (s_resolverRegistered) return;

            try
            {
                NativeLibrary.SetDllImportResolver(typeof(ShadercCompiler).Assembly, ResolveLibrary);
            }
            catch (InvalidOperationException)
            {
                // 同一程序集只允许注册一个解析器；运行时在该程序集已有解析器时抛 InvalidOperationException
                // （不是 ArgumentException），此时保留既有注册，依赖当前解析器按名回退。
            }

            Volatile.Write(ref s_resolverRegistered, true);
        }
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal)) return nint.Zero;

        foreach (string candidate in EnumerateLibraryCandidates())
        {
            // File.Exists 为真不代表可加载：损坏文件、错架构或错误页都会让 TryLoad 抛异常，逐个候选试到成功为止。
            try
            {
                if (!NativeLibrary.TryLoad(candidate, out nint handle)) continue;

                Volatile.Write(ref s_loadedLibraryPath, candidate);
                return handle;
            }
            catch (Exception exception) when (exception is BadImageFormatException or DllNotFoundException or IOException)
            {
                // 该候选不可用，继续尝试下一个；不让单个坏文件终止整个解析过程。
            }
        }

        // 系统默认搜索路径成功时无法得知文件位置，退化为记录库名。
        try
        {
            if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out nint fallbackHandle))
            {
                Volatile.Write(ref s_loadedLibraryPath, libraryName);
                return fallbackHandle;
            }
        }
        catch (Exception exception) when (exception is BadImageFormatException or DllNotFoundException or IOException)
        {
            // 系统搜索也可能命中旁路目录中的坏文件，同样不能让异常逃出解析器。
        }

        return nint.Zero;
    }

    // 按优先级返回全部候选路径；调用方逐个 TryLoad，第一个成功的胜出。
    // 仅凭 File.Exists 无法判断文件是否可加载（损坏文件、错架构、错误页），因此不在这里提前返回。
    private static IEnumerable<string> EnumerateLibraryCandidates()
    {
        string fileName = OperatingSystem.IsWindows()
            ? WindowsLibraryFile
            : OperatingSystem.IsMacOS()
                ? MacLibraryFile
                : UnixLibraryFile;

        // 1. 应用目录旁路：NativeAOT 单文件发布时原生库随应用一起部署。
        yield return Path.Combine(AppContext.BaseDirectory, fileName);

        // 2. Vulkan SDK 环境变量；Windows 标准目录为 Bin，类 Unix 为 lib。
        foreach (string variable in SdkVariables)
        {
            foreach (string candidate in EnumerateSdkEnvironmentCandidates(variable, fileName)) yield return candidate;
        }

        // 3. Windows 默认安装根目录中的全部 SDK，版本号最高者优先。
        if (OperatingSystem.IsWindows())
        {
            foreach (string candidate in EnumerateWindowsSdkRootCandidates(fileName)) yield return candidate;
        }
    }

    private static IEnumerable<string> EnumerateSdkEnvironmentCandidates(string variable, string fileName)
    {
        string? root = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(root)) yield break;

        root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string[] relativeDirectories = OperatingSystem.IsWindows()
            ? WindowsSdkRelativeDirectories
            : UnixSdkRelativeDirectories;

        foreach (string relativeDirectory in relativeDirectories)
        {
            string candidate = relativeDirectory.Length == 0
                ? Path.Combine(root, fileName)
                : Path.Combine(root, relativeDirectory, fileName);

            if (!File.Exists(candidate)) continue;

            yield return candidate;
        }
    }

    // 按版本号降序返回，保持"最高版本优先"；最高版本里的库不可加载时仍可退到次高版本。
    private static IEnumerable<string> EnumerateWindowsSdkRootCandidates(string fileName)
    {
        List<(Version Version, string Path)> candidates = [];

        try
        {
            if (!Directory.Exists(WindowsSdkRoot)) yield break;

            foreach (string directory in Directory.EnumerateDirectories(WindowsSdkRoot))
            {
                if (!Version.TryParse(Path.GetFileName(directory), out Version? version)) continue;

                string candidate = Path.Combine(directory, "Bin", fileName);
                if (!File.Exists(candidate)) continue;

                candidates.Add((version, candidate));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 探测失败按"该顺序未找到"处理，继续走系统默认搜索路径。
        }

        candidates.Sort(static (left, right) => right.Version.CompareTo(left.Version));

        foreach ((_, string path) in candidates) yield return path;
    }

    [LibraryImport(LibraryName, EntryPoint = "shaderc_compiler_initialize")]
    private static partial nint CompilerInitialize();

    [LibraryImport(LibraryName, EntryPoint = "shaderc_compiler_release")]
    private static partial void CompilerRelease(nint compiler);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_compile_options_initialize")]
    private static partial nint CompileOptionsInitialize();

    [LibraryImport(LibraryName, EntryPoint = "shaderc_compile_options_release")]
    private static partial void CompileOptionsRelease(nint options);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_compile_options_set_target_env")]
    private static partial void CompileOptionsSetTargetEnvironment(nint options, int target, uint version);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_compile_options_set_optimization_level")]
    private static partial void CompileOptionsSetOptimizationLevel(nint options, int level);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_compile_into_spv")]
    private static unsafe partial nint CompileIntoSpirv(
        nint compiler, byte* sourceText, nuint sourceTextSize, int shaderKind,
        byte* inputFileName, byte* entryPointName, nint options);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_result_release")]
    private static partial void ResultRelease(nint result);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_result_get_length")]
    private static partial nuint ResultGetLength(nint result);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_result_get_bytes")]
    private static unsafe partial byte* ResultGetBytes(nint result);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_result_get_compilation_status")]
    private static partial int ResultGetCompilationStatus(nint result);

    [LibraryImport(LibraryName, EntryPoint = "shaderc_result_get_error_message")]
    private static unsafe partial byte* ResultGetErrorMessage(nint result);
}
