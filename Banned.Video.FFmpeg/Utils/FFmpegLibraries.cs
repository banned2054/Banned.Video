using Banned.Video.FFmpeg.Models;
using FFmpeg.AutoGen.Abstractions;
using System.Runtime.InteropServices;
using Bindings = FFmpeg.AutoGen.Bindings.DynamicallyLinked.DynamicallyLinkedBindings;

namespace Banned.Video.FFmpeg.Utils;

/// <summary>
///     <para>为绑定提供随应用交付的原生库。绑定缓存入口地址，因此模块随进程存活。</para>
///     <para>Resolves packaged libraries for the bindings. Modules live for the process lifetime because bindings cache entry points.</para>
/// </summary>
internal static class FFmpegLibraries
{
    private static readonly Lazy<IReadOnlyList<FFmpegLibraryInfo>> Loaded = new(Initialize);

    /// <summary>
    ///     <para>在首次探测时绑定，并在各次探测间共享不可变诊断。</para>
    ///     <para>Binds on first use and shares immutable diagnostics across probes.</para>
    /// </summary>
    internal static IReadOnlyList<FFmpegLibraryInfo> Load() => Loaded.Value;

    /// <summary>
    ///     <para>按依赖顺序校验库，再开放解码入口。</para>
    ///     <para>Validates libraries in dependency order before allowing decoding.</para>
    /// </summary>
    private static IReadOnlyList<FFmpegLibraryInfo> Initialize()
    {
        if (!(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64) &&
            !(OperatingSystem.IsAndroid() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64))
            throw new PlatformNotSupportedException($"FFmpeg: {RuntimeInformation.RuntimeIdentifier}");

        var modules = new Dictionary<string, nint>(StringComparer.Ordinal);
        // 绑定自带版本化的库名，Android 包内则使用不带版本的 SONAME。
        NativeLibrary.SetDllImportResolver(typeof(Bindings).Assembly, (name, _, _) => modules[name]);
        NativeLibrary.SetDllImportResolver(typeof(FFmpegLibraries).Assembly, (name, _, _) => modules[name]);

        var libraries = new List<FFmpegLibraryInfo>(7);
        BindLibraries(OperatingSystem.IsAndroid(), Bind);
        FFmpegNative.CheckExports(modules);
        return libraries.AsReadOnly();

        void Bind(string name, int major, Func<uint> version, Func<string> license, Func<string> configuration)
        {
            var id = $"{name}-{major}";
            var path = OperatingSystem.IsAndroid() ? $"lib{name}.so" : WindowsPath(AppContext.BaseDirectory, id);
            var handle = LoadModule(path);
            modules.Add(id, handle);
            modules.Add(name, handle);
            var info = Inspect(name, path, major, version(), license(), configuration());
            libraries.Add(info);
        }
    }

    /// <summary>
    ///     <para>按依赖顺序绑定探测库，Android 文件探测不初始化相机设备栈。</para>
    ///     <para>Binds probe libraries in dependency order without initializing the Android camera stack for file input.</para>
    /// </summary>
    internal static void BindLibraries(
        bool android, Action<string, int, Func<uint>, Func<string>, Func<string>> bind)
    {
        bind("avutil", ffmpeg.LIBAVUTIL_VERSION_MAJOR, Bindings.avutil_version,
             Bindings.avutil_license, Bindings.avutil_configuration);
        bind("swresample", ffmpeg.LIBSWRESAMPLE_VERSION_MAJOR, Bindings.swresample_version,
             Bindings.swresample_license, Bindings.swresample_configuration);
        bind("swscale", ffmpeg.LIBSWSCALE_VERSION_MAJOR, Bindings.swscale_version,
             Bindings.swscale_license, Bindings.swscale_configuration);
        bind("avcodec", ffmpeg.LIBAVCODEC_VERSION_MAJOR, Bindings.avcodec_version,
             Bindings.avcodec_license, Bindings.avcodec_configuration);
        bind("avformat", ffmpeg.LIBAVFORMAT_VERSION_MAJOR, Bindings.avformat_version,
             Bindings.avformat_license, Bindings.avformat_configuration);
        bind("avfilter", ffmpeg.LIBAVFILTER_VERSION_MAJOR, Bindings.avfilter_version,
             Bindings.avfilter_license, Bindings.avfilter_configuration);

        // Android 的 libavdevice.so 依赖 libcamera2ndk.so，仅加载就可能执行设备栈的静态初始化。
        if (android) return;
        bind("avdevice", ffmpeg.LIBAVDEVICE_VERSION_MAJOR, Bindings.avdevice_version,
             Bindings.avdevice_license, Bindings.avdevice_configuration);
    }

    /// <summary>
    ///     <para>加载应用内模块，补充平台加载器可能省略的库名。</para>
    ///     <para>Loads an application module and reports the library name even when the platform loader omits it.</para>
    /// </summary>
    private static nint LoadModule(string path)
    {
        try
        {
            if (OperatingSystem.IsAndroid()) return NativeLibrary.Load(path, typeof(FFmpegLibraries).Assembly, null);

            return NativeLibrary.Load(path, typeof(FFmpegLibraries).Assembly,
                                      DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        }
        catch (BadImageFormatException error)
        {
            throw new BadImageFormatException($"{path}: {error.Message}", error);
        }
        catch (DllNotFoundException error)
        {
            throw new DllNotFoundException($"{path}: {error.Message}", error);
        }
    }

    /// <summary>
    ///     <para>只检查应用发布目录和该应用的 NuGet RID 资产目录。</para>
    ///     <para>Checks only the application publish directory and its NuGet RID asset directory.</para>
    /// </summary>
    internal static string WindowsPath(string root, string id)
    {
        var file = id + ".dll";
        var path = Path.Combine(root, file);
        if (File.Exists(path)) return path;

        path = Path.Combine(root, "runtimes", "win-x64", "native", file);
        if (!File.Exists(path)) throw new FileNotFoundException($"Missing packaged FFmpeg library: {file}", path);
        return path;
    }

    /// <summary>
    ///     <para>拒绝不匹配的 ABI 及非 LGPLv3 共享构建。</para>
    ///     <para>Rejects incompatible ABIs and builds other than shared LGPLv3.</para>
    /// </summary>
    internal static FFmpegLibraryInfo Inspect(
        string name, string path, int major, uint packed, string license, string configuration)
    {
        var version = new Version((int)(packed >> 16), (int)(packed >> 8 & 255), (int)(packed & 255));
        if (version.Major != major)
            throw new InvalidDataException($"{path}: ABI {version}, expected major {major}.");

        if (!license.StartsWith("LGPL version 3", StringComparison.Ordinal) ||
            !configuration.Contains("--enable-shared", StringComparison.Ordinal) ||
            configuration.Contains("--enable-gpl", StringComparison.Ordinal) ||
            configuration.Contains("--enable-nonfree", StringComparison.Ordinal))
            throw new InvalidDataException($"{path}: incompatible license or build flags ({license}).");

        return new FFmpegLibraryInfo(name, path, version, license, configuration);
    }
}
