using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using System.Collections.Generic;

namespace Banned.Video.Consumer.Utils;

/// <summary>
///     <para>用已知亮度的单帧短片核对实际加载的解码库。</para>
///     <para>Checks the loaded decoders with a one-frame clip of known luma.</para>
/// </summary>
internal static class MediaSample
{
    /// <summary>
    ///     <para>在工作线程探测首帧。页面取消不记为解码失败。</para>
    ///     <para>Probes on a worker thread without reporting page cancellation as a decode failure.</para>
    /// </summary>
    internal static async Task<bool> ProbeAsync(
        Action<string> log, CancellationToken token, Func<string, CancellationToken, FFmpegProbeResult>? read = null)
    {
        try
        {
            await Task.Run(() => Verify(log, token, read), token);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            log($"Probe failed: {ex}");
            return false;
        }
    }

    /// <summary>
    ///     <para>输出版本和首帧结果，失败时保留具体阶段。</para>
    ///     <para>Reports versions and the first frame, preserving the failing stage.</para>
    /// </summary>
    internal static void Verify(
        Action<string> log, CancellationToken token, Func<string, CancellationToken, FFmpegProbeResult>? read = null)
    {
        token.ThrowIfCancellationRequested();
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.y4m");
        try
        {
            using (var stream = File.Create(path))
            {
                stream.Write("YUV4MPEG2 W16 H16 F25:1 Ip A1:1 C420jpeg\nFRAME\n"u8);
                Span<byte> planes = stackalloc byte[384];
                planes[..256].Fill(81);
                planes[256..320].Fill(90);
                planes[320..].Fill(240);
                stream.Write(planes);
            }

            bool android = OperatingSystem.IsAndroid();
            if (android) log("Android file probe excludes libavdevice.so to avoid initializing libcamera2ndk.so. " +
                             "The APK must still contain all seven FFmpeg libraries.");
            var result = (read ?? FFmpegProbe.ReadFirstFrame)(path, token);
            if (result.Stage == "Cancelled" || result.Success) token.ThrowIfCancellationRequested();
            foreach (var library in result.Libraries) log($"{library}");
            log($"Stage={result.Stage} Error={result.Error} Size={result.Width}x{result.Height} " +
                $"PixelFormat={result.PixelFormat} Timestamp={result.Timestamp} LumaChecksum={result.LumaChecksum}");

            if (!result.Success ||
                result.StreamCount != 1 ||
                result.StreamIndex != 0 ||
                result.Width != 16 ||
                result.Height != 16 ||
                result.PixelFormat != "yuv420p" ||
                result.Timestamp != 0 ||
                result.LumaChecksum != 20736)
                throw new InvalidDataException($"FFmpeg probe failed at {result.Stage}: {result.Error}");

            VerifyLibraries(result.Libraries, android);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    ///     <para>独立核对首帧探测实际加载的每个库、依赖顺序和 ABI 主版本。</para>
    ///     <para>Independently checks each loaded library, its dependency order and ABI major for the first-frame probe.</para>
    /// </summary>
    internal static void VerifyLibraries(IReadOnlyList<FFmpegLibraryInfo> libraries, bool android)
    {
        ReadOnlySpan<(string Name, int Major)> expected =
        [
            ("avutil", 61), ("swresample", 7), ("swscale", 10), ("avcodec", 63),
            ("avformat", 63), ("avfilter", 12), ("avdevice", 63)
        ];
        // Android 单独在 APK 中核验末尾的设备库，文件解码无需初始化相机。
        if (android) expected = expected[..^1];

        for (int i = 0; i < expected.Length; i++)
        {
            var (name, major) = expected[i];
            if (i >= libraries.Count) throw new InvalidDataException($"Missing FFmpeg library {name}-{major}.");
            var actual = libraries[i];
            if (actual.Name != name || actual.Version.Major != major)
                throw new InvalidDataException($"Expected {name}-{major} at index {i}, got {actual.Name}-{actual.Version}.");
        }

        if (libraries.Count > expected.Length)
            throw new InvalidDataException($"Unexpected FFmpeg library {libraries[expected.Length].Name}.");
    }
}
