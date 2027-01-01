namespace Banned.Video.FFmpeg.Models;

/// <summary>
///     <para>按原生扬声器顺序排列的声道掩码。</para>
///     <para>Channel masks in native speaker order.</para>
/// </summary>
internal enum PcmLayout
{
    /// <summary>
    ///     <para>中置。</para>
    ///     <para>Center.</para>
    /// </summary>
    Mono = 4,
    /// <summary>
    ///     <para>前左、前右。</para>
    ///     <para>Front left and right.</para>
    /// </summary>
    Stereo = 3,
    /// <summary>
    ///     <para>前置、中置、低频、侧置。</para>
    ///     <para>Front pair, center, LFE and side pair.</para>
    /// </summary>
    Surround51Side = 0x60f,
    /// <summary>
    ///     <para>前置、中置、低频、后置。</para>
    ///     <para>Front pair, center, LFE and back pair.</para>
    /// </summary>
    Surround51Back = 0x3f
}

/// <summary>
///     <para>本机字节序样本编码。</para>
///     <para>Native-endian sample encoding.</para>
/// </summary>
internal enum PcmEncoding
{
    /// <summary>
    ///     <para>有符号十六位。</para>
    ///     <para>Signed 16-bit.</para>
    /// </summary>
    Int16,
    /// <summary>
    ///     <para>有符号三十二位。</para>
    ///     <para>Signed 32-bit.</para>
    /// </summary>
    Int32,
    /// <summary>
    ///     <para>单精度浮点。</para>
    ///     <para>Single-precision floating point.</para>
    /// </summary>
    Float32
}

/// <summary>
///     <para>托管 PCM 描述，分平面时每声道一个数组，交错时共用一个数组。</para>
///     <para>Managed PCM description with one array per planar channel or one interleaved array.</para>
/// </summary>
internal readonly record struct PcmFormat(int Rate, PcmLayout Layout, PcmEncoding Encoding, bool Planar = false)
{
    /// <summary>
    ///     <para>声道数。</para>
    ///     <para>Channel count.</para>
    /// </summary>
    internal int Channels => Layout switch
    {
        PcmLayout.Mono => 1,
        PcmLayout.Stereo => 2,
        PcmLayout.Surround51Side or PcmLayout.Surround51Back => 6,
        _ => throw new ArgumentOutOfRangeException(nameof(Layout))
    };

    /// <summary>
    ///     <para>所需数组数。</para>
    ///     <para>Required array count.</para>
    /// </summary>
    internal int Planes => Planar ? Channels : 1;

    /// <summary>
    ///     <para>单平面每帧占用字节数。</para>
    ///     <para>Bytes per frame in each plane.</para>
    /// </summary>
    internal int Stride => (Planar ? 1 : Channels) * (Encoding == PcmEncoding.Int16 ? 2 : 4);
}
