#if ANDROID_EGL_PROBE
using Android.Util;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Sandbox.Android.Services;
using Banned.Video.Vulkan.Services;
using System;
using System.IO;
using Build = Android.OS.Build;

namespace Banned.Video.Sandbox.Android.Presentation.Controls;

/// <summary>
///     <para>先验证 EGL 与触摸，再依次验证小尺寸和全屏单槽。</para>
///     <para>Checks EGL and touch before small and full-size single-slot probes.</para>
/// </summary>
internal sealed class AndroidProbePage : Grid
{
    private const string LogTag = "BannedM85";
    private const string Gl = "GL";
    private const string Small = "Small";
    private const string Reference = "Reference";
    private const string Full = "Full";
    private readonly TextBlock _label = new() { Foreground = Brushes.White, FontSize = 20 };
    private readonly Border _host = new();
    private readonly DispatcherTimer _timeout = new() { Interval = TimeSpan.FromSeconds(90) };
    private string? _stage;
    private ProbeRun? _run;
    private bool _sizeVerified;
    private int _warmFd;
    private int _lastFd;
    private int _increases;
    private int _samples;

    /// <summary>
    ///     <para>在渲染区域中心叠加半透明触摸目标。</para>
    ///     <para>Overlays a translucent touch target at the center of the render area.</para>
    /// </summary>
    internal AndroidProbePage()
    {
        var target = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(30, 20),
            CornerRadius = new CornerRadius(12),
            Child = _label,
        };
        target.PointerPressed += (_, e) =>
        {
            if (_stage != Gl) return;
            Log.Info(LogTag, $"TOUCH type={e.Pointer.Type} position={e.GetPosition(this)}");
            _label.Text = "Touch received";
            Observe(Gl, "TOUCH");
        };
        Children.Add(_host);
        Children.Add(target);
        _timeout.Tick += (_, _) => Stop($"ERROR timeout stage={_stage}");
        Loaded += (_, _) =>
        {
            Log.Info(LogTag, $"START model={Build.Model} api={Build.VERSION.SdkInt} page={Environment.SystemPageSize} mode=EglOnly");
#if ANDROID_SKIA_PROBE
            Start(Small);
#else
            Start(Gl);
#endif
        };
        DetachedFromVisualTree += (_, _) => Stop("DETACHED");
    }

    /// <summary>
    ///     <para>初始化本轮引擎，构造成功后交给控件释放。</para>
    ///     <para>Initializes the engine and transfers disposal to the constructed control.</para>
    /// </summary>
    private void Start(string stage)
    {
        var run = new ProbeRun(stage != Gl);
        _run = run;
        _stage = stage;
        _sizeVerified = false;
        _warmFd = _lastFd = _increases = _samples = 0;
        _timeout.Stop();
        _timeout.Start();
        _label.Text = stage == Gl ? "Tap here to test AHB" : $"AHB · {stage}";
        VulkanRenderEngine? engine = null;
        try
        {
            Log.Info(LogTag, $"BEGIN stage={stage} fd={CountDescriptors()}");
            if (stage != Gl)
            {
                engine = new VulkanRenderEngine();
                engine.Initialize();
            }

#if ANDROID_SKIA_PROBE
            var probe = new AndroidSkiaProbe(engine!, message =>
#else
            var probe = new AndroidSharedTextureProbe(engine, message =>
#endif
            {
                Log.Info(LogTag, $"{message} stage={stage}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (run == _run) Observe(stage, message);
                });
            });
            engine = null;
            if (stage is Small or Reference)
            {
                double scale = TopLevel.GetTopLevel(this)!.RenderScaling;
                probe.Width = (stage == Small ? 640 : 3008) / scale;
                probe.Height = (stage == Small ? 360 : 1743) / scale;
            }
            _host.Child = probe;
        }
        catch (Exception ex)
        {
            Stop($"ERROR start stage={stage} {ex}");
            engine?.Dispose();
        }
    }

    /// <summary>
    ///     <para>控件完成后分离，等待生产端排空再开始下一轮。</para>
    ///     <para>Detaches on completion and waits for producer drain before advancing.</para>
    /// </summary>
    private void Observe(string stage, string message)
    {
        if (_run is null) return;
        if (message.StartsWith("FBO ", StringComparison.Ordinal))
        {
            double scale = TopLevel.GetTopLevel(this)!.RenderScaling;
            string expected = stage switch
            {
                Small => "640x360",
                Reference => "3008x1743",
                _ => $"{Math.Round(Bounds.Width * scale)}x{Math.Round(Bounds.Height * scale)}"
            };
            _sizeVerified = message.EndsWith($" pixels={expected}", StringComparison.Ordinal);
            if (!_sizeVerified)
            {
                Stop($"ERROR stage={stage} expected={expected} {message}");
                return;
            }
        }
        if (message.StartsWith("CHECKPOINT ", StringComparison.Ordinal))
        {
            int fd = CountDescriptors();
            Log.Info(LogTag, $"FD stage={stage} sample={++_samples} count={fd}");
            if (_samples == 1) _warmFd = fd;
            else _increases = fd > _lastFd ? _increases + 1 : 0;
            _lastFd = fd;
            // 进程还包含宿主临时描述符，同时检查连续上升及累计偏移。
            if (fd < 0 || _increases >= 4 || fd > _warmFd + 8)
            {
                Stop($"ERROR FD stage={stage} warm={_warmFd} current={fd}");
                return;
            }
        }
        if (message.StartsWith("AHB_DONE", StringComparison.Ordinal) && (!_sizeVerified || _samples != 6))
        {
            Stop($"ERROR incomplete measurements stage={stage}");
            return;
        }
        bool advance = _run.Observe(message, out bool detach);
        if (message.StartsWith("ERROR", StringComparison.Ordinal))
        {
            Stop(message);
            return;
        }

        if (detach)
        {
            Log.Info(LogTag, $"END stage={stage} fd={CountDescriptors()}");
            _host.Child = null;
        }
        else if (message.StartsWith("DRAINED", StringComparison.Ordinal))
        {
            int fd = CountDescriptors();
            Log.Info(LogTag, $"AFTER_DRAIN stage={stage} fd={fd}");
            if (fd < 0 || fd > _warmFd + 8)
            {
                Stop($"ERROR drain FD stage={stage} warm={_warmFd} current={fd}");
                return;
            }
            if (!advance) Stop($"ERROR premature drain stage={stage}");
        }
        else if (message.StartsWith("GL_DONE", StringComparison.Ordinal))
            _label.Text = "GL done · tap to test AHB";

        if (!advance) return;
        if (stage == Full) Stop("PROBE_DONE");
        else Start(stage switch { Gl => Small, Small => Reference, _ => Full });
    }

    /// <summary>
    ///     <para>终止本次探测，忽略迟到的回调。</para>
    ///     <para>Ends this run and ignores late callbacks.</para>
    /// </summary>
    private void Stop(string result)
    {
        _stage = null;
        _run = null;
        _timeout.Stop();
        _host.Child = null;
        _label.Text = result;
        Log.Info(LogTag, result);
    }

    /// <summary>
    ///     <para>采样进程描述符数量，无法访问时返回负值。</para>
    ///     <para>Samples process descriptors, returning a negative count if unavailable.</para>
    /// </summary>
    private static int CountDescriptors()
    {
        try
        {
            return Directory.GetFileSystemEntries("/proc/self/fd").Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(LogTag, ex.Message);
            return -1;
        }
    }
}
#endif
