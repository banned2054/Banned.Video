namespace Banned.Video.Playback.Models;

/// <summary>
///     <para>单帧时间戳被修正的原因。修正只影响调度时间，原始时间戳始终保留。</para>
///     <para>The reason a single frame timestamp was corrected. Corrections only affect scheduling; the raw timestamp is always preserved.</para>
/// </summary>
internal enum TimestampCorrection
{
    /// <summary>
    ///     <para>未作修正：时间戳有效且调度时间前进；或首帧时间戳缺失、以相对 0 起步且没有标称帧率可用。</para>
    ///     <para>No correction: the timestamp is valid and the scheduling time advances, or the first frame's timestamp is missing and it starts at relative zero without a usable nominal rate.</para>
    /// </summary>
    None,

    /// <summary>
    ///     <para>时间戳未知，用上一帧的已知时长推算。</para>
    ///     <para>The timestamp is unknown and was inferred from the previous frame's known duration.</para>
    /// </summary>
    MissingLastDuration,

    /// <summary>
    ///     <para>时间戳未知且上一帧时长缺失，用有效的标称帧间隔推算。</para>
    ///     <para>The timestamp is unknown and the previous duration is missing, so the valid nominal frame interval was used.</para>
    /// </summary>
    MissingNominalRate,

    /// <summary>
    ///     <para>时间戳与上一帧相同，调度起点按步长前移以免重叠。</para>
    ///     <para>The timestamp equals the previous frame's, so the scheduling start advances by one step to avoid overlap.</para>
    /// </summary>
    Duplicate,

    /// <summary>
    ///     <para>时间戳回退，调度起点不倒退而按步长前移。</para>
    ///     <para>The timestamp regressed, so the scheduling start advances by one step instead of moving backwards.</para>
    /// </summary>
    Regressed
}

/// <summary>
///     <para>帧源为单帧提供的原始时间信息，全部为流时间基单位的整数值。</para>
///     <para>Raw timing information a frame source provides for one frame, all integers in stream time base units.</para>
/// </summary>
/// <param name="RawPts">
///     <para>流时间基单位的原始时间戳；未知用 <see cref="long.MinValue" />。</para>
///     <para>Raw timestamp in stream time base units; <see cref="long.MinValue" /> when unknown.</para>
/// </param>
/// <param name="TimeBaseNumerator">
///     <para>流时间基分子，必须为正。</para>
///     <para>Stream time base numerator; must be positive.</para>
/// </param>
/// <param name="TimeBaseDenominator">
///     <para>流时间基分母，必须为正。</para>
///     <para>Stream time base denominator; must be positive.</para>
/// </param>
/// <param name="Duration">
///     <para>帧时长，流时间基单位；0 表示未知。</para>
///     <para>Frame duration in stream time base units; 0 means unknown.</para>
/// </param>
/// <param name="NominalRateNumerator">
///     <para>标称帧率分子；分子分母不同时为正时视为未知。</para>
///     <para>Nominal frame rate numerator; the rate is unknown unless both parts are positive.</para>
/// </param>
/// <param name="NominalRateDenominator">
///     <para>标称帧率分母。</para>
///     <para>Nominal frame rate denominator.</para>
/// </param>
internal readonly record struct FrameTimingInput(
    long RawPts,
    int TimeBaseNumerator,
    int TimeBaseDenominator,
    long Duration,
    int NominalRateNumerator,
    int NominalRateDenominator);

/// <summary>
///     <para>归一化后的单帧呈现时间。时间单位为 100 ns 滴答，起点相对会话首帧归零。</para>
///     <para>Normalized presentation timing of one frame, in 100 ns ticks with the start zeroed to the session's first frame.</para>
/// </summary>
/// <param name="FrameIndex">
///     <para>帧序号，从 0 起按读取顺序递增。</para>
///     <para>Frame index, increasing from 0 in read order.</para>
/// </param>
/// <param name="RawPts">
///     <para>原始时间戳，原样保留（未知时仍为 <see cref="long.MinValue" />）。</para>
///     <para>The raw timestamp, preserved as received (still <see cref="long.MinValue" /> when unknown).</para>
/// </param>
/// <param name="TimeBaseNumerator">
///     <para>原始时间基分子。</para>
///     <para>The original time base numerator.</para>
/// </param>
/// <param name="TimeBaseDenominator">
///     <para>原始时间基分母。</para>
///     <para>The original time base denominator.</para>
/// </param>
/// <param name="StartTicks">
///     <para>归零后的呈现起点（滴答），按会话内单调不减。</para>
///     <para>Presentation start in ticks after zeroing; never decreases within a session.</para>
/// </param>
/// <param name="DurationTicks">
///     <para>帧时长（滴答）；0 表示未知。</para>
///     <para>Frame duration in ticks; 0 means unknown.</para>
/// </param>
/// <param name="Correction">
///     <para>该帧时间戳被修正的原因。</para>
///     <para>The reason this frame's timestamp was corrected.</para>
/// </param>
internal readonly record struct FrameTiming(
    long FrameIndex,
    long RawPts,
    int TimeBaseNumerator,
    int TimeBaseDenominator,
    long StartTicks,
    long DurationTicks,
    TimestampCorrection Correction);
