using Banned.Video.Playback.Models;

namespace Banned.Video.Playback.Services;

/// <summary>
///     <para>纯托管播放命令与状态机协调器：串行管理三轴独立状态、代次隔离、不可取消清理所有权及锁外有序快照与轴状态派发。</para>
///     <para>Pure-managed playback command and state-machine coordinator serializing three-axis state, generation isolation, non-cancellable cleanup ownership and lock-free ordered snapshot and axis dispatch.</para>
/// </summary>
internal sealed class PlaybackController : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly IPlayerSessionBackend _backend;
    private readonly Queue<PlayerSnapshot> _dispatchQueue = new();
    private readonly List<IPlayerSessionInstance> _stalePendingClose = [];
    private readonly List<(long Generation, TaskCompletionSource Done)> _inFlightOpens = [];

    private PlayerState _state = PlayerState.Empty;
    private BufferingReason _bufferingReason, _backendBuffering;
    private long _commandId, _sessionGeneration, _segmentGeneration;
    private string? _sourcePath;
    private TimeSpan _position;
    private TimeSpan? _duration;
    private bool _canSeek, _isPausedByUser, _isBlockedBySystem, _isDetached, _pauseRequestedDuringOpen;
    private int _endedCount;
    private PlayerFaultInfo? _fault;
    private IPlayerSessionInstance? _activeInstance, _pendingCloseInstance, _forwardedInstance;
    private bool _forwardedPaused, _forwardedBlocked, _forwardedDetached;
    private Task? _closeInFlightTask;
    private TaskCompletionSource? _forwardingDrained;
    private CancellationTokenSource? _openCts;
    private bool _disposing, _disposed, _dispatching, _forwarding;
    private PlayerSnapshot _snapshot;

    /// <summary>
    ///     <para>使用指定会话后端创建处于 <see cref="PlayerState.Empty" /> 状态的控制器。</para>
    ///     <para>Creates a controller initialized in <see cref="PlayerState.Empty" /> using the specified session backend.</para>
    /// </summary>
    internal PlaybackController(IPlayerSessionBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _snapshot = PublishSnapshotLocked(enqueue: false);
    }

    /// <summary>
    ///     <para>在快照原子更新后于锁外按发布顺序触发；允许事件处理程序同步或异步重入发起新命令。</para>
    ///     <para>Raised outside internal locks in publication order after each snapshot update; handlers may reenter synchronously or asynchronously.</para>
    /// </summary>
    internal event Action<PlayerSnapshot>? SnapshotChanged;

    /// <summary>
    ///     <para>最近一次发布的不可变状态快照。</para>
    ///     <para>Most recently published immutable state snapshot.</para>
    /// </summary>
    internal PlayerSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    /// <summary>
    ///     <para>校验路径并打开新媒体源；取消在途打开并在开启新会话前完成旧会话与残留实例的不可取消清理。</para>
    ///     <para>Validates the path and opens a new source, canceling any in-flight open and completing non-cancellable cleanup of previous and stale sessions first.</para>
    /// </summary>
    internal async Task OpenAsync(string path, bool autoPlay = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        long generation;
        CancellationTokenSource openCts;
        CancellationTokenSource? previousOpenCts;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _disposing, this);
            openCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            generation = ++_sessionGeneration;
            _segmentGeneration++;
            _commandId++;
            previousOpenCts = _openCts;
            _openCts = openCts;
            _sourcePath = path;
            _state = PlayerState.Opening;
            _bufferingReason = _backendBuffering = BufferingReason.None;
            _position = TimeSpan.Zero;
            _duration = null;
            _canSeek = _pauseRequestedDuringOpen = false;
            _isPausedByUser = !autoPlay;
            _endedCount = 0;
            _fault = null;
            if (_activeInstance is not null)
            {
                _pendingCloseInstance = _activeInstance;
                _activeInstance = null;
            }
            PublishSnapshotLocked();
        }

        (long Generation, TaskCompletionSource Done)? openEntry = null;
        bool openCtsDisposed = false;
        try
        {
            try { previousOpenCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            DrainSnapshotEvents();

            // 派发 Opening 快照后先复核代次，再不可取消清理旧会话及残留实例，最后在调用后端前登记在途打开（避免清理失败派发 Failed 时同步重入 Close/Dispose 自死锁）。
            lock (_gate)
            {
                if (_disposed || _disposing || generation != _sessionGeneration)
                    throw new OperationCanceledException("Open request superseded or canceled.", openCts.Token);
            }

            await EnsurePreviousSessionClosedAsync(generation).ConfigureAwait(false);
            bool staleBeforeBackend = false;
            lock (_gate)
            {
                if (_disposed || _disposing || generation != _sessionGeneration || openCts.IsCancellationRequested)
                {
                    staleBeforeBackend = true;
                }
                else
                {
                    openEntry = (generation, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                    _inFlightOpens.Add(openEntry.Value);
                }
            }
            if (staleBeforeBackend)
            {
                SettleOpenOutcome(generation, cancellationToken, error: null);
                throw new OperationCanceledException("Open request superseded or canceled.", openCts.Token);
            }

            PlayerOpenResult opened;
            try
            {
                opened = await _backend.OpenAsync(path, generation, openCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error)
            {
                ReleaseInFlightOpen(ref openEntry, openCts);
                bool stale = IsStaleOpen(generation, openCts);
                SettleOpenOutcome(generation, cancellationToken, stale ? null : error);
                throw;
            }
            catch (Exception error)
            {
                ReleaseInFlightOpen(ref openEntry, openCts);
                if (IsStaleOpen(generation, openCts))
                {
                    SettleOpenOutcome(generation, cancellationToken, error: null);
                    throw new OperationCanceledException("Open request superseded or canceled.", cancellationToken);
                }
                SettleOpenOutcome(generation, cancellationToken, error);
                throw;
            }

            bool adopt = false;
            TaskCompletionSource? adoptedDone = null;
            lock (_gate)
            {
                if (!_disposed && !_disposing && generation == _sessionGeneration &&
                    !openCts.IsCancellationRequested && _pendingCloseInstance is null)
                {
                    adopt = true;
                    _activeInstance = opened.Instance;
                    _duration = opened.Duration;
                    _canSeek = opened.CanSeek;
                    _position = opened.InitialPosition;
                    _backendBuffering = BufferingReason.None;
                    if (ReferenceEquals(_openCts, openCts)) _openCts = null;
                    if (openEntry is { } entry)
                    {
                        _inFlightOpens.Remove(entry);
                        adoptedDone = entry.Done;
                        openEntry = null;
                    }
                    ApplyActiveStateLocked(justOpened: true);
                    PublishSnapshotLocked();
                }
            }

            if (!adopt)
            {
                await DisposeStaleInstanceAsync(opened.Instance, generation, openEntry, openCts).ConfigureAwait(false);
                ReleaseInFlightOpen(ref openEntry, openCts);
                SettleOpenOutcome(generation, cancellationToken, error: null);
                throw new OperationCanceledException("Open request superseded or canceled.", openCts.Token);
            }

            openCts.Dispose();
            openCtsDisposed = true;
            adoptedDone?.TrySetResult();
            DrainInstanceForwarding();
            DrainSnapshotEvents();
        }
        finally
        {
            ReleaseInFlightOpen(ref openEntry, openCts);
            if (!openCtsDisposed) openCts.Dispose();
        }
    }

    /// <summary>
    ///     <para>请求播放当前源；停止、自然结束或故障态时从头重开，否则仅更新用户播放意图并保持幂等。</para>
    ///     <para>Requests playback of the current source, reopening from the start when stopped, ended or failed, and remaining idempotent otherwise.</para>
    /// </summary>
    internal Task PlayAsync(CancellationToken cancellationToken = default)
    {
        string? reopenPath = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _disposing, this);
            if (string.IsNullOrWhiteSpace(_sourcePath))
                throw new InvalidOperationException("No media source is set.");

            if (_state is PlayerState.Stopped or PlayerState.Ended or PlayerState.Failed ||
                (_activeInstance is null && _state != PlayerState.Opening))
            {
                reopenPath = _sourcePath;
            }
            else
            {
                _commandId++;
                _isPausedByUser = _pauseRequestedDuringOpen = false;
                if (_state != PlayerState.Opening) ApplyActiveStateLocked(justOpened: false);
                PublishSnapshotLocked();
            }
        }

        if (reopenPath is not null) return OpenAsync(reopenPath, autoPlay: true, cancellationToken);
        DrainInstanceForwarding();
        DrainSnapshotEvents();
        return Task.CompletedTask;
    }

    /// <summary>
    ///     <para>设置用户主动暂停意图并冻结位置；打开途中调用时抑制打开完成后的自动播放。</para>
    ///     <para>Sets explicit user pause intent and freezes position; suppresses auto-play when called during Opening.</para>
    /// </summary>
    internal Task PauseAsync()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _disposing, this);
            _commandId++;
            _isPausedByUser = true;
            if (_state == PlayerState.Opening) _pauseRequestedDuringOpen = true;
            else if (_state is PlayerState.Playing or PlayerState.Buffering or PlayerState.Ready)
            {
                _state = PlayerState.Paused;
                _bufferingReason = BufferingReason.None;
            }
            PublishSnapshotLocked();
        }
        DrainInstanceForwarding();
        DrainSnapshotEvents();
        return Task.CompletedTask;
    }

    /// <summary>
    ///     <para>打断在途打开并不可取消地停止释放当前会话与残留实例，保留源路径与归零位置，绝不触发自然结束。</para>
    ///     <para>Interrupts in-flight opens and non-cancellably stops and closes active and stale sessions without emitting Ended.</para>
    /// </summary>
    internal Task StopAsync() => StopOrCloseCoreAsync(clearSource: false, forDispose: false);

    /// <summary>
    ///     <para>停止会话并清空源路径、时长、位置与故障；清理失败时保留旧会话所有权供后续重试。</para>
    ///     <para>Stops the session and clears source, duration, position and fault, retaining ownership for retry on cleanup failure.</para>
    /// </summary>
    internal Task CloseAsync() => StopOrCloseCoreAsync(clearSource: true, forDispose: false);

    /// <summary>
    ///     <para>不可取消地终止协调器生命周期；等待在途打开退出并清理全部残留实例，失败时保留所有权允许重试。</para>
    ///     <para>Non-cancellably terminates controller lifetime, draining in-flight opens and all stale instances, retaining ownership for retry on failure.</para>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        bool alreadyDone;
        lock (_gate)
        {
            alreadyDone = _disposed && _activeInstance is null && _pendingCloseInstance is null && _stalePendingClose.Count == 0;
            if (!alreadyDone) _disposing = true;
        }
        if (alreadyDone) return;
        await StopOrCloseCoreAsync(clearSource: true, forDispose: true).ConfigureAwait(false);
        lock (_gate) _disposed = true;
    }

    /// <summary>
    ///     <para>更新系统焦点或路由阻塞轴；解除阻塞绝不覆盖用户主动暂停意图。</para>
    ///     <para>Updates the system focus or route blocking axis without ever overriding explicit user pause intent.</para>
    /// </summary>
    internal void SetSystemBlocked(bool blocked) => UpdateExternalAxis(isDetachedAxis: false, blocked);

    /// <summary>
    ///     <para>更新宿主视觉树脱离轴；重新附着绝不覆盖用户主动暂停意图。</para>
    ///     <para>Updates the visual-tree detachment axis without ever overriding explicit user pause intent.</para>
    /// </summary>
    internal void SetDetached(bool detached) => UpdateExternalAxis(isDetachedAxis: true, detached);

    /// <summary>
    ///     <para>接收后端自然结束通知；按代次与实例严格过滤，且同一会话最多通知一次。</para>
    ///     <para>Handles a backend natural-end notification with strict generation/instance filtering, emitting Ended at most once per session.</para>
    /// </summary>
    internal void NotifyEnded(long sessionGeneration, IPlayerSessionInstance instance)
    {
        lock (_gate)
        {
            if (!IsCurrentInstanceLocked(sessionGeneration, instance) ||
                _state is PlayerState.Ended or PlayerState.Stopped or PlayerState.Failed)
                return;
            _state = PlayerState.Ended;
            _bufferingReason = BufferingReason.None;
            _endedCount++;
            PublishSnapshotLocked();
        }
        DrainSnapshotEvents();
    }

    /// <summary>
    ///     <para>接收后端不可恢复故障通知；过期代次的迟到故障被静默忽略，绝不覆盖新源状态。</para>
    ///     <para>Handles a backend unrecoverable fault notification; stale generations are ignored so new sources are never overwritten.</para>
    /// </summary>
    internal void NotifyFailed(long sessionGeneration, IPlayerSessionInstance instance, PlayerFaultInfo fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        lock (_gate)
        {
            if (!IsCurrentInstanceLocked(sessionGeneration, instance) ||
                _state is PlayerState.Stopped or PlayerState.Failed)
                return;
            _state = PlayerState.Failed;
            _bufferingReason = BufferingReason.None;
            _fault = fault;
            PublishSnapshotLocked();
        }
        DrainSnapshotEvents();
    }

    /// <summary>
    ///     <para>接收后端缓冲原因更新；仅在用户未暂停且会话活跃时在 Playing 与 Buffering 间切换。</para>
    ///     <para>Handles backend buffering updates, toggling Playing and Buffering only while unpaused and active.</para>
    /// </summary>
    internal void NotifyBuffering(long sessionGeneration, IPlayerSessionInstance instance, BufferingReason reason)
    {
        lock (_gate)
        {
            if (!IsCurrentInstanceLocked(sessionGeneration, instance) || _backendBuffering == reason) return;
            _backendBuffering = reason;
            if (ApplyActiveStateLocked(justOpened: false)) PublishSnapshotLocked();
        }
        DrainSnapshotEvents();
    }

    /// <summary>
    ///     <para>接收后端媒体位置推进；用户暂停、自然结束、已停止或故障状态下冻结位置不更新。</para>
    ///     <para>Handles backend media position updates while keeping position frozen when paused, ended, stopped or faulted.</para>
    /// </summary>
    internal void NotifyPosition(long sessionGeneration, IPlayerSessionInstance instance, TimeSpan position)
    {
        lock (_gate)
        {
            if (!IsCurrentInstanceLocked(sessionGeneration, instance) ||
                _isPausedByUser ||
                _state is PlayerState.Paused or PlayerState.Ended or PlayerState.Stopped or PlayerState.Failed)
                return;
            _position = position;
            PublishSnapshotLocked();
        }
        DrainSnapshotEvents();
    }

    /// <summary>
    ///     <para>更新系统阻塞或视觉树脱离轴：轴值变化即刷新快照，并经单消费者循环锁外转发给活动会话。</para>
    ///     <para>Updates the system-blocked or detached axis, always publishing a snapshot on change and forwarding via the single-consumer loop.</para>
    /// </summary>
    private void UpdateExternalAxis(bool isDetachedAxis, bool value)
    {
        lock (_gate)
        {
            if (_disposed || _disposing) return;
            ref bool axis = ref isDetachedAxis ? ref _isDetached : ref _isBlockedBySystem;
            if (axis == value) return;
            axis = value;
            ApplyActiveStateLocked(justOpened: false);
            PublishSnapshotLocked();
        }
        DrainInstanceForwarding();
        DrainSnapshotEvents();
    }

    /// <summary>
    ///     <para>执行停止、关闭或销毁共用的按代次取消打开、排空旧打开与不可取消会话清理流程。</para>
    ///     <para>Runs the shared generation-scoped open drain and non-cancellable cleanup flow for Stop, Close and Dispose.</para>
    /// </summary>
    private async Task StopOrCloseCoreAsync(bool clearSource, bool forDispose)
    {
        long generation;
        CancellationTokenSource? openCts;
        List<Task>? waitOpens = null;
        lock (_gate)
        {
            if (!forDispose) ObjectDisposedException.ThrowIf(_disposed || _disposing, this);
            generation = ++_sessionGeneration;
            _segmentGeneration++;
            _commandId++;
            openCts = _openCts;
            _openCts = null;
            _backendBuffering = BufferingReason.None;
            _endedCount = 0;
            if (_activeInstance is not null)
            {
                _pendingCloseInstance = _activeInstance;
                _activeInstance = null;
            }
            for (int i = 0; i < _inFlightOpens.Count; i++)
            {
                if (_inFlightOpens[i].Generation < generation)
                    (waitOpens ??= []).Add(_inFlightOpens[i].Done.Task);
            }
        }

        try { openCts?.Cancel(); }
        catch (ObjectDisposedException) { }

        if (waitOpens is not null) await Task.WhenAll(waitOpens).ConfigureAwait(false);
        lock (_gate)
        {
            // 若等待旧打开退出期间已被更新命令取代，直接退出，绝不越权清理或覆写新会话状态。
            if (!forDispose && generation != _sessionGeneration) return;
        }

        await EnsurePreviousSessionClosedAsync(generation).ConfigureAwait(false);

        lock (_gate)
        {
            if (generation != _sessionGeneration && !forDispose) return;
            _position = TimeSpan.Zero;
            _bufferingReason = BufferingReason.None;
            _isPausedByUser = _pauseRequestedDuringOpen = false;
            _fault = null;
            if (clearSource)
            {
                _sourcePath = null;
                _duration = null;
                _canSeek = false;
                _state = PlayerState.Empty;
            }
            else _state = PlayerState.Stopped;
            PublishSnapshotLocked();
        }
        DrainSnapshotEvents();
    }

    /// <summary>
    ///     <para>单飞执行待关闭会话及所有残留过期实例的不可取消清理，关闭前先等锁外三轴转发退出。</para>
    ///     <para>Single-flights non-cancellable cleanup of pending and stale sessions after waiting for in-flight axis forwarding to exit.</para>
    /// </summary>
    private async Task EnsurePreviousSessionClosedAsync(long callerGeneration)
    {
        while (true)
        {
            Task? existing = null;
            IPlayerSessionInstance? target = null;
            bool isStaleTarget = false;
            TaskCompletionSource? ownTcs = null;
            lock (_gate)
            {
                if (_closeInFlightTask is not null)
                {
                    existing = _closeInFlightTask;
                }
                else if (_pendingCloseInstance is not null)
                {
                    target = _pendingCloseInstance;
                    ownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _closeInFlightTask = ownTcs.Task;
                }
                else if (_stalePendingClose.Count > 0)
                {
                    target = _stalePendingClose[0];
                    isStaleTarget = true;
                    ownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _closeInFlightTask = ownTcs.Task;
                }
                else return;
            }
            if (existing is not null)
            {
                await existing.ConfigureAwait(false);
                continue;
            }

            try
            {
                Task? waitForwarding;
                lock (_gate)
                    waitForwarding = _forwarding
                        ? (_forwardingDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                        : null;
                if (waitForwarding is not null) await waitForwarding.ConfigureAwait(false);

                target!.RequestStop();
                await target.CloseAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    if (isStaleTarget) _stalePendingClose.Remove(target);
                    else if (ReferenceEquals(_pendingCloseInstance, target)) _pendingCloseInstance = null;
                    _closeInFlightTask = null;
                }
                ownTcs!.TrySetResult();
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    _closeInFlightTask = null;
                    _state = PlayerState.Failed;
                    _bufferingReason = BufferingReason.None;
                    _fault = new PlayerFaultInfo(PlaybackFaultStage.Cleanup, error.Message, callerGeneration);
                    PublishSnapshotLocked();
                }
                ownTcs!.TrySetException(error);
                DrainSnapshotEvents();
                throw;
            }
        }
    }

    /// <summary>
    ///     <para>清理过期后端实例；失败时当前代次上报清理故障，已被新源替换时登记到残留列表并在事件派发前解除在途登记。</para>
    ///     <para>Closes a stale backend instance; on failure, reports cleanup fault if current or records it in the stale list, releasing in-flight registration before event dispatch.</para>
    /// </summary>
    private async Task DisposeStaleInstanceAsync(
        IPlayerSessionInstance stale, long generation,
        (long Generation, TaskCompletionSource Done)? openEntry, CancellationTokenSource openCts)
    {
        try
        {
            stale.RequestStop();
            await stale.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            bool retainForCurrent;
            TaskCompletionSource? done = null;
            lock (_gate)
            {
                retainForCurrent = generation == _sessionGeneration && !_disposed && !_disposing;
                if (retainForCurrent)
                {
                    _pendingCloseInstance = stale;
                    _state = PlayerState.Failed;
                    _bufferingReason = BufferingReason.None;
                    _fault = new PlayerFaultInfo(PlaybackFaultStage.Cleanup, error.Message, generation);
                    PublishSnapshotLocked();
                }
                else if (!_stalePendingClose.Contains(stale))
                {
                    // 不吞旧实例所有权，留待后续打开/停止/关闭/销毁重试清理；同时绝不覆盖新源状态与 Fault。
                    _stalePendingClose.Add(stale);
                }
                if (ReferenceEquals(_openCts, openCts)) _openCts = null;
                if (openEntry is { } entry && _inFlightOpens.Remove(entry)) done = entry.Done;
            }
            done?.TrySetResult();
            if (retainForCurrent)
            {
                DrainSnapshotEvents();
                throw;
            }
        }
    }

    /// <summary>
    ///     <para>幂等解除指定在途打开登记并唤醒等待该代次的关闭流程。</para>
    ///     <para>Idempotently unregisters an in-flight open entry and signals any waiters for that generation.</para>
    /// </summary>
    private void ReleaseInFlightOpen(
        ref (long Generation, TaskCompletionSource Done)? openEntry, CancellationTokenSource openCts)
    {
        TaskCompletionSource? done = null;
        lock (_gate)
        {
            if (ReferenceEquals(_openCts, openCts)) _openCts = null;
            if (openEntry is { } entry)
            {
                _inFlightOpens.Remove(entry);
                done = entry.Done;
                openEntry = null;
            }
        }
        done?.TrySetResult();
    }

    /// <summary>
    ///     <para>结算当前代次打开取消或失败；用户取消回到 Stopped，异常进入 Failed。</para>
    ///     <para>Settles cancellation or failure of the current open generation: Stopped on caller cancel, Failed on error.</para>
    /// </summary>
    private void SettleOpenOutcome(long generation, CancellationToken callerToken, Exception? error)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_disposed || _disposing || generation != _sessionGeneration) return;
            if (error is not null)
            {
                _state = PlayerState.Failed;
                _bufferingReason = BufferingReason.None;
                _fault = new PlayerFaultInfo(PlaybackFaultStage.Open, error.Message, generation);
                PublishSnapshotLocked();
                changed = true;
            }
            else if (callerToken.IsCancellationRequested && _state == PlayerState.Opening)
            {
                _state = PlayerState.Stopped;
                _bufferingReason = BufferingReason.None;
                _position = TimeSpan.Zero;
                PublishSnapshotLocked();
                changed = true;
            }
        }
        if (changed) DrainSnapshotEvents();
    }

    /// <summary>
    ///     <para>单消费者锁外三轴转发循环：按当前活动实例收敛转发最新暂停/阻塞/脱离态，退出时唤醒关闭等待者。</para>
    ///     <para>Single-consumer lock-free three-axis forwarding loop converging latest pause/block/detach states to the active instance and signaling close waiters on exit.</para>
    /// </summary>
    private void DrainInstanceForwarding()
    {
        lock (_gate)
        {
            if (_forwarding) return;
            _forwarding = true;
        }
        TaskCompletionSource? drained = null;
        try
        {
            while (true)
            {
                IPlayerSessionInstance? target;
                bool sendPaused, sendBlocked, sendDetached;
                bool paused, blocked, detached;
                lock (_gate)
                {
                    target = _activeInstance;
                    if (target is null)
                    {
                        _forwardedInstance = null;
                        _forwarding = false;
                        drained = _forwardingDrained;
                        _forwardingDrained = null;
                        break;
                    }
                    bool isNew = !ReferenceEquals(_forwardedInstance, target);
                    (paused, blocked, detached) = (_isPausedByUser, _isBlockedBySystem, _isDetached);
                    sendPaused = isNew || _forwardedPaused != paused;
                    sendBlocked = isNew || _forwardedBlocked != blocked;
                    sendDetached = isNew || _forwardedDetached != detached;
                    if (!sendPaused && !sendBlocked && !sendDetached)
                    {
                        _forwarding = false;
                        drained = _forwardingDrained;
                        _forwardingDrained = null;
                        break;
                    }
                    _forwardedInstance = target;
                    (_forwardedPaused, _forwardedBlocked, _forwardedDetached) = (paused, blocked, detached);
                }

                if (sendPaused) target.SetUserPaused(paused);
                if (sendBlocked) target.SetSystemBlocked(blocked);
                if (sendDetached) target.SetDetached(detached);
            }
        }
        catch
        {
            lock (_gate)
            {
                _forwarding = false;
                drained = _forwardingDrained;
                _forwardingDrained = null;
            }
            throw;
        }
        finally
        {
            drained?.TrySetResult();
        }
    }

    /// <summary>
    ///     <para>按序在锁外派发所有已发布快照，支持事件处理程序同步或异步重入而不死锁。</para>
    ///     <para>Dispatches all published snapshots outside the lock in order, supporting synchronous and asynchronous reentrancy without deadlock.</para>
    /// </summary>
    private void DrainSnapshotEvents()
    {
        lock (_gate)
        {
            if (_dispatching) return;
            _dispatching = true;
        }
        try
        {
            while (true)
            {
                PlayerSnapshot next;
                lock (_gate)
                {
                    if (_dispatchQueue.Count == 0)
                    {
                        _dispatching = false;
                        return;
                    }
                    next = _dispatchQueue.Dequeue();
                }
                SnapshotChanged?.Invoke(next);
            }
        }
        catch
        {
            lock (_gate) _dispatching = false;
            throw;
        }
    }

    /// <summary>
    ///     <para>在锁内根据三轴状态与后端缓冲原因重算活动会话有效状态，返回状态或缓冲原因是否发生变化。</para>
    ///     <para>Recomputes effective active session state from the three axes and backend buffering under lock, returning whether state or reason changed.</para>
    /// </summary>
    private bool ApplyActiveStateLocked(bool justOpened)
    {
        if (!justOpened && (_activeInstance is null || _isPausedByUser ||
            _state is not (PlayerState.Playing or PlayerState.Buffering or PlayerState.Ready or PlayerState.Paused)))
            return false;

        PlayerState prevState = _state;
        BufferingReason prevReason = _bufferingReason;
        if (_isPausedByUser)
        {
            _state = justOpened && !_pauseRequestedDuringOpen ? PlayerState.Ready : PlayerState.Paused;
            _bufferingReason = BufferingReason.None;
        }
        else if (_isBlockedBySystem || _isDetached)
        {
            _state = PlayerState.Buffering;
            _bufferingReason = BufferingReason.SystemInterrupted;
        }
        else if (_backendBuffering != BufferingReason.None)
        {
            _state = PlayerState.Buffering;
            _bufferingReason = _backendBuffering;
        }
        else
        {
            _state = PlayerState.Playing;
            _bufferingReason = BufferingReason.None;
        }
        return prevState != _state || prevReason != _bufferingReason;
    }

    /// <summary>
    ///     <para>判断打开操作是否已被新代次、销毁或令牌取消取代。</para>
    ///     <para>Checks whether an open has been superseded by a newer generation, disposal or cancellation.</para>
    /// </summary>
    private bool IsStaleOpen(long generation, CancellationTokenSource openCts)
    {
        lock (_gate) return _disposed || _disposing || generation != _sessionGeneration || openCts.IsCancellationRequested;
    }

    /// <summary>
    ///     <para>校验回调所属代次与实例是否仍为当前活动会话。</para>
    ///     <para>Verifies whether a callback's generation and instance still match the current active session.</para>
    /// </summary>
    private bool IsCurrentInstanceLocked(long sessionGeneration, IPlayerSessionInstance instance) =>
        !_disposed && !_disposing && sessionGeneration == _sessionGeneration && ReferenceEquals(instance, _activeInstance);

    /// <summary>
    ///     <para>在锁内构造并发布最新不可变快照，按需入队等待锁外有序派发。</para>
    ///     <para>Builds and publishes the latest immutable snapshot under lock and optionally enqueues it for ordered lock-free dispatch.</para>
    /// </summary>
    private PlayerSnapshot PublishSnapshotLocked(bool enqueue = true)
    {
        bool hasActive = _activeInstance is not null || _pendingCloseInstance is not null || _stalePendingClose.Count > 0;
        _snapshot = new PlayerSnapshot(
            _state, _bufferingReason, _commandId, _sessionGeneration, _segmentGeneration,
            _sourcePath, _position, _duration, _canSeek, _isPausedByUser, _isBlockedBySystem,
            _isDetached, _endedCount, _fault, hasActive);
        if (enqueue) _dispatchQueue.Enqueue(_snapshot);
        return _snapshot;
    }
}
