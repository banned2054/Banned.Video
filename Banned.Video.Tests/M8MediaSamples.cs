using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Banned.Video.FFmpeg;

namespace Banned.Video.Tests;

/// <summary>
///     <para>M8 媒体样本助手：样本生成到测试输出目录的 <c>m8-media/&lt;夹具名&gt;</c>，同名覆盖且从不删除；命令行样本优先使用随运行时包交付的 ffmpeg。</para>
///     <para>M8 media sample helper: samples are generated under <c>m8-media/&lt;fixture&gt;</c> of the test output directory, overwritten in place and never deleted; CLI samples prefer the ffmpeg shipped with the runtime package.</para>
/// </summary>
internal static class M8MediaSamples
{
    /// <summary>
    ///     <para>命令行调用超时，仅作防挂起保护。</para>
    ///     <para>Timeout of command line invocations, used only as hang protection.</para>
    /// </summary>
    internal static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(60);

    /// <summary>S01 样本宽度（像素）。Width of the S01 sample in pixels.</summary>
    internal const int S01Width = 64;

    /// <summary>S01 样本高度（像素）。Height of the S01 sample in pixels.</summary>
    internal const int S01Height = 48;

    /// <summary>S01 样本帧数。Frame count of the S01 sample.</summary>
    internal const int S01Frames = 8;

    /// <summary>S01 帧号标记块边长（像素）。Side length in pixels of the frame-number marker block of S01.</summary>
    internal const int MarkerSize = 16;

    /// <summary>S02 基础样本宽度（像素）。Width of the S02 base sample in pixels.</summary>
    internal const int S02Width = 320;

    /// <summary>S02 基础样本高度（像素）。Height of the S02 base sample in pixels.</summary>
    internal const int S02Height = 180;

    /// <summary>S02 基础样本帧数。Frame count of the S02 base sample.</summary>
    internal const int S02Frames = 50;

    /// <summary>S03a 十位样本宽度（像素）：六个亮度条各 16 列。Width of the S03a ten-bit sample: six luma bars of 16 columns.</summary>
    internal const int S03aWidth = 96;

    /// <summary>S03a 十位样本高度（像素）。Height of the S03a ten-bit sample in pixels.</summary>
    internal const int S03aHeight = 64;

    /// <summary>S03a 十位样本帧数。Frame count of the S03a ten-bit sample.</summary>
    internal const int S03aFrames = 4;

    /// <summary>
    ///     <para>S03a 自左向右六个亮度条的十位码值（样本定义）。</para>
    ///     <para>Ten-bit code values of the six S03a luma bars from left to right (sample definition).</para>
    /// </summary>
    internal static readonly int[] S03aLumaLevels = [0, 1, 64, 512, 940, 1023];

    /// <summary>
    ///     <para>S03a 左半区色度码值：U 为 256、V 为 768（样本定义）。</para>
    ///     <para>S03a chroma code values of the left half: U 256 and V 768 (sample definition).</para>
    /// </summary>
    internal const int S03aLeftChroma = 256;

    /// <summary>
    ///     <para>S03a 右半区色度码值：U 为 768、V 为 256，用于区分 U / V 通道是否互换（样本定义）。</para>
    ///     <para>S03a chroma code values of the right half: U 768 and V 256, to detect a U / V channel swap (sample definition).</para>
    /// </summary>
    internal const int S03aRightChroma = 768;

    /// <summary>
    ///     <para>S03b 母版最大亮度（cd/m²，样本定义）。</para>
    ///     <para>S03b mastering maximum luminance in cd/m² (sample definition).</para>
    /// </summary>
    internal const int S03bMaxLuminance = 1000;

    /// <summary>
    ///     <para>S03b 母版最小亮度（cd/m²，样本定义）。</para>
    ///     <para>S03b mastering minimum luminance in cd/m² (sample definition).</para>
    /// </summary>
    internal const double S03bMinLuminance = 0.1;

    /// <summary>
    ///     <para>S03b 最大内容亮度级别 MaxCLL（nit，样本定义）。</para>
    ///     <para>S03b Maximum Content Light Level in nits (sample definition).</para>
    /// </summary>
    internal const int S03bMaxContentLightLevel = 1000;

    /// <summary>
    ///     <para>S03b 最大帧平均亮度级别 MaxFALL（nit，样本定义）。</para>
    ///     <para>S03b Maximum Frame-Average Light Level in nits (sample definition).</para>
    /// </summary>
    internal const int S03bMaxFrameAverageLightLevel = 400;

    /// <summary>S03c 参考样本宽度（像素）：8 个竖条各 16 列。Width of the S03c reference sample: eight vertical bars of 16 columns.</summary>
    internal const int S03cWidth = 128;

    /// <summary>S03c 参考样本高度（像素）：上半幅为中性灰阶，下半幅为色块。Height of the S03c reference sample: neutral grey bars in the upper half and colour patches in the lower half.</summary>
    internal const int S03cHeight = 64;

    /// <summary>S03c 参考样本帧数，各帧内容相同。Frame count of the S03c reference sample; every frame has the same content.</summary>
    internal const int S03cFrames = 2;

    /// <summary>
    ///     <para>S03c 灰阶条的目标亮度（cd/m²，样本定义），自左向右；对应码值见 <see cref="S03cLumaCodes" />。</para>
    ///     <para>Target luminance of the S03c grey bars in cd/m² from left to right (sample definition); see <see cref="S03cLumaCodes" /> for the matching codes.</para>
    /// </summary>
    internal static readonly int[] S03cLumaNits = [0, 1, 10, 50, 100, 203, 500, 1000];

    /// <summary>
    ///     <para>S03c 灰阶条的十位有限范围码值：64 + round(876 × PQ OETF(亮度))，由 <see cref="S03cLumaNits" /> 按 SMPTE ST.2084 逐项算出（样本定义）。</para>
    ///     <para>Ten-bit limited-range codes of the S03c grey bars: 64 + round(876 × PQ OETF(luminance)), computed from <see cref="S03cLumaNits" /> per SMPTE ST.2084 (sample definition).</para>
    /// </summary>
    internal static readonly int[] S03cLumaCodes = [64, 195, 327, 450, 509, 573, 657, 723];

    /// <summary>
    ///     <para>S03c 中性色度码值：U、V 均为 512。</para>
    ///     <para>Neutral chroma code of S03c: U and V are both 512.</para>
    /// </summary>
    internal const int S03cNeutralChroma = 512;

    /// <summary>
    ///     <para>S03c 色块区的亮度码值（与 100 nits 灰阶条相同）。</para>
    ///     <para>Luma code of the S03c colour patches, the same as the 100 nits grey bar.</para>
    /// </summary>
    internal const int S03cColorLuma = 509;

    /// <summary>
    ///     <para>
    ///         S03c 自左向右八个色块的 (U, V) 码值（样本定义）：色度在中性值两侧偏移 24～46，按公开的 BT.2020 / BT.709 矩阵换算后全部落在 BT.709 色域内；
    ///         偏移量逐块选取，使色调映射后的 sRGB 8 位期望值都远离舍入边界（余量不小于 0.17 LSB）。
    ///     </para>
    ///     <para>
    ///         (U, V) codes of the eight S03c colour patches from left to right (sample definition): chroma deviates by 24 to 46 around the neutral value, and after conversion
    ///         with the public BT.2020 / BT.709 matrices every patch lies inside the BT.709 gamut; the offsets are chosen per patch so that the tone-mapped sRGB 8-bit
    ///         expectations all stay away from rounding boundaries (margin of at least 0.17 LSB).
    ///     </para>
    /// </summary>
    internal static readonly (int U, int V)[] S03cColorPatches = [(474, 512), (558, 512), (512, 487), (512, 538), (484, 540), (550, 474), (488, 488), (539, 539)];

    // BT.2020 原色与 D65 白点的公开色度坐标（ITU-R BT.2020），以 0.00002 为单位：G、B、R、白点。
    private static readonly ushort[] MasteringDisplayPoints = [8500, 39850, 6550, 2300, 35400, 14600, 15635, 16450];

    /// <summary>
    ///     <para>S04 样本保留的 50 fps 源帧号（样本定义）。</para>
    ///     <para>Source frame numbers kept by the S04 sample at 50 fps (sample definition).</para>
    /// </summary>
    internal static readonly int[] S04SourceFrames = [0, 2, 5, 6];

    /// <summary>S05 样本帧数。Frame count of the S05 sample.</summary>
    internal const int S05Frames = 50;

    /// <summary>S05 样本宽度（像素）。Width of the S05 sample in pixels.</summary>
    internal const int S05Width = 320;

    /// <summary>S05 样本高度（像素）。Height of the S05 sample in pixels.</summary>
    internal const int S05Height = 180;

    /// <summary>S05 末帧标记块边长（像素）。Side length in pixels of the S05 end marker block.</summary>
    internal const int S05MarkerSize = 64;

    /// <summary>S05 带标记块的帧号。Frame number that carries the marker block in S05.</summary>
    internal const int S05MarkedFrame = S05Frames - 1;

    private static readonly string[] CliPrefix = ["-hide_banner", "-loglevel", "error", "-nostdin", "-y"];

    private static readonly Lazy<Cli?> Tools = new(LoadCli);
    private static readonly Lazy<string> S01Eight = new(() => GenerateS01("s01.y4m", S01Frames));
    private static readonly Lazy<string> S01Single = new(() => GenerateS01("s01-single.y4m", 1));
    private static readonly Lazy<string> S02VideoFile = new(GenerateS02Video);
    private static readonly Lazy<string> S02AudioVideoFile = new(GenerateS02AudioVideo);
    private static readonly Lazy<string> S02LongAudioFile = new(GenerateS02LongAudio);
    private static readonly Lazy<string> S03aFile = new(GenerateS03a);
    private static readonly Lazy<string> S03bFile = new(GenerateS03b);
    private static readonly Lazy<string> S03cFile = new(GenerateS03c);
    private static readonly Lazy<string> S04File = new(GenerateS04);
    private static readonly Lazy<string> S05File = new(GenerateS05);
    private static readonly Lazy<string> S06WideFile =
        new(() => GenerateSar("sar.mkv", "testsrc2=size=720x576:rate=25:duration=0.2", "setsar=16/15"));
    private static readonly Lazy<string> S06SquareFile =
        new(() => GenerateSar("square.mkv", "testsrc2=size=360x640:rate=25:duration=0.2", "setsar=1/1"));
    private static readonly Lazy<string> S07AudioOnlyFile = new(() => GenerateAudio("audio-only.mkv", 2));
    private static readonly Lazy<string> S07CoverAudioFile = new(GenerateS07CoverAudio);
    private static readonly Lazy<string> S07DualDefaultFile = new(() => GenerateDualVideo("dual-default.mkv", S06WideSar(), "default"));
    private static readonly Lazy<string> S07DualNoDefaultFile = new(() => GenerateDualVideo("dual-nodefault.mkv", S06Square(), "0"));
    private static readonly Lazy<string> S07TruncatedFile = new(GenerateS07Truncated);
    private static readonly Lazy<string> S07SpacedFile = new(GenerateS07SpacedPath);
    private static readonly Lazy<string> S07PlaylistFile = new(GenerateS07Playlist);
    private static readonly Lazy<string> S07OddFile = new(GenerateS07OddDimensions);
    private static readonly Lazy<string> S07Yuv444File = new(() => GenerateColorTagged("s07", "yuv444.mkv", "yuv444p", null));
    private static readonly Lazy<string> S08Bt709File = new(() => GenerateColorTagged("s08", "color-709.mkv", "yuv420p", "bt709"));
    private static readonly Lazy<string> S08Bt601File = new(() => GenerateColorTagged("s08", "color-601.mkv", "yuv420p", "smpte170m"));

    /// <summary>
    ///     <para>取得样本根目录 <c>m8-media/&lt;夹具名&gt;</c>，不存在则创建。</para>
    ///     <para>Gets the sample root <c>m8-media/&lt;fixture&gt;</c>, creating it when missing.</para>
    /// </summary>
    internal static string Fixture(string name)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "m8-media", name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    ///     <para>依赖命令行的样本统一在此判断一次：命令行不可用时按仓库既有写法标记未运行。</para>
    ///     <para>Single gate for every CLI-dependent sample: when the command line is unavailable the test is marked as not run, following the existing repository convention.</para>
    /// </summary>
    internal static void RequireCli()
    {
        if (Tools.Value is null)
            Assert.Ignore("No ffmpeg executable is available: neither the packaged runtimes/win-x64/native/ffmpeg.exe nor one on PATH.");
    }

    /// <summary>
    ///     <para>返回实际使用的 ffmpeg 可执行文件路径与 <c>-version</c> 首行，供报告使用。</para>
    ///     <para>Returns the ffmpeg executable actually in use and the first line of its <c>-version</c> output, for the report.</para>
    /// </summary>
    internal static (string Path, string Version) DescribeCli()
    {
        RequireCli();
        string output = Capture(Tools.Value!.Path, ["-version"], out int exitCode);
        Assert.That(exitCode, Is.Zero, output);
        return (Tools.Value.Path, output.Split('\n')[0].Trim());
    }

    /// <summary>
    ///     <para>返回运行时包 ffmpeg 的视频编码器名清单中，本样本集关心的几项是否存在。</para>
    ///     <para>Reports whether the encoders this sample set cares about exist in the packaged ffmpeg.</para>
    /// </summary>
    internal static IReadOnlyDictionary<string, bool> EncoderAvailability()
    {
        RequireCli();
        string[] names = ["libx264", "libx265", "libvpx-vp9", "libaom-av1", "libsvtav1", "mpeg4", "mpeg2video", "ffv1", "mjpeg", "aac", "pcm_s16le"];
        return names.ToDictionary(name => name, name => Tools.Value!.Encoders.Contains(name), StringComparer.Ordinal);
    }

    internal static string S01EightFrames() => S01Eight.Value;
    internal static string S01SingleFrame() => S01Single.Value;
    internal static string S02Video() { RequireCli(); return S02VideoFile.Value; }
    internal static string S02AudioVideo() { RequireCli(); return S02AudioVideoFile.Value; }
    internal static string S02LongAudio() { RequireCli(); return S02LongAudioFile.Value; }
    internal static string S03aTenBit() { RequireCli(); return S03aFile.Value; }
    internal static string S03bHdr() { RequireCli(); return S03bFile.Value; }
    internal static string S03cReference() { RequireCli(); return S03cFile.Value; }
    internal static string S04Vfr() { RequireCli(); return S04File.Value; }
    internal static string S05BFrames() { RequireCli(); return S05File.Value; }
    internal static string S06WideSar() { RequireCli(); return S06WideFile.Value; }
    internal static string S06Square() { RequireCli(); return S06SquareFile.Value; }
    internal static string S07CoverAudio() { RequireCli(); return S07CoverAudioFile.Value; }
    internal static string S07DualDefault() { RequireCli(); return S07DualDefaultFile.Value; }
    internal static string S07DualNoDefault() { RequireCli(); return S07DualNoDefaultFile.Value; }
    internal static string S07Truncated() { RequireCli(); return S07TruncatedFile.Value; }
    internal static string S07SpacedPath() { RequireCli(); return S07SpacedFile.Value; }
    internal static string S07Playlist() { RequireCli(); return S07PlaylistFile.Value; }
    internal static string S07Yuv444() { RequireCli(); return S07Yuv444File.Value; }
    internal static string S08Bt709() { RequireCli(); return S08Bt709File.Value; }
    internal static string S08Bt601() { RequireCli(); return S08Bt601File.Value; }

    /// <summary>
    ///     <para>返回仅音频的 S07 样本路径。</para>
    ///     <para>Returns the audio-only S07 sample path.</para>
    /// </summary>
    internal static string S07AudioOnly() { RequireCli(); return S07AudioOnlyFile.Value; }

    /// <summary>
    ///     <para>返回空的 S07 样本路径（0 字节文件，纯代码生成）。</para>
    ///     <para>Returns the empty S07 sample path (a zero-byte file generated without the CLI).</para>
    /// </summary>
    internal static string S07Empty()
    {
        string path = Path.Combine(Fixture("s07"), "empty.bin");
        File.WriteAllBytes(path, []);
        return path;
    }

    /// <summary>S07 奇数尺寸样本宽度（像素）。Width of the odd-dimension S07 sample in pixels.</summary>
    internal const int S07OddWidth = 63;

    /// <summary>S07 奇数尺寸样本高度（像素）。Height of the odd-dimension S07 sample in pixels.</summary>
    internal const int S07OddHeight = 47;

    /// <summary>
    ///     <para>返回奇数尺寸的 S07 样本路径（63×47、单帧 Y4M，纯代码生成）：用于验证 4:2:0 的奇数宽高被整体拒绝而不是静默裁边。</para>
    ///     <para>Returns the odd-dimension S07 sample path (63×47, one Y4M frame, generated without the CLI): it verifies that odd 4:2:0 dimensions are rejected as a whole instead of being silently cropped.</para>
    /// </summary>
    internal static string S07OddDimensions() => S07OddFile.Value;

    /// <summary>
    ///     <para>按样本定义构造 S01 的一帧紧凑平面数据：Y 左上 16×16 写 32 + 20 × 帧号，其余 Y=128，U=V=128。</para>
    ///     <para>Builds one compact S01 frame per the sample definition: the top-left 16×16 luma block holds 32 + 20 × frame number, the rest of Y is 128 and U = V = 128.</para>
    /// </summary>
    /// <param name="frameIndex">
    ///     <para>从零开始的帧号。</para>
    ///     <para>Zero-based frame number.</para>
    /// </param>
    internal static byte[] BuildS01Frame(int frameIndex)
    {
        var frame = new byte[S01Width * S01Height * 3 / 2];
        Array.Fill(frame, (byte)128);
        byte marker = (byte)(32 + 20 * frameIndex);
        for (int y = 0; y < MarkerSize; y++)
            Array.Fill(frame, marker, y * S01Width, MarkerSize);
        return frame;
    }

    /// <summary>
    ///     <para>构造 S01 的 Y4M 文件内容；头部字段写法与仓库现有自制样本一致。</para>
    ///     <para>Builds the S01 Y4M file content; the header fields follow the existing in-repo samples.</para>
    /// </summary>
    /// <param name="frameCount">
    ///     <para>帧数。</para>
    ///     <para>Number of frames.</para>
    /// </param>
    internal static byte[] BuildS01File(int frameCount)
    {
        var stream = new MemoryStream();
        stream.Write("YUV4MPEG2 W64 H48 F25:1 Ip A1:1 C420jpeg\n"u8);
        for (int i = 0; i < frameCount; i++)
        {
            stream.Write("FRAME\n"u8);
            stream.Write(BuildS01Frame(i));
        }

        return stream.ToArray();
    }

    /// <summary>
    ///     <para>按样本定义构造 S03a 的一帧十位平面数据（小端 16 位，低 10 位有效）：六个亮度条，U 左 256 右 768，V 左 768 右 256。</para>
    ///     <para>Builds one ten-bit S03a frame per the sample definition (little-endian 16-bit, low 10 bits active): six luma bars, U 256 left / 768 right and V 768 left / 256 right.</para>
    /// </summary>
    internal static byte[] BuildS03aFrame()
    {
        var frame = new byte[S03aWidth * S03aHeight * 3];
        for (int y = 0; y < S03aHeight; y++)
        {
            for (int x = 0; x < S03aWidth; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan((y * S03aWidth + x) * 2, 2), (ushort)S03aLumaLevels[x * S03aLumaLevels.Length / S03aWidth]);
        }

        int chromaWidth = S03aWidth / 2, chromaHeight = S03aHeight / 2;
        int uOffset = S03aWidth * S03aHeight * 2, vOffset = uOffset + chromaWidth * chromaHeight * 2;
        for (int y = 0; y < chromaHeight; y++)
        {
            for (int x = 0; x < chromaWidth; x++)
            {
                bool left = x < chromaWidth / 2;
                int u = left ? S03aLeftChroma : S03aRightChroma, v = left ? S03aRightChroma : S03aLeftChroma;
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(uOffset + (y * chromaWidth + x) * 2, 2), (ushort)u);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(vOffset + (y * chromaWidth + x) * 2, 2), (ushort)v);
            }
        }

        return frame;
    }

    /// <summary>
    ///     <para>按样本定义构造 S03c 的一帧十位平面数据（小端 16 位，低 10 位有效）：上半幅自左向右八条中性灰阶，下半幅自左向右八个色块。</para>
    ///     <para>Builds one ten-bit S03c frame per the sample definition (little-endian 16-bit, low 10 bits active): eight neutral grey bars from left to right in the upper half and eight colour patches from left to right in the lower half.</para>
    /// </summary>
    internal static byte[] BuildS03cFrame()
    {
        var frame = new byte[S03cWidth * S03cHeight * 3];
        int bars = S03cLumaCodes.Length;
        for (int y = 0; y < S03cHeight; y++)
        {
            for (int x = 0; x < S03cWidth; x++)
            {
                int column = x * bars / S03cWidth;
                int luma = y < S03cHeight / 2 ? S03cLumaCodes[column] : S03cColorLuma;
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan((y * S03cWidth + x) * 2, 2), (ushort)luma);
            }
        }

        int chromaWidth = S03cWidth / 2, chromaHeight = S03cHeight / 2;
        int uOffset = S03cWidth * S03cHeight * 2, vOffset = uOffset + chromaWidth * chromaHeight * 2;
        for (int y = 0; y < chromaHeight; y++)
        {
            for (int x = 0; x < chromaWidth; x++)
            {
                bool grey = y < chromaHeight / 2;
                (int u, int v) = grey ? (S03cNeutralChroma, S03cNeutralChroma) : S03cColorPatches[x * bars / chromaWidth];
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(uOffset + (y * chromaWidth + x) * 2, 2), (ushort)u);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(vOffset + (y * chromaWidth + x) * 2, 2), (ushort)v);
            }
        }

        return frame;
    }

    /// <summary>
    ///     <para>计算解码帧的有效像素哈希（固定算法）：逐平面拼接 LE32(行字节数) ‖ LE32(行数) ‖ 行主序有效字节（不含行尾填充），取 SHA-256 小写十六进制。</para>
    ///     <para>Computes the effective pixel hash of a decoded frame (fixed algorithm): per plane concatenate LE32(rowBytes) ‖ LE32(rows) ‖ row-major active bytes without padding, then SHA-256 as lowercase hex.</para>
    /// </summary>
    /// <param name="frame">
    ///     <para>解码帧。</para>
    ///     <para>Decoded frame.</para>
    /// </param>
    internal static string EffectivePixelHash(DecodedVideoFrame frame)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        for (int plane = 0; plane < frame.PlaneCount; plane++)
        {
            int rows = frame.GetPlaneHeight(plane), rowBytes = frame.GetPlaneRowBytes(plane), stride = frame.GetPlaneStride(plane);
            ReadOnlySpan<byte> data = frame.GetPlane(plane);
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)rowBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)rows);
            hash.AppendData(header);
            for (int y = 0; y < rows; y++) hash.AppendData(data.Slice(y * stride, rowBytes));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    ///     <para>计算紧凑平面序列（平面 0、1、… 依次排列）的有效像素哈希，供与解码帧比对。</para>
    ///     <para>Computes the effective pixel hash of compact planes laid out one after another (plane 0, 1, ...), for comparison with a decoded frame.</para>
    /// </summary>
    /// <param name="geometry">
    ///     <para>平面几何。</para>
    ///     <para>Plane geometry.</para>
    /// </param>
    /// <param name="planes">
    ///     <para>依次排列的紧凑平面数据。</para>
    ///     <para>Compact plane data laid out one after another.</para>
    /// </param>
    internal static string EffectivePixelHash(Banned.Video.FFmpeg.Models.MediaPlaneGeometry geometry, ReadOnlySpan<byte> planes)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        int offset = 0;
        for (int plane = 0; plane < geometry.PlaneCount; plane++)
        {
            int rows = geometry.GetPlaneHeight(plane), rowBytes = geometry.GetPlaneRowBytes(plane);
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)rowBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)rows);
            hash.AppendData(header);
            hash.AppendData(planes.Slice(offset, rows * rowBytes));
            offset += rows * rowBytes;
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    ///     <para>返回字节序列的 SHA-256 小写十六进制。</para>
    ///     <para>Returns the lowercase SHA-256 hex of a byte sequence.</para>
    /// </summary>
    internal static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>
    ///     <para>写入指定帧数的 S01 原始样本。</para>
    ///     <para>Writes the requested number of raw S01 frames.</para>
    /// </summary>
    private static string GenerateS01(string name, int frames)
    {
        string path = Path.Combine(Fixture("s01"), name);
        File.WriteAllBytes(path, BuildS01File(frames));
        return path;
    }

    private static string GenerateS02Video()
    {
        string path = Path.Combine(Fixture("s02"), "v.mkv");
        Run(["-f", "lavfi", "-i", $"testsrc2=size={S02Width}x{S02Height}:rate=25:duration=2", "-c:v", "ffv1", "-pix_fmt", "yuv420p", path]);
        return path;
    }

    private static string GenerateS02AudioVideo()
    {
        string path = Path.Combine(Fixture("s02"), "av.mkv");
        Run(["-i", S02Video(), "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2", "-map", "0:v", "-map", "1:a",
             "-c:v", "copy", "-c:a", "pcm_s16le", path]);
        return path;
    }

    private static string GenerateS02LongAudio()
    {
        string path = Path.Combine(Fixture("s02"), "long.mkv");
        // 音频排在流索引 0、视频排在索引 1，用于验证按轨道类型而不是按「第一条流」选轨。
        Run(["-i", S02Video(), "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=3", "-map", "1:a", "-map", "0:v",
             "-c:v", "copy", "-c:a", "pcm_s16le", path]);
        return path;
    }

    /// <summary>
    ///     <para>生成十位亮度阶梯样本。</para>
    ///     <para>Generates the ten-bit luma staircase.</para>
    /// </summary>
    private static string GenerateS03a() =>
        GeneratePqSample("s03a-10bit.y4m", "s03a.mkv", S03aWidth, S03aHeight, S03aFrames, BuildS03aFrame());

    /// <summary>
    ///     <para>生成回读参考色块样本。</para>
    ///     <para>Generates the reference patches for readback.</para>
    /// </summary>
    private static string GenerateS03c() =>
        GeneratePqSample("s03c-reference.y4m", "s03c.mkv", S03cWidth, S03cHeight, S03cFrames, BuildS03cFrame());

    /// <summary>
    ///     <para>重复写入同一帧并无损封装，保留 BT.2020、PQ 和有限范围标签。</para>
    ///     <para>Repeats one frame and encodes it losslessly with BT.2020, PQ and limited-range tags.</para>
    /// </summary>
    private static string GeneratePqSample(string rawName, string name, int width, int height, int frames, byte[] frame)
    {
        string root = Fixture("s03");
        string raw = Path.Combine(root, rawName);
        using (var stream = File.Create(raw))
        {
            stream.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{width} H{height} F25:1 Ip A1:1 C420p10\n"));
            for (int i = 0; i < frames; i++)
            {
                stream.Write("FRAME\n"u8);
                stream.Write(frame);
            }
        }

        string path = Path.Combine(root, name);
        Run(["-f", "yuv4mpegpipe", "-i", raw, "-vf", "setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv",
             "-c:v", "ffv1", "-pix_fmt", "yuv420p10le", path]);
        return path;
    }

    private static string GenerateS03b()
    {
        string path = Path.Combine(Fixture("s03"), "s03b.mp4");
        Run(["-f", "lavfi", "-i", $"testsrc2=size={S02Width}x{S02Height}:rate=25:duration=1",
             "-vf", "setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv",
             "-c:v", "libvpx-vp9", "-pix_fmt", "yuv420p10le", "-profile:v", "2", "-b:v", "2M", "-deadline", "good", "-cpu-used", "4",
             "-strict", "-2", path]);
        InjectIsoBmfHdr(path);
        return path;
    }

    private static string GenerateS04()
    {
        string path = Path.Combine(Fixture("s04"), "vfr.mkv");
        Run(["-f", "lavfi", "-i", "testsrc2=size=320x180:rate=50:duration=0.14",
             "-vf", $"select={string.Join("+", S04SourceFrames.Select(frame => $"eq(n\\,{frame})"))}", "-fps_mode", "vfr", "-c:v", "ffv1", path]);
        return path;
    }

    private static string GenerateS05()
    {
        string path = Path.Combine(Fixture("s05"), "bframes.mp4");
        // 纯黑底加仅末帧出现的左上白色标记块：输出顺序错乱或末帧丢失都会直接体现在标记位置上。
        Run(["-f", "lavfi", "-i", $"color=c=black:size={S05Width}x{S05Height}:rate=25:duration=2",
             "-vf", $"drawbox=x=0:y=0:w={S05MarkerSize}:h={S05MarkerSize}:color=white:t=fill:enable='eq(n\\,{S05MarkedFrame})'",
             "-c:v", "mpeg4", "-bf", "2", "-g", "25", path]);
        return path;
    }

    private static string GenerateSar(string name, string source, string filter)
    {
        string path = Path.Combine(Fixture("s06"), name);
        Run(["-f", "lavfi", "-i", source, "-vf", filter, "-c:v", "ffv1", "-pix_fmt", "yuv420p", path]);
        return path;
    }

    private static string GenerateAudio(string name, int seconds)
    {
        string path = Path.Combine(Fixture("s07"), name);
        Run(["-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={seconds}", "-c:a", "pcm_s16le", path]);
        return path;
    }

    private static string GenerateS07CoverAudio()
    {
        string root = Fixture("s07");
        string cover = Path.Combine(root, "cover.png");
        Run(["-f", "lavfi", "-i", "color=c=red:size=64x48:rate=25:duration=0.04", "-frames:v", "1", cover]);
        string path = Path.Combine(root, "cover-audio.m4a");
        Run(["-i", GenerateAudio("cover-audio-source.mkv", 2), "-i", cover, "-map", "1:v", "-map", "0:a",
             "-c:v", "mjpeg", "-disposition:v", "attached_pic", "-c:a", "aac", path]);
        return path;
    }

    /// <summary>
    ///     <para>按固定轨序封装双视频，显式设置第二轨的默认标记。</para>
    ///     <para>Muxes two video tracks in fixed order with an explicit disposition for the second.</para>
    /// </summary>
    private static string GenerateDualVideo(string name, string second, string disposition)
    {
        string path = Path.Combine(Fixture("s07"), name);
        Run(["-i", S02Video(), "-i", second, "-map", "0:v", "-map", "1:v", "-c", "copy",
             "-disposition:0", "0", "-disposition:1", disposition, path]);
        return path;
    }

    private static string GenerateS07Truncated()
    {
        string path = Path.Combine(Fixture("s07"), "truncated.mkv");
        var source = File.ReadAllBytes(S02Video());
        File.WriteAllBytes(path, source.AsSpan(0, 20_000).ToArray());
        return path;
    }

    private static string GenerateS07SpacedPath()
    {
        string directory = Path.Combine(Fixture("s07"), "路径 含 空格");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "视频 文件.mkv");
        File.WriteAllBytes(path, File.ReadAllBytes(S02Video()));
        return path;
    }

    private static string GenerateS07Playlist()
    {
        string path = Path.Combine(Fixture("s07"), "playlist.m3u8");
        File.WriteAllText(path, "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXTINF:2.0,\nsegment0.ts\n#EXT-X-ENDLIST\n");
        return path;
    }

    private static string GenerateS07OddDimensions()
    {
        // 头部字段写法与 S01 一致，只是宽高为奇数；4:2:0 的色度宽高各为亮度的一半向上取整。
        string path = Path.Combine(Fixture("s07"), "odd-dimensions.y4m");
        var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{S07OddWidth} H{S07OddHeight} F25:1 Ip A1:1 C420jpeg\n"));
        stream.Write("FRAME\n"u8);
        stream.Write(new byte[S07OddWidth * S07OddHeight]);
        stream.Write(new byte[((S07OddWidth + 1) / 2) * ((S07OddHeight + 1) / 2) * 2]);
        File.WriteAllBytes(path, stream.ToArray());
        return path;
    }

    private static string GenerateColorTagged(string fixture, string name, string pixelFormat, string? primaries)
    {
        string path = Path.Combine(Fixture(fixture), name);
        var arguments = new List<string> { "-f", "lavfi", "-i", $"testsrc2=size={S02Width}x{S02Height}:rate=25:duration=2" };
        // 未给出原色名称时保持源帧的未标记状态，用于验证默认策略。
        if (primaries is not null)
            arguments.AddRange(["-vf", $"setparams=color_primaries={primaries}:color_trc={primaries}:colorspace={primaries}:range=tv"]);
        arguments.AddRange(["-c:v", "ffv1", "-pix_fmt", pixelFormat, path]);
        Run(arguments.ToArray());
        return path;
    }

    /// <summary>
    ///     <para>按 ISO/IEC 14496-12 把 <c>mdcv</c>（母版显示色量）与 <c>clli</c>（内容亮度级别）box 追加到首个可视样本条目末尾，并修正祖先 box 大小。</para>
    ///     <para>Appends the ISO/IEC 14496-12 <c>mdcv</c> (mastering display color volume) and <c>clli</c> (content light level) boxes to the end of the first visual sample entry and fixes the ancestor box sizes.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         随运行时包交付的 ffmpeg 在命令行上没有可用的 HDR 静态元数据写入途径（无 libx265，libvpx-vp9 无 <c>-master-display</c> /
    ///         <c>-max-cll</c>），因此由测试代码按公开标准写入容器级静态元数据：<c>mdcv</c> 坐标以 0.00002 为单位、亮度以 0.0001 cd/m² 为单位，
    ///         <c>clli</c> 两个值以 cd/m² 为单位。
    ///     </para>
    ///     <para>
    ///         The ffmpeg shipped with the runtime package offers no command line way to write HDR static metadata (no libx265, and libvpx-vp9
    ///         lacks <c>-master-display</c> / <c>-max-cll</c>), so the test writes container-level static metadata per the public standard:
    ///         <c>mdcv</c> coordinates in 0.00002 units and luminance in 0.0001 cd/m², <c>clli</c> values in cd/m².
    ///     </para>
    /// </remarks>
    internal static void InjectIsoBmfHdr(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        int moov = FindBox(data, 0, data.Length, "moov");
        int trak = FindBox(data, moov + 8, moov + (int)Size(data, moov), "trak");
        int mdia = FindBox(data, trak + 8, trak + (int)Size(data, trak), "mdia");
        int minf = FindBox(data, mdia + 8, mdia + (int)Size(data, mdia), "minf");
        int stbl = FindBox(data, minf + 8, minf + (int)Size(data, minf), "stbl");
        int stsd = FindBox(data, stbl + 8, stbl + (int)Size(data, stbl), "stsd");
        int entry = stsd + 16;
        int entrySize = (int)Size(data, entry);

        const int MasteringBoxBytes = 32, LightBoxBytes = 12;
        var payload = new byte[MasteringBoxBytes + LightBoxBytes];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), MasteringBoxBytes);
        Encoding.ASCII.GetBytes("mdcv").CopyTo(payload, 4);
        for (int i = 0; i < MasteringDisplayPoints.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(8 + i * 2, 2), MasteringDisplayPoints[i]);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(24, 4), (uint)Math.Round(S03bMaxLuminance * 10000d));
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(28, 4), (uint)Math.Round(S03bMinLuminance * 10000d));
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(32, 4), LightBoxBytes);
        Encoding.ASCII.GetBytes("clli").CopyTo(payload, 36);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(40, 2), (ushort)S03bMaxContentLightLevel);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(42, 2), (ushort)S03bMaxFrameAverageLightLevel);

        int insertAt = entry + entrySize;
        var output = new byte[data.Length + payload.Length];
        data.AsSpan(0, insertAt).CopyTo(output);
        payload.AsSpan().CopyTo(output.AsSpan(insertAt));
        data.AsSpan(insertAt).CopyTo(output.AsSpan(insertAt + payload.Length));
        foreach (int box in new[] { moov, trak, mdia, minf, stbl, stsd, entry })
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(box, 4), Size(output, box) + (uint)payload.Length);
        File.WriteAllBytes(path, output);
    }

    private static uint Size(byte[] data, int box) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(box, 4));

    private static int FindBox(byte[] data, int start, int end, string type)
    {
        int position = start;
        while (position + 8 <= end)
        {
            long size = Size(data, position);
            Assert.That(size, Is.InRange(8L, long.MaxValue), $"Malformed ISO BMFF box at {position} while looking for '{type}'.");
            if (Encoding.ASCII.GetString(data, position + 4, 4) == type) return position;
            position += (int)size;
        }

        Assert.Fail($"ISO BMFF box '{type}' was not found in [{start}, {end}).");
        return 0;
    }

    private static Cli? LoadCli()
    {
        string packaged = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "ffmpeg.exe");
        string? path = File.Exists(packaged) ? packaged : LocateOnPath();
        if (path is null) return null;

        string output = Capture(path, ["-hide_banner", "-loglevel", "error", "-encoders"], out int exitCode);
        if (exitCode != 0) return null;
        var encoders = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in output.Split('\n'))
        {
            string[] columns = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length >= 2 && columns[0].Length == 6 && columns[0][0] is 'V' or 'A' && !columns[0].Contains('='))
                encoders.Add(columns[1]);
        }

        return new Cli(path, encoders);
    }

    private static string? LocateOnPath()
    {
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                string candidate = Path.Combine(directory, "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // PATH 中可能混入非法目录项，跳过即可。
            }
        }

        return null;
    }

    private static string Capture(string fileName, IReadOnlyList<string> arguments, out int exitCode)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(CliTimeout))
        {
            // 只终止本次调用启动的命令行子进程。
            process.Kill(entireProcessTree: true);
            exitCode = -1;
            Assert.Fail($"ffmpeg timed out after {CliTimeout.TotalSeconds:F0} s: {string.Join(' ', arguments)}");
        }

        exitCode = process.ExitCode;
        return output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult();
    }

    /// <summary>
    ///     <para>不经 shell 运行样本生成命令，非零退出码附带错误输出。</para>
    ///     <para>Runs sample generation without a shell and reports stderr on nonzero exit.</para>
    /// </summary>
    internal static void Run(string[] arguments)
    {
        Assert.That(Tools.Value, Is.Not.Null, "The sample fixture requires the ffmpeg command line.");
        string output = Capture(Tools.Value!.Path, [.. CliPrefix, .. arguments], out int exitCode);
        Assert.That(exitCode, Is.Zero, $"ffmpeg {arguments[^1]} failed ({exitCode}): {output}");
    }

    private sealed record Cli(string Path, IReadOnlySet<string> Encoders);
}
