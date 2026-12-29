#if M85_ACCEPTANCE
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Banned.Video.Avalonia.Models;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Services;
using Java.Nio;
using System;
using System.IO;
using System.Threading.Tasks;
using Color = Avalonia.Media.Color;
using ColorMatrix = Banned.Video.Core.Models.ColorMatrix;
using Environment = System.Environment;
using PixelFormat = Banned.Video.Core.Models.PixelFormat;
using Rect = Android.Graphics.Rect;

namespace Banned.Video.Sandbox.Android.Presentation.Controls;

/// <summary>
///     <para>在相同渲染配置下依次用共享直采和回读渲染合成测试图并保存原始 RGBA8 像素。</para>
///     <para>Renders synthetic test charts via both shared direct sampling and readback under identical options and saves raw RGBA8 pixels.</para>
/// </summary>
internal sealed class SynthComparePage : Border
{
    private const string LogTag = "BannedM8";
    private const int ChartWidth = 1280;
    private const int ChartHeight = 720;

    private readonly record struct SceneSpec(
        string Name,
        VideoFrameDescriptor Descriptor,
        VideoRenderOptions Options,
        SceneKind Kind);

    private enum SceneKind
    {
        Smpte,
        DarkGradient,
        PqStep
    }

    private readonly ContentControl _host = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private bool _started;

    /// <summary>
    ///     <para>创建居中呈现合成测试图的验收页面。</para>
    ///     <para>Creates the acceptance page displaying centered synthetic test charts.</para>
    /// </summary>
    internal SynthComparePage()
    {
        Background = new SolidColorBrush(Color.FromRgb(0, 0, 0));
        Child = _host;
        Loaded += OnLoaded;
    }

    /// <summary>
    ///     <para>布局就绪后启动顺序对比任务。</para>
    ///     <para>Starts the sequential comparison once layout is ready.</para>
    /// </summary>
    private void OnLoaded(object? sender, EventArgs e)
    {
        if (_started) return;
        _started = true;
        Loaded -= OnLoaded;
        _ = RunAllAsync();
    }

    /// <summary>
    ///     <para>逐场景运行共享和回读两种路径并落盘二进制 RGBA8 文件。</para>
    ///     <para>Runs both shared and readback paths for every scene and writes binary RGBA8 files.</para>
    /// </summary>
    private async Task RunAllAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this) ?? throw new InvalidOperationException("No TopLevel");
        void ApplyHostSize()
        {
            double s = topLevel.RenderScaling;
            _host.Width = ChartWidth / s;
            _host.Height = ChartHeight / s;
        }
        EventHandler onScaling = (_, _) => ApplyHostSize();
        topLevel.ScalingChanged += onScaling;
        try
        {
            double expectedDensity = global::Android.App.Application.Context.Resources?.DisplayMetrics?.Density ?? 1.0;
            for (int wait = 0; wait < 20 && Math.Abs(topLevel.RenderScaling - expectedDensity) > 0.05; wait++)
                await Task.Delay(50);
            ApplyHostSize();
            await Task.Delay(200);
            double scale = topLevel.RenderScaling;

            var scenes = new SceneSpec[]
            {
                new("smpte_yuv420p",
                    new VideoFrameDescriptor(ChartWidth, ChartHeight, PixelFormat.Yuv420P, ColorMatrix.Bt709,
                                             ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Limited),
                    new VideoRenderOptions { ToneMappingEnabled = false, DebandEnabled = false, DitherEnabled = true },
                    SceneKind.Smpte),
                new("smpte_nv12",
                    new VideoFrameDescriptor(ChartWidth, ChartHeight, PixelFormat.Nv12, ColorMatrix.Bt709,
                                             ColorPrimaries.Bt709, TransferFunction.Srgb, ColorRange.Limited),
                    new VideoRenderOptions { ToneMappingEnabled = false, DebandEnabled = false, DitherEnabled = true },
                    SceneKind.Smpte),
                new("dark_p010",
                    SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.P010, TransferFunction.Srgb, ChartWidth, ChartHeight),
                    new VideoRenderOptions { ToneMappingEnabled = false, DebandEnabled = true, DebandIterations = 2,
                                             DebandThreshold = 0.016f, DebandRange = 16f, DitherEnabled = true },
                    SceneKind.DarkGradient),
                new("dark_yuv420p10le",
                    SyntheticTestBench.CreateDarkGradientChartDescriptor(PixelFormat.Yuv420P10Le, TransferFunction.Srgb, ChartWidth, ChartHeight),
                    new VideoRenderOptions { ToneMappingEnabled = false, DebandEnabled = true, DebandIterations = 2,
                                             DebandThreshold = 0.016f, DebandRange = 16f, DitherEnabled = true },
                    SceneKind.DarkGradient),
                new("pq_p010",
                    SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.P010, ChartWidth, ChartHeight),
                    new VideoRenderOptions { ToneMappingEnabled = true, PeakNits = 10000f, TargetNits = 203f,
                                             TargetTransfer = TransferFunction.Srgb, DebandEnabled = false, DitherEnabled = true },
                    SceneKind.PqStep),
                new("pq_yuv420p10le",
                    SyntheticTestBench.CreatePqStepChartDescriptor(PixelFormat.Yuv420P10Le, ChartWidth, ChartHeight),
                    new VideoRenderOptions { ToneMappingEnabled = true, PeakNits = 10000f, TargetNits = 203f,
                                             TargetTransfer = TransferFunction.Srgb, DebandEnabled = false, DitherEnabled = true },
                    SceneKind.PqStep)
            };

            string dir = global::Android.App.Application.Context.GetExternalFilesDir(null)!.AbsolutePath;
            foreach (var old in Directory.GetFiles(dir, "synth-*.rgba")) File.Delete(old);
            Log.Info(LogTag, $"SYNTH_START scale={scale:F3} dir={dir}");

            foreach (var scene in scenes)
            {
                await CaptureAsync(scene, shared: true, topLevel, dir);
                await CaptureAsync(scene, shared: false, topLevel, dir);
            }
            Log.Info(LogTag, "SYNTH_DONE ok=true");
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, $"SYNTH_DONE ok=false error={ex}");
        }
        finally
        {
            topLevel.ScalingChanged -= onScaling;
        }
    }

    /// <summary>
    ///     <para>渲染单个场景并等待稳定出帧后采集原始 RGBA8。</para>
    ///     <para>Renders one scene, waits for settled frames and captures raw RGBA8 pixels.</para>
    /// </summary>
    private async Task CaptureAsync(SceneSpec scene, bool shared, TopLevel topLevel, string dir)
    {
        string mode = shared ? "shared" : "readback";
        var expected = shared ? VideoPresentationPath.GpuShared : VideoPresentationPath.CpuReadback;
        var view = new VideoView
        {
            ForceCompatibility = !shared,
            EnableAndroidSharedTexture = shared,
            UseAndroidLegacyComposition = false,
            AndroidDiagnosticCallback = static message => Log.Info(LogTag, message)
        };
        var engine = new VulkanRenderEngine();
        try
        {
            engine.Initialize();
            engine.RenderOptions = scene.Options;
            SubmitScene(engine, scene);
            _host.Content = view;
            view.Engine = engine;

            long start = Environment.TickCount64;
            VideoPresentationDiagnostics diag = default;
            while (Environment.TickCount64 - start < 15000)
            {
                await Task.Delay(50);
                diag = view.PresentationDiagnostics;
                if (diag.Path == expected && diag.FramesDelivered >= 8 && diag.PixelWidth == ChartWidth && diag.PixelHeight == ChartHeight)
                    break;
            }
            if (diag.Path != expected || diag.FramesDelivered < 8 || diag.PixelWidth != ChartWidth || diag.PixelHeight != ChartHeight)
                throw new InvalidOperationException($"{scene.Name}/{mode} not ready: path={diag.Path} frames={diag.FramesDelivered} size={diag.PixelWidth}x{diag.PixelHeight} fallback={diag.FallbackReason} err={diag.Error}");
            if (shared && diag.ReadbackBytes != 0)
                throw new InvalidOperationException($"{scene.Name}/shared unexpected readback={diag.ReadbackBytes}");

            // 等待合成器将最近一帧提交至 SurfaceView。
            await Task.Delay(250);
            var surface = FindSurface(PlaybackActivity.CurrentRoot) ?? throw new InvalidOperationException("SurfaceView unavailable");
            double scale = topLevel.RenderScaling;
            var origin = view.TranslatePoint(default, topLevel) ?? new global::Avalonia.Point(0, 0);
            int x = (int)Math.Round(origin.X * scale);
            int y = (int)Math.Round(origin.Y * scale);
            if (x < 0 || y < 0 || x + ChartWidth > surface.Width || y + ChartHeight > surface.Height)
            {
                x = (surface.Width - ChartWidth) / 2;
                y = (surface.Height - ChartHeight) / 2;
            }

            string file = System.IO.Path.Combine(dir, $"synth-{scene.Name}-{mode}.rgba");
            await CopySurfaceRgbaAsync(surface, x, y, ChartWidth, ChartHeight, file);
            Log.Info(LogTag, $"SYNTH_CAPTURE scene={scene.Name} mode={mode} path={diag.Path} size={diag.PixelWidth}x{diag.PixelHeight} " +
                             $"origin={x},{y} surface={surface.Width}x{surface.Height} frames={diag.FramesDelivered} " +
                             $"bytes={diag.ReadbackBytes} fallbacks={view.AndroidFallbacks} file={file}");
        }
        finally
        {
            await view.DetachEngineAsync();
            _host.Content = null;
            await Task.Run(engine.Dispose);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
        }
    }

    /// <summary>
    ///     <para>生成并提交指定合成场景的帧缓冲。</para>
    ///     <para>Generates and submits plane buffers for the specified synthetic scene.</para>
    /// </summary>
    private static void SubmitScene(VulkanRenderEngine engine, SceneSpec scene)
    {
        var d = scene.Descriptor;
        int stride0 = d.GetPlaneRowBytes(0);
        int stride1 = d.GetPlaneRowBytes(1);
        int stride2 = d.PlaneCount == 3 ? d.GetPlaneRowBytes(2) : 0;
        var p0 = new byte[stride0 * d.GetPlaneHeight(0)];
        var p1 = new byte[stride1 * d.GetPlaneHeight(1)];
        var p2 = d.PlaneCount == 3 ? new byte[stride2 * d.GetPlaneHeight(2)] : Array.Empty<byte>();
        switch (scene.Kind)
        {
            case SceneKind.Smpte:
                SyntheticTestBench.GenerateSmpteBars(d, p0, stride0, p1, stride1, p2, stride2);
                break;
            case SceneKind.DarkGradient:
                SyntheticTestBench.GenerateDarkGradientChart(d, p0, stride0, p1, stride1, p2, stride2);
                break;
            case SceneKind.PqStep:
                SyntheticTestBench.GeneratePqStepChart(d, p0, stride0, p1, stride1, p2, stride2);
                break;
        }

        var frame = new VideoFrameData(d,
                                       new VideoFramePlane(p0, stride0),
                                       new VideoFramePlane(p1, stride1),
                                       d.PlaneCount == 3 ? new VideoFramePlane(p2, stride2) : default);
        engine.SubmitFrame(frame);
    }

    /// <summary>
    ///     <para>通过 <see cref="PixelCopy" /> 截取指定矩形并写入原始 RGBA8 文件。</para>
    ///     <para>Copies the requested rectangle via <see cref="PixelCopy" /> into a raw RGBA8 file.</para>
    /// </summary>
    private static async Task CopySurfaceRgbaAsync(SurfaceView surface, int x, int y, int width, int height, string file)
    {
        using var bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new CopyListener(tcs);
        using var handler = new Handler(Looper.MainLooper!);
        using var region = new Rect(x, y, x + width, y + height);
        PixelCopy.Request(surface, region, bitmap, listener, handler);
        int result = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (result != 0) throw new InvalidOperationException($"PixelCopy failed code={result}");

        int byteCount = width * height * 4;
        var data = new byte[byteCount];
        using var buffer = ByteBuffer.AllocateDirect(byteCount)!;
        bitmap.CopyPixelsToBuffer(buffer);
        buffer.Rewind();
        buffer.Get(data);
        File.WriteAllBytes(file, data);
    }

    /// <summary>
    ///     <para>递归查找当前活动视图树中的绘制表面。</para>
    ///     <para>Recursively finds the drawing surface inside the current activity view tree.</para>
    /// </summary>
    private static SurfaceView? FindSurface(View? view)
    {
        if (view is SurfaceView surface) return surface;
        if (view is ViewGroup group)
            for (int i = 0; i < group.ChildCount; i++)
                if (FindSurface(group.GetChildAt(i)) is { } found) return found;
        return null;
    }

    /// <summary>
    ///     <para>将异步 <see cref="PixelCopy" /> 回调桥接为任务结果。</para>
    ///     <para>Bridges the asynchronous <see cref="PixelCopy" /> callback to a task result.</para>
    /// </summary>
    private sealed class CopyListener(TaskCompletionSource<int> tcs) : Java.Lang.Object, PixelCopy.IOnPixelCopyFinishedListener
    {
        /// <inheritdoc />
        public void OnPixelCopyFinished(int copyResult) => tcs.TrySetResult(copyResult);
    }
}
#endif
