namespace Banned.Video.Consumer.Presentation.Controls;

/// <summary>
///     <para>在 UI 线程串行处理页面附着。每次附着只允许最新请求启动和报告结果。</para>
///     <para>Serializes page attachments on the UI thread. Only the latest request may start and publish results.</para>
/// </summary>
internal sealed class ConsumerSession(TimeSpan? cleanupTimeout = null)
{
    private readonly TimeSpan _cleanupTimeout = cleanupTimeout ?? TimeSpan.FromSeconds(30);
    private CancellationTokenSource? _active;
    private Task _idle = Task.CompletedTask;
    private Task<Exception?> _release = Task.FromResult<Exception?>(null);
    private IDisposable? _engine;
    private bool _foreground;
    private bool _attached;

    /// <summary>
    ///     <para>取消当前请求，已开始的排空继续执行。</para>
    ///     <para>Cancels the current request without interrupting an ongoing drain.</para>
    /// </summary>
    internal void Cancel() => _active?.Cancel();

    /// <summary>
    ///     <para>只有前台且已附着时才请求启动，任一条件失效立即取消。</para>
    ///     <para>Requests a start only when resumed and attached, cancelling as soon as either condition ends.</para>
    /// </summary>
    internal bool UpdateActivity(bool? foreground = null, bool? attached = null)
    {
        bool running = _foreground && _attached;
        _foreground = foreground ?? _foreground;
        _attached = attached ?? _attached;
        if (_foreground && _attached) return !running;
        if (running) Cancel();
        return false;
    }

    /// <summary>
    ///     <para>桌面首次通过即停止。移动端只通知一次，后续交付继续刷新超时期限。</para>
    ///     <para>Stops on desktop acceptance. On mobile, notifies once and renews the deadline on further deliveries.</para>
    /// </summary>
    internal static async Task RunFramesAsync(
        Action submit, Func<(long FramesDelivered, bool Passed)> observe, CancellationTokenSource deadline,
        Action? accepted = null, TimeSpan? deliveryTimeout = null)
    {
        bool verified = false;
        long lastDelivery = 0;
        var timeout = deliveryTimeout ?? TimeSpan.FromSeconds(30);
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            submit();
            await Task.Delay(33, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            var (delivered, passed) = observe();
            deadline.Token.ThrowIfCancellationRequested();
            // 首轮必须在同一世代完成验收，之后只用控件累计交付量判断是否停帧。
            if (verified ? delivered <= lastDelivery : !passed) continue;
            if (accepted is null) return;

            lastDelivery = delivered;
            deadline.CancelAfter(timeout);
            if (verified) continue;
            verified = true;
            accepted();
        }
    }

    /// <summary>
    ///     <para>桌面验收结束后保持 UI 调度，等待原始排空任务。清理无法确认时以失败码退出。</para>
    ///     <para>Keeps the desktop dispatcher alive for the original drain and exits with failure if cleanup remains unconfirmed.</para>
    /// </summary>
    internal async Task RunDesktopAsync(Func<CancellationToken, Task<bool>> run, Action<string> log, Action<int> shutdown)
    {
        bool passed = await RunAsync(run, log);
        try
        {
            if (await _release.WaitAsync(_cleanupTimeout) is { } failure)
            {
                log($"Exiting with failed engine cleanup: {failure}");
                passed = false;
            }
        }
        catch (TimeoutException)
        {
            log($"Desktop shutdown timed out after {_cleanupTimeout}. Exiting with engine cleanup pending.");
            passed = false;
        }

        shutdown(passed ? 0 : 1);
    }

    /// <summary>
    ///     <para>等待上一轮退出和引擎释放。排空失败后拒绝复用页面。</para>
    ///     <para>Waits for the previous run and engine release. A failed drain prevents page reuse.</para>
    /// </summary>
    internal async Task<bool> RunAsync(
        Func<CancellationToken, Task<bool>> run, Action<string> log, Action<bool>? completed = null)
    {
        Cancel();
        using var request = new CancellationTokenSource();
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        wait.CancelAfter(_cleanupTimeout);
        _active = request;
        TaskCompletionSource? done = null;
        bool passed = false;
        try
        {
            await _idle.WaitAsync(wait.Token);
            wait.Token.ThrowIfCancellationRequested();
            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _idle = done.Task;

            var failure = await _release.WaitAsync(wait.Token);
            wait.CancelAfter(Timeout.InfiniteTimeSpan);
            wait.Token.ThrowIfCancellationRequested();
            if (failure is not null)
                log($"Cannot reattach after failed engine cleanup: {failure}");
            else if (!request.IsCancellationRequested)
                passed = await run(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == wait.Token)
        {
            log($"Reattachment timed out after {_cleanupTimeout} waiting for the previous run or engine cleanup.");
        }
        finally
        {
            if (ReferenceEquals(_active, request)) _active = null;
            done?.SetResult();
        }

        if (request.IsCancellationRequested) return false;
        completed?.Invoke(passed);
        return passed;
    }

    /// <summary>
    ///     <para>限制本次验收的等待时间，超时后仍持有引擎并跟踪原始排空任务。</para>
    ///     <para>Bounds the test wait while retaining the engine and tracking the original drain past timeout.</para>
    /// </summary>
    internal async Task DrainAsync(IDisposable engine, Func<Task> detach, TimeSpan timeout)
    {
        if (_engine is not null) throw new InvalidOperationException("The previous engine is still owned.");
        _engine = engine;
        _release = ReleaseAsync(engine, detach);
        if (await _release.WaitAsync(timeout) is { } failure)
            throw new InvalidOperationException("Engine cleanup failed.", failure);
    }

    /// <summary>
    ///     <para>只在排空成功时释放一次，保存迟到的失败结果供下一次附着检查。</para>
    ///     <para>Disposes once after a successful drain and retains late failures for the next attachment.</para>
    /// </summary>
    private async Task<Exception?> ReleaseAsync(IDisposable engine, Func<Task> detach)
    {
        try
        {
            await detach();
            engine.Dispose();
            _engine = null;
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }
}
