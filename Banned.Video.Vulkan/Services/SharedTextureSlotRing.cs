using Banned.Video.Core.Models;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>共享纹理槽位从获取到消费者归还的状态。</para>
///     <para>State of a shared texture slot from acquisition through consumer return.</para>
/// </summary>
internal enum SharedTextureSlotState
{
    /// <summary>
    ///     <para>槽位空闲，可被引擎重新获取。</para>
    ///     <para>The slot is free and can be acquired by the engine again.</para>
    /// </summary>
    Free = 0,

    /// <summary>
    ///     <para>槽位已被引擎获取，命令仍在录制或等待 GPU 执行。</para>
    ///     <para>The slot is acquired by the engine while its commands are still recorded or awaiting GPU execution.</para>
    /// </summary>
    Rendering = 1,

    /// <summary>
    ///     <para>槽位已提交给 UI 消费者，正在等待消费完成通知。</para>
    ///     <para>The slot is handed to the UI consumer and awaits its completion notification.</para>
    /// </summary>
    PendingConsumer = 2,

    /// <summary>
    ///     <para>消费者已报告失败，互斥键状态未知，槽位停止复用。</para>
    ///     <para>The consumer reported failure, so the slot is excluded from reuse because its mutex key is unknown.</para>
    /// </summary>
    ConsumerFailed = 3,
}

/// <summary>
///     <para>共享纹理环的纯状态机，按世代与槽位索引跟踪槽位状态，不接触任何图形 API 类型。</para>
///     <para>The pure state machine of a shared texture ring tracking slot state by generation and slot index without touching any graphics API type.</para>
/// </summary>
/// <remarks>
///     <para>
///         本类型只用单个 <see cref="object" /> 锁包裹全部读写，因此 <see cref="Complete" /> 可以从任意线程调用；
///         所有方法在稳态下不产生托管堆分配。世代从 <c>1</c> 开始，只有 <see cref="RestartClean" /> 会把它复位为 <c>0</c>。
///         过期世代的归还计数独立记录，只有计数归零后才由 <see cref="TryReclaimRetiredGeneration" /> 交出该世代，
///         保证旧世代令牌永远不能释放新世代的槽位。
///     </para>
///     <para>
///         A single <see cref="object" /> lock guards every read and write, so <see cref="Complete" /> may be called from any
///         thread, and no method allocates on the managed heap in steady state. Generations start at <c>1</c>; only
///         <see cref="RestartClean" /> resets them to <c>0</c>. Returns of expired generations are counted separately and a
///         generation is only handed out by <see cref="TryReclaimRetiredGeneration" /> once its count reaches zero, guaranteeing
///         that an old token can never release a new-generation slot.
///     </para>
/// </remarks>
internal sealed class SharedTextureSlotRing
{
    private readonly object _sync = new();
    private readonly SharedTextureSlotState[] _states;
    private readonly List<ExpiredGeneration> _expiredGenerations = new();

    private long _generation = 1;

/// <summary>
///     <para>按指定槽位数量创建初始世代为 <c>1</c> 且全部空闲的槽位环。</para>
///     <para>Creates a ring with the specified slot count, generation <c>1</c>, and every slot free.</para>
/// </summary>
/// <param name="slotCount">
///     <para>槽位数量，必须为正。</para>
///     <para>The slot count; must be positive.</para>
/// </param>
internal SharedTextureSlotRing(int slotCount)
        : this(slotCount, 1)
    {
    }

    // 世代起点由调用方给定：重建目标时传入比上一个环更大的起点，
    // 使跨重挂仍在途的旧令牌因为世代号不同而无法归还到新环的槽位。
    private SharedTextureSlotRing(int slotCount, long initialGeneration)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialGeneration);
        _states = new SharedTextureSlotState[slotCount];
        _generation = initialGeneration;
    }

    // 创建从指定世代开始的全新槽位环，供同一引擎在重建共享目标时沿用递增的世代号。
    internal static SharedTextureSlotRing StartingAt(int slotCount, long initialGeneration) =>
        new(slotCount, initialGeneration);

    /// <summary>
    ///     <para>获取槽位总数。</para>
    ///     <para>Gets the total slot count.</para>
    /// </summary>
    internal int SlotCount => _states.Length;

    /// <summary>
    ///     <para>获取当前世代，从 <c>1</c> 开始；<see cref="RestartClean" /> 之后为 <c>0</c>。</para>
    ///     <para>Gets the current generation, starting at <c>1</c> and becoming <c>0</c> after <see cref="RestartClean" />.</para>
    /// </summary>
    internal long Generation
    {
        get
        {
            lock (_sync) return _generation;
        }
    }

    /// <summary>
    ///     <para>获取当前世代中等待消费者归还的槽位数量。</para>
    ///     <para>Gets the number of slots in the current generation awaiting consumer return.</para>
    /// </summary>
    internal int InConsumerCount
    {
        get
        {
            lock (_sync) return CountPendingConsumerSlots();
        }
    }

    private int CountPendingConsumerSlots()
    {
        int count = 0;
        for (int i = 0; i < _states.Length; i++)
        {
            if (_states[i] == SharedTextureSlotState.PendingConsumer) count++;
        }

        return count;
    }

    /// <summary>
    ///     <para>获取全部过期世代尚未归还的槽位数量。</para>
    ///     <para>Gets the number of unrecovered slots across every expired generation.</para>
    /// </summary>
    internal int RetiredInConsumerCount
    {
        get
        {
            lock (_sync)
            {
                int count = 0;
                for (int i = 0; i < _expiredGenerations.Count; i++) count += _expiredGenerations[i].PendingCount;
                return count;
            }
        }
    }

    /// <summary>
    ///     <para>判断任一世代是否仍有未归还的帧令牌。</para>
    ///     <para>Checks whether any generation still has outstanding frame tokens.</para>
    /// </summary>
    internal bool HasOutstandingConsumers
    {
        get
        {
            lock (_sync)
            {
                if (HasPendingConsumerSlots()) return true;

                for (int i = 0; i < _expiredGenerations.Count; i++)
                {
                    if (_expiredGenerations[i].PendingCount > 0) return true;
                }

                return false;
            }
        }
    }

    /// <summary>
    ///     <para>获取当前世代中处于空闲状态的槽位数量。</para>
    ///     <para>Gets the number of free slots in the current generation.</para>
    /// </summary>
    internal int FreeCount
    {
        get
        {
            lock (_sync)
            {
                int count = 0;
                for (int i = 0; i < _states.Length; i++)
                {
                    if (_states[i] == SharedTextureSlotState.Free) count++;
                }

                return count;
            }
        }
    }

    /// <summary>
    ///     <para>尝试获取一个空闲槽位并把它标记为渲染中。</para>
    ///     <para>Tries to acquire a free slot and marks it as rendering.</para>
    /// </summary>
    /// <param name="token">
    ///     <para>成功时返回当前世代与新占用槽位的令牌；没有空闲槽位时为 <see cref="SharedTextureFrameToken.Invalid" />。</para>
    ///     <para>On success, the token of the current generation and the newly occupied slot; otherwise <see cref="SharedTextureFrameToken.Invalid" />.</para>
    /// </param>
    /// <returns>
    ///     <para>成功获取槽位时为 <see langword="true" />；所有槽位均被占用时为 <see langword="false" />，此时状态保持不变。</para>
    ///     <para><see langword="true" /> when a slot was acquired; <see langword="false" /> when every slot is taken, leaving all state unchanged.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         经历过 <see cref="RestartClean" /> 的状态机世代为 <c>0</c>，此时首次获取会把世代推进到 <c>1</c>，
    ///         保证交出的令牌始终满足 <see cref="SharedTextureFrameToken.IsValid" />。
    ///     </para>
    ///     <para>
    ///         A state machine that went through <see cref="RestartClean" /> sits at generation <c>0</c>; the first acquire then advances it
    ///         to <c>1</c> so every handed-out token satisfies <see cref="SharedTextureFrameToken.IsValid" />.
    ///     </para>
    /// </remarks>
    internal bool TryAcquireFreeSlot(out SharedTextureFrameToken token) => TryAcquireFrom(0, out token);

    /// <summary>
    ///     <para>从指定槽开始循环查找，跳过仍在使用的槽。</para>
    ///     <para>Searches cyclically from the given slot, skipping slots still in use.</para>
    /// </summary>
    internal bool TryAcquireFrom(int start, out SharedTextureFrameToken token)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)start, (uint)_states.Length);
        lock (_sync)
        {
            // RestartClean 把世代复位为 0；重新启用时从 1 开始，避免交出世代为 0 的无效令牌。
            if (_generation == 0) _generation = 1;

            for (int offset = 0; offset < _states.Length; offset++)
            {
                int i = (start + offset) % _states.Length;
                if (_states[i] != SharedTextureSlotState.Free) continue;

                _states[i] = SharedTextureSlotState.Rendering;
                token = new SharedTextureFrameToken(_generation, i);
                return true;
            }

            token = SharedTextureFrameToken.Invalid;
            return false;
        }
    }

    /// <summary>
    ///     <para>把已获取的槽位标记为已提交给消费者，状态由渲染中转为等待归还。</para>
    ///     <para>Marks an acquired slot as submitted to the consumer, moving it from rendering to awaiting return.</para>
    /// </summary>
    /// <param name="token">
    ///     <para>必须属于当前世代且对应槽位正处于渲染中。</para>
    ///     <para>Must belong to the current generation and refer to a slot currently rendering.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>令牌世代不是当前世代、槽位索引越界，或该槽位不处于渲染中状态。</para>
    ///     <para>The token generation is not current, the slot index is out of range, or the slot is not in the rendering state.</para>
    /// </exception>
    internal void MarkSubmitted(SharedTextureFrameToken token)
    {
        lock (_sync)
        {
            if (token.Generation != _generation ||
                !IsSlotInRange(token.SlotIndex) ||
                _states[token.SlotIndex] != SharedTextureSlotState.Rendering)
            {
                throw new InvalidOperationException(
                    $"帧令牌（世代 {token.Generation}、槽位 {token.SlotIndex}）不是当前世代的渲染中帧，不能标记为已提交。");
            }

            _states[token.SlotIndex] = SharedTextureSlotState.PendingConsumer;
        }
    }

    /// <summary>
    ///     <para>接收槽位的消费完成通知。成功时恢复为空闲，失败时禁用该槽位。过期世代只递减归还计数。</para>
    ///     <para>Accepts a slot's completion notification. Success frees the slot, failure disables it, and expired generations only decrement their return counters.</para>
    /// </summary>
    /// <param name="token">
    ///     <para>待归还的帧令牌，可以来自任意世代。</para>
    ///     <para>The frame token to return, possibly from any generation.</para>
    /// </param>
    /// <param name="succeeded">
    ///     <para>消费者是否已成功完成使用并归还互斥键。</para>
    ///     <para>Whether the consumer successfully finished using the slot and returned its mutex key.</para>
    /// </param>
    /// <returns>
    ///     <para>收到当前世代等待中槽位的有效完成通知时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when the notification matches a current-generation slot awaiting return.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         每个过期槽位只计一次归还：重复归还同一令牌不会把计数减到负数，也不会提前交出该世代。
    ///     </para>
    ///     <para>
    ///         Every expired slot counts one return only: returning the same token twice never drives the count negative or retires the
    ///         generation early.
    ///     </para>
    /// </remarks>
    internal bool Complete(SharedTextureFrameToken token, bool succeeded = true)
    {
        lock (_sync)
        {
            if (token.Generation == _generation)
            {
                if (!IsSlotInRange(token.SlotIndex)) return false;
                if (_states[token.SlotIndex] != SharedTextureSlotState.PendingConsumer) return false;

                _states[token.SlotIndex] = succeeded ? SharedTextureSlotState.Free : SharedTextureSlotState.ConsumerFailed;
                return true;
            }

            if (token.Generation <= 0 || token.Generation >= _generation) return false;

            for (int i = 0; i < _expiredGenerations.Count; i++)
            {
                ExpiredGeneration expired = _expiredGenerations[i];
                if (expired.Generation != token.Generation) continue;
                if (!IsSlotInRange(token.SlotIndex)) return false;
                if (!expired.PendingSlots[token.SlotIndex]) return false;

                expired.MarkReturned(token.SlotIndex);
                return false;
            }

            return false;
        }
    }

    /// <summary>
    ///     <para>把已获取但尚未提交的槽位立即退回空闲；录制或提交早期失败时使用。</para>
    ///     <para>Returns an acquired but not yet submitted slot to free immediately; used when recording or submission fails early.</para>
    /// </summary>
    /// <param name="token">
    ///     <para><see cref="TryAcquireFreeSlot" /> 返回的令牌。</para>
    ///     <para>The token returned by <see cref="TryAcquireFreeSlot" />.</para>
    /// </param>
    /// <returns>
    ///     <para>该令牌属于当前世代且槽位处于渲染中并已退回空闲时为 <see langword="true" />；过期世代、未知令牌或状态不符时为 <see langword="false" /> 且不改动任何计数。</para>
    ///     <para><see langword="true" /> when the token belongs to the current generation and its rendering slot became free; <see langword="false" /> with no counter change for expired generations, unknown tokens, or mismatched states.</para>
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         只有"已获取、未标记提交"的槽位可以被弃置：已交给消费者的槽位必须由 <see cref="Complete" /> 归还，
    ///         否则会在消费者仍持有显存时被引擎覆写。过期世代不参与计数，因为该世代尚未记录任何在途槽位。
    ///     </para>
    ///     <para>
    ///         Only an acquired slot that was never marked submitted can be abandoned: a slot already handed to the consumer must be
    ///         returned through <see cref="Complete" />, or the engine could overwrite memory the consumer still holds. Expired
    ///         generations take no part because they never recorded an in-flight slot.
    ///     </para>
    /// </remarks>
    internal bool Abandon(SharedTextureFrameToken token)
    {
        lock (_sync)
        {
            if (token.Generation != _generation) return false;
            if (!IsSlotInRange(token.SlotIndex)) return false;
            if (_states[token.SlotIndex] != SharedTextureSlotState.Rendering) return false;

            _states[token.SlotIndex] = SharedTextureSlotState.Free;
            return true;
        }
    }

    /// <summary>
    ///     <para>获取指定槽位在当前世代中的状态。</para>
    ///     <para>Gets the state of the specified slot in the current generation.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>槽位索引，必须在 <c>[0, SlotCount)</c> 范围内。</para>
    ///     <para>The slot index, which must be within <c>[0, SlotCount)</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>该槽位的当前状态。</para>
    ///     <para>The current state of that slot.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>槽位索引越界。</para>
    ///     <para>The slot index is out of range.</para>
    /// </exception>
    internal SharedTextureSlotState GetState(int slot)
    {
        lock (_sync)
        {
            if (!IsSlotInRange(slot)) throw new ArgumentOutOfRangeException(nameof(slot), slot, "槽位索引越界。");
            return _states[slot];
        }
    }

    /// <summary>
    ///     <para>把当前世代整体退役：仍有等待归还的槽位时记录为一个过期世代计数，随后递增世代并让全部槽位空闲。</para>
    ///     <para>Retires the whole current generation: when slots still await return their count is recorded for the expired generation, then the generation advances and every slot becomes free.</para>
    /// </summary>
    internal void AdvanceGeneration()
    {
        lock (_sync)
        {
            if (HasPendingConsumerSlots()) _expiredGenerations.Add(new ExpiredGeneration(_generation, CopyStates()));

            Array.Clear(_states);
            _generation++;
        }
    }

    /// <summary>
    ///     <para>把当前世代整体退役并切换到指定的下一个世代；新世代必须严格大于当前世代。</para>
    ///     <para>Retires the current generation and switches to the specified next generation, which must be strictly greater than the current one.</para>
    /// </summary>
    /// <param name="nextGeneration">
    ///     <para>新的世代号，必须大于当前世代。</para>
    ///     <para>The new generation number; must exceed the current one.</para>
    /// </param>
    /// <remarks>
    ///     <para>
    ///         世代号由引擎统一分配，使"原地 resize"与"分离后重挂"共用同一个递增序列；
    ///         若两条路径各自递增，重挂就可能拿到与 resize 相同的世代号，让迟到的旧令牌误匹配。
    ///     </para>
    ///     <para>
    ///         The engine allocates generation numbers so in-place resize and detach-then-reattach share one increasing sequence.
    ///         Were both paths to increment independently, a re-attach could reuse the generation number of an earlier resize and let a
    ///         stale token match it.
    ///     </para>
    /// </remarks>
    internal void AdvanceTo(long nextGeneration)
    {
        lock (_sync)
        {
            if (nextGeneration <= _generation)
                throw new ArgumentOutOfRangeException(nameof(nextGeneration), nextGeneration, "新世代必须大于当前世代。");

            if (HasPendingConsumerSlots()) _expiredGenerations.Add(new ExpiredGeneration(_generation, CopyStates()));

            Array.Clear(_states);
            _generation = nextGeneration;
        }
    }

    /// <summary>
    ///     <para>尝试交出第一个已全部归还的过期世代，供调用方销毁其资源。</para>
    ///     <para>Tries to hand out the first expired generation whose slots were all returned so the caller can destroy its resources.</para>
    /// </summary>
    /// <param name="retiredGeneration">
    ///     <para>成功时为该过期世代的世代号；没有可回收世代时为 <c>0</c>。</para>
    ///     <para>On success, the generation number of that expired generation; <c>0</c> when none can be reclaimed.</para>
    /// </param>
    /// <returns>
    ///     <para>存在归还计数已归零的过期世代时为 <see langword="true" />，并将该世代从记录中移除。</para>
    ///     <para><see langword="true" /> when an expired generation whose return count reached zero exists; that record is removed.</para>
    /// </returns>
    internal bool TryReclaimRetiredGeneration(out long retiredGeneration)
    {
        lock (_sync)
        {
            for (int i = 0; i < _expiredGenerations.Count; i++)
            {
                if (_expiredGenerations[i].PendingCount != 0) continue;

                retiredGeneration = _expiredGenerations[i].Generation;
                _expiredGenerations.RemoveAt(i);
                return true;
            }

            retiredGeneration = 0;
            return false;
        }
    }

    /// <summary>
    ///     <para>把状态机复位为世代 <c>0</c>、全部槽位空闲且不保留任何过期世代记录。</para>
    ///     <para>Resets the state machine to generation <c>0</c> with every slot free and no expired-generation records.</para>
    /// </summary>
    internal void RestartClean()
    {
        lock (_sync)
        {
            Array.Clear(_states);
            _expiredGenerations.Clear();
            _generation = 0;
        }
    }

    private bool IsSlotInRange(int slot) => (uint)slot < (uint)_states.Length;

    private bool HasPendingConsumerSlots()
    {
        for (int i = 0; i < _states.Length; i++)
        {
            if (_states[i] == SharedTextureSlotState.PendingConsumer) return true;
        }

        return false;
    }

    // 退役世代必须按槽位记录在途状态：只有真正提交给消费者的槽位才能被归还，
    // 否则同一令牌的重复归还会把计数减到负数，让旧世代资源被提前释放。
    private bool[] CopyStates()
    {
        bool[] pendingSlots = new bool[_states.Length];
        for (int i = 0; i < _states.Length; i++) pendingSlots[i] = _states[i] == SharedTextureSlotState.PendingConsumer;
        return pendingSlots;
    }

    private sealed class ExpiredGeneration
    {
        internal ExpiredGeneration(long generation, bool[] pendingSlots)
        {
            Generation = generation;
            PendingSlots = pendingSlots;

            int pendingCount = 0;
            for (int i = 0; i < pendingSlots.Length; i++)
            {
                if (pendingSlots[i]) pendingCount++;
            }

            PendingCount = pendingCount;
        }

        internal long   Generation   { get; }
        internal bool[] PendingSlots { get; }
        internal int    PendingCount { get; private set; }

        internal void MarkReturned(int slot)
        {
            PendingSlots[slot] = false;
            PendingCount--;
        }
    }
}
