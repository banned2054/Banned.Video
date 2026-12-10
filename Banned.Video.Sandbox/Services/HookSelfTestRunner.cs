using Avalonia;
using Avalonia.Controls;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Sandbox.Models;
using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Services;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vortice.Vulkan;

namespace Banned.Video.Sandbox.Services;

/// <summary>
///     <para>在精确物理尺寸的 Avalonia 视频区验收外部着色器，并将结果并入沙盒自检报告。</para>
///     <para>Verifies external shaders in an Avalonia video region at exact physical sizes and records results in the sandbox self-test report.</para>
/// </summary>
internal sealed class HookSelfTestRunner
{
    private const int Width = 320;
    private const int Height = 180;
    private const string Identity = """
        //!HOOK LUMA
        //!BIND HOOKED
        vec4 hook() { return HOOKED_texOff(0); }
        """;

    private static readonly VideoRenderOptions Options = VideoRenderOptions.Default with
    {
        DitherEnabled = false,
        DebandEnabled = false,
        ScalingFilter = ScalingFilter.CatmullRom,
        TargetTransfer = TransferFunction.Srgb,
    };

    private readonly VulkanRenderEngine _engine;
    private readonly VideoView _view;
    private readonly Window _window;
    private readonly Action<string, bool, string> _record;
    private readonly Action<string, string> _skip;
    private bool _hostEnding;

    private HookSelfTestRunner(VulkanRenderEngine engine, PixelRect? area, Action<string, bool, string> record, Action<string, string> skip)
    {
        _engine = engine;
        _record = record;
        _skip = skip;
        _view = new VideoView { Engine = engine };
        _window = new Window
        {
            Content = _view,
            Width = Width,
            Height = Height,
            Position = area is { } bounds ? new PixelPoint(bounds.X + 16, bounds.Y + 16) : new PixelPoint(16, 16),
            WindowDecorations = WindowDecorations.None,
            Topmost = true,
            ShowActivated = false,
            Title = "Banned.Video M5 self-test",
        };
        _window.Closing += OnWindowClosing;
    }

    /// <summary>
    ///     <para>在所选屏幕上运行专项检查，完成后关闭独立的视频宿主。</para>
    ///     <para>Runs the hook checks on the selected display and closes the dedicated video host on completion.</para>
    /// </summary>
    internal static async Task RunAsync(
        VulkanRenderEngine engine, PixelRect? area, Action<string, bool, string> record, Action<string, string> skip)
    {
        engine.SetHookShaders([]);
        var runner = new HookSelfTestRunner(engine, area, record, skip);
        try
        {
            runner._window.Show();
            await runner.VerifyAsync();
        }
        finally
        {
            if (!runner._hostEnding)
            {
                runner._view.SetRenderPaused(true);
                runner._view.Engine = null;
                try
                {
                    engine.DetachSurface();
                }
                finally
                {
                    if (runner._window.IsVisible) runner._window.Close();
                }
            }
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.CloseReason is not (WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)) return;

        _hostEnding = true;
        _view.AbandonForProcessExit();
    }

    private async Task VerifyAsync()
    {
        _engine.RenderOptions = Options;
        foreach (PixelFormat format in new[] { PixelFormat.Yuv420P, PixelFormat.Nv12, PixelFormat.Yuv420P10Le, PixelFormat.P010 })
        {
            await Check($"M5_LumaIdentity_{format}_Default", () => IdentityParity(format, false));
            if (format is PixelFormat.Yuv420P10Le or PixelFormat.P010)
                await Check($"M5_LumaIdentity_{format}_Packed", () => IdentityParity(format, true));
        }

        await Check("M5_LumaNearest2x_FullImage", () => RoundTrip(false));
        await Check("M5_LumaLinear2x_Reference", () => RoundTrip(true));
        await Check("M5_LumaOffset_ChromaAlignment", () => Offset(false, false));
        await Check("M5_LumaOffsetAlign", () => Offset(false, true));
        await Check("M5_MainOffset_Bilinear", () => Offset(true, false, ScalingFilter.Bilinear));
        await Check("M5_MainOffset_CatmullRom", () => Offset(true, false));
        await Check("M5_SideOutputOffset", SideOffset);
        await Check("M5_CrossStageWhenAndFullCoverage", CrossStage);
        await Check("M5_MainAspectRatio", Aspect);
        await Check("M5_HookInputAndDebandRebuilds", SwitchInputs);
        await Check("M5_HookSteadyStateZeroAlloc", SteadyAllocations);
        await Check("M5_HookFallbackPixelParity", Fallback);
        await Check("M5_SourceFailureBeforeAcquire", PreAcquireFailure);

        var diagnostic = _engine.Diagnostics;
        const string validationCheck = "M5_HookValidationLayer";
        bool clean = diagnostic.ValidationErrorCount == 0 && diagnostic.ValidationWarningCount == 0;
#if DEBUG
        _record(validationCheck, diagnostic.ValidationEnabled && clean,
                $"enabled={diagnostic.ValidationEnabled}, errors={diagnostic.ValidationErrorCount}, warnings={diagnostic.ValidationWarningCount}");
#else
        if (!diagnostic.ValidationEnabled && clean)
            _skip(validationCheck, "Vulkan Validation Layer is enabled by the Debug build");
        else
            _record(validationCheck, clean, $"errors={diagnostic.ValidationErrorCount}, warnings={diagnostic.ValidationWarningCount}, lastError={diagnostic.LastError}");
#endif
    }

    private async Task Check(string name, Func<Task<string>> check)
    {
        Require(_window.IsVisible, "M5 self-test window was closed");
        try
        {
            string evidence = await check();
            _record(name, true, evidence);
        }
        catch (Exception error)
        {
            _record(name, false, $"{error.GetType().Name}: {error.Message}");
        }
    }

    private async Task<string> IdentityParity(PixelFormat format, bool packed)
    {
        _engine.ForcePacked10BitFallback = packed;
        _engine.RenderOptions = Options;
        Submit(format, bars: true);
        SetHooks(null);
        CapturedImage reference = await Capture(Width, Height);
        SetHooks(Identity);
        CapturedImage actual = await Capture(Width, Height);
        Require(_engine.IsLumaHookActive && _engine.HookDiagnostics.Count == 0, "恒等 hook 未实际出图");
        string path = _engine.Diagnostics.ActiveUploadPath;
        if (format is PixelFormat.Yuv420P10Le or PixelFormat.P010)
        {
            string expected = packed ? "R8G8_UNORM fallback (forced)" : "R16_UNORM";
            Require(path == expected, $"实际上传路径 {path} 与预期 {expected} 不符");
        }

        return $"max RGB |Δ|={CheckPixels(reference, actual, 2)} LSB, upload={path}";
    }

    private async Task<string> RoundTrip(bool linear)
    {
        _engine.ForcePacked10BitFallback = false;
        _engine.RenderOptions = Options;
        Submit(PixelFormat.Yuv420P);
        SetHooks(null);
        CapturedImage reference = await Capture(Width, Height);
        string sampling = linear
            ? "return HOOKED_texOff(0);"
            : "return HOOKED_tex((floor(HOOKED_pos * HOOKED_size) + vec2(0.5)) * HOOKED_pt);";
        SetHooks($"//!HOOK LUMA\n//!BIND HOOKED\n//!WIDTH HOOKED.w 2 *\n//!HEIGHT HOOKED.h 2 *\nvec4 hook(){{{sampling}}}");
        CapturedImage actual = await Capture(Width, Height);
        CheckHookExtents(640, 360, 0, 0);
        int difference = linear
            ? CheckPixels(reference, actual, 2, [1, 6, 1], [1, 6, 1])
            : CheckPixels(reference, actual, 2);
        return $"全幅 {Width * Height} 像素 / {Width * Height * 3} 通道，最大参考误差 {difference} LSB，LUMA 输出 640×360";
    }

    private async Task<string> Offset(bool main, bool align, ScalingFilter filter = ScalingFilter.CatmullRom)
    {
        _engine.ForcePacked10BitFallback = false;
        _engine.RenderOptions = Options with { ScalingFilter = filter };
        Submit(PixelFormat.Yuv420P, colored: true);
        SetHooks(null);
        CapturedImage reference = await Capture(Width, Height);
        string stage = main ? "MAIN" : "LUMA";
        string script = $"//!HOOK {stage}\n//!BIND HOOKED\n//!OFFSET 0.5 0\nvec4 hook(){{return HOOKED_texOff(vec2(0.5, 0));}}";
        if (align) script += "\n//!HOOK LUMA\n//!BIND HOOKED\n//!OFFSET ALIGN\nvec4 hook(){return HOOKED_texOff(0);}";
        SetHooks(script);
        CapturedImage actual = await Capture(Width, Height);
        CheckHookExtents(main ? 0u : 320u, main ? 0u : 180u, main ? 320u : 0u, main ? 180u : 0u);
        // 半像素线性位移与反相位的终级核做卷积，Catmull-Rom 的负瓣需要保留。
        int[] weights = main && filter == ScalingFilter.CatmullRom ? [-1, 8, 18, 8, -1] : [1, 2, 1];
        int worst = CheckPixels(reference, actual, 2, weights, [1], !main, true);
        return $"带色度边缘非对称帧，内部 RGB 最大参考误差 {worst} LSB";
    }

    private async Task<string> SideOffset()
    {
        _engine.RenderOptions = Options;
        Submit(PixelFormat.Yuv420P, colored: true);
        SetHooks(null);
        CapturedImage reference = await Capture(Width, Height);
        SetHooks("""
            //!HOOK LUMA
            //!BIND HOOKED
            //!SAVE CHECK_SIDE
            //!OFFSET 3 1
            vec4 hook(){return HOOKED_texOff(0);}

            //!HOOK LUMA
            //!BIND CHECK_SIDE
            vec4 hook(){return CHECK_SIDE_texOff(0);}
            """);
        CapturedImage actual = await Capture(Width, Height);
        CheckHookExtents(320, 180, 0, 0);
        return $"max RGB |Δ|={CheckPixels(reference, actual, 2)} LSB";
    }

    private async Task<string> CrossStage()
    {
        _engine.RenderOptions = Options with { ToneMappingEnabled = true };
        VideoFrameDescriptor frame = Submit(PixelFormat.Yuv420P, transfer: TransferFunction.Bt1886);
        Require(ColorPipelineMath.ComputeHdrToneMapParameters(frame, _engine.RenderOptions).NeedsPass, "Stage 4 测试前提不成立");
        SetHooks("""
            //!HOOK LUMA
            //!BIND HOOKED
            //!WHEN OUTPUT.w NATIVE.w / 1.5 > OUTPUT.h NATIVE.h / 1.5 > *
            //!WIDTH HOOKED.w 2 *
            //!HEIGHT HOOKED.h 2 *
            vec4 hook(){return HOOKED_texOff(0);}

            //!HOOK MAIN
            //!BIND MAIN LUMA
            //!SAVE MAIN
            //!WHEN OUTPUT.w NATIVE.w / 1.5 > OUTPUT.h NATIVE.h / 1.5 > *
            //!WIDTH LUMA.w
            //!HEIGHT LUMA.h
            vec4 hook(){
                ivec2 block = ivec2(floor(MAIN_pos * 2.0));
                float y = (0.16 + 0.48 * float(block.x) + 0.24 * float(block.y));
                return vec4(vec3(y + 0.01 * LUMA_texOff(0).r), 1.0);
            }

            //!HOOK MAIN
            //!BIND MAIN
            //!SAVE MAIN
            //!WHEN OUTPUT.w NATIVE.w / 1.5 > OUTPUT.h NATIVE.h / 1.5 > *
            vec4 hook(){return vec4(vec3(1.0) - MAIN_texOff(0).rgb, 1.0);}
            """);
        CapturedImage result = await Capture(640, 360);
        CheckHookExtents(640, 360, 640, 360);
        Require(_engine.LumaDeclaredPassCount == 1 && _engine.MainDeclaredPassCount == 2 &&
                _engine.LumaWhenPrunedPassCount == 0 && _engine.MainWhenPrunedPassCount == 0, "2× Pass 计数错误");
        int tl = Sample(result, 80, 45);
        int tr = Sample(result, 560, 45);
        int bl = Sample(result, 80, 315);
        int br = Sample(result, 560, 315);
        Require(tl - bl >= 20 && bl - tr >= 20 && tr - br >= 20, $"象限顺序或覆盖有误 {tl}/{tr}/{bl}/{br}");

        await Capture(320, 180);
        CheckHookExtents(0, 0, 0, 0);
        Require(_engine.LumaWhenPrunedPassCount == 1 && _engine.MainWhenPrunedPassCount == 2, "1× 未全部按 WHEN 剪除");
        return $"2× LUMA 1 / MAIN 2 Pass，Stage 4 启用，四象限亮度 {tl}/{tr}/{bl}/{br}；1× 剪除 LUMA 1 / MAIN 2";
    }

    private async Task<string> Aspect()
    {
        _engine.RenderOptions = Options;
        Submit(PixelFormat.Yuv420P);
        SetHooks("""
            //!HOOK MAIN
            //!BIND MAIN
            //!SAVE MAIN
            //!WIDTH MAIN.w 2 *
            vec4 hook(){return vec4(vec3(0.40 + 0.20 * MAIN_pos.x),1);}
            """);
        CapturedImage result = await Capture(640, 360);
        CheckHookExtents(0, 0, 640, 180);
        int min = Enumerable.Range(0, result.Width * result.Height).Min(i => (int)result.BgraPixels[i * 4]);
        int left = Sample(result, 30, 10);
        int right = Sample(result, 610, 350);
        Require(min > 90 && right - left >= 35, $"画面出现黑边或采样不完整 min={min}, left={left}, right={right}");
        return $"MAIN 640×180，Swapchain 640×360，全幅最低码值 {min}，跨幅亮度 {left}→{right}";
    }

    private async Task<string> SwitchInputs()
    {
        _engine.ForcePacked10BitFallback = false;
        _engine.RenderOptions = Options;
        SetHooks(Identity + "\n//!HOOK MAIN\n//!BIND MAIN\nvec4 hook(){return MAIN_texOff(0);}");
        Submit(PixelFormat.Nv12, bars: true);
        await Capture(320, 180);
        CheckHookExtents(320, 180, 320, 180);
        int before = _engine.HookGraphRebuildCount;
        Submit(PixelFormat.P010, bars: true);
        await Capture(320, 180);
        Require(_engine.HookGraphRebuildCount == before + 1 && _engine.Diagnostics.ActiveUploadPath == "R16_UNORM", "NV12→P010 未重建或实际上传路径错误");
        _engine.ForcePacked10BitFallback = true;
        await Capture(320, 180);
        Require(_engine.HookGraphRebuildCount == before + 2 && _engine.Diagnostics.ActiveUploadPath == "R8G8_UNORM fallback (forced)", "强制打包未重建");
        _engine.RenderOptions = Options with { DebandEnabled = true };
        await Capture(320, 180);
        CheckHookExtents(320, 180, 320, 180);
        Require(_engine.HookGraphRebuildCount == before + 3, "Deband 开关未重建");
        return "同一 shader 快照，三次配置变化各仅重建一次，均持续呈现";
    }

    private async Task<string> SteadyAllocations()
    {
        CheckHookExtents(320, 180, 320, 180);
        long presented = _engine.PresentedFrameCount;
        int before = _view.SteadyStateFrames;
        int goal = before + 80;
        for (int attempt = 0; attempt < 350 && _view.SteadyStateFrames < goal; attempt++)
            await Task.Delay(50);
        int observed = _view.SteadyStateFrames - before;
        long presentedDelta = _engine.PresentedFrameCount - presented;
        CheckHookExtents(320, 180, 320, 180);
        Require(observed >= 80 && presentedDelta >= 80 && _view.MaxAllocatedBytesSteadyState == 0,
                $"steadyFrames={observed}, presentedFrames={presentedDelta}, maxAlloc={_view.MaxAllocatedBytesSteadyState} B");
        return $"steadyFrames={observed}, presentedFrames={presentedDelta}, maxAlloc=0 B, 双阶段 hook 激活";
    }

    private async Task<string> Fallback()
    {
        _engine.ForcePacked10BitFallback = false;
        _engine.RenderOptions = Options;
        Submit(PixelFormat.Nv12, bars: true);
        SetHooks(SelfTestRunner.HookFallbackGoodScript);
        CapturedImage old = await Capture(320, 180);
        int before = _engine.HookGraphRebuildCount;
        SetHooks(SelfTestRunner.HookFallbackBrokenScript);
        CapturedImage retained = await Capture(320, 180);
        Require(_engine.HookGraphBuildFailed && _engine.IsLumaHookActive && _engine.HookGraphRebuildCount == before + 1, "A 未保留旧图或重复重建");
        Require(CheckPixels(old, retained, 0) == 0, "A 像素与旧效果不同");

        Submit(PixelFormat.P010, bars: true);
        CapturedImage fallback = await Capture(320, 180);
        Require(_engine.HookGraphBuildFailed && !_engine.IsLumaHookActive && _engine.HookGraphRebuildCount == before + 2, "B 未在源格式更换后回退");
        SetHooks(null);
        CapturedImage baseImage = await Capture(320, 180);
        Require(CheckPixels(baseImage, fallback, 0) == 0, "B 回退画面与无 hook 的 P010 基线不同");
        return "A：坏图编译失败，像素与旧效果相同；B：NV12→P010 后像素与无 hook 基线相同；两次各重建一次";
    }

    private VideoFrameDescriptor Submit(
        PixelFormat format, bool bars = false, bool colored = false, TransferFunction transfer = TransferFunction.Srgb)
    {
        var frame = new VideoFrameDescriptor(Width, Height, format, ColorMatrix.Bt709, ColorPrimaries.Bt709, transfer,
                                             bars ? ColorRange.Limited : ColorRange.Full);
        byte[] a = new byte[frame.GetCompactPlaneSize(0)];
        byte[] b = new byte[frame.GetCompactPlaneSize(1)];
        byte[] c = frame.PlaneCount == 3 ? new byte[frame.GetCompactPlaneSize(2)] : [];
        int ra = frame.GetPlaneRowBytes(0);
        int rb = frame.GetPlaneRowBytes(1);
        int rc = frame.PlaneCount == 3 ? frame.GetPlaneRowBytes(2) : 0;
        if (bars)
            SyntheticTestBench.GenerateSmpteBars(frame, a, ra, b, rb, c, rc);
        else
        {
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                    a[y * Width + x] = (byte)AsymmetricY(x, y);
            for (int y = 0; y < Height / 2; y++)
            {
                for (int x = 0; x < Width / 2; x++)
                {
                    int i = y * Width / 2 + x;
                    b[i] = (byte)(colored ? (x < 50 ? 116 : 140) : 128);
                    c[i] = (byte)(colored ? (y < 31 ? 119 : 137) : 128);
                }
            }
        }

        _engine.SubmitFrame(new VideoFrameData(frame, new VideoFramePlane(a, ra), new VideoFramePlane(b, rb),
                                              frame.PlaneCount == 3 ? new VideoFramePlane(c, rc) : default));
        return frame;
    }

    private async Task<string> PreAcquireFailure()
    {
        SetHooks(Identity);
        Submit(PixelFormat.Nv12, bars: true);
        await Capture(320, 180);
        CheckHookExtents(320, 180, 0, 0);

        _view.SetRenderPaused(true);
        string message = string.Empty;
        try
        {
            const int invalidWidth = 131072;
            var desc = new VideoFrameDescriptor(invalidWidth, 2, PixelFormat.Nv12, ColorMatrix.Bt709,
                                                ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Limited);
            byte[] y = new byte[desc.GetCompactPlaneSize(0)];
            byte[] uv = new byte[desc.GetCompactPlaneSize(1)];
            _engine.SubmitFrame(new VideoFrameData(desc, new VideoFramePlane(y, desc.GetPlaneRowBytes(0)),
                                                        new VideoFramePlane(uv, desc.GetPlaneRowBytes(1))));
            long prior = _engine.PresentedFrameCount;
            int rebuilds = _engine.HookGraphRebuildCount;
            try
            {
                _engine.RenderFrame();
            }
            catch (NotSupportedException error) when (error.Message.Contains("超过设备上限", StringComparison.Ordinal))
            {
                message = error.Message;
            }

            Require(message.Length > 0, "本应在上传器的图像尺寸校验失败");
            Require(_engine.PresentedFrameCount == prior && _engine.HookGraphRebuildCount == rebuilds, "失败帧推进了呈现或 hook 建图");
        }
        finally
        {
            Submit(PixelFormat.P010, bars: true);
            _view.SetRenderPaused(false);
        }

        await Capture(320, 180);
        CheckHookExtents(320, 180, 0, 0);
        return $"{message} 失败帧的呈现及 hook 重建增量均为 0，随后合法 P010 帧恢复呈现";
    }

    private static int AsymmetricY(int x, int y) => 64 + ((x * 13 + y * 19 + ((x / 23) + (y / 17) * 3) * 7) % 105);

    private void SetHooks(string? source) =>
        _view.SetHookShaders(source is null ? [] : [MpvHookParser.Parse("M5 acceptance", source)]);

    private async Task<CapturedImage> Capture(int width, int height)
    {
        _window.Width = width / _window.RenderScaling;
        _window.Height = height / _window.RenderScaling;

        long initial = _engine.PresentedFrameCount;
        for (int i = 0; i < 100; i++)
        {
            await Task.Delay(40);
            Require(_window.IsVisible, "M5 self-test window was closed");
            VkExtent2D extent = _engine.SwapchainExtent;
            if (extent.width != width || extent.height != height || _engine.PresentedFrameCount - initial < 6) continue;

            int actualWidth = (int)Math.Round(_view.Bounds.Width * _window.RenderScaling);
            int actualHeight = (int)Math.Round(_view.Bounds.Height * _window.RenderScaling);
            Require(actualWidth == width && actualHeight == height, $"VideoView {actualWidth}×{actualHeight} != {width}×{height}");
            var origin = _view.PointToScreen(new Point(0, 0));
            CapturedImage image = CaptureVisibleRegion(origin, width, height);
            await Task.Delay(40);
            CapturedImage duplicate = CaptureVisibleRegion(origin, width, height);
            CheckPixels(image, duplicate, 0);
            return image;
        }

        VkExtent2D actualExtent = _engine.SwapchainExtent;
        throw new InvalidOperationException(
            $"expected={width}x{height}, swapchain={actualExtent.width}x{actualExtent.height}, layout={_view.Bounds}, scaling={_window.RenderScaling}, " +
            $"presentedDelta={_engine.PresentedFrameCount - initial}, error={_engine.Diagnostics.LastError}");
    }

    private CapturedImage CaptureVisibleRegion(PixelPoint origin, int width, int height)
    {
        nint window = _window.TryGetPlatformHandle()?.Handle ?? 0;
        Require(window != 0, "M5 self-test window has no HWND");
        const int rootWindow = 2;
        Span<ScreenPoint> points =
        [
            new(origin.X + 2, origin.Y + 2),
            new(origin.X + width - 3, origin.Y + 2),
            new(origin.X + 2, origin.Y + height - 3),
            new(origin.X + width - 3, origin.Y + height - 3),
            new(origin.X + width / 2, origin.Y + height / 2),
        ];
        foreach (ScreenPoint point in points)
        {
            nint hit = WindowFromPoint(point);
            Require(hit != 0 && GetAncestor(hit, rootWindow) == window,
                    $"M5 capture does not belong to the test window at ({point.X}, {point.Y})");
        }

        return ScreenCapture.CaptureRegion(origin.X, origin.Y, width, height);
    }

    private void CheckHookExtents(uint lw, uint lh, uint mw, uint mh)
    {
        VkExtent2D luma = _engine.LumaOutputExtent;
        VkExtent2D main = _engine.MainOutputExtent;
        Require(luma.width == lw && luma.height == lh && main.width == mw && main.height == mh &&
                _engine.IsLumaHookActive == (lw > 0) && _engine.IsMainHookActive == (mw > 0),
                $"实际 LUMA {luma.width}×{luma.height} MAIN {main.width}×{main.height}");
        Require(_engine.HookDiagnostics.Count == 0 && !_engine.HookGraphBuildFailed,
                string.Join(" | ", _engine.HookDiagnostics.Select(d => d.Message)));
    }

    private static int CheckPixels(
        CapturedImage reference, CapturedImage actual, int tolerance,
        int[]? horizontal = null, int[]? vertical = null, bool lumaOnly = false, bool interior = false)
    {
        Require(reference.Width == actual.Width && reference.Height == actual.Height, "对照截图尺寸不同");
        horizontal ??= [1];
        vertical ??= [1];
        int denominator = horizontal.Sum() * vertical.Sum();
        int width = actual.Width;
        int height = actual.Height;
        int margin = interior ? 2 : 0;
        int worst = 0;
        int bad = 0;
        for (int y = margin; y < height - margin; y++)
            for (int x = margin; x < width - margin; x++)
                for (int channel = 0; channel < 3; channel++)
                {
                    int index = (y * width + x) * 4 + channel;
                    int weighted = 0;
                    for (int j = 0; j < vertical.Length; j++)
                        for (int i = 0; i < horizontal.Length; i++)
                        {
                            int xx = Math.Clamp(x + i - horizontal.Length / 2, 0, width - 1);
                            int yy = Math.Clamp(y + j - vertical.Length / 2, 0, height - 1);
                            int sample = lumaOnly ? AsymmetricY(xx, yy) : reference.BgraPixels[(yy * width + xx) * 4 + channel];
                            weighted += sample * horizontal[i] * vertical[j];
                        }

                    int expected = (weighted + denominator / 2) / denominator;
                    if (lumaOnly) expected += reference.BgraPixels[index] - AsymmetricY(x, y);
                    int difference = Math.Abs(actual.BgraPixels[index] - expected);
                    worst = Math.Max(worst, difference);
                    if (difference > tolerance) bad++;
                }

        Require(bad == 0, $"max RGB |Δ|={worst} LSB，{bad} 个通道超出 {tolerance} LSB");
        return worst;
    }

    private static int Sample(CapturedImage image, int x, int y) => image.BgraPixels[(y * image.Width + x) * 4];

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ScreenPoint(int X, int Y);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint WindowFromPoint(ScreenPoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetAncestor(nint window, int flags);
}
