using Avalonia;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    private long _m6DeliveredAtChange;
    private CapturedImage? _m6OverlayOffCapture;
    private PixelRect _m6OverlayRect;

    // 叠层混合取证第一步：叠层可见时记下控制栏屏幕矩形并打开 50% 进度，随后由下一步隐藏叠层并截取基准图。
    private void SetupM6OverlayRect()
    {
        _m6OverlayOffCapture = null;
        if (!_m6SharedSupported) return;

        _window.SetClipScenario(false);
        _window.SetOverlayVisible(true);
        _window.SetProgress(0.5);
        _window.AdvanceOverlay(0.5);
    }

    private void TakeM6OverlayRect()
    {
        if (!_m6SharedSupported) return;

        _m6OverlayRect = _window.TryGetOverlayControlBarScreenRect(out PixelPoint topLeft, out int width, out int height)
            ? new PixelRect(topLeft, new PixelSize(width, height))
            : default;
    }

    private void CaptureM6OverlayBaseline()
    {
        if (!_m6SharedSupported || _m6OverlayRect is not { Width: > 0, Height: > 0 }) return;

        _m6OverlayOffCapture = CaptureRegionSafe(_m6OverlayRect.Position, _m6OverlayRect.Width, _m6OverlayRect.Height);
    }

    // 叠层混合取证第二步：重新打开叠层与 50% 进度，等合成器把叠层提交上屏。
    private void SetupM6OverlayAlphaBlend()
    {
        if (!_m6SharedSupported) return;

        _window.SetOverlayVisible(true);
        _window.SetProgress(0.5);
        _window.AdvanceOverlay(0.5);
        _m6DeliveredAtChange = _window.SharedFramesDelivered;
    }

    private void VerifyM6OverlayAlphaBlend()
    {
        const string resultName = "M6_SharedOverlayAlphaBlend";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (TakeCapture(ref _m6OverlayOffCapture) is not { } offCapture)
        {
            RecordResult(resultName, false, "not evaluated: the overlay control bar rectangle was unavailable before enabling the overlay");
            return;
        }

        if (!_window.TryGetOverlayControlBarScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the overlay control bar rectangle is unavailable after enabling the overlay");
            return;
        }

        if (new PixelRect(topLeft, new PixelSize(width, height)) != _m6OverlayRect)
        {
            RecordResult(resultName, false,
                         string.Format(CultureInfo.InvariantCulture,
                                       "not evaluated: control bar geometry changed between captures (before={0}x{1} at {2},{3}, after={4}x{5} at {6},{7})",
                                       _m6OverlayRect.Width, _m6OverlayRect.Height, _m6OverlayRect.X, _m6OverlayRect.Y,
                                       width, height, topLeft.X, topLeft.Y));
            return;
        }

        CapturedImage onCapture;
        try
        {
            onCapture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        // 结构判据：控制栏区域的像素必须与"关掉叠层时同一位置的视频内容"存在可测通道差，证明叠层被真实合成而不是 Airspace 遮挡。
        int    sampled  = 0;
        int    changed  = 0;
        double sumDelta = 0.0;
        int    maxDelta = 0;

        for (int y = 0; y < onCapture.Height; y++)
        {
            int rowOffset = y * onCapture.Width * 4;
            for (int x = 0; x < onCapture.Width; x += 3)
            {
                int idx = rowOffset + x * 4;
                int delta = 0;
                for (int c = 0; c < 3; c++)
                    delta = Math.Max(delta, Math.Abs(onCapture.BgraPixels[idx + c] - offCapture.BgraPixels[idx + c]));

                sampled++;
                sumDelta += delta;
                if (delta > maxDelta) maxDelta = delta;
                if (delta >= M6OverlayMinChannelDelta) changed++;
            }
        }

        double changedRatio = sampled > 0 ? changed / (double)sampled : 0.0;
        double meanDelta    = sampled > 0 ? sumDelta / sampled : 0.0;

        // 混合判据：不只要求"像素变了"，而是要求实测值符合 source-over 公式 out = src*a + dst*(1-a)。
        // 底色取控制栏实际使用的不透明 RGB，alpha 取其声明值；凡与公式偏差过大的采样点都计入违规，
        // 因此把控制栏改成完全不透明会让实测值偏离公式而必然测不过。
        var blendDiagnostics = new StringBuilder();
        AlphaBlendCheck blend = MeasureAlphaBlend(onCapture, offCapture, blendDiagnostics);

        bool structural = sampled > 0 && maxDelta >= M6OverlayMinChannelDelta && changedRatio >= 0.5;
        bool blendOk    = blend.Sampled >= 64 && blend.ViolatingRatio <= M6AlphaBlendViolationRatio;
        bool passed     = structural && blendOk && _window.SharedFramesDelivered > _m6DeliveredAtChange;

        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "bar={0}x{1}, sampled={2}, changedRatio={3:F3} (need >= 0.500), meanDelta={4:F2}, maxDelta={5} (need >= {6}), " +
                                   "blendSamples={7}, blendViolating={8:F4} (need <= {9}), blendMeanErr={10:F2}, blendMaxErr={11}, src=({12},{13},{14}) a={15:F3}, delivered={16}",
                                   width, height, sampled, changedRatio, meanDelta, maxDelta, M6OverlayMinChannelDelta,
                                   blend.Sampled, blend.ViolatingRatio, M6AlphaBlendViolationRatio, blend.MeanError, blend.MaxError,
                                   M6OverlayBarSourceR, M6OverlayBarSourceG, M6OverlayBarSourceB, M6OverlayBarSourceAlpha,
                                   _window.SharedFramesDelivered) + "; samples:" + blendDiagnostics);
    }

    // 逐采样点验证 source-over 混合：按 out = src*a + dst*(1-a) 在 8-bit 码值上比对。
    // 采样范围是预先划定的纯背景带：控制栏上下边缘各一条窄带，横向避开左侧图标与右侧时间文本，
    // 因此这些点只含"纯色底 + 下方视频"，不含文字、滑块与边框，混合公式才有确定期望值。
    private static AlphaBlendCheck MeasureAlphaBlend(CapturedImage onCapture, CapturedImage offCapture, StringBuilder Diagnostics)
    {
        // 上下两条窄带：避开垂直居中的图标/滑块/文本，以及 1 像素边框与圆角。
        int bandOffset = Math.Max(2, onCapture.Height / 8);
        int bandHeight = Math.Min(BandHeight, Math.Max(1, onCapture.Height / 4));

        // 横向留白：左侧播放图标与右侧时间文本分别占据两端。
        int leftEdge  = Math.Max(4, onCapture.Width / 6);
        int rightEdge = onCapture.Width - leftEdge;

        int    samples  = 0;
        int    violating = 0;
        double sumError  = 0.0;
        int    maxError  = 0;

        double alpha  = M6OverlayBarSourceAlpha;
        int[]  source = [M6OverlayBarSourceB, M6OverlayBarSourceG, M6OverlayBarSourceR];

        for (int band = 0; band < 2; band++)
        {
            int bandStart = band == 0 ? bandOffset : onCapture.Height - bandOffset - bandHeight;
            int bandEnd   = Math.Min(bandStart + bandHeight, onCapture.Height);

            for (int y = Math.Max(0, bandStart); y < bandEnd; y++)
            {
                int rowOffset = y * onCapture.Width * 4;

                for (int x = leftEdge; x < rightEdge; x += 3)
                {
                    int idx       = rowOffset + x * 4;
                    int pointError = 0;

                    for (int c = 0; c < 3; c++)
                    {
                        int video    = offCapture.BgraPixels[idx + c];
                        int expected = (int)Math.Round(source[c] * alpha + video * (1.0 - alpha));
                        int actual   = onCapture.BgraPixels[idx + c];
                        int error    = Math.Abs(actual - expected);
                        if (error > pointError) pointError = error;
                        sumError += error;
                    }

                    // 前若干点留档，供诊断判断偏差是系统性偏亮/偏暗还是个别区域异常。
                    if (samples < DiagnosticSampleCount)
                    {
                        Diagnostics.Append(string.Create(CultureInfo.InvariantCulture,
                                                         $" [{x},{y}] off=({offCapture.BgraPixels[idx + 2]},{offCapture.BgraPixels[idx + 1]},{offCapture.BgraPixels[idx]}) " +
                                                         $"on=({onCapture.BgraPixels[idx + 2]},{onCapture.BgraPixels[idx + 1]},{onCapture.BgraPixels[idx]})"));
                    }

                    samples++;
                    if (pointError > M6AlphaBlendTolerance) violating++;
                    if (pointError > maxError) maxError = pointError;
                }
            }
        }

        double violatingRatio = samples > 0 ? violating / (double)samples : 1.0;
        double meanError      = samples > 0 ? sumError / (samples * 3.0) : double.MaxValue;

        return new AlphaBlendCheck(samples, violatingRatio, meanError, maxError);
    }

    private void SetupM6RoundedClip()
    {
        if (!_m6SharedSupported) return;

        _window.SetOverlayVisible(false);
        _window.SetClipScenario(true);
        _m6DeliveredAtChange = _window.SharedFramesDelivered;
    }

    private void VerifyM6RoundedClipCorners()
    {
        const string resultName = "M6_SharedRoundedClipCorners";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (!_window.TryGetOverlayClipScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the rounded clip container rectangle is unavailable");
            return;
        }

        CapturedImage capture;
        try
        {
            capture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        int cornerInset = Math.Max(2, (int)Math.Round(M6CornerInsetPixels * (_window.RenderScaling > 0 ? _window.RenderScaling : 1.0)));

        // 相对判据：中心落在圆角内的纯色矩形内，四角落在圆角之外应透出下方视频。
        // 完全不写死绝对色值，只要求四角与中心存在可测通道差（证明四角被裁掉）。
        Vector3 center = Sample5x5AverageRgb(capture, width / 2, height / 2);

        int cornersClipped = 0;
        double minCornerDelta = double.MaxValue;
        cornersClipped += MeasureCornerDelta(capture, cornerInset, cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, width - 1 - cornerInset, cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, cornerInset, height - 1 - cornerInset, center, ref minCornerDelta);
        cornersClipped += MeasureCornerDelta(capture, width - 1 - cornerInset, height - 1 - cornerInset, center, ref minCornerDelta);

        int half = (int)(Math.Min(width, height) * 0.08);
        double centerSpread = MeasureRegionChannelSpread(capture, width / 2, height / 2, half, M6ClipFillSpreadTolerance,
                                                         out string? diagnostics);

        // 中心必须是稳定的纯色填充（区域通道互差很小），四角必须与中心明显不同；两者同时成立才说明圆角裁剪生效。
        bool centerIsFill = centerSpread <= M6ClipFillSpreadTolerance;

        bool passed = centerIsFill && cornersClipped == 4 && _window.SharedFramesDelivered > _m6DeliveredAtChange;
        string detail = string.Format(CultureInfo.InvariantCulture,
                                      "clip={0}x{1}, radius={2}, center=({3:F0},{4:F0},{5:F0}), centerSpread={6:F2} (need <= {7}), cornersClipped={8}/4, minCornerDelta={9:F1} (need >= {10}), inset={11} px, delivered={12}",
                                      width, height, _window.ClipCornerRadius, center.X, center.Y, center.Z, centerSpread,
                                      M6ClipFillSpreadTolerance, cornersClipped, cornersClipped > 0 ? minCornerDelta : 0.0,
                                      M6OverlayMinChannelDelta, cornerInset, _window.SharedFramesDelivered);

        if (diagnostics is not null) detail += "; " + diagnostics;

        RecordResult(resultName, passed, detail);
    }

    // 角点与中心填充色的最大通道差超过阈值时计为 1（该角被裁掉），同时刷新最小角差供报告记录。
    private static int MeasureCornerDelta(CapturedImage capture, int x, int y, Vector3 center, ref double minDelta)
    {
        Vector3 corner = Sample5x5AverageRgb(capture, x, y);
        double delta = Math.Max(Math.Abs(corner.X - center.X), Math.Max(Math.Abs(corner.Y - center.Y), Math.Abs(corner.Z - center.Z)));
        if (delta < minDelta) minDelta = delta;
        return delta >= M6OverlayMinChannelDelta ? 1 : 0;
    }

    // 通道序取证：关叠层、关 hook，用 SMPTE 彩条的红条与蓝条各自对已知真值取样。
    // 只有共享模式下的红条真的偏红、蓝条真的偏蓝，才能排除视频纹理的 R/B 互换；
    // 随后回切直出再测一次，两种模式对同一真值的一致性构成模式间对照。
    private void SetupM6ChannelOrder()
    {
        if (!_m6SharedSupported) return;

        // 只关叠层与裁剪，不切换测试图：切换图案会在共享模式下触发目标 resize，
        // 而回切直出需要一个已正确重建的交换链，额外 resize 会让该前提变得脆弱。
        // 启动时的默认图案本身就是 SMPTE 彩条，红条与蓝条已经可用。
        _window.SetOverlayVisible(false);
        _window.SetClipScenario(false);
        _m6DeliveredAtChange = _window.SharedFramesDelivered;
    }

    private void VerifyM6ChannelOrder()
    {
        const string resultName = "M6_SharedTextureChannelOrder";
        if (!_m6SharedSupported)
        {
            RecordSkip(resultName, M6UnsupportedSkipReason);
            return;
        }

        if (!_window.TryGetVideoViewScreenRect(out PixelPoint topLeft, out int width, out int height))
        {
            RecordResult(resultName, false, "not evaluated: the video view screen rectangle is unavailable");
            return;
        }

        CapturedImage capture;
        try
        {
            capture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            RecordResult(resultName, false, $"capture failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        // 复用既有 SMPTE 度量：它对全部 7 条彩条逐条比对 CPU 参考色，因此红蓝两条是否落位正确一目了然。
        SmpteMetrics metrics = MeasureSmpte(capture);

        Vector3 redExpected = SyntheticTestBench.GetSmpteBarRgb(SmpteRedBarIndex) * 255f;
        Vector3 blueExpected = SyntheticTestBench.GetSmpteBarRgb(SmpteBlueBarIndex) * 255f;

        (Vector3 redActual, Vector3 blueActual) = SampleSmpteBars(capture, SmpteRedBarIndex, SmpteBlueBarIndex);

        double redError  = MaxChannelError(redActual, redExpected);
        double blueError = MaxChannelError(blueActual, blueExpected);

        // 红蓝互换时这两条会分别命中对方的期望值，因此额外断言"红条的主导通道是 R、蓝条的主导通道是 B"。
        bool redDominant  = redActual.X > redActual.Y + SmpteDominanceMargin && redActual.X > redActual.Z + SmpteDominanceMargin;
        bool blueDominant = blueActual.Z > blueActual.Y + SmpteDominanceMargin && blueActual.Z > blueActual.X + SmpteDominanceMargin;

        bool passed = metrics.MaxBarDiff <= SmpteBarTolerance &&
                      redError <= SmpteBarTolerance && blueError <= SmpteBarTolerance &&
                      redDominant && blueDominant &&
                      _window.SharedFramesDelivered > _m6DeliveredAtChange;

        RecordResult(resultName, passed,
                     string.Format(CultureInfo.InvariantCulture,
                                   "shared: allBarsMaxDiff={0} (need <= {1}), redExcess=({2:F0},{3:F0},{4:F0}) vs expected ({5:F0},{6:F0},{7:F0}), redErr={8:F1}, " +
                                   "blueSample=({9:F0},{10:F0},{11:F0}) vs expected ({12:F0},{13:F0},{14:F0}), blueErr={15:F1}, " +
                                   "redDominantR={16}, blueDominantB={17}, delivered={18}",
                                   metrics.MaxBarDiff, SmpteBarTolerance,
                                   redActual.X, redActual.Y, redActual.Z, redExpected.X, redExpected.Y, redExpected.Z, redError,
                                   blueActual.X, blueActual.Y, blueActual.Z, blueExpected.X, blueExpected.Y, blueExpected.Z, blueError,
                                   redDominant, blueDominant, _window.SharedFramesDelivered));
    }

    // 叠层、圆角与通道序依次切换，各自至少再交付一帧；resize 另按新尺寸取证。
    private bool M6FramesAfterChange() => !_m6SharedSupported || _window.SharedFramesDelivered > _m6DeliveredAtChange;

    // 截图失败只返回 null：取证步骤据此记录失败原因，不让异常打断整轮自检。
    private static CapturedImage? CaptureRegionSafe(PixelPoint topLeft, int width, int height)
    {
        try
        {
            return ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 叠层截图失败: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    // 叠层混合度量：参与比对的采样点数、超差比例、平均与最大通道偏差（8-bit 码值）。
    private readonly record struct AlphaBlendCheck(int Sampled, double ViolatingRatio, double MeanError, int MaxError);
}
