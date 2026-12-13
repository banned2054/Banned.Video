using System.Runtime.InteropServices;
using System.Text;
using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;
using static Banned.Video.FFmpeg.Utils.FFmpegNative;

namespace Banned.Video.FFmpeg;

internal sealed class MediaVideoReader
{
    /// <summary>
    ///     <para>允许解复用的容器格式（FFmpeg 公开解复用器名称，逗号分隔）。</para>
    ///     <para>Container formats allowed for demuxing (FFmpeg public demuxer names, comma separated).</para>
    /// </summary>
    internal const string AllowedFormats = "yuv4mpegpipe,matroska,webm,mov,mp4,m4a,m4v,3gp,3g2,mj2";

    /// <summary>
    ///     <para>允许访问的协议，只允许本地文件。</para>
    ///     <para>Protocols allowed for access; local files only.</para>
    /// </summary>
    internal const string AllowedProtocols = "file";

    private const int ErrorTextCapacity = 128;
    private const int ProbeBufferBytes = 64 * 1024;
    private static int OffsetOf<T>(string field) where T : struct => (int)Marshal.OffsetOf<T>(field);

    private static string? ReadString(nint pointer) => pointer == 0 ? null : Marshal.PtrToStringUTF8(pointer);
    /// <summary>
    ///     <para>原生调用失败时保留函数名和返回码。</para>
    ///     <para>Preserves the function name and return code when a native call fails.</para>
    /// </summary>
    internal static void Check(int code, string function)
    {
        if (code < 0) throw new MediaNativeException(code, function);
    }

    private static bool IsExpected(Exception error) =>
        error is MediaFrameFormatException or MediaNativeException or
               IOException or OperationCanceledException or InvalidDataException or NotSupportedException or InvalidOperationException or
               ArgumentException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or KeyNotFoundException or
               TypeInitializationException or MarshalDirectiveException or OverflowException or UnauthorizedAccessException;

    // 打开失败的分类：中断为取消；探测到不允许的容器格式（播放列表等）为拒绝输入；
    // 其余按返回码区分数据无效与读取失败。细节一律带 av_strerror 原文，不把打开失败笼统归为白名单问题。
    private static (MediaErrorKind Kind, string? Detail) DescribeOpenFailure(int code, string fullPath)
    {
        string text = DescribeError(code);
        if (code == ffmpeg.AVERROR_EXIT) return (MediaErrorKind.Canceled, text);

        string? name = ProbeFormatName(fullPath);
        if (name is not null && !IsAllowedFormat(name))
            return (MediaErrorKind.RejectedInput, $"Container format '{name}' is not in the allowed list. {text}");
        return code == ffmpeg.AVERROR_INVALIDDATA ? (MediaErrorKind.InvalidData, text) : (MediaErrorKind.IoError, text);
    }

    private static MediaErrorKind ClassifyException(Exception error, string stage) => error switch
    {
        OperationCanceledException => MediaErrorKind.Canceled,
        FileNotFoundException or InvalidDataException when stage == "Binding" => MediaErrorKind.NativeLibraryUnavailable,
        DllNotFoundException or BadImageFormatException or EntryPointNotFoundException => MediaErrorKind.NativeLibraryUnavailable,
        IOException or UnauthorizedAccessException => MediaErrorKind.IoError,
        InvalidDataException => MediaErrorKind.InvalidData,
        ArgumentOutOfRangeException or OverflowException => MediaErrorKind.InvalidParameters,
        _ => MediaErrorKind.Unknown
    };

    private static string DescribeError(int code)
    {
        nint buffer = Marshal.AllocHGlobal(ErrorTextCapacity);
        try
        {
            for (int i = 0; i < ErrorTextCapacity; i++) Marshal.WriteByte(buffer, i, 0);
            if (av_strerror(code, buffer, (nuint)ErrorTextCapacity) < 0) return $"error {code}";
            return Marshal.PtrToStringUTF8(buffer) ?? $"error {code}";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? DescribeRejections(IReadOnlyList<MediaTrackRejection> rejected)
    {
        if (rejected.Count == 0) return null;
        var text = new StringBuilder();
        foreach (var item in rejected)
        {
            if (text.Length > 0) text.Append("; ");
            text.Append('#').Append(item.StreamIndex).Append(' ').Append(item.Reason).Append(": ").Append(item.Detail);
        }

        return text.ToString();
    }

    /// <summary>
    ///     <para>判断探测到的容器格式是否在允许清单内；格式的公开名称可含逗号分隔的别名，任一别名命中即视为允许。</para>
    ///     <para>Decides whether a probed container format is in the allowed list; a public format name may list comma separated aliases and any matching alias counts as allowed.</para>
    /// </summary>
    private static bool IsAllowedFormat(string probedName)
    {
        foreach (string alias in probedName.Split(','))
            if (AllowedFormats.Split(',').Contains(alias, StringComparer.Ordinal)) return true;
        return false;
    }

    /// <summary>
    ///     <para>只做格式探测而不执行解复用器的打开流程，用于在打开失败时报告实际探测到的容器格式。</para>
    ///     <para>Probes the format without running the demuxer open sequence, to report the actual container format when an open fails.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>av_probe_input_format</c> 按「是否已打开」分两类解复用器：未打开时只凭文件名判断不需要自行 I/O 的
    ///         解复用器（如 concat），已打开时用已读数据判断其余解复用器（如 HLS、DASH）。播放列表类输入两者都可能，
    ///         所以先按内容再按文件名各探测一次；全程只读取这一个文件，不扫描同目录。
    ///     </para>
    ///     <para>
    ///         <c>av_probe_input_format</c> splits demuxers by whether the input is already open: when not open it decides only by
    ///         filename for demuxers that need no I/O of their own (such as concat), and when open it uses the data already read for
    ///         all others (such as HLS and DASH). Playlist-like input may be either, so the data is probed first and the filename
    ///         second; only this one file is read and the directory is never scanned.
    ///     </para>
    /// </remarks>
    private static string? ProbeFormatName(string fullPath)
    {
        try
        {
            using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[ProbeBufferBytes + ffmpeg.AVPROBE_PADDING_SIZE];
            int read = file.Read(buffer.AsSpan(0, ProbeBufferBytes));
            nint probe = Marshal.AllocHGlobal(Marshal.SizeOf<AVProbeData>());
            nint data = Marshal.AllocHGlobal(buffer.Length);
            nint name = 0;
            try
            {
                // 探测接口按 UTF-8 读取文件名，自行写入以零结尾的原生字符串。
                byte[] nameBytes = Encoding.UTF8.GetBytes(fullPath);
                name = Marshal.AllocHGlobal(nameBytes.Length + 1);
                Marshal.Copy(nameBytes, 0, name, nameBytes.Length);
                Marshal.WriteByte(name, nameBytes.Length, 0);
                Marshal.Copy(buffer, 0, data, buffer.Length);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.filename)), name);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.buf)), data);
                Marshal.WriteInt32(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.buf_size)), read);
                Marshal.WriteIntPtr(probe, OffsetOf<AVProbeData>(nameof(AVProbeData.mime_type)), 0);
                return NameOf(av_probe_input_format(probe, 1)) ?? NameOf(av_probe_input_format(probe, 0));
            }
            finally
            {
                if (name != 0) Marshal.FreeHGlobal(name);
                Marshal.FreeHGlobal(data);
                Marshal.FreeHGlobal(probe);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        static string? NameOf(nint format) =>
            format == 0 ? null : ReadString(Marshal.ReadIntPtr(format, OffsetOf<AVInputFormat>(nameof(AVInputFormat.name))));
    }

    /// <summary>
    ///     <para>校验本地文件路径，返回拒绝原因，成功时返回 null。</para>
    ///     <para>Validates a local file path and returns the rejection reason or null on success.</para>
    /// </summary>
    private static string? ValidateLocalPath(string path, out string fullPath)
    {
        // 播放列表与间接外部资源由协议和格式白名单拦截。
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return "The input path is empty.";
        if (path.Contains("://", StringComparison.Ordinal)) return "URL-style input is not allowed.";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return "UNC and device paths are not allowed.";
        if (path.StartsWith("/dev/", StringComparison.Ordinal) || path.StartsWith("/proc/", StringComparison.Ordinal))
            return "Device and pseudo-filesystem paths are not allowed.";
        if (!Path.IsPathFullyQualified(path)) return "The input path must be fully qualified.";

        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return $"The input path is invalid: {error.Message}";
        }

        // File.Exists 对目录返回 false，因此目录在此时同样被拒绝。
        return File.Exists(fullPath) ? null : $"Missing local file: {fullPath}";
    }

    /// <summary>
    ///     <para>打开输入或读取数据包时的原生失败，保留 FFmpeg 的错误码以便映射为具体错误类别。</para>
    ///     <para>Native failure while opening input or reading a packet, keeping the FFmpeg error code so it can be mapped to a specific error category.</para>
    /// </summary>
    private sealed class MediaNativeException(int code, string function) : Exception($"{function} failed ({code}).")
    {
        /// <summary>
        ///     <para>原生返回码对应的错误类别。</para>
        ///     <para>Error category corresponding to the native return code.</para>
        /// </summary>
        internal MediaErrorKind Kind => Code == ffmpeg.AVERROR_EXIT ? MediaErrorKind.Canceled
            : Code == ffmpeg.AVERROR_INVALIDDATA ? MediaErrorKind.InvalidData : MediaErrorKind.IoError;

        /// <summary>
        ///     <para>FFmpeg 返回的原始错误码。</para>
        ///     <para>Original error code returned by FFmpeg.</para>
        /// </summary>
        internal int Code { get; } = code;
    }
}
