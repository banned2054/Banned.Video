using Avalonia.Controls;
using Banned.Video.Consumer.Utils;
using Banned.Video.Sandbox.Presentation.Controls;
using Banned.Video.Vulkan.Services;

namespace Banned.Video.Consumer.Presentation.Controls;

/// <summary>
///     <para>独立消费者的动态合成、输入和解码验收。</para>
///     <para>Dynamic composition, input and decoding checks in the independent consumer.</para>
/// </summary>
internal sealed class ConsumerPage : Grid
{
    private readonly CompositionScene _scene = new();
    private readonly ConsumerSession _session = new();
#if ANDROID
    private static int _nextPage;
    private readonly int _page = Interlocked.Increment(ref _nextPage);
    private readonly TextBlock _status = new()
    {
        Margin = new global::Avalonia.Thickness(8, 36, 8, 0),
        IsHitTestVisible = false,
        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
        Foreground = global::Avalonia.Media.Brushes.White
    };
    private int _run;
    private bool _autoClick;
#endif

    /// <summary>
    ///     <para>在移动设备上按页面的可视树生命周期启动并排空测试。</para>
    ///     <para>Starts and drains the mobile test with the page's visual tree lifetime.</para>
    /// </summary>
    internal ConsumerPage()
    {
        Children.Add(_scene);
#if ANDROID
        Children.Add(_status);
        _scene.SwitchButton.Click += (_, _) =>
        {
            if (!_autoClick) Log($"Run={_run} InputClick Clicks={_scene.ClickCount} Frame={_scene.FrameNumber}");
        };
        AttachedToVisualTree += (_, _) =>
        {
            Log("Attach");
            if (_session.UpdateActivity(attached: true)) StartMobile();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Log("Detach");
            _session.UpdateActivity(attached: false);
        };
#endif
    }

    /// <summary>
    ///     <para>停止提交，允许控件异步释放消费者。</para>
    ///     <para>Stops submissions so the view can drain its consumers asynchronously.</para>
    /// </summary>
    internal void Cancel() => _session.Cancel();

#if ANDROID
    /// <summary>
    ///     <para>用页面编号关联同一 Activity 的所有生命周期记录。</para>
    ///     <para>Correlates lifecycle records for an activity using its page number.</para>
    /// </summary>
    internal void Log(string line) => Android.Util.Log.Info("VideoConsumer", $"Page={_page} {line}");

    /// <summary>
    ///     <para>处理不伴随可视树变更的前后台切换。</para>
    ///     <para>Handles foreground changes without requiring visual tree changes.</para>
    /// </summary>
    internal void SetResumed(bool resumed)
    {
        Log(resumed ? "Resume" : "Pause");
        if (_session.UpdateActivity(foreground: resumed)) StartMobile();
    }

    /// <summary>
    ///     <para>每次恢复都重新验收，旧任务排空时保留其原始编号。</para>
    ///     <para>Rechecks on each resume and keeps the original run ID for late drains.</para>
    /// </summary>
    private async void StartMobile()
    {
        int run = ++_run;
        _status.Text = "Checking…";
        Action<string> log = line => Log($"Run={run} {line}");
        Action<bool> report = passed => _status.Text = passed ? "PASS" : "FAIL • VideoConsumer";
        log("Start");
        await _session.RunAsync(token => VerifyAsync(log, token, report), log, report);
    }
#else
    /// <summary>
    ///     <para>桌面入口将退出时机交给跟踪排空的会话。</para>
    ///     <para>Lets the session tracking the drain determine when the desktop host shuts down.</para>
    /// </summary>
    internal Task RunDesktopAsync(Action<string> log, Action<int> shutdown) =>
        _session.RunDesktopAsync(token => VerifyAsync(log, token), log, shutdown);
#endif

    /// <summary>
    ///     <para>先验证默认合成与按钮响应，再独立检查解码结果。</para>
    ///     <para>Verifies default composition and button input, then independently checks decoding.</para>
    /// </summary>
    private async Task<bool> VerifyAsync(Action<string> log, CancellationToken token, Action<bool>? liveStatus = null)
    {
        bool rendered = false;
        Task<bool>? liveProbe = null;
        Action? accepted = liveStatus is null ? null : () => liveProbe = ProbeAndReportAsync(true, log, token, liveStatus);
        try
        {
            await RenderAsync(log, token, accepted);
            rendered = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            log("Stopped");
        }
        catch (Exception ex)
        {
            log($"Composition failed: {ex}");
        }

        if (liveProbe is not null)
        {
            await liveProbe;
            return false;
        }
        return !token.IsCancellationRequested && await ProbeAndReportAsync(rendered, log, token);
    }

    /// <summary>
    ///     <para>即使合成失败也独立记录探测结果，页面取消后不再更新状态。</para>
    ///     <para>Reports the probe independently even if composition fails, suppressing updates after cancellation.</para>
    /// </summary>
    private static async Task<bool> ProbeAndReportAsync(
        bool rendered, Action<string> log, CancellationToken token, Action<bool>? liveStatus = null)
    {
        bool decoded = await MediaSample.ProbeAsync(log, token);
        if (token.IsCancellationRequested) return false;
        log($"Composition={rendered} FFmpeg={decoded}");
        liveStatus?.Invoke(rendered && decoded);
        return rendered && decoded;
    }

    /// <summary>
    ///     <para>要求按钮命中前后均有实际交付的合成帧，分离成功后才销毁引擎。</para>
    ///     <para>Requires delivered frames before and after the button hit and disposes only after a successful detach.</para>
    /// </summary>
    private async Task RenderAsync(Action<string> log, CancellationToken token, Action? accepted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var view = _scene.Player;
        var engine = new VulkanRenderEngine();
        try
        {
            engine.Initialize();
            var evidence = new CompositionEvidence(view.PresentationDiagnostics);
            Func<bool> click = () =>
            {
#if ANDROID
                _autoClick = true;
                bool hit;
                try { hit = _scene.TryClick(); }
                finally { _autoClick = false; }
#else
                bool hit = _scene.TryClick();
#endif
                log($"AutoClick={hit} Clicks={_scene.ClickCount}");
                return hit;
            };
            int submitted = _scene.FrameNumber;
            int clicks = _scene.ClickCount;
            int submittedClicks = clicks;
            int lastClicks = clicks;
            long lastReport = -1;
            long generation = -1;
            view.Engine = engine;
            await ConsumerSession.RunFramesAsync(Submit, Observe, deadline, accepted);

            void Submit()
            {
                _scene.Advance(engine);
                submittedClicks = _scene.ClickCount;
            }

            (long FramesDelivered, bool Passed) Observe()
            {
                if (view.DirectSurfaceHwnd != 0) throw new InvalidOperationException("Unexpected direct surface.");
                var state = view.PresentationDiagnostics;
                var sample = evidence.Sample(state, view.IsCompositionAttached, click);
                if (!sample.Passed) return sample;
                if (generation == state.Generation &&
                    lastClicks == submittedClicks &&
                    evidence.Delivered - lastReport < 60) return sample;

                generation = state.Generation;
                lastClicks = submittedClicks;
                lastReport = evidence.Delivered;
                log($"Path={state.Path} Delivered={evidence.Delivered} Submitted={_scene.FrameNumber - submitted} " +
                    $"Clicks={submittedClicks - clicks} Size={state.PixelWidth}x{state.PixelHeight} " +
                    $"ReadbackBytes={evidence.ReadbackBytes} Adapter={state.AdapterName} Fallback={state.FallbackReason} " +
                    $"Generation={state.Generation} Frame={_scene.FrameNumber} Swapped={(submittedClicks & 1) != 0} " +
                    $"ReadbackMs={state.LastReadbackLatency.TotalMilliseconds:F2}");
                return sample;
            }
        }
        finally
        {
            string? error = view.LastPresentationError;
            await _session.DrainAsync(engine, view.DetachEngineAsync, TimeSpan.FromSeconds(15));
            log($"Drained EngineDisposed=True Frame={_scene.FrameNumber} Attached={view.IsCompositionAttached}");
            if (error is { Length: > 0 }) log(error);
        }
    }
}
