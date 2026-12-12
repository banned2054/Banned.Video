using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using System.Globalization;
using System.Numerics;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>从 BGRA 截图测量彩条、区域色差和亮度细节。</para>
///     <para>Measures color bars, regional color differences and luma detail in BGRA captures.</para>
/// </summary>
internal static class CaptureMetrics
{
    private const int SmpteWidth = 1280;
    private const int SmpteHeight = 720;

    // 采样 SMPTE 顶区指定索引的彩条中心；坐标换算与 MeasureSmpte 保持一致。
    internal static (Vector3 First, Vector3 Second) SampleSmpteBars(CapturedImage capture, int firstBar, int secondBar)
    {
        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(SmpteWidth, SmpteHeight, capture.Width, capture.Height);

        float contentX = rect.X * capture.Width;
        float contentY = rect.Y * capture.Height;
        float contentW = (rect.Z - rect.X) * capture.Width;
        float contentH = (rect.W - rect.Y) * capture.Height;

        Vector3 Sample(int bar) =>
            Sample5x5AverageRgb(capture,
                                (int)MathF.Round(contentX + ((bar + 0.5f) / SyntheticTestBench.SmpteBarCount) * contentW),
                                (int)MathF.Round(contentY + 0.35f * contentH));

        return (Sample(firstBar), Sample(secondBar));
    }

    internal static double MaxChannelError(Vector3 actual, Vector3 expected) =>
        Math.Max(Math.Abs(actual.X - expected.X), Math.Max(Math.Abs(actual.Y - expected.Y), Math.Abs(actual.Z - expected.Z)));

    internal static SmpteMetrics MeasureSmpte(CapturedImage capture, in HdrToneMapParameters toneMapParameters = default)
    {
        Vector4 rect  = ColorPipelineMath.ComputeLetterboxRect(SmpteWidth, SmpteHeight, capture.Width, capture.Height);
        float contentX = rect.X * capture.Width;
        float contentY = rect.Y * capture.Height;
        float contentW = (rect.Z - rect.X) * capture.Width;
        float contentH = (rect.W - rect.Y) * capture.Height;

        int maxBarDiff = 0;
        for (int i = 0; i < SyntheticTestBench.SmpteBarCount; i++)
        {
            int cx = (int)MathF.Round(contentX + ((i + 0.5f) / SyntheticTestBench.SmpteBarCount) * contentW);
            int cy = (int)MathF.Round(contentY + 0.35f * contentH);
            Vector3 actual      = Sample5x5AverageRgb(capture, cx, cy);
            Vector3 expectedRgb = SyntheticTestBench.GetSmpteBarRgb(i);
            // 源色域或传输函数与目标 BT.709/sRGB 不一致时，管线会经过色域/传输变换，期望彩条同步经 CPU 参考变换。
            if (toneMapParameters.NeedsPass)
                expectedRgb = ColorPipelineMath.TransformHdrToSdr(expectedRgb, in toneMapParameters);

            Vector3 expected = expectedRgb * 255f;

            int dr = (int)MathF.Round(MathF.Abs(actual.X - expected.X));
            int dg = (int)MathF.Round(MathF.Abs(actual.Y - expected.Y));
            int db = (int)MathF.Round(MathF.Abs(actual.Z - expected.Z));
            maxBarDiff = Math.Max(maxBarDiff, Math.Max(dr, Math.Max(dg, db)));
        }

        int blackX = (int)MathF.Round(contentX + (0.5f / 4f) * contentW);
        int whiteX = (int)MathF.Round(contentX + (3.5f / 4f) * contentW);
        int rampY  = (int)MathF.Round(contentY + 0.88f * contentH);

        Vector3 blackAvg = Sample5x5AverageRgb(capture, blackX, rampY);
        Vector3 whiteAvg = Sample5x5AverageRgb(capture, whiteX, rampY);

        int blackMax = (int)MathF.Round(MathF.Max(blackAvg.X, MathF.Max(blackAvg.Y, blackAvg.Z)));
        int whiteMin = (int)MathF.Round(MathF.Min(whiteAvg.X, MathF.Min(whiteAvg.Y, whiteAvg.Z)));

        return new SmpteMetrics(maxBarDiff, blackMax, whiteMin);
    }

    internal static (int InteriorMaxDiff, int FullMaxDiff, double Rmse) CompareSmpteCaptures(
        CapturedImage native,
        CapturedImage fallback)
    {
        Vector4 rect  = ColorPipelineMath.ComputeLetterboxRect(SmpteWidth, SmpteHeight, native.Width, native.Height);
        int x0 = Math.Clamp((int)MathF.Ceiling(rect.X * native.Width) + 2, 0, native.Width - 1);
        int y0 = Math.Clamp((int)MathF.Ceiling(rect.Y * native.Height) + 2, 0, native.Height - 1);
        int x1 = Math.Clamp((int)MathF.Floor(rect.Z * native.Width) - 2, x0 + 1, native.Width);
        int y1 = Math.Clamp((int)MathF.Floor(rect.W * native.Height) - 2, y0 + 1, native.Height);

        int fullMaxDiff = 0;
        double sumSq    = 0;
        long sampleCount = 0;

        for (int y = y0; y < y1; y++)
        {
            int rowOffset = y * native.Width * 4;
            for (int x = x0; x < x1; x++)
            {
                int idx = rowOffset + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int diff = Math.Abs(native.BgraPixels[idx + c] - fallback.BgraPixels[idx + c]);
                    if (diff > fullMaxDiff) fullMaxDiff = diff;
                    sumSq += (double)diff * diff;
                    sampleCount++;
                }
            }
        }

        float contentX = rect.X * native.Width;
        float contentY = rect.Y * native.Height;
        float contentW = (rect.Z - rect.X) * native.Width;
        float contentH = (rect.W - rect.Y) * native.Height;

        int barY0 = Math.Clamp((int)MathF.Ceiling(contentY + 0.05f * contentH), y0, y1 - 1);
        int barY1 = Math.Clamp((int)MathF.Floor(contentY + 0.70f * contentH), barY0 + 1, y1);
        int interiorMaxDiff = 0;

        for (int bar = 0; bar < SyntheticTestBench.SmpteBarCount; bar++)
        {
            int bx0 = Math.Clamp((int)MathF.Ceiling(contentX + (bar / (float)SyntheticTestBench.SmpteBarCount) * contentW) + 8, x0, x1 - 1);
            int bx1 = Math.Clamp((int)MathF.Floor(contentX + ((bar + 1) / (float)SyntheticTestBench.SmpteBarCount) * contentW) - 8, bx0 + 1, x1);

            for (int y = barY0; y < barY1; y++)
            {
                int rowOffset = y * native.Width * 4;
                for (int x = bx0; x < bx1; x++)
                {
                    int idx = rowOffset + x * 4;
                    for (int c = 0; c < 3; c++)
                    {
                        int diff = Math.Abs(native.BgraPixels[idx + c] - fallback.BgraPixels[idx + c]);
                        if (diff > interiorMaxDiff) interiorMaxDiff = diff;
                    }
                }
            }
        }

        double rmse = sampleCount > 0 ? Math.Sqrt(sumSq / sampleCount) : double.MaxValue;
        return (interiorMaxDiff, fullMaxDiff, rmse);
    }

    internal static Vector3 Sample5x5AverageRgb(CapturedImage image, int centerX, int centerY)
    {
        float sumR = 0f;
        float sumG = 0f;
        float sumB = 0f;
        int count  = 0;

        for (int dy = -2; dy <= 2; dy++)
        {
            int y = Math.Clamp(centerY + dy, 0, image.Height - 1);
            int rowOffset = y * image.Width * 4;
            for (int dx = -2; dx <= 2; dx++)
            {
                int x   = Math.Clamp(centerX + dx, 0, image.Width - 1);
                int idx = rowOffset + x * 4;
                sumB += image.BgraPixels[idx];
                sumG += image.BgraPixels[idx + 1];
                sumR += image.BgraPixels[idx + 2];
                count++;
            }
        }

        return new Vector3(sumR / count, sumG / count, sumB / count);
    }

    internal static int SampleRegionMaxChannel(CapturedImage image, int x0, int y0, int x1, int y1)
    {
        int clampedX0 = Math.Clamp(x0, 0, image.Width - 1);
        int clampedY0 = Math.Clamp(y0, 0, image.Height - 1);
        int clampedX1 = Math.Clamp(x1, clampedX0 + 1, image.Width);
        int clampedY1 = Math.Clamp(y1, clampedY0 + 1, image.Height);

        int maxChannel = 0;
        for (int y = clampedY0; y < clampedY1; y++)
        {
            int rowOffset = y * image.Width * 4;
            for (int x = clampedX0; x < clampedX1; x++)
            {
                int idx = rowOffset + x * 4;
                int b   = image.BgraPixels[idx];
                int g   = image.BgraPixels[idx + 1];
                int r   = image.BgraPixels[idx + 2];
                int m   = Math.Max(r, Math.Max(g, b));
                if (m > maxChannel) maxChannel = m;
            }
        }

        return maxChannel;
    }

    internal static int ComputeRegionMaxDiff(CapturedImage a, CapturedImage b, int x0, int y0, int x1, int y1)
    {
        int maxDiff = 0;
        for (int y = y0; y < y1; y++)
        {
            int rowOffset = y * a.Width * 4;
            for (int x = x0; x < x1; x++)
            {
                int idx = rowOffset + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int diff = Math.Abs(a.BgraPixels[idx + c] - b.BgraPixels[idx + c]);
                    if (diff > maxDiff) maxDiff = diff;
                }
            }
        }

        return maxDiff;
    }

    internal static double ComputeLaplacianEnergy(CapturedImage image, int x0, int y0, int x1, int y1)
    {
        int startX = Math.Max(x0, 1);
        int startY = Math.Max(y0, 1);
        int endX   = Math.Min(x1, image.Width - 1);
        int endY   = Math.Min(y1, image.Height - 1);

        double sum = 0;
        long count = 0;
        int stride = image.Width * 4;

        for (int y = startY; y < endY; y++)
        {
            for (int x = startX; x < endX; x++)
            {
                double center = SampleLuma(image.BgraPixels, y * stride + x * 4);
                double left   = SampleLuma(image.BgraPixels, y * stride + (x - 1) * 4);
                double right  = SampleLuma(image.BgraPixels, y * stride + (x + 1) * 4);
                double top    = SampleLuma(image.BgraPixels, (y - 1) * stride + x * 4);
                double bottom = SampleLuma(image.BgraPixels, (y + 1) * stride + x * 4);

                double laplacian = 4.0 * center - left - right - top - bottom;
                sum += Math.Abs(laplacian);
                count++;
            }
        }

        return count > 0 ? sum / count : 0;
    }

    private static double SampleLuma(byte[] bgra, int offset) =>
        0.2126 * bgra[offset + 2] + 0.7152 * bgra[offset + 1] + 0.0722 * bgra[offset];

    internal readonly record struct SmpteMetrics(int MaxBarDiff, int BlackMaxChannel, int WhiteMinChannel);

    /// <summary>
    ///     <para>测量区域内最大的单通道极差，仅在超限时生成采样诊断。</para>
    ///     <para>Measures the maximum per-channel spread and describes the samples only when the tolerance is exceeded.</para>
    /// </summary>
    internal static double MeasureRegionChannelSpread(
        CapturedImage capture, int centerX, int centerY, int half, double tolerance, out string? diagnostics)
    {
        int x0 = Math.Clamp(centerX - half, 0, capture.Width - 1);
        int x1 = Math.Clamp(centerX + half, x0, capture.Width - 1);
        int y0 = Math.Clamp(centerY - half, 0, capture.Height - 1);
        int y1 = Math.Clamp(centerY + half, y0, capture.Height - 1);

        Span<int> min = stackalloc int[3];
        Span<int> max = stackalloc int[3];
        min.Fill(255);
        max.Fill(0);

        for (int y = y0; y <= y1; y++)
        {
            int rowOffset = y * capture.Width * 4;
            for (int x = x0; x <= x1; x++)
            {
                int idx = rowOffset + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int value = capture.BgraPixels[idx + c];
                    if (value < min[c]) min[c] = value;
                    if (value > max[c]) max[c] = value;
                }
            }
        }

        int spread = 0;
        for (int c = 0; c < 3; c++)
        {
            int channelSpread = max[c] - min[c];
            if (channelSpread > spread) spread = channelSpread;
        }

        diagnostics = spread > tolerance ? DescribeRegionChannels(capture, centerX, centerY, x0, x1, y0, y1, min, max) : null;
        return spread;
    }

    /// <summary>
    ///     <para>描述区域内各通道的极值和代表点。</para>
    ///     <para>Describes the channel extrema and representative pixels within a region.</para>
    /// </summary>
    private static string DescribeRegionChannels(
        CapturedImage capture, int centerX, int centerY, int x0, int x1, int y0, int y1, ReadOnlySpan<int> min, ReadOnlySpan<int> max)
    {
        static string Pixel(in CapturedImage image, int x, int y)
        {
            int idx = (y * image.Width + x) * 4;
            return string.Create(CultureInfo.InvariantCulture,
                                 $"({image.BgraPixels[idx + 2]},{image.BgraPixels[idx + 1]},{image.BgraPixels[idx]})");
        }

        int midX = Math.Clamp(centerX, 0, capture.Width - 1);
        int midY = Math.Clamp(centerY, 0, capture.Height - 1);
        int quarterX = Math.Clamp(x0 + (x1 - x0) / 4, 0, capture.Width - 1);
        int quarterY = Math.Clamp(y0 + (y1 - y0) / 4, 0, capture.Height - 1);
        int threeQuarterX = Math.Clamp(x0 + (x1 - x0) * 3 / 4, 0, capture.Width - 1);
        int threeQuarterY = Math.Clamp(y0 + (y1 - y0) * 3 / 4, 0, capture.Height - 1);

        return string.Create(CultureInfo.InvariantCulture,
                             $"region=x[{x0}..{x1}) y[{y0}..{y1}) rgbMin=({min[2]},{min[1]},{min[0]}) rgbMax=({max[2]},{max[1]},{max[0]}) "
                             + $"center={Pixel(capture, midX, midY)} q1={Pixel(capture, quarterX, quarterY)} "
                             + $"q2={Pixel(capture, threeQuarterX, quarterY)} q3={Pixel(capture, quarterX, threeQuarterY)} "
                             + $"q4={Pixel(capture, threeQuarterX, threeQuarterY)}");
    }
}
