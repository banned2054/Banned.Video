using Banned.Video.FFmpeg.Models;
using Banned.Video.FFmpeg.Utils;
using FFmpeg.AutoGen.Abstractions;
using AvRange = FFmpeg.AutoGen.Abstractions.AVColorRange;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证 FFmpeg 公开颜色枚举的逐值映射、帧级优先于流级的合并、默认策略、无法表示值的诊断，以及 HDR 静态元数据的换算与非法值丢弃。</para>
///     <para>Verifies the value-by-value mapping of the public FFmpeg color enums, frame-over-stream merging, the default policy, diagnostics for unrepresentable values, and HDR static metadata conversion with invalid values dropped.</para>
/// </summary>
[TestFixture]
public sealed class MediaColorMappingTests
{
    // 期望值来源：FFmpeg 公开头文件 <libavutil/pixfmt.h> 的枚举值，以及简报的映射表。
    private static readonly (int Value, MediaColorValue? Expected, string? Name)[] PrimariesTable =
    [
        ((int)AVColorPrimaries.AVCOL_PRI_RESERVED0, null, null),
        ((int)AVColorPrimaries.AVCOL_PRI_BT709, MediaColorValue.Bt709, "bt709"),
        ((int)AVColorPrimaries.AVCOL_PRI_UNSPECIFIED, null, null),
        ((int)AVColorPrimaries.AVCOL_PRI_RESERVED, null, "primaries(3)"),
        ((int)AVColorPrimaries.AVCOL_PRI_BT470M, null, "bt470m"),
        ((int)AVColorPrimaries.AVCOL_PRI_BT470BG, MediaColorValue.Bt601, "bt470bg"),
        ((int)AVColorPrimaries.AVCOL_PRI_SMPTE170M, MediaColorValue.Bt601, "smpte170m"),
        ((int)AVColorPrimaries.AVCOL_PRI_SMPTE240M, null, "smpte240m"),
        ((int)AVColorPrimaries.AVCOL_PRI_FILM, null, "film"),
        ((int)AVColorPrimaries.AVCOL_PRI_BT2020, MediaColorValue.Bt2020, "bt2020"),
        ((int)AVColorPrimaries.AVCOL_PRI_SMPTE428, null, "smpte428"),
        ((int)AVColorPrimaries.AVCOL_PRI_SMPTE431, null, "smpte431"),
        ((int)AVColorPrimaries.AVCOL_PRI_SMPTE432, null, "smpte432"),
        ((int)AVColorPrimaries.AVCOL_PRI_EBU3213, null, "ebu3213"),
        ((int)AVColorPrimaries.AVCOL_PRI_NB, null, "primaries(23)"),
        ((int)AVColorPrimaries.AVCOL_PRI_EXT_BASE, null, "primaries(256)"),
        (999, null, "primaries(999)")
    ];

    private static readonly (int Value, MediaColorValue? Expected, string? Name)[] TransferTable =
    [
        (0, null, null),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_BT709, MediaColorValue.Bt1886, "bt709"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED, null, null),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_RESERVED, null, "transfer(3)"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_GAMMA22, null, "gamma22"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_GAMMA28, null, "gamma28"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_SMPTE170M, MediaColorValue.Bt1886, "smpte170m"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_SMPTE240M, null, "smpte240m"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_LINEAR, null, "linear"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_LOG, null, "log"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_LOG_SQRT, null, "log_sqrt"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_IEC61966_2_4, null, "iec61966-2-4"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_BT1361_ECG, null, "bt1361-ecg"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_IEC61966_2_1, MediaColorValue.Srgb, "iec61966-2-1"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_BT2020_10, null, "bt2020-10"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_BT2020_12, null, "bt2020-12"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, MediaColorValue.Pq, "smpte2084"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_SMPTE428, null, "smpte428"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67, MediaColorValue.Hlg, "arib-std-b67"),
        ((int)AVColorTransferCharacteristic.AVCOL_TRC_NB, null, "transfer(19)")
    ];

    private static readonly (int Value, MediaColorValue? Expected, string? Name, bool Diagnostic)[] MatrixTable =
    [
        ((int)AVColorSpace.AVCOL_SPC_RGB, null, "rgb", true),
        ((int)AVColorSpace.AVCOL_SPC_BT709, MediaColorValue.Bt709, "bt709", false),
        ((int)AVColorSpace.AVCOL_SPC_UNSPECIFIED, null, null, false),
        ((int)AVColorSpace.AVCOL_SPC_RESERVED, null, "reserved", true),
        ((int)AVColorSpace.AVCOL_SPC_FCC, null, "fcc", true),
        ((int)AVColorSpace.AVCOL_SPC_BT470BG, MediaColorValue.Bt601, "bt470bg", false),
        ((int)AVColorSpace.AVCOL_SPC_SMPTE170M, MediaColorValue.Bt601, "smpte170m", false),
        ((int)AVColorSpace.AVCOL_SPC_SMPTE240M, null, "smpte240m", true),
        ((int)AVColorSpace.AVCOL_SPC_YCGCO, null, "ycgco", true),
        ((int)AVColorSpace.AVCOL_SPC_BT2020_NCL, MediaColorValue.Bt2020, "bt2020nc", false),
        ((int)AVColorSpace.AVCOL_SPC_BT2020_CL, MediaColorValue.Bt2020ConstantLuminance, "bt2020c", true),
        ((int)AVColorSpace.AVCOL_SPC_SMPTE2085, null, "smpte2085", true),
        ((int)AVColorSpace.AVCOL_SPC_CHROMA_DERIVED_NCL, null, "chroma-derived-ncl", true),
        ((int)AVColorSpace.AVCOL_SPC_CHROMA_DERIVED_CL, null, "chroma-derived-cl", true),
        ((int)AVColorSpace.AVCOL_SPC_ICTCP, null, "ictcp", true),
        ((int)AVColorSpace.AVCOL_SPC_IPT_C2, null, "ipt-c2", true),
        ((int)AVColorSpace.AVCOL_SPC_YCGCO_RE, null, "ycgco-re", true),
        ((int)AVColorSpace.AVCOL_SPC_YCGCO_RO, null, "ycgco-ro", true),
        ((int)AVColorSpace.AVCOL_SPC_NB, null, "matrix(18)", true)
    ];

    /// <summary>
    ///     <para>量程枚举逐值映射：MPEG 为 Limited，JPEG 为 Full，未指定为空，越界值记诊断。</para>
    ///     <para>Maps the range enum value by value: MPEG to Limited, JPEG to Full, unspecified to null, out-of-range values with a diagnostic.</para>
    /// </summary>
    [Test]
    public void MapRange_EveryEnumValue()
    {
        AssertField(MediaColorMapping.MapRange((int)AvRange.AVCOL_RANGE_UNSPECIFIED, MediaColorFieldSource.Stream), null, null, MediaColorFieldSource.Unspecified, null);
        AssertField(MediaColorMapping.MapRange((int)AvRange.AVCOL_RANGE_MPEG, MediaColorFieldSource.Stream), MediaColorValue.Limited, "mpeg", MediaColorFieldSource.Stream, null);
        AssertField(MediaColorMapping.MapRange((int)AvRange.AVCOL_RANGE_JPEG, MediaColorFieldSource.Frame), MediaColorValue.Full, "jpeg", MediaColorFieldSource.Frame, null);
        AssertField(MediaColorMapping.MapRange((int)AvRange.AVCOL_RANGE_NB, MediaColorFieldSource.Stream), null, "range(3)", MediaColorFieldSource.Stream, "range(3)");
    }

    /// <summary>
    ///     <para>原色枚举逐值映射。</para>
    ///     <para>Maps the primaries enum value by value.</para>
    /// </summary>
    [Test]
    public void MapPrimaries_EveryEnumValue()
    {
        foreach (var (value, expected, name) in PrimariesTable)
        {
            MediaColorField field = MediaColorMapping.MapPrimaries(value, MediaColorFieldSource.Stream);
            Assert.Multiple(() =>
            {
                Assert.That(field.Value, Is.EqualTo(expected), $"primaries {value}");
                Assert.That(field.RawName, Is.EqualTo(name), $"primaries {value}");
                Assert.That(field.Source, Is.EqualTo(expected is null && name is null ? MediaColorFieldSource.Unspecified : MediaColorFieldSource.Stream), $"primaries {value}");
                Assert.That(field.Diagnostic, expected is null && name is not null ? Does.Contain(MediaColorMapping.UnrepresentablePrefix + name) : Is.Null, $"primaries {value}");
            });
        }
    }

    /// <summary>
    ///     <para>传输函数枚举逐值映射。</para>
    ///     <para>Maps the transfer enum value by value.</para>
    /// </summary>
    [Test]
    public void MapTransfer_EveryEnumValue()
    {
        foreach (var (value, expected, name) in TransferTable)
        {
            MediaColorField field = MediaColorMapping.MapTransfer(value, MediaColorFieldSource.Frame);
            Assert.Multiple(() =>
            {
                Assert.That(field.Value, Is.EqualTo(expected), $"transfer {value}");
                Assert.That(field.RawName, Is.EqualTo(name), $"transfer {value}");
                Assert.That(field.Source, Is.EqualTo(expected is null && name is null ? MediaColorFieldSource.Unspecified : MediaColorFieldSource.Frame), $"transfer {value}");
                Assert.That(field.Diagnostic, expected is null && name is not null ? Does.Contain(MediaColorMapping.UnrepresentablePrefix + name) : Is.Null, $"transfer {value}");
            });
        }
    }

    /// <summary>
    ///     <para>矩阵枚举逐值映射；常量亮度矩阵带有独立取值及诊断。</para>
    ///     <para>Maps matrix enum values individually, giving the constant-luminance matrix a distinct value and diagnostic.</para>
    /// </summary>
    [Test]
    public void MapMatrix_EveryEnumValue()
    {
        foreach (var (value, expected, name, diagnostic) in MatrixTable)
        {
            MediaColorField field = MediaColorMapping.MapMatrix(value, MediaColorFieldSource.Stream);
            bool unspecified = expected is null && name is null;
            Assert.Multiple(() =>
            {
                Assert.That(field.Value, Is.EqualTo(expected), $"matrix {value}");
                Assert.That(field.RawName, Is.EqualTo(name), $"matrix {value}");
                Assert.That(field.Source, Is.EqualTo(unspecified ? MediaColorFieldSource.Unspecified : MediaColorFieldSource.Stream), $"matrix {value}");
                Assert.That(field.Diagnostic is not null, Is.EqualTo(diagnostic), $"matrix {value}");
            });
        }

        Assert.That(MediaColorMapping.MapMatrix((int)AVColorSpace.AVCOL_SPC_BT2020_CL, MediaColorFieldSource.Stream).Diagnostic, Does.Contain("constant-luminance"));
    }

    /// <summary>
    ///     <para>帧级有效值优先于流级；帧级未指定时取流级。</para>
    ///     <para>A valid frame value wins over the stream value; when the frame leaves it unspecified the stream value applies.</para>
    /// </summary>
    [Test]
    public void Merge_FrameValueWinsOverStreamValue()
    {
        MediaColorInfo stream = Color((MediaColorValue.Bt709, MediaColorFieldSource.Stream), (MediaColorValue.Bt709, MediaColorFieldSource.Stream),
                                      (MediaColorValue.Bt1886, MediaColorFieldSource.Stream), (MediaColorValue.Limited, MediaColorFieldSource.Stream));
        MediaColorInfo frame = Color((MediaColorValue.Bt2020, MediaColorFieldSource.Frame), (null, MediaColorFieldSource.Unspecified),
                                     (MediaColorValue.Pq, MediaColorFieldSource.Frame), (null, MediaColorFieldSource.Unspecified));

        MediaColorInfo merged = MediaColorMapping.Merge(stream, frame, 1080);

        Assert.That((merged.Matrix.Value, merged.Matrix.Source), Is.EqualTo((MediaColorValue.Bt2020, MediaColorFieldSource.Frame)));
        Assert.That((merged.Primaries.Value, merged.Primaries.Source), Is.EqualTo((MediaColorValue.Bt709, MediaColorFieldSource.Stream)));
        Assert.That((merged.Transfer.Value, merged.Transfer.Source), Is.EqualTo((MediaColorValue.Pq, MediaColorFieldSource.Frame)));
        Assert.That((merged.Range.Value, merged.Range.Source), Is.EqualTo((MediaColorValue.Limited, MediaColorFieldSource.Stream)));
    }

    /// <summary>
    ///     <para>帧级已明确但无法表示时不回退流级，而是走默认策略并保留诊断与原始名称。</para>
    ///     <para>An explicit but unrepresentable frame value does not fall back to the stream: the default policy applies and the diagnostic and raw name are kept.</para>
    /// </summary>
    [Test]
    public void Merge_ExplicitButUnrepresentableFrameValueFallsBackToDefaultWithDiagnostic()
    {
        MediaColorInfo stream = Color((MediaColorValue.Bt709, MediaColorFieldSource.Stream), (MediaColorValue.Bt709, MediaColorFieldSource.Stream),
                                      (MediaColorValue.Srgb, MediaColorFieldSource.Stream), (MediaColorValue.Limited, MediaColorFieldSource.Stream));
        MediaColorInfo frame = MediaColorMapping.ImplyFullRange(
            new MediaColorInfo(MediaColorMapping.MapMatrix((int)AVColorSpace.AVCOL_SPC_RGB, MediaColorFieldSource.Frame),
                               MediaColorMapping.MapPrimaries((int)AVColorPrimaries.AVCOL_PRI_FILM, MediaColorFieldSource.Frame),
                               MediaColorMapping.MapTransfer((int)AVColorTransferCharacteristic.AVCOL_TRC_GAMMA22, MediaColorFieldSource.Frame),
                               MediaColorMapping.MapRange((int)AvRange.AVCOL_RANGE_UNSPECIFIED, MediaColorFieldSource.Frame), null),
            "yuv420p", MediaColorFieldSource.Frame);

        MediaColorInfo merged = MediaColorMapping.Merge(stream, frame, 720);

        Assert.That((merged.Matrix.Value, merged.Matrix.Source, merged.Matrix.RawName), Is.EqualTo((MediaColorValue.Bt709, MediaColorFieldSource.Default, "rgb")));
        Assert.That((merged.Primaries.Value, merged.Primaries.Source, merged.Primaries.RawName), Is.EqualTo((MediaColorValue.Bt709, MediaColorFieldSource.Default, "film")));
        Assert.That((merged.Transfer.Value, merged.Transfer.Source, merged.Transfer.RawName), Is.EqualTo((MediaColorValue.Bt1886, MediaColorFieldSource.Default, "gamma22")));
        Assert.That(merged.Transfer.Diagnostic, Does.Contain("gamma22").And.Contain("unrepresentable"));
        Assert.That((merged.Range.Value, merged.Range.Source), Is.EqualTo((MediaColorValue.Limited, MediaColorFieldSource.Stream)));
    }

    /// <summary>
    ///     <para>默认策略：两级都未指定时量程 Limited、传输 Bt1886，矩阵与原色在可见高度 720 两侧分别取 Bt709 与 Bt601。</para>
    ///     <para>Default policy: when neither level specifies anything the range is Limited, the transfer Bt1886, and matrix / primaries take Bt709 or Bt601 on either side of a visible height of 720.</para>
    /// </summary>
    // 测试类保持 public（仓库惯例），internal 枚举以整数值传入。
    [TestCase(479, (int)MediaColorValue.Bt601)]
    [TestCase(480, (int)MediaColorValue.Bt601)]
    [TestCase(576, (int)MediaColorValue.Bt601)]
    [TestCase(719, (int)MediaColorValue.Bt601)]
    [TestCase(720, (int)MediaColorValue.Bt709)]
    [TestCase(1080, (int)MediaColorValue.Bt709)]
    [TestCase(2160, (int)MediaColorValue.Bt709)]
    public void Merge_DefaultPolicySplitsAtHighDefinitionHeight(int visibleHeight, int expectedDefaultCode)
    {
        MediaColorValue expectedDefault = (MediaColorValue)expectedDefaultCode;
        MediaColorInfo merged = MediaColorMapping.Merge(None(), None(), visibleHeight);

        Assert.That((merged.Matrix.Value, merged.Matrix.Source, merged.Matrix.RawName), Is.EqualTo((expectedDefault, MediaColorFieldSource.Default, (string?)null)));
        Assert.That((merged.Primaries.Value, merged.Primaries.Source), Is.EqualTo((expectedDefault, MediaColorFieldSource.Default)));
        Assert.That((merged.Transfer.Value, merged.Transfer.Source), Is.EqualTo((MediaColorValue.Bt1886, MediaColorFieldSource.Default)));
        Assert.That((merged.Range.Value, merged.Range.Source), Is.EqualTo((MediaColorValue.Limited, MediaColorFieldSource.Default)));
        Assert.That(merged.ChromaLocation, Is.Null);
    }

    /// <summary>
    ///     <para>同一帧只要有一个字段属于 BT.2020 体系，未指定的矩阵与原色按 Bt2020 取默认，即使在标清高度下也一样。</para>
    ///     <para>Once any field of the frame belongs to the BT.2020 system, unspecified matrix and primaries default to Bt2020, even at standard-definition heights.</para>
    /// </summary>
    [Test]
    public void Merge_AnyBt2020FieldPullsUnspecifiedMatrixAndPrimariesToBt2020()
    {
        MediaColorInfo byPrimaries = MediaColorMapping.Merge(None(), Color((null, MediaColorFieldSource.Unspecified), (MediaColorValue.Bt2020, MediaColorFieldSource.Stream),
                                                                           (null, MediaColorFieldSource.Unspecified), (null, MediaColorFieldSource.Unspecified)), 180);
        MediaColorInfo byTransfer = MediaColorMapping.Merge(None(), Color((null, MediaColorFieldSource.Unspecified), (null, MediaColorFieldSource.Unspecified),
                                                                          (MediaColorValue.Pq, MediaColorFieldSource.Frame), (null, MediaColorFieldSource.Unspecified)), 180);
        MediaColorInfo byHlg = MediaColorMapping.Merge(None(), Color((null, MediaColorFieldSource.Unspecified), (null, MediaColorFieldSource.Unspecified),
                                                                     (MediaColorValue.Hlg, MediaColorFieldSource.Frame), (null, MediaColorFieldSource.Unspecified)), 180);
        MediaColorInfo byMatrix = MediaColorMapping.Merge(None(), Color((MediaColorValue.Bt2020, MediaColorFieldSource.Stream), (null, MediaColorFieldSource.Unspecified),
                                                                        (null, MediaColorFieldSource.Unspecified), (null, MediaColorFieldSource.Unspecified)), 180);

        Assert.That((byPrimaries.Matrix.Value, byPrimaries.Primaries.Value, byPrimaries.Primaries.Source), Is.EqualTo((MediaColorValue.Bt2020, MediaColorValue.Bt2020, MediaColorFieldSource.Stream)));
        Assert.That((byTransfer.Matrix.Value, byTransfer.Primaries.Value), Is.EqualTo((MediaColorValue.Bt2020, MediaColorValue.Bt2020)));
        Assert.That((byHlg.Matrix.Value, byHlg.Primaries.Value), Is.EqualTo((MediaColorValue.Bt2020, MediaColorValue.Bt2020)));
        Assert.That((byMatrix.Matrix.Value, byMatrix.Matrix.Source, byMatrix.Primaries.Value), Is.EqualTo((MediaColorValue.Bt2020, MediaColorFieldSource.Stream, MediaColorValue.Bt2020)));
    }

    /// <summary>
    ///     <para>未知 HDR 不得强行标成 PQ：传输函数未指定时即使原色为 BT.2020 也仍是 Bt1886，且默认策略自身不会触发 BT.2020 联动。</para>
    ///     <para>Unknown HDR is never forced to PQ: with an unspecified transfer the result stays Bt1886 even for BT.2020 primaries, and the default policy never triggers the BT.2020 linkage by itself.</para>
    /// </summary>
    [Test]
    public void Merge_UnspecifiedTransferIsNeverPromotedToPq()
    {
        MediaColorInfo hdr = MediaColorMapping.Merge(None(), Color((MediaColorValue.Bt2020, MediaColorFieldSource.Frame), (MediaColorValue.Bt2020, MediaColorFieldSource.Frame),
                                                                   (null, MediaColorFieldSource.Unspecified), (null, MediaColorFieldSource.Unspecified)), 2160);
        MediaColorInfo wideSd = MediaColorMapping.Merge(None(), None(), 2160);

        Assert.That((hdr.Transfer.Value, hdr.Transfer.Source, hdr.Transfer.RawName), Is.EqualTo((MediaColorValue.Bt1886, MediaColorFieldSource.Default, (string?)null)));
        Assert.That((wideSd.Matrix.Value, wideSd.Primaries.Value), Is.EqualTo((MediaColorValue.Bt709, MediaColorValue.Bt709)));
    }

    /// <summary>
    ///     <para><c>yuvj420p</c> 隐含全量程，只在量程未指定时补入；显式的量程标签与普通格式不受影响。</para>
    ///     <para><c>yuvj420p</c> implies full range and is applied only when the range is unspecified; an explicit range tag and ordinary formats are unaffected.</para>
    /// </summary>
    [Test]
    public void ImplyFullRange_OnlyWhenRangeIsUnspecified()
    {
        MediaColorInfo implied = MediaColorMapping.ImplyFullRange(None(), "yuvj420p", MediaColorFieldSource.Stream);
        Assert.That((implied.Range.Value, implied.Range.Source, implied.Range.RawName), Is.EqualTo((MediaColorValue.Full, MediaColorFieldSource.Stream, "jpeg")));

        MediaColorInfo explicitLimited = MediaColorMapping.ImplyFullRange(
            Color((null, MediaColorFieldSource.Unspecified), (null, MediaColorFieldSource.Unspecified), (null, MediaColorFieldSource.Unspecified), (MediaColorValue.Limited, MediaColorFieldSource.Stream)),
            "yuvj420p", MediaColorFieldSource.Frame);
        Assert.That((explicitLimited.Range.Value, explicitLimited.Range.Source), Is.EqualTo((MediaColorValue.Limited, MediaColorFieldSource.Stream)));

        Assert.That(MediaColorMapping.ImplyFullRange(None(), "yuv420p", MediaColorFieldSource.Stream), Is.EqualTo(None()));
    }

    /// <summary>
    ///     <para>色度位置名称逐值映射，仅作诊断。</para>
    ///     <para>Maps the chroma location names value by value, for diagnostics only.</para>
    /// </summary>
    [Test]
    public void ChromaLocationName_EveryEnumValue()
    {
        Assert.That(MediaColorMapping.ChromaLocationName((int)AVChromaLocation.AVCHROMA_LOC_UNSPECIFIED), Is.Null);
        Assert.That(MediaColorMapping.ChromaLocationName((int)AVChromaLocation.AVCHROMA_LOC_LEFT), Is.EqualTo("left"));
        Assert.That(MediaColorMapping.ChromaLocationName((int)AVChromaLocation.AVCHROMA_LOC_CENTER), Is.EqualTo("center"));
        Assert.That(MediaColorMapping.ChromaLocationName((int)AVChromaLocation.AVCHROMA_LOC_TOPLEFT), Is.EqualTo("topleft"));
        Assert.That(MediaColorMapping.ChromaLocationName((int)AVChromaLocation.AVCHROMA_LOC_TOP), Is.EqualTo("top"));
        Assert.That(MediaColorMapping.ChromaLocationName((int)AVChromaLocation.AVCHROMA_LOC_BOTTOMLEFT), Is.EqualTo("bottomleft"));
        Assert.That(MediaColorMapping.ChromaLocationName((int)AVChromaLocation.AVCHROMA_LOC_BOTTOM), Is.EqualTo("bottom"));
        Assert.That(MediaColorMapping.ChromaLocationName(99), Is.EqualTo("chroma-location(99)"));
    }

    /// <summary>
    ///     <para>母版亮度以有理数 cd/m² 换算为 nit；内容亮度取整数 nit。</para>
    ///     <para>Mastering luminance given as rational cd/m² converts to nits; content light levels are integer nits.</para>
    /// </summary>
    [Test]
    public void ToHdrMetadata_ConvertsRationalCandelaPerSquareMetre()
    {
        // 实测本机 FFmpeg 对 ISO BMFF mdcv 的读数：最大 10000000/10000 = 1000 cd/m²，最小 1000/10000 = 0.1 cd/m²。
        var sideData = new MediaHdrSideData(true, 10000000, 10000, 1000, 10000, true, 1000, 400);

        MediaHdrMetadata hdr = MediaColorMapping.ToHdrMetadata(sideData, default, out string? diagnostic);

        Assert.That(hdr.MasteringDisplayMaxLuminance, Is.EqualTo(1000f).Within(0.001f));
        Assert.That(hdr.MasteringDisplayMinLuminance, Is.EqualTo(0.1f).Within(0.0001f));
        Assert.That((hdr.MaxContentLightLevel, hdr.MaxFrameAverageLightLevel), Is.EqualTo((1000f, 400f)));
        Assert.That(diagnostic, Is.Null);
    }

    /// <summary>
    ///     <para>帧级静态元数据优先于流级；帧级缺少的部分由流级补足。</para>
    ///     <para>Frame-level static metadata wins over the stream level; parts missing at frame level are filled from the stream.</para>
    /// </summary>
    [Test]
    public void ToHdrMetadata_FrameWinsAndStreamFillsTheGaps()
    {
        var frame = new MediaHdrSideData(true, 4000000, 10000, 50, 10000, false, 0, 0);
        var stream = new MediaHdrSideData(true, 10000000, 10000, 1000, 10000, true, 1000, 400);

        MediaHdrMetadata hdr = MediaColorMapping.ToHdrMetadata(frame, stream, out string? diagnostic);

        Assert.That(hdr.MasteringDisplayMaxLuminance, Is.EqualTo(400f).Within(0.001f), "母版最大亮度取帧级。");
        Assert.That(hdr.MasteringDisplayMinLuminance, Is.EqualTo(0.005f).Within(0.0001f), "母版最小亮度取帧级。");
        Assert.That((hdr.MaxContentLightLevel, hdr.MaxFrameAverageLightLevel), Is.EqualTo((1000f, 400f)), "内容亮度帧级缺失，取流级。");
        Assert.That(hdr.MasteringDisplayMaxLuminanceSource, Is.EqualTo(MediaColorFieldSource.Frame));
        Assert.That(hdr.MaxContentLightLevelSource, Is.EqualTo(MediaColorFieldSource.Stream));
        Assert.That(diagnostic, Is.Null);
    }

    /// <summary>
    ///     <para>帧级字段无效或缺失时单独回退到流级。</para>
    ///     <para>Invalid or absent frame fields fall back to the stream independently.</para>
    /// </summary>
    [Test]
    public void ToHdrMetadata_FallsBackPerField()
    {
        var stream = new MediaHdrSideData(true, 1000, 1, 1, 10, true, 1200, 400);
        var frame = new MediaHdrSideData(true, 10001, 1, 1, 4, true, 0, 300);
        var hdr = MediaColorMapping.ToHdrMetadata(frame, stream, out var diagnostic);
        Assert.That(hdr, Is.EqualTo(new MediaHdrMetadata(1000, 0.25f, 1200, 300)
        {
            MasteringDisplayMaxLuminanceSource = MediaColorFieldSource.Stream,
            MaxContentLightLevelSource = MediaColorFieldSource.Stream
        }));
        Assert.That(diagnostic, Does.Contain("10001"));

        frame = new MediaHdrSideData(true, 800, 1, 1, 0, true, 900, -1);
        hdr = MediaColorMapping.ToHdrMetadata(frame, stream, out diagnostic);
        Assert.That(hdr, Is.EqualTo(new MediaHdrMetadata(800, 0.1f, 900, 400)
        {
            MasteringDisplayMaxLuminanceSource = MediaColorFieldSource.Frame,
            MaxContentLightLevelSource = MediaColorFieldSource.Frame
        }));
        Assert.That(diagnostic, Does.Contain("1/0").And.Contain("MaxFALL"));
    }

    /// <summary>
    ///     <para>丢弃非法母版亮度字段并保留有效峰值。</para>
    ///     <para>Drops invalid mastering luminance fields while preserving a valid peak.</para>
    /// </summary>
    [TestCase(1000, 0, 1, 10000, 0f, 0.0001f)]
    [TestCase(1000, -10000, 1, 10000, 0f, 0.0001f)]
    [TestCase(-1000, 10000, 1, 10000, 0f, 0.0001f)]
    [TestCase(10000000, 10000, -1, 10000, 1000f, 0f)]
    [TestCase(10000000, 10000, 20000000, 10000, 1000f, 0f)]
    [TestCase(10000000, 10000, 10000000, 10000, 1000f, 0f)]
    public void ToHdrMetadata_DropsInvalidMasteringLuminance(
        int maxNumerator, int maxDenominator, int minNumerator, int minDenominator, float expectedMax, float expectedMin)
    {
        var sideData = new MediaHdrSideData(true, maxNumerator, maxDenominator, minNumerator, minDenominator, true, 1000, 400);

        MediaHdrMetadata hdr = MediaColorMapping.ToHdrMetadata(sideData, default, out string? diagnostic);

        Assert.That(hdr.MasteringDisplayMaxLuminance, Is.EqualTo(expectedMax));
        Assert.That(hdr.MasteringDisplayMinLuminance, Is.EqualTo(expectedMin));
        Assert.That(diagnostic, Does.Contain("mastering display luminance dropped"));
        Assert.That((hdr.MaxContentLightLevel, hdr.MaxFrameAverageLightLevel), Is.EqualTo((1000f, 400f)), "内容亮度不受母版亮度影响。");
    }

    /// <summary>
    ///     <para>内容亮度为负时丢弃并记诊断。</para>
    ///     <para>Negative content light levels are dropped with a diagnostic.</para>
    /// </summary>
    [Test]
    public void ToHdrMetadata_DropsNegativeContentLightLevel()
    {
        MediaHdrMetadata hdr = MediaColorMapping.ToHdrMetadata(new MediaHdrSideData(false, 0, 0, 0, 0, true, -1, 400), default, out string? diagnostic);

        Assert.That((hdr.MaxContentLightLevel, hdr.MaxFrameAverageLightLevel), Is.EqualTo((0f, 400f)));
        Assert.That(diagnostic, Does.Contain("content light level dropped"));
    }

    /// <summary>
    ///     <para>没有任何静态元数据时得到 None，且不产生诊断。</para>
    ///     <para>Without any static metadata the result is None and no diagnostic is produced.</para>
    /// </summary>
    [Test]
    public void ToHdrMetadata_WithoutSideDataIsNone()
    {
        MediaHdrMetadata hdr = MediaColorMapping.ToHdrMetadata(default, default, out string? diagnostic);

        Assert.That(hdr, Is.EqualTo(MediaHdrMetadata.None));
        Assert.That(diagnostic, Is.Null);
    }

    /// <summary>
    ///     <para>像素宽高比约分为最简分数，任一值非正时记为 0/0。</para>
    ///     <para>The sample aspect ratio is reduced to lowest terms, and a non-positive value yields 0/0.</para>
    /// </summary>
    [TestCase(16, 15, 16, 15)]
    [TestCase(32, 30, 16, 15)]
    [TestCase(1920, 1080, 16, 9)]
    [TestCase(1, 1, 1, 1)]
    [TestCase(0, 1, 0, 0)]
    [TestCase(1, 0, 0, 0)]
    [TestCase(0, 0, 0, 0)]
    [TestCase(-1, 2, 0, 0)]
    [TestCase(2, -1, 0, 0)]
    public void Reduce_ReturnsLowestTermsOrUnknown(int numerator, int denominator, int expectedNumerator, int expectedDenominator)
    {
        Assert.That(MediaColorMapping.Reduce(numerator, denominator), Is.EqualTo((expectedNumerator, expectedDenominator)));
    }

    private static MediaColorInfo None() =>
        new(new(null, null, MediaColorFieldSource.Unspecified, null), new(null, null, MediaColorFieldSource.Unspecified, null),
            new(null, null, MediaColorFieldSource.Unspecified, null), new(null, null, MediaColorFieldSource.Unspecified, null), null);

    private static MediaColorInfo Color((MediaColorValue? Value, MediaColorFieldSource Source) matrix, (MediaColorValue? Value, MediaColorFieldSource Source) primaries,
                                        (MediaColorValue? Value, MediaColorFieldSource Source) transfer, (MediaColorValue? Value, MediaColorFieldSource Source) range) =>
        new(new(matrix.Value, null, matrix.Source, null), new(primaries.Value, null, primaries.Source, null),
            new(transfer.Value, null, transfer.Source, null), new(range.Value, null, range.Source, null), null);

    private static void AssertField(MediaColorField field, MediaColorValue? value, string? name, MediaColorFieldSource source, string? diagnosticFragment)
    {
        Assert.That((field.Value, field.RawName, field.Source), Is.EqualTo((value, name, source)));
        Assert.That(field.Diagnostic, diagnosticFragment is null ? Is.Null : Does.Contain(diagnosticFragment));
    }
}
