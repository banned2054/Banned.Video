using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;

namespace Banned.Video.FFmpeg.Utils;

/// <summary>
///     <para>视频轨选择的最终结果：选中索引、逐条排除原因与全部失败时的错误类别。</para>
///     <para>Outcome of video track selection: the selected index, every rejection and the error category when nothing was selected.</para>
/// </summary>
/// <param name="SelectedIndex">
///     <para>选中视频轨的流索引，未选中为 -1。</para>
///     <para>Stream index of the selected video track, or -1 when none is selected.</para>
/// </param>
/// <param name="Rejected">
///     <para>被排除的视频轨候选及原因，按试选顺序排列。</para>
///     <para>Rejected video track candidates with reasons, in trial order.</para>
/// </param>
/// <param name="Failure">
///     <para>未选中任何视频轨时的错误类别，取全部候选中最接近可解码的失败；选中时为 None。</para>
///     <para>Error category when no video track was selected, taken from the candidate that came closest to being decodable; None otherwise.</para>
/// </param>
internal readonly record struct MediaTrackSelectionResult(
    int SelectedIndex,
    IReadOnlyList<MediaTrackRejection> Rejected,
    MediaErrorKind Failure);

/// <summary>
///     <para>视频轨选择的纯函数：排除封面，默认轨优先、同优先级按流索引升序，默认组全部不可用时取首条可用轨。</para>
///     <para>Pure video track selection: cover art is excluded, default tracks come first and ties break by ascending stream index, and the first usable track is taken when the whole default group is unusable.</para>
/// </summary>
internal static class MediaTrackSelection
{
    /// <summary>
    ///     <para>先试默认音轨，再按索引试选，保留每次拒绝原因。无音轨时返回负索引且无故障。</para>
    ///     <para>Tries default audio first, then stream order, retaining rejections. No audio yields a negative index without failure.</para>
    /// </summary>
    internal static MediaTrackSelectionResult SelectAudio(
        IReadOnlyList<MediaTrackInfo> tracks, Func<MediaTrackInfo, bool> hasDecoder,
        Func<MediaTrackInfo, MediaTrackRejectionReason?> tryOpenDecoder)
    {
        List<MediaTrackRejection> rejected = [];
        var candidates = tracks.Where(t => t.Kind == MediaTrackKind.Audio)
                               .OrderByDescending(t => t.IsDefault).ThenBy(t => t.Index);
        foreach (var track in candidates)
        {
            var reason = hasDecoder(track) ? tryOpenDecoder(track) : MediaTrackRejectionReason.NoDecoder;
            if (reason is null) return new MediaTrackSelectionResult(track.Index, rejected.AsReadOnly(), MediaErrorKind.None);
            string detail = reason == MediaTrackRejectionReason.InvalidParameters
                ? $"{track.CodecName} audio parameters are invalid" : Describe(track, reason.Value);
            rejected.Add(new MediaTrackRejection(track.Index, reason.Value, detail));
        }
        var failure = rejected.Count == 0 ? MediaErrorKind.None : Classify(rejected.Select(r => r.Reason).ToList());
        return new MediaTrackSelectionResult(-1, rejected.AsReadOnly(), failure);
    }

    /// <summary>
    ///     <para>按固定优先级在视频轨候选中试选，逐条记录排除原因。</para>
    ///     <para>Trials video track candidates in the fixed priority order and records the reason for every rejection.</para>
    /// </summary>
    /// <param name="tracks">
    ///     <para>按流索引排列的轨道快照。</para>
    ///     <para>Track snapshot ordered by stream index.</para>
    /// </param>
    /// <param name="hasDecoder">
    ///     <para>判断本机是否有该轨编解码器的解码器。</para>
    ///     <para>Decides whether the local build has a decoder for the track codec.</para>
    /// </param>
    /// <param name="inspectFormat">
    ///     <para>判断该轨的像素格式与尺寸是否可表示，返回排除原因或 null。</para>
    ///     <para>Decides whether the pixel format and dimensions are representable; returns the rejection reason or null.</para>
    /// </param>
    /// <param name="tryOpenDecoder">
    ///     <para>尝试为该轨打开解码器并返回排除原因，成功时返回 null 并由调用方保留已打开的解码状态；为 null 时跳过该步。</para>
    ///     <para>Attempts to open a decoder for the track and returns the rejection reason, or null on success with the caller keeping the opened decode state; skipped when null.</para>
    /// </param>
    /// <returns>
    ///     <para>选择结果。</para>
    ///     <para>The selection result.</para>
    /// </returns>
    internal static MediaTrackSelectionResult Select(
        IReadOnlyList<MediaTrackInfo> tracks,
        Func<MediaTrackInfo, bool> hasDecoder,
        Func<MediaVideoTrackInfo, MediaTrackRejectionReason?> inspectFormat,
        Func<MediaTrackInfo, MediaTrackRejectionReason?>? tryOpenDecoder = null)
    {
        List<MediaTrackInfo> videos = [];
        foreach (var track in tracks)
            if (track.Kind == MediaTrackKind.Video && track.Video is not null)
                videos.Add(track);

        if (videos.Count == 0) return new MediaTrackSelectionResult(-1, [], MediaErrorKind.NoVideo);

        List<MediaTrackRejection> rejected = [];
        List<MediaTrackInfo> candidates = [];
        foreach (var track in videos)
        {
            if (track.IsCoverArt)
                rejected.Add(new MediaTrackRejection(track.Index, MediaTrackRejectionReason.CoverArt, $"{track.CodecName} {track.Video!.Width}x{track.Video.Height} attached_pic"));
            else
                candidates.Add(track);
        }

        if (candidates.Count == 0)
            return new MediaTrackSelectionResult(-1, rejected.AsReadOnly(), MediaErrorKind.OnlyCoverArt);

        // 先按是否默认轨分组，组内保持流索引升序；tracks 已按索引排列，稳定排序即得到试选顺序。
        var ordered = candidates.OrderBy(track => track.IsDefault ? 0 : 1).ToArray();
        List<MediaTrackRejectionReason> observed = [];
        foreach (var track in ordered)
        {
            MediaTrackRejectionReason? reason = hasDecoder(track) ? inspectFormat(track.Video!) : MediaTrackRejectionReason.NoDecoder;
            if (reason is null && tryOpenDecoder is not null) reason = tryOpenDecoder(track);
            if (reason is null) return new MediaTrackSelectionResult(track.Index, rejected.AsReadOnly(), MediaErrorKind.None);

            rejected.Add(new MediaTrackRejection(track.Index, reason.Value, Describe(track, reason.Value)));
            observed.Add(reason.Value);

            // 候选自身的排除原因停在它第一项没通过的检查（解码器可用性在前）；汇总另记其像素格式与尺寸是否可表示：
            // 「即使有解码器，输出格式引擎也消费不了」比「没有解码器」更接近可播放，对使用者也更有信息量。
            if (reason == MediaTrackRejectionReason.NoDecoder && inspectFormat(track.Video!) is { } format) observed.Add(format);
        }

        return new MediaTrackSelectionResult(-1, rejected.AsReadOnly(), Classify(observed));
    }

    /// <summary>
    ///     <para>检查视频轨的像素格式与尺寸是否可按 4:2:0 布局表示；尺寸规则镜像核心层 <c>VideoFrameDescriptor.Validate()</c> 对 4:2:0 的约束（宽高为正偶数）。</para>
    ///     <para>Checks whether the pixel format and dimensions of a video track fit a 4:2:0 layout; the dimension rule mirrors the 4:2:0 constraint of the core <c>VideoFrameDescriptor.Validate()</c> (positive even width and height).</para>
    /// </summary>
    /// <param name="video">
    ///     <para>视频轨的流级参数。</para>
    ///     <para>Stream-level parameters of the video track.</para>
    /// </param>
    /// <returns>
    ///     <para>可表示时为 null；像素格式不支持为 UnsupportedPixelFormat；宽高非正或为奇数时为 InvalidParameters。</para>
    ///     <para>Null when representable; UnsupportedPixelFormat for an unsupported pixel format; InvalidParameters for non-positive or odd dimensions.</para>
    /// </returns>
    internal static MediaTrackRejectionReason? Inspect(MediaVideoTrackInfo video)
    {
        if (video.PixelFormat is not { } pixelFormat)
            return MediaTrackRejectionReason.UnsupportedPixelFormat;

        // 复用同一份镜像几何校验，禁止静默裁边：奇数尺寸直接排除。
        try
        {
            new MediaPlaneGeometry(video.Width, video.Height, pixelFormat).Validate();
            return null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return MediaTrackRejectionReason.InvalidParameters;
        }
    }

    private static string Describe(MediaTrackInfo track, MediaTrackRejectionReason reason) => reason switch
    {
        MediaTrackRejectionReason.NoDecoder => $"{track.CodecName} has no decoder",
        MediaTrackRejectionReason.UnsupportedPixelFormat => $"{track.CodecName} pixel format {track.Video?.PixelFormatName} is unsupported",
        MediaTrackRejectionReason.InvalidParameters => $"{track.CodecName} dimensions {track.Video?.Width}x{track.Video?.Height} are invalid for 4:2:0",
        MediaTrackRejectionReason.DecoderOpenFailed => $"{track.CodecName} decoder failed to open",
        MediaTrackRejectionReason.OpenFailed => $"failed to establish the decode state for {track.CodecName}",
        _ => $"{track.CodecName} rejected"
    };

    // 汇总报告「最接近可解码」的失败：解码器打不开优先于参数无效，再到像素格式，最后是全部没有解码器。
    private static MediaErrorKind Classify(List<MediaTrackRejectionReason> observed)
    {
        if (observed.Contains(MediaTrackRejectionReason.DecoderOpenFailed) ||
            observed.Contains(MediaTrackRejectionReason.OpenFailed))
            return MediaErrorKind.DecoderError;
        if (observed.Contains(MediaTrackRejectionReason.InvalidParameters)) return MediaErrorKind.InvalidParameters;
        if (observed.Contains(MediaTrackRejectionReason.UnsupportedPixelFormat)) return MediaErrorKind.UnsupportedPixelFormat;
        if (observed.Contains(MediaTrackRejectionReason.NoDecoder)) return MediaErrorKind.NoDecoder;
        return MediaErrorKind.Unknown;
    }
}
