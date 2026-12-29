using Android.Util;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Banned.Video.Sandbox.Android.Services;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Banned.Video.Sandbox.Android.Presentation.Controls;

internal sealed partial class PlaybackPage
{
    private readonly PlaybackRun _run;
    private readonly DispatcherTimer _animation = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly TextBlock _caption = new() { Foreground = Brushes.White, FontSize = 18 };
    private DeliverySeries _series = new();
    private bool _paused;
    private bool _holding;
    private int _updates;
    private long _sharedDelivered;
    private long _bitmapDelivered;
    private long _initialVk;
    private long _initialGl;
    private long _initialFallbacks;
    private long _initialSkipped;
    private long _initialBytes;
    private TopLevel? _scaledTopLevel;

    /// <summary>
    ///     <para>叠加字幕、独立运动文字和可触摸的半透明控制栏。</para>
    ///     <para>Overlays subtitles, independently moving text and a translucent touch bar.</para>
    /// </summary>
    private Grid CreateOverlay()
    {
        var offset = new TranslateTransform();
        var ticker = new TextBlock
        {
            Text = "Banned.Video   •   1080p30",
            Foreground = Brushes.Aquamarine,
            FontSize = 22,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 60, 0, 0),
            RenderTransform = offset
        };
        var bar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(170, 15, 21, 33)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(50, 16),
            Margin = new Thickness(0, 0, 0, 32),
            Child = _caption
        };
        bar.PointerPressed += (_, e) =>
        {
            if (_session is null || _stop is not { Task.IsCompleted: false }) return;
            e.Handled = true;
            if (_holding)
            {
                _stop.TrySetResult("Release");
                return;
            }

            _paused = !_paused;
            if (_paused)
            {
                _session.Core.Suspend();
                _clock.Stop();
            }
            else
            {
                _session.Core.Resume();
                _clock.Start();
            }
            _caption.Text = _paused ? "Resume" : "Pause";
            Log.Info(LogTag, $"Touch type={e.Pointer.Type} paused={_paused} frame={_last} updates={_updates}");
        };
        var layer = new Grid
        {
            ClipToBounds = true,
            Children =
            {
                _view, ticker,
                new TextBlock
                {
                    Text = "A quiet moment in motion",
                    Foreground = Brushes.White,
                    Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)),
                    FontSize = 22,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 110)
                },
                bar
            }
        };
        _animation.Tick += (_, _) =>
        {
            double span = layer.Bounds.Width + ticker.Bounds.Width;
            if (span > 0) offset.X = layer.Bounds.Width - (++_updates * 3.0 % span);
        };
        return layer;
    }

    /// <summary>
    ///     <para>按物理像素固定对照尺寸，记录合成器实际提供的句柄类型。</para>
    ///     <para>Sets physical comparison dimensions and records handles advertised by the compositor.</para>
    /// </summary>
    private async Task PrepareRunAsync()
    {
        _series = new DeliverySeries();
        _updates = 0;
        _paused = _holding = false;
        _caption.Text = "Pause";
        _sharedDelivered = _bitmapDelivered = 0;
        _initialVk = _view.AndroidVulkanSubmissions;
        _initialGl = _view.AndroidGlSubmissions;
        _initialFallbacks = _view.AndroidFallbacks;
        _initialSkipped = _view.SharedFramesSkipped;
        _initialBytes = _view.PresentationDiagnostics.ReadbackBytes;
        _view.AndroidFailAfterFrames = _run.FailAfter < 0 || _run.FailAfter > long.MaxValue - _initialGl
            ? -1 : _initialGl + _run.FailAfter;
        if (_run.Width > 0)
        {
            var topLevel = TopLevel.GetTopLevel(this)!;
            if (!ReferenceEquals(_scaledTopLevel, topLevel))
            {
                if (_scaledTopLevel is not null) _scaledTopLevel.ScalingChanged -= OnRunScalingChanged;
                _scaledTopLevel = topLevel;
                _scaledTopLevel.ScalingChanged += OnRunScalingChanged;
            }
            ApplyRunSize(topLevel);
        }

        string backend = _run.Group == 'A' ? "Unknown" : "EglRequestedUnconfirmed";
        if (_run.Group == 'A' && ElementComposition.GetElementVisual(_view)?.Compositor is { } compositor)
        {
            try
            {
                var interop = await compositor.TryGetCompositionGpuInterop().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                if (interop is not null)
                {
                    var handles = interop.SupportedImageHandleTypes;
                    if (handles.Contains(KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaquePosixFileDescriptor))
                        backend = "Vulkan";
                    Log.Info(LogTag, $"Handles={string.Join(',', handles)}");
                }
            }
            catch (Exception error)
            {
                Log.Warn(LogTag, $"Backend probe failed {error.Message}");
            }
        }
        Log.Info(LogTag, $"Config {_run} ui={backend} fd={CountDescriptors()}");
    }

    /// <summary>
    ///     <para>按会话记录应用交付与各阶段提交，排除重复 UI 刷新。</para>
    ///     <para>Logs application deliveries and stage submissions per session, excluding UI redraws.</para>
    /// </summary>
    private void ReportPresentation(string stage)
    {
        var d = _view.PresentationDiagnostics;
        long delivered = _sharedDelivered + _bitmapDelivered;
        double fps = _clock.ElapsedTicks > 0 ? delivered / _clock.Elapsed.TotalSeconds : 0;
        Log.Info(LogTag, $"Comparison group={_run.Group} session={_session?.SessionId} pixels={d.PixelWidth}x{d.PixelHeight} " +
                         $"generation={d.Generation} handle={d.HandleKind} sync={d.SyncKind} vkShared={_view.AndroidVulkanSubmissions - _initialVk} " +
                         $"gl={_view.AndroidGlSubmissions - _initialGl} shared={_sharedDelivered} bitmap={_bitmapDelivered} " +
                         $"bytes={d.ReadbackBytes - _initialBytes} fallbacks={_view.AndroidFallbacks - _initialFallbacks} " +
                         $"sharedSkips={_view.SharedFramesSkipped - _initialSkipped} steady={_view.SteadyStateFrames} " +
                         $"maxEngineBytes={_view.MaxAllocatedBytesSteadyState} adapter={d.AdapterName} " +
                         $"fps={fps:F3} uiTicks={_updates} fd={CountDescriptors()} rss={Environment.WorkingSet} " +
                         $"fallback={d.FallbackReason} error={d.Error}");
        if (stage == "Progress") return;
        var stats = _series.Summarize();
        Log.Info(LogTag, $"IntervalsMs session={_session?.SessionId} p50={stats.P50:F2} p95={stats.P95:F2} " +
                         $"p99={stats.P99:F2} maxGap={stats.Gap}");
    }

    /// <summary>
    ///     <para>按当前物理缩放比例保持目标物理像素尺寸不变。</para>
    ///     <para>Keeps the target physical pixel size stable across render scaling updates.</para>
    /// </summary>
    private void ApplyRunSize(TopLevel topLevel)
    {
        if (_run.Width <= 0 || Child is null) return;
        double scale = topLevel.RenderScaling;
        Child.Width = _run.Width / scale;
        Child.Height = _run.Height / scale;
        Child.HorizontalAlignment = HorizontalAlignment.Center;
        Child.VerticalAlignment = VerticalAlignment.Center;
    }

    private void OnRunScalingChanged(object? sender, EventArgs e)
    {
        if (sender is TopLevel topLevel) ApplyRunSize(topLevel);
    }

    /// <summary>
    ///     <para>进程描述符不可见时返回负值。</para>
    ///     <para>Returns a negative count if process descriptors are unavailable.</para>
    /// </summary>
    private static int CountDescriptors()
    {
        try
        {
            return Directory.GetFileSystemEntries("/proc/self/fd").Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }
}
