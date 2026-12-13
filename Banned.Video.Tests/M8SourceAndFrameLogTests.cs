using Banned.Video.FFmpeg;
using Banned.Video.FFmpeg.Models;
using Banned.Video.Sandbox.Services.M8;
using Banned.Video.Sandbox.Utils;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证受控源几何信息和长报告的元数据连续性。</para>
///     <para>Checks controlled source geometry and metadata continuity in long reports.</para>
/// </summary>
[TestFixture]
internal sealed class M8SourceAndFrameLogTests
{
    /// <summary>
    ///     <para>分别检查存储宽高与像素宽高比。</para>
    ///     <para>Checks stored dimensions and sample aspect ratio independently.</para>
    /// </summary>
    [TestCase("s01", 64, 48)]
    [TestCase("s03a", 96, 64)]
    [TestCase("s03c", 128, 64)]
    public void MatchesSource_RequiresSampleGeometry(string sample, int width, int height)
    {
        static MediaColorField Field(MediaColorValue value) => new(value, null, MediaColorFieldSource.Default, null);

        bool pq = sample != "s01";
        var format = pq ? MediaPixelFormat.Yuv420P10Le : MediaPixelFormat.Yuv420P;
        var standard = Field(pq ? MediaColorValue.Bt2020 : MediaColorValue.Bt601);
        var transfer = Field(pq ? MediaColorValue.Pq : MediaColorValue.Bt1886);
        var color = new MediaColorInfo(standard, standard, transfer, Field(MediaColorValue.Limited), null);
        bool Matches(int w, int h, int numerator, int denominator) =>
            M8PixelChecks.MatchesSource(sample, w, h, numerator, denominator, format, color, MediaHdrMetadata.None);

        Assert.That(Matches(width, height, 1, 1), Is.True);
        Assert.That(Matches(width + 2, height, 1, 1), Is.False);
        Assert.That(Matches(width, height + 2, 1, 1), Is.False);
        Assert.That(Matches(width, height, 2, 1), Is.False);
        Assert.That(Matches(width, height, 1, 2), Is.False);
    }

    /// <summary>
    ///     <para>尾段首帧继承省略区间的变化，并保留自身的 HDR 清除记录。</para>
    ///     <para>The first retained tail frame inherits omitted changes and preserves its own HDR reset.</para>
    /// </summary>
    [Test]
    public void Records_RestoreMetadataAcrossOmittedFrames()
    {
        const int limit = M8FrameLog.MaxKeptRecords;
        const int edge = limit / 2;
        var log = new M8FrameLog();
        var color = new MediaColorInfo(default, default, default, default, "left");
        var hdr = new MediaHdrMetadata(1000, 0, 800, 200);
        var frame = new M8FrameRecord(0, null, default, null, null, null, null, "", 0, 64, 48, "Yuv420P", null, null, null);
        log.Add(frame with { Color = default(MediaColorInfo), Hdr = hdr });
        for (int i = 1; i < limit; i++)
        {
            log.Add(frame with { Index = i, Color = i == edge ? color : null, Hdr = i == edge + 2 ? MediaHdrMetadata.None : null });
        }

        Assert.That(log.Records[edge].Hdr, Is.Null);
        log.Add(frame with { Index = limit });
        var records = log.Records;
        Assert.That(records.Count, Is.EqualTo(limit));
        Assert.That(records[edge].Index, Is.EqualTo(edge + 1));
        Assert.That(records[edge].Color, Is.EqualTo(color));
        Assert.That(records[edge].Hdr, Is.EqualTo(hdr));
        Assert.That(records[edge + 1].Color, Is.Null);

        log.Add(frame with { Index = limit + 1 });
        records = log.Records;
        Assert.That(log.OmittedCount, Is.EqualTo(2));
        Assert.That(records[edge].Color, Is.EqualTo(color));
        Assert.That(records[edge].Hdr, Is.EqualTo(MediaHdrMetadata.None));
        Assert.That(records[edge + 1].Hdr, Is.Null);
    }
}
