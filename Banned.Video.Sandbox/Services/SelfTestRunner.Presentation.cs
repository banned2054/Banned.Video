using Avalonia;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Models;
using System.Globalization;
using System.Numerics;
using static Banned.Video.Sandbox.Utils.CaptureMetrics;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    // 约束后的几何必须逐项成立：约束分支确实被选中（widthConstrained），预期宽度是自然高度扣除上下黑边后的 16:9 宽度，
    // 实测控件宽度等于该预期，截图区域有效且水平居中，几何一律取自约束落位后的活状态。
    private void VerifyLetterboxWidthConstraintGeometry()
    {
        // 预期宽度：自然高度扣除上下黑边后按 16:9 取整，纯几何算式。
        int  expectedWidth        = (int)Math.Floor((_letterboxPlan.NaturalHeightPx - 2 * LetterboxConstraintPlan.BarPx) * 16.0 / 9.0);
        bool expectedPositive     = expectedWidth > 0;
        bool hasView              = _window.TryGetVideoViewScreenRect(out PixelPoint viewTopLeft, out int viewWidth, out int viewHeight);
        bool hasWindow            = _window.TryGetWindowScreenRect(out PixelPoint windowTopLeft, out int windowWidth, out int windowHeight);
        bool sizeApplied          = LetterboxWindowSizeApplied(out string sizeDetail);

        PixelRect view   = hasView ? new PixelRect(viewTopLeft.X, viewTopLeft.Y, viewWidth, viewHeight) : default;
        PixelRect window = hasWindow ? new PixelRect(windowTopLeft.X, windowTopLeft.Y, windowWidth, windowHeight) : default;

        // 自然宽高比必须允许约束：自然宽度不小于自然高度的 16/9，否则约束分支本就不该被选中。
        bool naturalAspectAllowsConstraint = _letterboxPlan.NaturalWidthPx > 0 &&
                                             _letterboxPlan.NaturalHeightPx > 0 &&
                                             _letterboxPlan.NaturalWidthPx * 9L >= _letterboxPlan.NaturalHeightPx * 16L;
        bool planWidthIsExpected = _letterboxPlan.ConstrainedWidthPx == expectedWidth;
        bool viewWidthIsIntended = hasView && viewWidth == expectedWidth;
        bool viewInsideWindow    = hasView && hasWindow && IsCaptureRegionValid(view, window, _letterboxPlan, true, out _);
        bool viewCentered        = viewInsideWindow && IsHorizontallyCentered(view, window, 1);

        bool passed = _letterboxWidthConstrained &&
                      sizeApplied &&
                      expectedPositive &&
                      naturalAspectAllowsConstraint &&
                      planWidthIsExpected &&
                      viewWidthIsIntended &&
                      viewInsideWindow &&
                      viewCentered;

        string detail = string.Format(
            CultureInfo.InvariantCulture,
            "widthConstrained={0}, naturalView={1}x{2} px, expectedWidth=floor(({2} - 2x{3}) x 16/9)={4} px, planConstrainedWidth={5} px, actualViewWidth={6} px, viewRect=({7},{8})-({9},{10}) {11}x{12} px, windowClientRect=({13},{14})-({15},{16}) {17}x{18} px, scaling={19}, naturalAspectAllowsConstraint={20}, planWidthIsExpected={21}, viewWidthIsIntended={22}, insideWindow={23}, centered={24}, windowSizeApplied={25} [{26}]",
            _letterboxWidthConstrained,
            _letterboxPlan.NaturalWidthPx,
            _letterboxPlan.NaturalHeightPx,
            LetterboxConstraintPlan.BarPx,
            expectedWidth,
            _letterboxPlan.ConstrainedWidthPx,
            viewWidth,
            view.X,
            view.Y,
            view.Right,
            view.Bottom,
            view.Width,
            view.Height,
            window.X,
            window.Y,
            window.Right,
            window.Bottom,
            window.Width,
            window.Height,
            _window.RenderScaling,
            naturalAspectAllowsConstraint,
            planWidthIsExpected,
            viewWidthIsIntended,
            viewInsideWindow,
            viewCentered,
            sizeApplied,
            sizeDetail);

        // 失败时给出首个不成立项的具体原因，便于从报告直接定位是窗口几何还是布局取整问题。
        if (passed)
        {
            RecordResult("DiagonalGrid_Letterbox_WidthConstraint", true, detail);
            return;
        }

        string reason = !_letterboxWidthConstrained     ? $"width constraint was not applied (natural view {_letterboxPlan.NaturalWidthPx}x{_letterboxPlan.NaturalHeightPx} px is not wider than 16:9, or the view has no valid size)"
                        : !sizeApplied                  ? $"window client size has not settled on the requested size ({sizeDetail})"
                        : !expectedPositive             ? $"natural height {_letterboxPlan.NaturalHeightPx} px cannot hold two {LetterboxConstraintPlan.BarPx} px bars"
                        : !naturalAspectAllowsConstraint ? $"natural view {_letterboxPlan.NaturalWidthPx}x{_letterboxPlan.NaturalHeightPx} px is not wider than 16:9"
                        : !planWidthIsExpected          ? $"plan width {_letterboxPlan.ConstrainedWidthPx} px differs from the computed {expectedWidth} px"
                        : !hasView                      ? "video view screen rectangle is unavailable"
                        : !viewWidthIsIntended          ? $"actual view width {viewWidth} px differs from the intended {expectedWidth} px"
                        : !viewInsideWindow             ? "video view rectangle does not lie inside the window client rectangle"
                        : LetterboxCenteringFailure;
        RecordResult("DiagonalGrid_Letterbox_WidthConstraint", false, detail + "; invalid: " + reason);
    }

    // Letterbox 像素验收：截图区域先经几何校验，无效时判失败且不采样；约束在 finally 中清除，校验抛异常或提前返回都不会残留。
    private void VerifyLetterbox()
    {
        try
        {
            VerifyLetterboxCore();
        }
        finally
        {
            _window.ResetVideoViewConstraint();
        }
    }

    private void VerifyLetterboxCore()
    {
        if (!TryValidateLetterboxCaptureRegion(out PixelPoint topLeft, out int width, out int height, out string geometryDetail))
        {
            RecordResult("DiagonalGrid_Letterbox_Geometry", false, geometryDetail);
            RecordResult("DiagonalGrid_Letterbox", false, $"not evaluated: invalid capture region ({geometryDetail})");
            return;
        }

        RecordResult("DiagonalGrid_Letterbox_Geometry", true, geometryDetail);

        CapturedImage capture = ScreenCapture.CaptureRegion(topLeft.X, topLeft.Y, width, height);
        Vector4 rect = ColorPipelineMath.ComputeLetterboxRect(DiagonalGridWidth, DiagonalGridHeight, capture.Width, capture.Height);

        int topBarHeight   = (int)MathF.Floor(rect.Y * capture.Height);
        int bottomBarStart = (int)MathF.Ceiling(rect.W * capture.Height);

        int topMax    = topBarHeight >= 6 ? SampleRegionMaxChannel(capture, 2, 2, capture.Width - 2, topBarHeight - 2) : 255;
        int bottomMax = capture.Height - bottomBarStart >= 6 ? SampleRegionMaxChannel(capture, 2, bottomBarStart + 2, capture.Width - 2, capture.Height - 2) : 255;

        int contentX0  = Math.Clamp((int)MathF.Ceiling(rect.X * capture.Width) + 2, 0, capture.Width - 1);
        int contentY0  = Math.Clamp((int)MathF.Ceiling(rect.Y * capture.Height) + 2, 0, capture.Height - 1);
        int contentX1  = Math.Clamp((int)MathF.Floor(rect.Z * capture.Width) - 2, contentX0 + 1, capture.Width);
        int contentY1  = Math.Clamp((int)MathF.Floor(rect.W * capture.Height) - 2, contentY0 + 1, capture.Height);
        int contentMax = SampleRegionMaxChannel(capture, contentX0, contentY0, contentX1, contentY1);

        // 黑边验收只在宽度约束生效的前提下有意义：没有约束时的自然黑边与约束后的上下黑边像素上无法区分。
        bool passed = _letterboxWidthConstrained &&
                      topBarHeight >= 6 &&
                      capture.Height - bottomBarStart >= 6 &&
                      topMax <= 1 &&
                      bottomMax <= 1 &&
                      contentMax >= 80;
        RecordResult(
            "DiagonalGrid_Letterbox",
            passed,
            $"view={capture.Width}x{capture.Height}, topBarH={topBarHeight}, topMax={topMax}, bottomMax={bottomMax}, contentMax={contentMax}, widthConstrained={_letterboxWidthConstrained}");
    }

    // 取窗口客户区与视频控件的屏幕矩形做截图区域校验；通过时返回可直接用于截图的左上角与尺寸。
    private bool TryValidateLetterboxCaptureRegion(out PixelPoint topLeft, out int width, out int height, out string detail)
    {
        topLeft = default;
        width   = 0;
        height  = 0;

        bool hasWindow = _window.TryGetWindowScreenRect(out PixelPoint windowTopLeft, out int windowWidth, out int windowHeight);
        bool hasView   = _window.TryGetVideoViewScreenRect(out topLeft, out width, out height);

        PixelRect window = hasWindow ? new PixelRect(windowTopLeft.X, windowTopLeft.Y, windowWidth, windowHeight) : default;
        PixelRect view   = hasView ? new PixelRect(topLeft.X, topLeft.Y, width, height) : default;

        // 取不到矩形时以默认矩形送入纯函数判定：窗口矩形为零即“窗口客户区不可用”，视频矩形为零即“视频控件矩形为空”。
        bool valid    = IsCaptureRegionValid(view, window, _letterboxPlan, _letterboxWidthConstrained, out string failure);
        bool centered = valid && IsHorizontallyCentered(view, window, 1);

        string geometry = string.Format(
            CultureInfo.InvariantCulture,
            "widthConstrained={0}, naturalView={1}x{2} px, intendedWidth={3} px, viewRect=({4},{5})-({6},{7}) {8}x{9} px, windowClientRect=({10},{11})-({12},{13}) {14}x{15} px, scaling={16}, insideWindow={17}, widthMatchesIntent={18}, centered={19}",
            _letterboxWidthConstrained,
            _letterboxPlan.NaturalWidthPx,
            _letterboxPlan.NaturalHeightPx,
            _letterboxPlan.ConstrainedWidthPx,
            view.X,
            view.Y,
            view.Right,
            view.Bottom,
            view.Width,
            view.Height,
            window.X,
            window.Y,
            window.Right,
            window.Bottom,
            window.Width,
            window.Height,
            _window.RenderScaling,
            valid,
            valid && (!_letterboxWidthConstrained || view.Width == _letterboxPlan.ConstrainedWidthPx),
            centered);

        detail = valid && centered
            ? geometry
            : geometry + "; invalid: " + (valid ? LetterboxCenteringFailure : failure);
        return valid && centered;
    }

    // 截图区域有效性判定（纯函数）：区域非空且完全落在窗口客户区内；施加了宽度约束时，视频控件宽度必须等于约束意图的物理宽度。
    private static bool IsCaptureRegionValid(PixelRect view, PixelRect window, LetterboxConstraintPlan plan, bool widthConstrained, out string failure)
    {
        failure = string.Empty;
        if (window.Width <= 0 || window.Height <= 0)
        {
            failure = "window client rectangle is unavailable";
            return false;
        }

        if (view.Width <= 0 || view.Height <= 0)
        {
            failure = $"video view rectangle is empty ({view.Width}x{view.Height} px)";
            return false;
        }

        if (view.X < window.X || view.Y < window.Y || view.Right > window.Right || view.Bottom > window.Bottom)
        {
            failure = $"video view rectangle ({view.X},{view.Y})-({view.Right},{view.Bottom}) lies outside the window client rectangle ({window.X},{window.Y})-({window.Right},{window.Bottom})";
            return false;
        }

        if (widthConstrained && view.Width != plan.ConstrainedWidthPx)
        {
            failure = $"constrained video width {view.Width} px does not equal the intended {plan.ConstrainedWidthPx} px (16:9 width of {plan.NaturalHeightPx} px height minus 2x{LetterboxConstraintPlan.BarPx} px bars)";
            return false;
        }

        return true;
    }

    // 视频控件是否在窗口客户区内水平居中：左右留白之差不超过 tolerancePx。
    private static bool IsHorizontallyCentered(PixelRect view, PixelRect window, int tolerancePx) =>
        Math.Abs((view.X - window.X) - (window.Right - view.Right)) <= tolerancePx;

    // 约束清除后的布局恢复验收：控件不再带任何约束，并重新横向填满窗口内容区（扣除根 Grid 的左右边距）。
    private void VerifyLetterboxConstraintReset()
    {
        bool constraintCleared = !_window.IsVideoViewConstraintActive;
        int  viewWidth         = 0;
        int  viewHeight        = 0;
        bool hasRects          = _window.TryGetWindowScreenRect(out _, out int windowWidth, out int windowHeight) &&
                                 _window.TryGetVideoViewScreenRect(out _, out viewWidth, out viewHeight);
        double scaling         = _window.RenderScaling > 0 ? _window.RenderScaling : 1.0;

        // 边距换算到物理像素后取整，与 Avalonia 布局对边距的取整方式一致。
        int  expectedViewWidth = hasRects ? windowWidth - (int)Math.Round(WindowContentSideMargin * scaling) : 0;
        int  widthDelta        = hasRects ? viewWidth - expectedViewWidth : int.MinValue;
        bool restored          = constraintCleared && hasRects && viewHeight > 0 && Math.Abs(widthDelta) <= 2;

        RecordResult(
            "LetterboxConstraintReset",
            restored,
            $"constraintCleared={constraintCleared}, view={viewWidth}x{viewHeight}, windowClient={windowWidth}x{windowHeight}, expectedViewWidth={expectedViewWidth} (±2 px), widthDelta={widthDelta}");
    }

    private void VerifySurfaceReattachRecovered()
    {
        CapturedImage capture = CaptureVideoView();
        int maxPixel          = SampleRegionMaxChannel(capture, 4, 4, capture.Width - 4, capture.Height - 4);
        bool passed           = _window.IsSurfaceAttached && maxPixel >= 80;

        RecordResult(
            "SurfaceReattach",
            passed,
            $"attached={_window.IsSurfaceAttached}, maxContentPixel={maxPixel}");
    }

    // statsResetObserved 为 false 表示分配统计未经表面重建清零、无法证明只覆盖当前配置，稳态零分配项按失败处理；context 追加在两条结果末尾。
    private void VerifySteadyStateAndValidation(string validationName, string zeroAllocName, string context, bool statsResetObserved)
    {
        VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;
        int  steadyFrames = _window.SteadyStateFrames;
        long maxAlloc     = _window.MaxAllocatedBytesSteadyState;
        long lastAlloc    = _window.AllocatedBytesLastFrame;

        bool validationPassed = diagnostics.ValidationErrorCount == 0 &&
                                diagnostics.ValidationWarningCount == 0 &&
                                string.IsNullOrEmpty(diagnostics.LastError);

        bool zeroAllocPassed = statsResetObserved &&
                               steadyFrames >= SteadyStateTargetFrames &&
                               maxAlloc == 0 &&
                               lastAlloc == 0;

        // Validation 层消息含换行与来源列表，直接内联会把报告行折断；压成单行并压缩连续空白后仍保留全文。
        string lastError = string.IsNullOrEmpty(diagnostics.LastError)
            ? "none"
            : string.Join(" ", diagnostics.LastError!
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        RecordResult(
            validationName,
            validationPassed,
            $"enabled={diagnostics.ValidationEnabled}, errors={diagnostics.ValidationErrorCount}, warnings={diagnostics.ValidationWarningCount}, lastError=\"{lastError}\"{context}");

        RecordResult(
            zeroAllocName,
            zeroAllocPassed,
            $"steadyFrames={steadyFrames}, maxAlloc={maxAlloc} B, lastAlloc={lastAlloc} B, native16Bit={diagnostics.Native16BitTextureSupported}, uploadPath=\"{diagnostics.ActiveUploadPath}\", presentedFrames={diagnostics.PresentedFrameCount}{context}");
    }
}
