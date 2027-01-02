using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Sandbox.Services.M9.Windows;

/// <summary>
///     <para>Windows 音频路由自动恢复宿主的只读诊断快照。</para>
///     <para>Read-only diagnostic snapshot of the Windows audio route recovery host.</para>
/// </summary>
internal readonly record struct WasapiRouteDiagnostics(
    int RecoveryCount,
    int FailureCount,
    AudioRouteReason LastReason,
    int LastHResult,
    long ActiveGeneration,
    long OldGeneration,
    long LastTrustedFrame,
    int LastAttempts,
    bool IsBlocked,
    string? FailureDetail);

/// <summary>
///     <para>将 <see cref="WasapiRouteController" /> 接入 <see cref="AvPlaybackSession" /> 的 Windows 路由宿主：以控制器为阻塞态唯一串行源，负责故障派发、路由变更注入与在途续体排空。</para>
///     <para>Windows route host adapting <see cref="WasapiRouteController" /> to <see cref="AvPlaybackSession" />, using the controller as the sole blocking state owner while handling fault dispatch and continuation draining.</para>
/// </summary>
internal sealed class WasapiRouteSessionHost : IAudioRouteHandler
{
    /// <summary>
    ///     <para>将协调器路由控制面与会话阻塞回调合二为一，确保阻塞态始终由 <see cref="WasapiRouteController" /> 串行驱动。</para>
    ///     <para>Combines coordinator route control with the session blocking callback so <see cref="WasapiRouteController" /> remains the single serialized owner of blocking state.</para>
    /// </summary>
    private sealed class CompositeRouteSession<TFrame>(
        AudioPlaybackCoordinator<TFrame> coordinator, Action<bool> onRouteBlockedChanged)
        : IAudioRouteSession where TFrame : class, IDisposable
    {
        /// <inheritdoc />
        public long ActiveGeneration => coordinator.ActiveGeneration;

        /// <inheritdoc />
        public long ConfirmedFrames => coordinator.ConfirmedFrames;

        /// <inheritdoc />
        public long WrittenFrames => coordinator.WrittenFrames;

        /// <inheritdoc />
        public long ReplayWindowFrames => coordinator.ReplayWindowFrames;

        /// <inheritdoc />
        public AudioPositionSnapshot? LastTrustedSnapshot => coordinator.LastTrustedSnapshot;

        /// <inheritdoc />
        public void MarkRouteInterrupted(long generation) => coordinator.MarkRouteInterrupted(generation);

        /// <inheritdoc />
        public Task RecoverAsync(long generation, CancellationToken cancellationToken) =>
            coordinator.RecoverAsync(generation, cancellationToken);

        /// <inheritdoc />
        public void SetBlocked(bool blocked)
        {
            coordinator.SetBlocked(blocked);
            onRouteBlockedChanged(blocked);
        }

        /// <inheritdoc />
        public bool TryConfirmSnapshot(AudioPositionSnapshot snapshot) => coordinator.TryConfirmSnapshot(snapshot);
    }

    private readonly Lock _gate = new();
    private readonly int _maxRetries;

    private WasapiRouteController? _controller;
    private WasapiAudioOutput? _wasapiOutput;
    private Func<bool>? _isAudioDrained;
    private Action<Exception>? _onUnrecoverableFault;
    private TaskCompletionSource? _inFlightDrained;
    private int _inFlightCount;
    private int _recoveryCount;
    private int _failureCount;
    private long _lastCountedNewGen;
    private long _lastCountedFailGen = -1;
    private AudioRouteReason _lastReason;
    private int _lastHResult;
    private long _oldGeneration;
    private long _lastTrustedFrame = -1;
    private int _lastAttempts;
    private string? _failureDetail;
    private bool _stopped;

    /// <summary>
    ///     <para>创建路由恢复宿主并配置单次中断的最大重开尝试次数。</para>
    ///     <para>Creates a route recovery host with the maximum reopen attempts per interruption.</para>
    /// </summary>
    internal WasapiRouteSessionHost(int maxRetries = 3)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetries);
        _maxRetries = maxRetries;
    }

    /// <summary>
    ///     <para>绑定已打开的音频输出与播放协调器，在宿主锁内同步订阅设备故障通知避免与 <see cref="StopAsync" /> 竞态。</para>
    ///     <para>Attaches the open audio output and coordinator, subscribing to output faults under the host lock to avoid racing with <see cref="StopAsync" />.</para>
    /// </summary>
    public void Attach<TFrame>(
        IAudioOutput output,
        AudioPlaybackCoordinator<TFrame> coordinator,
        long initialGeneration,
        Action<bool> onRouteBlockedChanged,
        Action<Exception> onUnrecoverableFault) where TFrame : class, IDisposable
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(onRouteBlockedChanged);
        ArgumentNullException.ThrowIfNull(onUnrecoverableFault);

        var composite = new CompositeRouteSession<TFrame>(coordinator, onRouteBlockedChanged);
        var controller = new WasapiRouteController(output, composite, initialGeneration, _maxRetries);
        WasapiAudioOutput? wasapi = output as WasapiAudioOutput;
        lock (_gate)
        {
            if (_stopped) return;
            _controller = controller;
            _wasapiOutput = wasapi;
            _isAudioDrained = () => coordinator.AudioDrained;
            _onUnrecoverableFault = onUnrecoverableFault;
            wasapi?.SetFaultHandler(OnOutputFault);
        }
    }

    /// <summary>
    ///     <para>同步兜底拦截写入或采样抛出的可恢复输出异常并派发后台恢复；不可恢复异常返回假交由会话处理。</para>
    ///     <para>Synchronously intercepts recoverable output write/sample errors and dispatches background recovery, returning false for unrecoverable errors.</para>
    /// </summary>
    public bool TryHandleOutputError(long failedGeneration, Exception error)
    {
        if (!WasapiErrors.IsRecoverable(error) && error is not AudioFormatUnavailableException)
            return false;
        int hr = ExtractHResult(error);
        AudioRouteReason reason = error is AudioFormatUnavailableException
            ? AudioRouteReason.FormatUnavailable
            : AudioRouteReason.None;
        return DispatchRecovery(reason, hr, failedGeneration);
    }

    /// <summary>
    ///     <para>注入外部路由变更通知（如默认设备迁移或测试模拟路由切换），触发与设备失效一致的串行恢复。</para>
    ///     <para>Injects an external route-change notification through the serialized recovery path.</para>
    /// </summary>
    internal bool NotifyRouteChanged(AudioRouteReason reason, int hresult = 0) =>
        DispatchRecovery(reason, hresult, failedGeneration: null);

    /// <summary>
    ///     <para>幂等停止路由恢复：在锁内摘除设备故障回调，再取消并等待控制器与全部在途恢复续体退出；不关闭底层输出。</para>
    ///     <para>Idempotently stops route recovery by detaching output fault callbacks under lock, stopping the controller and awaiting all in-flight continuations without closing the audio output.</para>
    /// </summary>
    public async ValueTask StopAsync()
    {
        WasapiRouteController? controller;
        lock (_gate)
        {
            _stopped = true;
            controller = _controller;
            _wasapiOutput?.SetFaultHandler(null);
        }
        if (controller is not null)
            await controller.StopAsync().ConfigureAwait(false);

        Task waitInFlight;
        lock (_gate)
        {
            if (_inFlightCount == 0) return;
            _inFlightDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waitInFlight = _inFlightDrained.Task;
        }
        await waitInFlight.ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>读取路由恢复次数、失败次数、末次原因与代次等只读诊断快照，避免锁内嵌套访问控制器锁。</para>
    ///     <para>Reads a diagnostic snapshot of recovery counts, failures, last reason and generations without nesting the controller lock inside the host lock.</para>
    /// </summary>
    internal WasapiRouteDiagnostics GetDiagnostics()
    {
        WasapiRouteController? controller;
        int recoveryCount, failureCount, lastHResult, lastAttempts;
        AudioRouteReason lastReason;
        long oldGen, lastTrustedFrame;
        string? failureDetail;
        lock (_gate)
        {
            controller = _controller;
            recoveryCount = _recoveryCount;
            failureCount = _failureCount;
            lastReason = _lastReason;
            lastHResult = _lastHResult;
            oldGen = _oldGeneration;
            lastTrustedFrame = _lastTrustedFrame;
            lastAttempts = _lastAttempts;
            failureDetail = _failureDetail;
        }
        return new WasapiRouteDiagnostics(
            recoveryCount,
            failureCount,
            lastReason,
            lastHResult,
            controller?.Generation ?? 0,
            oldGen,
            lastTrustedFrame,
            lastAttempts,
            controller?.IsBlocked ?? false,
            failureDetail);
    }

    /// <summary>
    ///     <para>处理 WASAPI 工作线程异步派发的设备故障通知。</para>
    ///     <para>Handles asynchronous device fault notifications dispatched from the WASAPI worker thread.</para>
    /// </summary>
    private void OnOutputFault(long failedGeneration, Exception fault)
    {
        int hr = ExtractHResult(fault);
        if (!DispatchRecovery(AudioRouteReason.None, hr, failedGeneration))
        {
            Func<bool>? isDrained;
            Action<Exception>? onFault;
            lock (_gate) (isDrained, onFault) = (_isAudioDrained, _stopped ? null : _onUnrecoverableFault);
            if (isDrained?.Invoke() == true) return;
            onFault?.Invoke(fault);
        }
    }

    /// <summary>
    ///     <para>登记在途计数并异步调度 <see cref="WasapiRouteController.HandleAsync" />；音频已排空进入单调钟尾段时直接忽略。</para>
    ///     <para>Registers an in-flight continuation and schedules <see cref="WasapiRouteController.HandleAsync" />, ignoring notifications once audio has drained to monotonic tail.</para>
    /// </summary>
    private bool DispatchRecovery(AudioRouteReason reason, int hresult, long? failedGeneration)
    {
        WasapiRouteController? controller;
        Func<bool>? isDrained;
        lock (_gate)
        {
            if (_stopped || _controller is null) return false;
            controller = _controller;
            isDrained = _isAudioDrained;
        }
        if (isDrained?.Invoke() == true) return false;

        lock (_gate)
        {
            if (_stopped || !ReferenceEquals(_controller, controller)) return false;
            _inFlightCount++;
        }

        _ = RunRecoveryContinuationAsync(controller, reason, hresult, failedGeneration);
        return true;
    }

    /// <summary>
    ///     <para>执行单次路由恢复并更新诊断计数或在不可恢复时向会话传播故障。</para>
    ///     <para>Runs one route recovery attempt, updating diagnostics or reporting unrecoverable faults to the session.</para>
    /// </summary>
    private async Task RunRecoveryContinuationAsync(
        WasapiRouteController controller, AudioRouteReason reason, int hresult, long? failedGeneration)
    {
        Action<Exception>? onFault = null;
        Exception? fatalError = null;
        try
        {
            AudioRouteEvent ev = await controller.HandleAsync(reason, hresult, failedGeneration).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_stopped)
                {
                    if (ev.NewGeneration > _lastCountedNewGen)
                    {
                        _lastCountedNewGen = ev.NewGeneration;
                        _recoveryCount++;
                    }
                    _lastReason = ev.Reason;
                    _lastHResult = ev.HResult;
                    _oldGeneration = ev.OldGeneration;
                    _lastTrustedFrame = ev.LastTrustedFrame;
                    _lastAttempts = ev.Attempts;
                    _failureDetail = null;
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
        {
            // 会话主动停止期间取消路由恢复，不记作运行故障。
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (!_stopped)
                {
                    long failGen = error is AudioRouteInterruptionException routeInfo ? routeInfo.RouteEvent.OldGeneration : failedGeneration ?? -1;
                    if (failGen != _lastCountedFailGen)
                    {
                        _lastCountedFailGen = failGen;
                        _failureCount++;
                    }
                    if (error is AudioRouteInterruptionException routeEx)
                    {
                        AudioRouteEvent ev = routeEx.RouteEvent;
                        _lastReason = ev.Reason;
                        _lastHResult = ev.HResult;
                        _oldGeneration = ev.OldGeneration;
                        _lastTrustedFrame = ev.LastTrustedFrame;
                        _lastAttempts = ev.Attempts;
                        _failureDetail = ev.Detail;
                    }
                    else
                    {
                        _lastReason = reason;
                        _lastHResult = hresult;
                        _failureDetail = error.Message;
                    }
                    onFault = _onUnrecoverableFault;
                    fatalError = error;
                }
            }
        }
        finally
        {
            if (fatalError is not null) onFault?.Invoke(fatalError);

            TaskCompletionSource? drained = null;
            lock (_gate)
            {
                _inFlightCount--;
                if (_inFlightCount == 0 && _stopped) drained = _inFlightDrained;
            }
            drained?.TrySetResult();
        }
    }

    /// <summary>
    ///     <para>沿异常链提取首个明确分类的 WASAPI HRESULT（穿透外层包装异常）。</para>
    ///     <para>Extracts the first classified WASAPI HRESULT along the exception chain, unwrapping outer wrapper exceptions.</para>
    /// </summary>
    private static int ExtractHResult(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            WasapiFailureKind kind = WasapiErrors.Classify(current.HResult);
            if (kind is not (WasapiFailureKind.None or WasapiFailureKind.Other))
                return current.HResult;
        }
        return error.InnerException?.HResult ?? error.HResult;
    }
}
