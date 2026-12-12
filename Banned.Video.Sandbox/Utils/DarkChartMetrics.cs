using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using System.Numerics;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;

namespace Banned.Video.Sandbox.Utils;

/// <summary>
///     <para>计算暗场图的采样区域、抖动、阶梯和细线度量。</para>
///     <para>Computes dark chart sampling regions and metrics for dithering, banding and fine strokes.</para>
/// </summary>
internal static class DarkChartMetrics
{
    internal const int DarkChartWidth  = 1280;
    internal const int DarkChartHeight = 720;

    // 蓝噪声平铺周期（屏幕像素）。行块高度取它的整数倍：任意连续 64 行对每个平铺行恰好各采样一次，
    // 列均值残差只取决于列相位，与行块起点无关。
    internal const int DitherTilePeriod = BlueNoiseLut.Size;

    // 顶区局部块宽度（屏幕列）：8 列 × 一个平铺周期的行数。
    internal const int DitherPatchWidth = 8;

    // 分区上下边界的避让量（物理像素）：Catmull-Rom 竖向抽头最远伸入相邻分区 2 源像素，缩放比接近 1 时留 4 行即可隔离。
    private const int DarkRegionMarginPx = 4;

    // 中区轮廓 ROI 的源列范围 [64, 1216)：距左右边至少 2 倍最大采样半径，避开 CLAMP_TO_EDGE 的边缘偏移。
    internal const int M4BandedSourceInset = 64;

    internal const double M4DitheredColumnStd = 0.05;

    // 细线文字保持：ROI 内笔画像素数下限、拉普拉斯锐度保留率下限、笔画峰值衰减上限（LSB）。
    // 缩放比接近 1 而不等于 1 时，1 px 竖笔画只有落回整数相位的那几列才保住 ±2 LSB 内的峰值，像素数随亚像素相位与
    // 缩放比在十几到几百之间起伏，下限只取 10；ROI 是否确实含文字另由“通道最大值达到笔画码值”保证，它不随相位变化。
    internal const int    M4TextMinStrokePixels    = 10;
    private const int    M4TextStrokeToleranceLsb = 2;
    internal const double M4TextSharpnessRetention = 0.95;
    internal const int    M4TextPeakDecayMax       = 2;

    // 顶区与中区占帧高的比例（由合成测试图的分区公式给出）。
    private static readonly double DarkTopRegionFraction    = SyntheticTestBench.GetDarkGradientTopHeight(DarkChartHeight) / (double)DarkChartHeight;
    private static readonly double DarkBandedRegionFraction = SyntheticTestBench.GetDarkBandedHeight(DarkChartHeight) / (double)DarkChartHeight;

    // 列范围换算的容差：内容矩形与缩放比来自截图尺寸的实数运算，抵消乘除带来的 1e-12 量级误差，避免边界列被浮点噪声挤出。
    private const double DarkColumnEpsilon = 1e-6;

    // 截图里 16:9 内容矩形的物理像素位置与尺寸。
    internal static DarkCaptureGeometry GetDarkCaptureGeometry(int viewWidth, int viewHeight)
    {
        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(DarkChartWidth, DarkChartHeight, viewWidth, viewHeight);
        return new DarkCaptureGeometry(rect.X * viewWidth, rect.Y * viewHeight, (rect.Z - rect.X) * viewWidth, (rect.W - rect.Y) * viewHeight);
    }

    // 分区内部行块：上下各避让 DarkRegionMarginPx 后能放下的最大 64 整数倍行数，起点对齐物理像素。
    internal static bool TryGetDarkRegionRows(double regionTop, double regionBottom, out int rowStart, out int rowCount)
    {
        rowStart = (int)Math.Ceiling(regionTop + DarkRegionMarginPx);
        int last = (int)Math.Floor(regionBottom - DarkRegionMarginPx);
        rowCount = Math.Max(0, last - rowStart) / DitherTilePeriod * DitherTilePeriod;
        return rowCount > 0;
    }

    // 顶区内部 ROI：行块加上像素中心落在内容矩形内的全部屏幕列。
    internal static bool TryGetDarkTopRoi(
        in DarkCaptureGeometry geometry, int imageWidth, out int columnStart, out int columnCount, out int rowStart, out int rowCount)
    {
        GetDarkContentColumns(geometry, imageWidth, out columnStart, out columnCount);
        return TryGetDarkRegionRows(geometry.ContentY, geometry.ContentY + DarkTopRegionFraction * geometry.ContentHeight, out rowStart, out rowCount) &&
               columnCount > 0;
    }

    // 中区内部 ROI：源列 [64, 1216) 对应的屏幕列，行块取法与顶区相同。
    internal static bool TryGetDarkBandedRoi(
        in DarkCaptureGeometry geometry, int imageWidth, out int columnStart, out int columnCount, out int rowStart, out int rowCount)
    {
        GetDarkSourceColumns(geometry, M4BandedSourceInset, DarkChartWidth - M4BandedSourceInset, out columnStart, out columnCount);
        double regionTop = geometry.ContentY + DarkTopRegionFraction * geometry.ContentHeight;
        return TryGetDarkRegionRows(regionTop, regionTop + DarkBandedRegionFraction * geometry.ContentHeight, out rowStart, out rowCount) &&
               columnCount > 0;
    }

    // 像素中心落在内容矩形内的屏幕列 [ceil(cx − 0.5), ceil(cx + cw − 0.5))，钳位在截图宽度内。
    internal static void GetDarkContentColumns(in DarkCaptureGeometry geometry, int imageWidth, out int columnStart, out int columnCount)
    {
        int first = Math.Clamp((int)Math.Ceiling(geometry.ContentX - 0.5 - DarkColumnEpsilon), 0, imageWidth);
        int last  = Math.Clamp((int)Math.Ceiling(geometry.ContentX + geometry.ContentWidth - 0.5 - DarkColumnEpsilon), first, imageWidth);
        columnStart = first;
        columnCount = last - first;
    }

    // 源坐标落在 [sourceX0, sourceX1) 内的屏幕列：列中心 x + 0.5 对应源坐标 (x + 0.5 − cx) / scale − 0.5。
    internal static void GetDarkSourceColumns(
        in DarkCaptureGeometry geometry, int sourceX0, int sourceX1, out int columnStart, out int columnCount)
    {
        columnStart = (int)Math.Ceiling(geometry.ContentX + (sourceX0 + 0.5) * geometry.ScaleX - 0.5 - DarkColumnEpsilon);
        int last    = (int)Math.Ceiling(geometry.ContentX + (sourceX1 + 0.5) * geometry.ScaleX - 0.5 - DarkColumnEpsilon);
        columnCount = Math.Max(0, last - columnStart);
    }

    // 源矩形覆盖的屏幕像素范围并各向外扩展 pad 像素，钳位在内容矩形内。
    internal static (int X, int Y, int Width, int Height) MapDarkSourceRect(
        in DarkCaptureGeometry geometry, int sourceX, int sourceY, int sourceWidth, int sourceHeight, int pad)
    {
        double scaleY = geometry.ContentHeight / DarkChartHeight;
        int left      = (int)Math.Floor(geometry.ContentX + sourceX * geometry.ScaleX) - pad;
        int top       = (int)Math.Floor(geometry.ContentY + sourceY * scaleY) - pad;
        int right     = (int)Math.Ceiling(geometry.ContentX + (sourceX + sourceWidth) * geometry.ScaleX) + pad;
        int bottom    = (int)Math.Ceiling(geometry.ContentY + (sourceY + sourceHeight) * scaleY) + pad;

        left   = Math.Max(left, (int)Math.Ceiling(geometry.ContentX - 0.5 - DarkColumnEpsilon));
        top    = Math.Max(top, (int)Math.Ceiling(geometry.ContentY - 0.5 - DarkColumnEpsilon));
        right  = Math.Min(right, (int)Math.Ceiling(geometry.ContentX + geometry.ContentWidth - 0.5 - DarkColumnEpsilon));
        bottom = Math.Min(bottom, (int)Math.Ceiling(geometry.ContentY + geometry.ContentHeight - 0.5 - DarkColumnEpsilon));
        return (left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    // 与 GPU 采样相同的解码链：非线性 RGB 码 → 10-bit Y'CbCr 码 → 归一化 → 矩阵变换，取 R 通道并换算为 8-bit LSB。
    private static float DecodeDarkGrayLsb(float codeValue, VideoFrameDescriptor frame, in YuvToRgbTransform transform)
    {
        (ushort y, ushort cb, ushort cr) = ColorPipelineMath.RgbToYuvCode(codeValue, codeValue, codeValue, frame.ColorMatrix, frame.ColorRange, frame.BitDepth);
        Vector3 sample = new(
            ColorPipelineMath.Normalize10BitSample(y, frame.PixelFormat),
            ColorPipelineMath.Normalize10BitSample(cb, frame.PixelFormat),
            ColorPipelineMath.Normalize10BitSample(cr, frame.PixelFormat));
        return transform.Transform(sample).X * 255f;
    }

    // 逐源列的解码参考值（LSB）；buildColumnValue 给出该源列的非线性码值。
    internal static float[] BuildDarkDecodedColumns(VideoFrameDescriptor frame, Func<int, float> buildColumnValue)
    {
        YuvToRgbTransform transform = ColorPipelineMath.ComputeYuvToRgbMatrix(frame.ColorMatrix, frame.ColorRange, frame.BitDepth);
        float[] columns = new float[frame.Width];
        for (int x = 0; x < columns.Length; x++)
            columns[x] = DecodeDarkGrayLsb(buildColumnValue(x), frame, in transform);

        return columns;
    }

    // 把逐源列的参考值按列中心映射线性插值到屏幕列；源坐标越过两端的钳位到端列。
    internal static void InterpolateDarkColumns(
        ReadOnlySpan<float> columnValues, in DarkCaptureGeometry geometry, int columnStart, int columnCount, Span<float> destination)
    {
        int last = columnValues.Length - 1;
        for (int i = 0; i < columnCount; i++)
        {
            double sourceX  = (columnStart + i + 0.5 - geometry.ContentX) / geometry.ScaleX - 0.5;
            int    index    = Math.Clamp((int)Math.Floor(sourceX), 0, last);
            int    next     = Math.Min(index + 1, last);
            double fraction = Math.Clamp(sourceX - index, 0.0, 1.0);
            destination[i]  = (float)(columnValues[index] * (1.0 - fraction) + columnValues[next] * fraction);
        }
    }

    // 四个 Catmull-Rom 竖向抽头（基准列及其后三列）全部落在精确黑源列 [0, exactBlackSourceColumns) 内的屏幕列数。
    internal static int CountExactBlackColumns(in DarkCaptureGeometry geometry, int columnStart, int exactBlackSourceColumns)
    {
        // 最远抽头 base + 2 不越过 N − 1，等价于列中心 x + 0.5 < cx + (N − 1.5)·scale。
        int last = (int)Math.Ceiling(geometry.ContentX + (exactBlackSourceColumns - 1.5) * geometry.ScaleX - 0.5 - DarkColumnEpsilon);
        return Math.Max(0, last - columnStart);
    }

    // 顶区抖动度量（LSB）：逐列统计垂直标准差与列均值残差，再按 8 列 × 一个平铺周期的块统计块均值残差。
    // 残差取像素码值相对同列参考值之差；行块高度是平铺周期的整数倍，块均值因此只取决于列相位。
    // 列级统计覆盖 ROI 的全部列，块级统计只取完整的 8 列组（列数不是 8 的整数倍时尾部落单的列不参与块均值）。
    internal static DarkDitherMetrics MeasureDarkTopDither(
        CapturedImage image, ReadOnlySpan<float> reference, int columnStart, int rowStart, int columnCount, int rowCount)
    {
        int stride = image.Width * 4;
        double maxColumnStd        = 0;
        int    columnsWithVariance = 0;
        double columnSumSquares    = 0;
        double patchSumSquares     = 0;
        double patchMeanMaxAbs     = 0;
        int    patchCount          = 0;

        // 列均值先整列算出：列级统计覆盖全部列，块级统计按滚动 8 列缓冲累加，尾部落单的列不参与块均值。
        Span<double> patchBuffer = stackalloc double[DitherPatchWidth];
        int    patchFilled       = 0;
        for (int i = 0; i < columnCount; i++)
        {
            int x = columnStart + i;
            int rowOffset = rowStart * stride;
            double sum = 0;
            double sumSquares = 0;
            for (int y = 0; y < rowCount; y++)
            {
                double residual = image.BgraPixels[rowOffset + x * 4 + 2] - reference[i];
                sum += residual;
                sumSquares += residual * residual;
                rowOffset += stride;
            }

            double mean = sum / rowCount;
            double std  = Math.Sqrt(Math.Max(0.0, sumSquares / rowCount - mean * mean));
            maxColumnStd = Math.Max(maxColumnStd, std);
            if (std > M4DitheredColumnStd) columnsWithVariance++;
            columnSumSquares += mean * mean;

            patchBuffer[patchFilled++] = mean;
            if (patchFilled < DitherPatchWidth) continue;

            double patchSum = 0;
            for (int dx = 0; dx < DitherPatchWidth; dx++)
                patchSum += patchBuffer[dx];

            double patchMean = patchSum / DitherPatchWidth;
            patchSumSquares += patchMean * patchMean;
            patchMeanMaxAbs = Math.Max(patchMeanMaxAbs, Math.Abs(patchMean));
            patchCount++;
            patchFilled = 0;
        }

        // 没有可比的列或块时取无穷大，使依赖它的断言失败而不是因 0 值通过。
        double columnRmse = columnCount > 0 ? Math.Sqrt(columnSumSquares / columnCount) : double.MaxValue;
        double patchRmse  = patchCount > 0 ? Math.Sqrt(patchSumSquares / patchCount) : double.MaxValue;
        return new DarkDitherMetrics(maxColumnStd, columnsWithVariance, columnCount, columnRmse, patchRmse, patchMeanMaxAbs);
    }

    // 区域内像素三通道互差的最大值，以及互差非零的像素数。
    internal static (int MaxSpread, int PixelsWithSpread) MeasureChannelSpread(CapturedImage image, int columnStart, int rowStart, int columnCount, int rowCount)
    {
        int stride = image.Width * 4;
        int maxSpread = 0;
        int pixelsWithSpread = 0;
        for (int y = rowStart; y < rowStart + rowCount; y++)
        {
            int rowOffset = y * stride;
            for (int x = columnStart; x < columnStart + columnCount; x++)
            {
                int idx = rowOffset + x * 4;
                int b = image.BgraPixels[idx];
                int g = image.BgraPixels[idx + 1];
                int r = image.BgraPixels[idx + 2];
                int spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                if (spread > maxSpread) maxSpread = spread;
                if (spread > 0) pixelsWithSpread++;
            }
        }

        return (maxSpread, pixelsWithSpread);
    }

    // 自 columnStart 起连续“整列所有像素三通道全为 0”的前导列数。
    internal static int CountLeadingBlackColumns(CapturedImage image, int columnStart, int rowStart, int rowCount)
    {
        int stride = image.Width * 4;
        int count = 0;
        for (int x = columnStart; x < image.Width; x++)
        {
            bool black = true;
            for (int y = rowStart; y < rowStart + rowCount && black; y++)
            {
                int idx = y * stride + x * 4;
                black = (image.BgraPixels[idx] | image.BgraPixels[idx + 1] | image.BgraPixels[idx + 2]) == 0;
            }

            if (!black) break;
            count++;
        }

        return count;
    }

    // 中区逐列均值轮廓（R 通道码值）。
    internal static void MeasureDarkColumnProfile(CapturedImage image, int columnStart, int rowStart, int columnCount, int rowCount, Span<double> profile)
    {
        int stride = image.Width * 4;
        for (int i = 0; i < columnCount; i++)
        {
            long sum = 0;
            int rowOffset = rowStart * stride + (columnStart + i) * 4 + 2;
            for (int y = 0; y < rowCount; y++)
            {
                sum += image.BgraPixels[rowOffset];
                rowOffset += stride;
            }

            profile[i] = (double)sum / rowCount;
        }
    }

    // 中区轮廓度量：相邻列最大跃变，以及轮廓相对理想斜坡参考值的 RMSE。
    internal static DarkBandedMetrics MeasureDarkBanded(
        CapturedImage image, ReadOnlySpan<float> reference, int columnStart, int rowStart, int columnCount, int rowCount)
    {
        double[] profile = new double[columnCount];
        MeasureDarkColumnProfile(image, columnStart, rowStart, columnCount, rowCount, profile);
        return new DarkBandedMetrics(MeasureProfileMaxJump(profile), MeasureProfileRmse(profile, reference));
    }

    // 轮廓相邻列的最大绝对跃变。
    internal static double MeasureProfileMaxJump(ReadOnlySpan<double> profile)
    {
        double maxJump = 0;
        for (int i = 1; i < profile.Length; i++)
            maxJump = Math.Max(maxJump, Math.Abs(profile[i] - profile[i - 1]));

        return maxJump;
    }

    // 轮廓相对参考值的均方根误差；没有可比的列时为无穷大，使依赖它的断言失败。
    internal static double MeasureProfileRmse(ReadOnlySpan<double> profile, ReadOnlySpan<float> reference)
    {
        int count = Math.Min(profile.Length, reference.Length);
        if (count == 0) return double.MaxValue;

        double sumSquares = 0;
        for (int i = 0; i < count; i++)
        {
            double diff = profile[i] - reference[i];
            sumSquares += diff * diff;
        }

        return Math.Sqrt(sumSquares / count);
    }

    // 细线文字 ROI 度量：值落在笔画码值 ±2 LSB 内的像素数、拉普拉斯锐度、通道最大值。
    internal static DarkTextMetrics MeasureDarkText(CapturedImage image, int x0, int y0, int width, int height, int strokeCode) =>
        new(CountPixelsNearValue(image, x0, y0, x0 + width, y0 + height, strokeCode, M4TextStrokeToleranceLsb),
            ComputeLaplacianEnergy(image, x0, y0, x0 + width, y0 + height),
            SampleRegionMaxChannel(image, x0, y0, x0 + width, y0 + height));

    // 区域内三通道最大值落在 [value − tolerance, value + tolerance] 的像素数。
    internal static int CountPixelsNearValue(CapturedImage image, int x0, int y0, int x1, int y1, int value, int tolerance)
    {
        int stride = image.Width * 4;
        int firstY = Math.Clamp(y0, 0, image.Height);
        int lastY  = Math.Clamp(y1, firstY, image.Height);
        int firstX = Math.Clamp(x0, 0, image.Width);
        int lastX  = Math.Clamp(x1, firstX, image.Width);
        int count  = 0;
        for (int y = firstY; y < lastY; y++)
        {
            int rowOffset = y * stride;
            for (int x = firstX; x < lastX; x++)
            {
                int idx = rowOffset + x * 4;
                int max = Math.Max(image.BgraPixels[idx + 2], Math.Max(image.BgraPixels[idx + 1], image.BgraPixels[idx]));
                if (Math.Abs(max - value) <= tolerance) count++;
            }
        }

        return count;
    }

    // 截图里 16:9 内容矩形的物理像素位置与尺寸。
    internal readonly record struct DarkCaptureGeometry(double ContentX, double ContentY, double ContentWidth, double ContentHeight)
    {
        // 水平与垂直缩放比（屏幕像素 / 源像素）。
        public double ScaleX => ContentWidth / DarkChartWidth;
        public double ScaleY => ContentHeight / DarkChartHeight;
    }

    // 顶区抖动度量（单位 LSB，像素码值相对参考值之差）。
    internal readonly record struct DarkDitherMetrics(
        double MaxColumnStd,
        int    ColumnsWithVariance,
        int    ColumnCount,
        double ColumnRmse,
        double PatchRmse,
        double PatchMeanMaxAbs);

    // 中区列均值轮廓度量（单位 LSB）。
    internal readonly record struct DarkBandedMetrics(double MaxJump, double Rmse);

    // 细线文字 ROI 的开关对照：拉普拉斯锐度保留率与笔画峰值衰减都由两侧度量直接得出。
    internal readonly record struct DarkTextComparison(string Name, int StrokeCode, DarkTextMetrics Off, DarkTextMetrics On)
    {
        // 关闭侧 ROI 的通道最大值到达笔画码值（容许 2 LSB）：ROI 里确实有文字，而不是纯背景。
        public bool ReachesStroke => Off.MaxChannel >= StrokeCode - M4TextStrokeToleranceLsb;

        // 开启后的拉普拉斯锐度相对关闭时的比值；关闭侧能量为 0 时取 0，使断言失败。
        public double Retention => Off.LaplacianEnergy > 0 ? On.LaplacianEnergy / Off.LaplacianEnergy : 0;

        // 笔画通道最大值在开启后的衰减量（LSB）。
        public int PeakDecay => Off.MaxChannel - On.MaxChannel;

        // 关闭侧 ROI 确实含文字，且开启后锐度与峰值都在容差内。
        public bool Passed => ReachesStroke &&
                              Off.StrokePixels >= M4TextMinStrokePixels &&
                              Retention >= M4TextSharpnessRetention &&
                              PeakDecay <= M4TextPeakDecayMax;
    }

    // 细线文字 ROI 度量：笔画像素数、拉普拉斯锐度、通道最大值。
    internal readonly record struct DarkTextMetrics(int StrokePixels, double LaplacianEnergy, int MaxChannel);
}
