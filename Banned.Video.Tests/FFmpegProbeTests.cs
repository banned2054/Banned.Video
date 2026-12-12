using Banned.Video.Consumer.Utils;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证本地样本首帧、原生依赖校验与异常清理。</para>
///     <para>Checks first-frame probing, native dependency validation and cleanup on failure.</para>
/// </summary>
[TestFixture]
public sealed class FFmpegProbeTests
{
    private const string Shared = "--enable-shared --disable-gpl --enable-version3 --disable-nonfree";
    private const string License = "LGPL version 3 or later";

    /// <summary>
    ///     <para>预取消不得创建样本，读取首包后取消必须删除临时文件，两者都不报告探测失败。</para>
    ///     <para>Pre-cancellation skips sample creation, cancellation after read deletes it, and neither logs a probe failure.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ConsumerProbe_CancellationIsNotFailure(bool preCancelled)
    {
        if (!preCancelled && (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64))
            Assert.Ignore("The packaged desktop probe requires win-x64.");

        using var source = new CancellationTokenSource();
        if (preCancelled) source.Cancel();
        var messages = new List<string>();
        string? sample = null;
        bool success = await MediaSample.ProbeAsync(messages.Add, source.Token, (path, token) =>
        {
            sample = path;
            return FFmpegProbe.ReadFirstFrame(path, token, source.Cancel);
        });

        Assert.That(success, Is.False);
        Assert.That(source.IsCancellationRequested, Is.True);
        Assert.That(messages, Is.Empty);
        if (preCancelled) Assert.That(sample, Is.Null);
        else
        {
            Assert.That(sample, Is.Not.Null);
            Assert.That(File.Exists(sample), Is.False);
        }
    }

    /// <summary>
    ///     <para>真实的探测失败保留阶段和错误，即使随后发生页面取消。</para>
    ///     <para>Preserves the stage and message of a genuine failure even if the page is then cancelled.</para>
    /// </summary>
    [Test]
    public async Task ConsumerProbe_PreservesRealFailure()
    {
        using var source = new CancellationTokenSource();
        var messages = new List<string>();
        string? sample = null;
        bool success = await MediaSample.ProbeAsync(messages.Add, source.Token, (path, _) =>
        {
            sample = path;
            source.Cancel();
            return new FFmpegProbeResult { Stage = "ReadPacket", Error = "av_read_frame failed" };
        });
        Assert.That(success, Is.False);
        Assert.That(messages.Last(), Does.Contain("Probe failed").And.Contain("ReadPacket").And.Contain("av_read_frame failed"));
        Assert.That(sample, Is.Not.Null);
        Assert.That(File.Exists(sample), Is.False);
    }

    /// <summary>
    ///     <para>验证 Android 文件探测的实际绑定顺序和 ABI，禁止请求相机设备库。</para>
    ///     <para>Checks Android file probe binding order and ABIs without requesting the camera device library.</para>
    /// </summary>
    [Test]
    public void BindLibraries_Android_ExcludesOnlyDeviceCapture()
    {
        var requests = new List<(string Name, int Major)>();
        FFmpegLibraries.BindLibraries(true, (name, major, _, _, _) => requests.Add((name, major)));
        Assert.That(requests, Is.EqualTo(new[]
        {
            ("avutil", 61), ("swresample", 7), ("swscale", 10),
            ("avcodec", 63), ("avformat", 63), ("avfilter", 12)
        }));
    }

    /// <summary>
    ///     <para>消费者严格区分 Android 文件探测和桌面全库探测，拒绝遗漏、重复、乱序和错误 ABI。</para>
    ///     <para>Distinguishes Android file probes from desktop probes and rejects missing, duplicate, reordered or incompatible libraries.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void VerifyLibraries_RequiresExactPlatformDependencies(bool android)
    {
        var libraries = new List<FFmpegLibraryInfo>();
        FFmpegLibraries.BindLibraries(android, (name, major, _, _, _) =>
            libraries.Add(new FFmpegLibraryInfo(name, name, new Version(major, 1, 102), License, Shared)));

        MediaSample.VerifyLibraries(libraries, android);
        Assert.Throws<InvalidDataException>(() => MediaSample.VerifyLibraries(libraries, !android));
        var incomplete = libraries.GetRange(0, libraries.Count - 1);
        Assert.Throws<InvalidDataException>(() => MediaSample.VerifyLibraries(incomplete, android));

        var original = libraries[3];
        libraries[3] = original with { Version = new Version(62, 1, 102) };
        var error = Assert.Throws<InvalidDataException>(() => MediaSample.VerifyLibraries(libraries, android));
        Assert.That(error!.Message, Does.Contain("avcodec-63").And.Contain("avcodec-62"));

        libraries[3] = libraries[4];
        Assert.Throws<InvalidDataException>(() => MediaSample.VerifyLibraries(libraries, android));
        libraries[4] = original;
        Assert.Throws<InvalidDataException>(() => MediaSample.VerifyLibraries(libraries, android));
    }

    /// <summary>
    ///     <para>Android 绑定失败时保留原始错误，禁止忽略缺库或不匹配的 ABI。</para>
    ///     <para>Preserves Android binding failures for missing libraries and incompatible ABIs.</para>
    /// </summary>
    [TestCase("avcodec", true)]
    [TestCase("avfilter", false)]
    public void BindLibraries_Android_PropagatesBindingFailure(string library, bool missing)
    {
        var path = $"lib{library}.so";
        Exception failure = missing ? new DllNotFoundException(path) : new InvalidDataException(path);
        var error = Assert.Catch(() => FFmpegLibraries.BindLibraries(true, (name, _, _, _, _) =>
        {
            if (name == library) throw failure;
        }));
        Assert.That(error, Is.SameAs(failure));
    }

    /// <summary>
    ///     <para>解出自制短片的第一帧并核对真实库版本和已知亮度。</para>
    ///     <para>Verifies the first frame of a generated clip, actual library versions and known luma values.</para>
    /// </summary>
    [Test]
    public void ReadFirstFrame_UsesPackagedLibrariesAndFirstFrameOnly()
    {
        WithSample(path =>
        {
            var result = FFmpegProbe.ReadFirstFrame(path);
            Assert.That(result.Success, Is.True, $"{result.Stage} {result.Error}");
            Assert.That(result.StreamCount, Is.EqualTo(1));
            Assert.That(result.StreamIndex, Is.Zero);
            Assert.That(result.Width, Is.EqualTo(16));
            Assert.That(result.Height, Is.EqualTo(16));
            Assert.That(result.PixelFormat, Is.EqualTo("yuv420p"));
            Assert.That(result.Timestamp, Is.Zero);
            Assert.That(result.LumaChecksum, Is.EqualTo(20736));
            MediaSample.VerifyLibraries(result.Libraries, false);
            Assert.That(result.Libraries.Select(info => (info.Name, info.Version.Major)), Is.EquivalentTo(new[]
            {
                ("avutil", 61), ("swresample", 7), ("swscale", 10), ("avcodec", 63),
                ("avformat", 63), ("avfilter", 12), ("avdevice", 63)
            }));
            foreach (var library in result.Libraries)
            {
                Assert.That(library.Path, Does.StartWith(AppContext.BaseDirectory).IgnoreCase);
                Assert.That(library.License, Does.StartWith("LGPL version 3"));
                Assert.That(library.Configuration, Does.Contain("--disable-gpl").And.Contain("--disable-nonfree"));
            }
        });
    }

    /// <summary>
    ///     <para>在已分配所有对象并读入包后取消，验证重复探测仍可成功。</para>
    ///     <para>Cancels after allocation and packet read, then verifies successful reuse.</para>
    /// </summary>
    [Test]
    public void ReadFirstFrame_CancellationAfterRead_ReleasesInput()
    {
        WithSample(path =>
        {
            for (var i = 0; i < 20; i++)
            {
                using var source = new CancellationTokenSource();
                var result = FFmpegProbe.ReadFirstFrame(path, source.Token, source.Cancel);
                Assert.That(source.IsCancellationRequested, Is.True, result.Error);
                Assert.That(result.Success, Is.False);
                Assert.That(result.Stage, Is.EqualTo("Cancelled"));
                using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }

            Assert.That(FFmpegProbe.ReadFirstFrame(path).Success, Is.True);
        });
    }

    /// <summary>
    ///     <para>区分损坏的头部和缺失的帧数据，并验证输入可以重新独占打开。</para>
    ///     <para>Distinguishes corrupt headers from missing frame data and verifies exclusive reopening.</para>
    /// </summary>
    [TestCase("invalid", "OpenInput", "avformat_open_input")]
    [TestCase("YUV4MPEG2 W16 H16 F25:1 Ip A1:1 C420jpeg\n", "ReadPacket", "av_read_frame")]
    public void ReadFirstFrame_DamagedInput_ReportsFunction(string text, string stage, string function)
    {
        WithSample(path =>
        {
            File.WriteAllText(path, text);
            var result = FFmpegProbe.ReadFirstFrame(path);
            Assert.That(result.Success, Is.False);
            Assert.That(result.Stage, Is.EqualTo(stage), result.Error);
            Assert.That(result.Error, Does.Contain(function));
        });
    }

    /// <summary>
    ///     <para>预取消优先于绑定或输入路径检查。</para>
    ///     <para>Checks cancellation before binding or inspecting the input path.</para>
    /// </summary>
    [Test]
    public void ReadFirstFrame_PreCancelled_DoesNotLoadLibraries()
    {
        var result = FFmpegProbe.ReadFirstFrame(string.Empty, new CancellationToken(true));
        Assert.That(result.Stage, Is.EqualTo("Cancelled"));
        Assert.That(result.Libraries, Is.Empty);
    }

    /// <summary>
    ///     <para>缺库时仅检查指定应用目录，不从系统路径补库。</para>
    ///     <para>Checks missing libraries against the application root without a system path fallback.</para>
    /// </summary>
    [Test]
    public void WindowsPath_MissingLibrary_NamesTheAbsentFile()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var error = Assert.Throws<FileNotFoundException>(() => FFmpegLibraries.WindowsPath(root, "avcodec-63"));
        Assert.That(error!.FileName, Is.EqualTo(Path.Combine(root, "runtimes", "win-x64", "native", "avcodec-63.dll")));
    }

    /// <summary>
    ///     <para>不同 ABI 主版本在读取原生结构前失败，兼容补丁版本正常接受。</para>
    ///     <para>Rejects a different ABI major before reading native structures and accepts compatible patches.</para>
    /// </summary>
    [Test]
    public void Inspect_ValidatesAbiMajor()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            FFmpegLibraries.Inspect("avcodec", "avcodec-63.dll", 63, 62u << 16, License, Shared));
        Assert.That(error!.Message, Does.Contain("avcodec-63.dll").And.Contain("ABI 62"));
        var info = FFmpegLibraries.Inspect("avcodec", "avcodec-63.dll", 63, (63u << 16) | 258, License, Shared);
        Assert.That(info.Version, Is.EqualTo(new Version(63, 1, 2)));
    }

    /// <summary>
    ///     <para>拒绝 GPL、nonfree 及静态构建。</para>
    ///     <para>Rejects GPL, nonfree and static builds.</para>
    /// </summary>
    [TestCase("GPL version 3", Shared)]
    [TestCase(License, "--enable-shared --enable-gpl")]
    [TestCase(License, "--enable-shared --enable-nonfree")]
    [TestCase(License, "--enable-static")]
    public void Inspect_RejectsIncompatibleBuild(string license, string flags)
    {
        Assert.Throws<InvalidDataException>(() =>
            FFmpegLibraries.Inspect("avutil", "avutil-61.dll", 61, 61u << 16, license, flags));
    }

    /// <summary>
    ///     <para>创建具有两种亮度的独立样本，检查释放后再清理。</para>
    ///     <para>Creates a two-luma clip and checks that it is released before cleanup.</para>
    /// </summary>
    private static void WithSample(Action<string> test)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            Assert.Ignore("The packaged desktop probe requires win-x64.");

        var path = Path.Combine(Path.GetTempPath(), $"首帧-{Guid.NewGuid():N}.y4m");
        try
        {
            using (var file = File.Create(path))
            {
                file.Write("YUV4MPEG2 W16 H16 F25:1 Ip A1:1 C420jpeg\n"u8);
                foreach (byte value in new byte[] { 81, 145 })
                {
                    file.Write("FRAME\n"u8);
                    file.Write(Enumerable.Repeat(value, 256).ToArray());
                    file.Write(Enumerable.Repeat((byte)90, 64).ToArray());
                    file.Write(Enumerable.Repeat((byte)240, 64).ToArray());
                }
            }

            test(path);
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
