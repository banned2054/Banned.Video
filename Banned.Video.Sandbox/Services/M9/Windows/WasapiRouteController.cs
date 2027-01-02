using Banned.Video.Playback.Models;
using Banned.Video.Playback.Services;

namespace Banned.Video.Sandbox.Services.M9.Windows;

/// <summary>
///     <para>路由变更来源与诊断原因。</para>
///     <para>Source and diagnostic reason of an audio route change.</para>
/// </summary>
internal enum AudioRouteReason
{
    /// <summary>
    ///     <para>未指定，按 HRESULT 推导。</para>
    ///     <para>Unspecified; derived from the HRESULT.</para>
    /// </summary>
    None,
    /// <summary>
    ///     <para>系统默认输出设备迁移。</para>
    ///     <para>System default render endpoint changed.</para>
    /// </summary>
    DefaultDeviceChanged,
    /// <summary>
    ///     <para>指定设备消失或失效。</para>
    ///     <para>The selected endpoint disappeared or was invalidated.</para>
    /// </summary>
    SpecificDeviceInvalidated,
    /// <summary>
    ///     <para>设备被占用，稍后可重试。</para>
    ///     <para>The device is in use; a bounded retry may recover.</para>
    /// </summary>
    DeviceInUse,
    /// <summary>
    ///     <para>协商格式不受支持，须转换后重开。</para>
    ///     <para>The negotiated mix format is unsupported.</para>
    /// </summary>
    FormatUnavailable,
    /// <summary>
    ///     <para>其他未分类中断。</para>
    ///     <para>Unclassified interruption.</para>
    /// </summary>
    Unknown
}

/// <summary>
///     <para>一次路由中断的只读诊断记录。</para>
///     <para>Read-only diagnostic record of one route interruption.</para>
/// </summary>
internal readonly record struct AudioRouteEvent(
    AudioRouteReason Reason,
    int HResult,
    long OldGeneration,
    long NewGeneration,
    long LastTrustedFrame,
    long LastTrustedTicks,
    int Attempts,
    string Detail);

/// <summary>
///     <para>路由恢复失败，携带原因、最后可信位置与重试次数。</para>
///     <para>Route recovery failure carrying reason, last trusted position and attempt count.</para>
/// </summary>
internal sealed class AudioRouteInterruptionException : InvalidOperationException
{
    /// <summary>
    ///     <para>以诊断记录和底层错误构造异常。</para>
    ///     <para>Creates the exception from a diagnostic record and underlying cause.</para>
    /// </summary>
    internal AudioRouteInterruptionException(AudioRouteEvent routeEvent, Exception? cause)
        : base(BuildMessage(routeEvent), cause)
    {
        RouteEvent = routeEvent;
    }

    /// <summary>
    ///     <para>本次失败的可诊断记录。</para>
    ///     <para>Diagnostic record of the failed recovery.</para>
    /// </summary>
    internal AudioRouteEvent RouteEvent { get; }

    private static string BuildMessage(AudioRouteEvent routeEvent) =>
        $"Audio route interruption: {routeEvent.Reason} (hr=0x{routeEvent.HResult:X8}, " +
        $"generation {routeEvent.OldGeneration}->{routeEvent.NewGeneration}, attempts={routeEvent.Attempts}, " +
        $"lastTrustedFrame={routeEvent.LastTrustedFrame}, detail={routeEvent.Detail}).";
}

/// <summary>
///     <para>播放协调器在设备代次、可信位置与阻塞状态上的路由控制面。</para>
///     <para>Route control surface of a playback coordinator over generations, trusted positions and blocking.</para>
/// </summary>
internal interface IAudioRouteSession
{
    /// <summary>
    ///     <para>协调器实际持有的代次，用于失败后对齐所有权。</para>
    ///     <para>Generation actually owned by the coordinator, used to align ownership after failures.</para>
    /// </summary>
    long ActiveGeneration { get; }

    /// <summary>
    ///     <para>已确认播放位置，与可信快照对齐校验。</para>
    ///     <para>Confirmed playback position used to validate trusted snapshots.</para>
    /// </summary>
    long ConfirmedFrames { get; }

    /// <summary>
    ///     <para>已提交内容末端，计算未播重放范围。</para>
    ///     <para>End of submitted content used to compute the unplayed replay range.</para>
    /// </summary>
    long WrittenFrames { get; }

    /// <summary>
    ///     <para>有限重放窗口容量，以帧计。</para>
    ///     <para>Capacity of the bounded replay window in frames.</para>
    /// </summary>
    long ReplayWindowFrames { get; }

    /// <summary>
    ///     <para>协调器当前代次最近一次经时钟验证的可信位置快照；尚未采样或已重开时为空。</para>
    ///     <para>Latest clock-verified trusted position snapshot of the coordinator's active generation, or null if unavailable.</para>
    /// </summary>
    AudioPositionSnapshot? LastTrustedSnapshot => null;

    /// <summary>
    ///     <para>原子标记系统阻塞与设备失效，不调用失效设备的 Pause。</para>
    ///     <para>Atomically marks system blocking and device loss without calling Pause on the failed device.</para>
    /// </summary>
    void MarkRouteInterrupted(long generation);

    /// <summary>
    ///     <para>关闭旧代并在可信位置重建未播窗口，超窗显式拒绝。</para>
    ///     <para>Closes the old generation and rebuilds the unplayed window, explicitly refusing expired content.</para>
    /// </summary>
    Task RecoverAsync(long generation, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>设置系统阻塞，不覆盖用户暂停意图。</para>
    ///     <para>Sets system blocking without overriding user pause intent.</para>
    /// </summary>
    void SetBlocked(bool blocked);

    /// <summary>
    ///     <para>校验快照与当前代次时钟映射一致，拒绝不可信位置。</para>
    ///     <para>Validates a snapshot against the current generation's clock mapping, rejecting untrusted positions.</para>
    /// </summary>
    bool TryConfirmSnapshot(AudioPositionSnapshot snapshot);
}

/// <summary>
///     <para>将双轨播放协调器适配为路由控制面。</para>
///     <para>Adapts the dual-track playback coordinator to the route control surface.</para>
/// </summary>
internal sealed class AudioRouteSessionAdapter<TFrame>(AudioPlaybackCoordinator<TFrame> coordinator)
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
    public void SetBlocked(bool blocked) => coordinator.SetBlocked(blocked);

    /// <inheritdoc />
    public bool TryConfirmSnapshot(AudioPositionSnapshot snapshot) => coordinator.TryConfirmSnapshot(snapshot);
}

/// <summary>
///     <para>纯托管 Windows 路由变更与共享模式中断恢复控制器，不触碰系统音量、默认设备或其他会话。</para>
///     <para>Managed Windows route-change and shared-mode interruption controller without touching system volume, default device or other sessions.</para>
/// </summary>
internal sealed class WasapiRouteController : IAsyncDisposable
{
    /// <summary>
    ///     <para>首次失效验证通过后的待恢复位置与窗口状态，供关闭超时重试复用。</para>
    ///     <para>Verified recovery point and window state from the first interruption, reused when retrying after a close timeout.</para>
    /// </summary>
    private readonly record struct VerifiedRecoveryPoint(
        long Generation, AudioPositionSnapshot Snapshot, long ConfirmedFrames, long WrittenFrames, long WindowFrames);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _recovery = new(1, 1);
    private readonly CancellationTokenSource _stopCts = new();
    private readonly Dictionary<long, Task<AudioRouteEvent>> _outcomes = new();
    private readonly IAudioOutput _output;
    private readonly IAudioRouteSession _session;
    private readonly int _maxRetries;
    private long _generation, _pendingOrigin;
    private AudioPositionSnapshot? _lastTrusted;
    private AudioRouteEvent? _lastEvent;
    private VerifiedRecoveryPoint? _verifiedPoint;
    private Task? _stopTask;
    private bool _blocked, _stopped, _disposing, _disposed;

    /// <summary>
    ///     <para>绑定输出与播放协调器，并配置有上限重开次数。</para>
    ///     <para>Binds the output and playback coordinator with a bounded reopen budget.</para>
    /// </summary>
    internal WasapiRouteController(
        IAudioOutput output, IAudioRouteSession session, long initialGeneration = 1, int maxRetries = 3)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialGeneration);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetries);
        _output = output;
        _session = session;
        _generation = initialGeneration;
        _maxRetries = maxRetries;
    }

    /// <summary>
    ///     <para>当前设备代次。</para>
    ///     <para>Current device generation.</para>
    /// </summary>
    internal long Generation
    {
        get { lock (_gate) return _generation; }
    }

    /// <summary>
    ///     <para>最近一次路由事件诊断。</para>
    ///     <para>Diagnostics of the most recent route event.</para>
    /// </summary>
    internal AudioRouteEvent? LastEvent
    {
        get { lock (_gate) return _lastEvent; }
    }

    /// <summary>
    ///     <para>最后可信设备位置快照。</para>
    ///     <para>Last trusted device position snapshot.</para>
    /// </summary>
    internal AudioPositionSnapshot? LastTrustedPosition
    {
        get { lock (_gate) return _lastTrusted; }
    }

    /// <summary>
    ///     <para>是否处于系统阻塞的恢复区间。</para>
    ///     <para>Whether system blocking is held during recovery.</para>
    /// </summary>
    internal bool IsBlocked
    {
        get { lock (_gate) return _blocked; }
    }

    /// <summary>
    ///     <para>记录当前代次可信位置，拒绝旧代次与同代单调时间或位置倒退。</para>
    ///     <para>Records a trusted position of the current generation, rejecting stale generations and monotonic rollback.</para>
    /// </summary>
    internal void RecordPosition(AudioPositionSnapshot snapshot)
    {
        lock (_gate) AcceptTrustedLocked(snapshot, _generation);
    }

    /// <summary>
    ///     <para>从 WASAPI HRESULT 推导原因并处理失效通知；同代或过期重复通知复用原操作完整结果。</para>
    ///     <para>Derives the reason from a WASAPI HRESULT and handles a failure notification; duplicate same-generation or stale notifications reuse the original outcome including exceptions.</para>
    /// </summary>
    internal Task<AudioRouteEvent> HandleHresultAsync(
        int hresult, long? failedGeneration = null, CancellationToken cancellationToken = default) =>
        HandleAsync(AudioRouteReason.None, hresult, failedGeneration, cancellationToken);

    /// <summary>
    ///     <para>处理失效通知；在途或已结算的同代/过期重复通知复用原操作完整结果，不再次重开。</para>
    ///     <para>Handles a failure notification; in-flight or settled duplicate same-generation/stale notifications reuse the original outcome without reopening.</para>
    /// </summary>
    internal Task<AudioRouteEvent> HandleAsync(
        AudioRouteReason reason, int hresult, long? failedGeneration = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = ResolveReason(reason, hresult);
        TaskCompletionSource<AudioRouteEvent> completion;
        long oldGen;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped || _disposing || _disposed, this);
            // 省略代次时归属于在途恢复的原始失效代次，否则按当前代次判定。
            long target = failedGeneration ?? (_pendingOrigin != 0 ? _pendingOrigin : _generation);
            if (_outcomes.TryGetValue(target, out var existing))
                return existing.WaitAsync(cancellationToken);
            if (failedGeneration is { } stale && stale != _generation)
                throw new InvalidOperationException("Stale route generation.");
            oldGen = _generation;
            completion = new TaskCompletionSource<AudioRouteEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            _outcomes[oldGen] = completion.Task;
            PruneOutcomesLocked(oldGen);
        }
        return RunRecoveryAsync(resolved, hresult, oldGen, completion, cancellationToken);
    }

    /// <summary>
    ///     <para>显式重试恢复（如关闭超时后旧资源已释放），绕过通知去重并复用首次已验证恢复点。</para>
    ///     <para>Explicitly retries recovery (for example after a close timeout once old resources are released), bypassing notification deduplication and reusing the initially verified recovery point.</para>
    /// </summary>
    internal Task<AudioRouteEvent> RetryAsync(
        AudioRouteReason reason, int hresult, long? failedGeneration = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = ResolveReason(reason, hresult);
        TaskCompletionSource<AudioRouteEvent> completion;
        long oldGen;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped || _disposing || _disposed, this);
            if (_pendingOrigin != 0) throw new InvalidOperationException("Recovery already in progress.");
            if (failedGeneration is { } stale && stale != _generation)
                throw new InvalidOperationException("Stale route generation.");
            oldGen = _generation;
            completion = new TaskCompletionSource<AudioRouteEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            _outcomes[oldGen] = completion.Task;
            PruneOutcomesLocked(oldGen);
        }
        return RunRecoveryAsync(resolved, hresult, oldGen, completion, cancellationToken);
    }

    /// <summary>
    ///     <para>幂等取消在途路由恢复并等待信号量退出（并发调用共享同一单飞任务）；不关闭底层音频输出。</para>
    ///     <para>Idempotently cancels in-flight route recovery and awaits semaphore exit with single-flight sharing across concurrent callers without closing the underlying output.</para>
    /// </summary>
    internal ValueTask StopAsync()
    {
        Task stopTask;
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _stopped = true;
            _blocked = true;
            stopTask = _stopTask ??= StopCoreAsync();
        }
        return new ValueTask(stopTask);
    }

    /// <summary>
    ///     <para>执行单飞停止：取消令牌并等待在途恢复释放信号量。</para>
    ///     <para>Executes single-flight stop by canceling the stop token and awaiting recovery semaphore release.</para>
    /// </summary>
    private async Task StopCoreAsync()
    {
        try { _stopCts.Cancel(); }
        catch (ObjectDisposedException) { }
        await _recovery.WaitAsync().ConfigureAwait(false);
        _recovery.Release();
    }

    /// <summary>
    ///     <para>停止路由控制并幂等关闭当前代设备；关闭超时保留再次清理能力。</para>
    ///     <para>Stops route control and idempotently closes the current generation, preserving retry on close timeout.</para>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _disposing = true;
            _blocked = true;
        }
        await _recovery.WaitAsync().ConfigureAwait(false);
        try
        {
            long generation;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                generation = _generation;
            }
            await _output.CloseAsync(generation).ConfigureAwait(false);
            lock (_gate) _disposed = true;
            _stopCts.Dispose();
        }
        catch
        {
            // 关闭超时或失败时保留再次清理能力。
            lock (_gate) _disposing = false;
            throw;
        }
        finally
        {
            _recovery.Release();
        }
    }

    /// <summary>
    ///     <para>串行执行隔离、旧代关闭与有上限重开；旧设备始终先于位置与窗口判定关闭，并在锁内原子结算恢复结果。</para>
    ///     <para>Serializes isolation, old-generation close and bounded reopening; the old device always closes before position and window decisions, and the outcome is settled atomically under the lock.</para>
    /// </summary>
    private async Task<AudioRouteEvent> RunRecoveryAsync(
        AudioRouteReason reason, int hresult, long oldGen,
        TaskCompletionSource<AudioRouteEvent> completion, CancellationToken cancellationToken)
    {
        AudioRouteEvent? result = null;
        Exception? failure = null;
        bool acquired = false;
        long origin = 0;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopCts.Token);
            CancellationToken token = linked.Token;
            await _recovery.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            long gen = oldGen;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopped || _disposing || _disposed, this);
                if (oldGen != _generation) throw new InvalidOperationException("Stale route generation.");
                gen = ++_generation;
                origin = oldGen;
                _pendingOrigin = origin;
                _blocked = true;
            }

            // 首次验证通过后保存恢复点与窗口状态；关闭超时重试复用该点，不依赖已失效时钟。
            AudioPositionSnapshot? trusted = CaptureTrusted(oldGen);
            bool trustworthy, withinWindow;
            lock (_gate)
            {
                if (_verifiedPoint is { } point && point.Generation == oldGen)
                {
                    trustworthy = true;
                    withinWindow = point.WrittenFrames - point.ConfirmedFrames >= 0 &&
                                   point.WrittenFrames - point.ConfirmedFrames <= point.WindowFrames;
                }
                else
                {
                    trustworthy = trusted is { } confirmed && _session.TryConfirmSnapshot(confirmed);
                    long confirmedFrames = _session.ConfirmedFrames;
                    long writtenFrames = _session.WrittenFrames;
                    long windowFrames = _session.ReplayWindowFrames;
                    withinWindow = writtenFrames - confirmedFrames >= 0 &&
                                   writtenFrames - confirmedFrames <= windowFrames;
                    if (trustworthy && withinWindow && trusted is { } verified)
                        _verifiedPoint = new VerifiedRecoveryPoint(oldGen, verified, confirmedFrames, writtenFrames, windowFrames);
                }
            }

            // 先原子隔离旧代并标记阻塞（不调用失效设备 Pause），再无条件关闭旧设备。
            _session.MarkRouteInterrupted(oldGen);
            _session.SetBlocked(true);

            Exception? lastError = await CloseOldAsync(oldGen).ConfigureAwait(false);
            if (AudioDeviceFailureClassifier.IsCloseTimeout(lastError))
                throw Failure(reason, hresult, oldGen, oldGen, 0,
                              "Close timeout: old generation still owns device resources.", lastError);
            if (!trustworthy)
                throw Failure(reason, hresult, oldGen, oldGen, 0,
                              "Unrecoverable: playback position is not trustworthy.", lastError);
            if (!withinWindow)
                throw Failure(reason, hresult, oldGen, oldGen, 0,
                              "Unrecoverable: PCM replay window exceeded.", lastError);

            int attempts = 0;
            bool retryable = IsRetryable(reason, hresult, lastError);
            while (retryable && attempts < _maxRetries)
            {
                lock (_gate) ObjectDisposedException.ThrowIf(_stopped || _disposing || _disposed, this);
                token.ThrowIfCancellationRequested();
                attempts++;
                try
                {
                    await _session.RecoverAsync(gen, token).ConfigureAwait(false);
                    bool stopping;
                    lock (_gate) stopping = _stopped || _disposing || _disposed;
                    if (stopping)
                    {
                        // 停止或释放已开始：立即关闭新开设备，禁止发布成功事件或解除阻塞。
                        await CloseReopenedAsync(gen).ConfigureAwait(false);
                        throw new ObjectDisposedException(nameof(WasapiRouteController));
                    }
                    var success = BuildEvent(reason, hresult, oldGen, gen, attempts, "Recovered.");
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_stopped || _disposing || _disposed, this);
                        _verifiedPoint = null;
                        _lastEvent = success;
                        _blocked = false;
                        // 仅解除系统阻塞；用户暂停意图仍由协调器保留，不误自动续播。
                        _session.SetBlocked(false);
                    }
                    result = success;
                    return success;
                }
                catch (ObjectDisposedException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (AudioFormatUnavailableException error)
                {
                    // 跨采样率或不可转换格式不可重试，按 FormatUnavailable 立即终止。
                    reason = AudioRouteReason.FormatUnavailable;
                    lastError = error;
                    break;
                }
                catch (Exception error)
                {
                    lastError = error;
                    if (AudioDeviceFailureClassifier.IsCloseTimeout(error))
                        throw Failure(reason, hresult, oldGen, gen, attempts,
                                      "Close timeout: old generation still owns device resources.", error);
                    if (WasapiErrors.Classify(error) == WasapiFailureKind.UnsupportedFormat)
                    {
                        reason = AudioRouteReason.FormatUnavailable;
                        hresult = WasapiErrors.UnsupportedFormat;
                        break;
                    }
                    retryable = IsRetryable(reason, hresult, error);
                    if (retryable && attempts < _maxRetries) lock (_gate) gen = ++_generation;
                }
            }

            throw Failure(reason, hresult, oldGen, gen, attempts,
                          lastError?.Message ?? (attempts == 0 ? "Recovery not retryable." : "Retries exhausted."),
                          lastError);
        }
        catch (Exception error)
        {
            failure = error;
            if (acquired)
            {
                // 对齐协调器实际持有的代次，避免遗留半递增无主代次并保留再次清理能力。
                long owned = _session.ActiveGeneration;
                lock (_gate)
                {
                    _generation = owned;
                    _blocked = true;
                    if (error is not AudioRouteInterruptionException)
                        _lastEvent = new AudioRouteEvent(reason, hresult, oldGen, owned,
                                                         _lastTrusted?.Position ?? -1, _lastTrusted?.SampledAtClockTicks ?? -1,
                                                         0, error.Message);
                }
            }
            throw;
        }
        finally
        {
            // 只有登记并取得在途所有权的请求才能清除自己的 _pendingOrigin；等待期间取消不得影响其他恢复。
            lock (_gate)
            {
                if (acquired && origin != 0 && _pendingOrigin == origin) _pendingOrigin = 0;
                if (!acquired && _outcomes.TryGetValue(oldGen, out var owned) && ReferenceEquals(owned, completion.Task))
                    _outcomes.Remove(oldGen);
                if (failure is not null) completion.TrySetException(failure);
                else if (result is { } completed) completion.TrySetResult(completed);
            }
            if (acquired) _recovery.Release();
        }
    }

    /// <summary>
    ///     <para>解析路由原因；格式不支持优先报告，其余未指定原因按 HRESULT 推导。</para>
    ///     <para>Resolves the route reason, prioritizing unsupported format and deriving unspecified reasons from the HRESULT.</para>
    /// </summary>
    private static AudioRouteReason ResolveReason(AudioRouteReason reason, int hresult)
    {
        var kind = WasapiErrors.Classify(hresult);
        if (kind == WasapiFailureKind.UnsupportedFormat) return AudioRouteReason.FormatUnavailable;
        if (reason != AudioRouteReason.None) return reason;
        return kind switch
        {
            WasapiFailureKind.DeviceInvalidated => AudioRouteReason.SpecificDeviceInvalidated,
            WasapiFailureKind.DeviceInUse => AudioRouteReason.DeviceInUse,
            _ => AudioRouteReason.Unknown
        };
    }

    /// <summary>
    ///     <para>判断当前原因与错误是否允许有上限重开，超窗、不可信与关闭超时均立即终止。</para>
    ///     <para>Determines whether bounded reopening is allowed, terminating immediately on expired window, untrusted position or close timeout.</para>
    /// </summary>
    private static bool IsRetryable(AudioRouteReason reason, int hresult, Exception? error)
    {
        if (reason == AudioRouteReason.FormatUnavailable ||
            error is AudioFormatUnavailableException ||
            WasapiErrors.Classify(hresult) == WasapiFailureKind.UnsupportedFormat ||
            WasapiErrors.Classify(error) == WasapiFailureKind.UnsupportedFormat) return false;
        // 超窗、位置不可信与关闭超时均不可重试。
        if (error is OperationCanceledException ||
            error?.Message.Contains("Unrecoverable", StringComparison.OrdinalIgnoreCase) == true ||
            AudioDeviceFailureClassifier.IsCloseTimeout(error)) return false;
        return reason is AudioRouteReason.DefaultDeviceChanged or AudioRouteReason.SpecificDeviceInvalidated
            or AudioRouteReason.DeviceInUse;
    }

    /// <summary>
    ///     <para>校验并缓存本代可信位置，拒绝旧代次与单调倒退。</para>
    ///     <para>Validates and caches a trusted position of one generation, rejecting stale generations and monotonic rollback.</para>
    /// </summary>
    private void AcceptTrustedLocked(AudioPositionSnapshot snapshot, long generation)
    {
        if (snapshot.DeviceGeneration != generation || !snapshot.IsValid ||
            snapshot.Reliability == AudioClockReliability.Unavailable) return;
        if (_lastTrusted is { } last && last.DeviceGeneration == generation &&
            (snapshot.SampledAtClockTicks < last.SampledAtClockTicks || snapshot.Position < last.Position)) return;
        _lastTrusted = snapshot;
    }

    /// <summary>
    ///     <para>采样旧代位置并回退到此前已验证的可信快照。</para>
    ///     <para>Samples the old generation and falls back to the previously verified trusted snapshot.</para>
    /// </summary>
    private AudioPositionSnapshot? CaptureTrusted(long generation)
    {
        try
        {
            var sample = _output.GetPositionSnapshot(generation);
            lock (_gate) AcceptTrustedLocked(sample, generation);
        }
        catch (Exception)
        {
            // 失效端点可能无法采样，回退到此前已验证的可信位置。
        }
        if (_session.LastTrustedSnapshot is { } sessionSnapshot)
            lock (_gate) AcceptTrustedLocked(sessionSnapshot, generation);
        lock (_gate) return _lastTrusted is { DeviceGeneration: var gen } && gen == generation ? _lastTrusted : null;
    }

    /// <summary>
    ///     <para>限制并发结果缓存规模，仅保留最近代次。</para>
    ///     <para>Bounds the outcome cache to recent generations.</para>
    /// </summary>
    private void PruneOutcomesLocked(long current)
    {
        while (_outcomes.Count >= 8)
        {
            long oldest = long.MaxValue;
            foreach (long key in _outcomes.Keys)
                if (key < oldest) oldest = key;
            if (oldest >= current) break;
            _outcomes.Remove(oldest);
        }
    }

    /// <summary>
    ///     <para>关闭旧代并返回清理错误，关闭超时由调用方优先诊断。</para>
    ///     <para>Closes the old generation and returns cleanup errors, leaving close timeout for prioritized diagnosis by the caller.</para>
    /// </summary>
    private async Task<Exception?> CloseOldAsync(long generation)
    {
        try
        {
            await _output.CloseAsync(generation).ConfigureAwait(false);
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    /// <summary>
    ///     <para>释放期间关闭刚打开的新代设备，关闭超时必须继续上报。</para>
    ///     <para>Closes the newly opened generation during disposal, always propagating a close timeout.</para>
    /// </summary>
    private async Task CloseReopenedAsync(long generation)
    {
        try
        {
            await _output.CloseAsync(generation).ConfigureAwait(false);
        }
        catch (Exception error) when (AudioDeviceFailureClassifier.IsCloseTimeout(error))
        {
            throw;
        }
        catch (Exception)
        {
            // 新设备已退出并释放，保留释放异常。
        }
    }

    /// <summary>
    ///     <para>记录失败诊断并构造携带底层原因的异常。</para>
    ///     <para>Records failure diagnostics and creates an exception carrying the underlying cause.</para>
    /// </summary>
    private AudioRouteInterruptionException Failure(
        AudioRouteReason reason, int hresult, long oldGen, long newGen, int attempts,
        string detail, Exception? cause)
    {
        var failure = BuildEvent(reason, hresult, oldGen, newGen, attempts, detail);
        lock (_gate) _lastEvent = failure;
        return new AudioRouteInterruptionException(failure, cause);
    }

    /// <summary>
    ///     <para>以最后可信位置构造当前路由事件记录。</para>
    ///     <para>Builds a route event record with the last trusted position.</para>
    /// </summary>
    private AudioRouteEvent BuildEvent(
        AudioRouteReason reason, int hresult, long oldGen, long newGen, int attempts, string detail)
    {
        lock (_gate)
        {
            return new AudioRouteEvent(reason, hresult, oldGen, newGen,
                                       _lastTrusted?.Position ?? -1, _lastTrusted?.SampledAtClockTicks ?? -1,
                                       attempts, detail);
        }
    }
}
