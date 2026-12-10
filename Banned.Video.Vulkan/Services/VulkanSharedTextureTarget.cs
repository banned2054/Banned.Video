using Banned.Video.Core.Models;
using Banned.Video.Vulkan.Utils;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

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
    internal bool TryAcquireFreeSlot(out SharedTextureFrameToken token)
    {
        lock (_sync)
        {
            // RestartClean 把世代复位为 0；重新启用时从 1 开始，避免交出世代为 0 的无效令牌。
            if (_generation == 0) _generation = 1;

            for (int i = 0; i < _states.Length; i++)
            {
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

/// <summary>
///     <para>共享呈现目标：为一组 D3D11 共享纹理创建可导入的 Vulkan 外部图像环，并导出消费者侧的 NT 句柄。</para>
///     <para>Shared presentation target creating a ring of importable Vulkan external images over a set of D3D11 shared textures and exporting consumer-side NT handles.</para>
/// </summary>
/// <remarks>
///     <para>
///         必须在 <see cref="VulkanContext" /> 已创建逻辑设备、且该设备启用了 <c>VK_KHR_external_memory_win32</c> 与
///         <c>VK_KHR_win32_keyed_mutex</c> 之后使用。释放前由调用方确认 Vulkan 提交已完成或设备已丢失，并释放所有导入图像。
///         消费者使用 <see cref="CompleteFrame" /> 归还令牌。Keyed Mutex 键方向固定：引擎侧获取 <c>0</c>、释放 <c>1</c>，消费者侧获取
///         <c>1</c>、释放 <c>0</c>（与引擎相反），由 <see cref="GetSlotExports" /> 原样提供给宿主。
///     </para>
///     <para>
///         Must be used after <see cref="VulkanContext" /> created a logical device enabling <c>VK_KHR_external_memory_win32</c>
///         and <c>VK_KHR_win32_keyed_mutex</c>. Before release, the caller confirms Vulkan submissions completed or the device was
///         lost and releases every imported image. Consumers return tokens through <see cref="CompleteFrame" />.
///         Keyed mutex keys always run engine-acquire <c>0</c>,
///         engine-release <c>1</c>, consumer-acquire <c>1</c>, consumer-release <c>0</c> (the reverse of the engine) and are handed
///         to the host unchanged by <see cref="GetSlotExports" />.
///     </para>
/// </remarks>
internal sealed unsafe class VulkanSharedTextureTarget : IDisposable
{
    /// <summary>
    ///     <para>默认槽位数量。</para>
    ///     <para>The default slot count.</para>
    /// </summary>
    internal const int DefaultSlotCount = 3;

    /// <summary>
    ///     <para>允许的最小槽位数量。</para>
    ///     <para>The minimum allowed slot count.</para>
    /// </summary>
    internal const int MinSlotCount = 2;

    /// <summary>
    ///     <para>允许的最大槽位数量。</para>
    ///     <para>The maximum allowed slot count.</para>
    /// </summary>
    internal const int MaxSlotCount = 4;

    /// <summary>
    ///     <para>引擎侧 Keyed Mutex 获取键：等待消费者归还上一个使用权。</para>
    ///     <para>Engine-side keyed mutex acquire key waiting for the consumer to return the previous ownership.</para>
    /// </summary>
    internal const int EngineAcquireKey = 0;

    /// <summary>
    ///     <para>引擎侧 Keyed Mutex 释放键：把写入完成的纹理移交消费者。</para>
    ///     <para>Engine-side keyed mutex release key handing the written texture to the consumer.</para>
    /// </summary>
    internal const int EngineReleaseKey = 1;

    /// <summary>
    ///     <para>消费者侧 Keyed Mutex 获取键，与引擎侧释放键相同。</para>
    ///     <para>Consumer-side keyed mutex acquire key, equal to the engine release key.</para>
    /// </summary>
    internal const int ConsumerAcquireKey = 1;

    /// <summary>
    ///     <para>消费者侧 Keyed Mutex 释放键，与引擎侧获取键相同。</para>
    ///     <para>Consumer-side keyed mutex release key, equal to the engine acquire key.</para>
    /// </summary>
    internal const int ConsumerReleaseKey = 0;

    private readonly VulkanContext _context;

    private SharedTextureSlotRing _ring = new(DefaultSlotCount);
    private SlotResources[] _slots = Array.Empty<SlotResources>();
    private SharedTextureTargetRequest _request;
    private ulong _targetLuid;
    private bool _created;
    private bool _disposed;

    /// <summary>
    ///     <para>绑定 Vulkan 上下文并准备空的共享纹理目标。</para>
    ///     <para>Binds the Vulkan context and prepares an empty shared texture target.</para>
    /// </summary>
    /// <param name="context">
    ///     <para>已创建共享兼容逻辑设备的 Vulkan 上下文。</para>
    ///     <para>The Vulkan context with a shared-compatible logical device created.</para>
    /// </param>
    internal VulkanSharedTextureTarget(VulkanContext context) => _context = context;

    /// <summary>
    ///     <para>获取当前是否已创建共享纹理环。</para>
    ///     <para>Gets whether the shared texture ring is currently created.</para>
    /// </summary>
    internal bool IsCreated => _created;

    /// <summary>
    ///     <para>获取当前槽位数量；尚未创建时为 <c>0</c>。</para>
    ///     <para>Gets the current slot count, or <c>0</c> before creation.</para>
    /// </summary>
    internal int SlotCount => _created ? _slots.Length : 0;

    /// <summary>
    ///     <para>获取当前世代号；销毁后为 <c>0</c>。</para>
    ///     <para>Gets the current generation number, or <c>0</c> after destruction.</para>
    /// </summary>
    internal long Generation => _ring.Generation;

    /// <summary>
    ///     <para>获取目标纹理的 Vulkan 格式；尚未创建时为 <see cref="VkFormat.Undefined" />。</para>
    ///     <para>Gets the Vulkan format of the target textures, or <see cref="VkFormat.Undefined" /> before creation.</para>
    /// </summary>
    internal VkFormat VkTargetFormat => _created ? ToVkFormat(_request.Format) : VkFormat.Undefined;

    /// <summary>
    ///     <para>获取当前目标纹理宽度（像素）；尚未创建时为 <c>0</c>。</para>
    ///     <para>Gets the current target texture width in pixels, or <c>0</c> before creation.</para>
    /// </summary>
    internal uint Width => _created ? (uint)_request.PixelWidth : 0;

    /// <summary>
    ///     <para>获取当前目标纹理高度（像素）；尚未创建时为 <c>0</c>。</para>
    ///     <para>Gets the current target texture height in pixels, or <c>0</c> before creation.</para>
    /// </summary>
    internal uint Height => _created ? (uint)_request.PixelHeight : 0;

    /// <summary>
    ///     <para>获取槽位导出的句柄类型，固定为 D3D11 NT 句柄。</para>
    ///     <para>Gets the handle kind exported by slots, always a D3D11 NT handle.</para>
    /// </summary>
    internal SharedTextureHandleKind HandleKind => SharedTextureHandleKind.D3D11NtHandle;

    /// <summary>
    ///     <para>获取槽位使用的同步类型，固定为 Win32 Keyed Mutex。</para>
    ///     <para>Gets the synchronization kind used by slots, always Win32 keyed mutex.</para>
    /// </summary>
    internal SharedTextureSyncKind SyncKind => SharedTextureSyncKind.Win32KeyedMutex;

    /// <summary>
    ///     <para>按请求创建共享纹理环并导出各槽位的 NT 句柄。</para>
    ///     <para>Creates the shared texture ring from the request and exports every slot's NT handle.</para>
    /// </summary>
    /// <param name="request">
    ///     <para>目标尺寸、格式、句柄与同步类型、首选适配器及槽位数量。</para>
    ///     <para>Target size, format, handle and sync kinds, preferred adapter, and slot count.</para>
    /// </param>
    /// <param name="compositorAdapter">
    ///     <para>UI 合成器所在物理适配器的标识，其 LUID 决定 D3D11 设备与共享纹理的归属。</para>
    ///     <para>The identity of the physical adapter hosting the UI compositor; its LUID decides which adapter owns the D3D11 device and shared textures.</para>
    /// </param>
    /// <param name="initialGeneration">
    ///     <para>新环的起始世代号，必须为正；调用方传入比上一个目标更大的值，使跨重挂的旧令牌无法凭证归还新槽位。</para>
    ///     <para>Initial generation of the new ring, which must be positive; callers pass a value above the previous target so stale tokens from an earlier attachment cannot release slots of the new one.</para>
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para><paramref name="request" /> 未通过 <see cref="SharedTextureTargetRequest.Validate" />，或宽高超出 <see cref="int" /> 范围。</para>
    ///     <para><paramref name="request" /> fails <see cref="SharedTextureTargetRequest.Validate" />, or its dimensions exceed the <see cref="int" /> range.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>已存在共享纹理环、逻辑设备未创建，或首选适配器与合成器适配器冲突。</para>
    ///     <para>A ring already exists, the logical device is missing, or the preferred adapter conflicts with the compositor adapter.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>平台、驱动或当前逻辑设备不支持 D3D11 NT 句柄与 Keyed Mutex 组合。</para>
    ///     <para>The platform, driver, or current logical device does not support the D3D11 NT handle and keyed mutex combination.</para>
    /// </exception>
    internal void Create(in SharedTextureTargetRequest request, GpuAdapterIdentity compositorAdapter, long initialGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsCreated) throw new InvalidOperationException("共享纹理目标已创建。");

        request.Validate();
        RequireSupportedKinds(request.PreferredHandleKind, request.PreferredSyncKind);
        RequireSharedDevice(compositorAdapter, request.PreferredAdapter);

        _request = request;
        _targetLuid = ResolveTargetLuid(compositorAdapter);
        _ring = SharedTextureSlotRing.StartingAt(request.BufferCount, initialGeneration);

        RequireImportableFormat(ToVkFormat(request.Format));

        _slots = CreateSlots((uint)request.PixelWidth, (uint)request.PixelHeight);
        _created = true;
    }

    /// <summary>
    ///     <para>以相同配置创建指定尺寸的新世代。旧环保持完整，直到引擎完成呈现资源切换。</para>
    ///     <para>Creates a generation at the requested size using the same configuration. The old ring stays intact until the engine switches presentation resources.</para>
    /// </summary>
    internal VulkanSharedTextureTarget CreateResized(int width, int height, GpuAdapterIdentity adapter, long nextGeneration)
    {
        VulkanSharedTextureTarget replacement = new(_context);
        replacement.Create(_request with { PixelWidth = width, PixelHeight = height }, adapter, nextGeneration);
        return replacement;
    }

    /// <summary>
    ///     <para>获取各槽位的导出描述，包含 NT 句柄与消费者侧 Keyed Mutex 键；每次调用返回新数组。</para>
    ///     <para>Gets the export description of every slot, including the NT handle and consumer-side keyed mutex keys; each call returns a new array.</para>
    /// </summary>
    /// <returns>
    ///     <para>按槽位索引排列的导出描述数组。</para>
    ///     <para>An array of export descriptions ordered by slot index.</para>
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     <para>共享纹理环尚未创建。</para>
    ///     <para>The shared texture ring has not been created.</para>
    /// </exception>
    internal IReadOnlyList<SharedTextureSlotExport> GetSlotExports()
    {
        if (!IsCreated) throw new InvalidOperationException("尚未创建共享纹理目标，无法导出槽位。");

        SharedTextureSlotExport[] exports = new SharedTextureSlotExport[_slots.Length];
        for (int i = 0; i < _slots.Length; i++)
        {
            exports[i] = new SharedTextureSlotExport(i,
                                                     _slots[i].SharedHandle,
                                                     HandleKind,
                                                     _request.Format,
                                                     _request.PixelWidth,
                                                     _request.PixelHeight,
                                                     ConsumerAcquireKey,
                                                     ConsumerReleaseKey);
        }

        return exports;
    }

    /// <summary>
    ///     <para>获取指定槽位的图像视图，供 Stage 6 渲染通道的 Framebuffer 使用。</para>
    ///     <para>Gets the image view of the specified slot for the Stage 6 render pass framebuffer.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>槽位索引，必须在 <c>[0, SlotCount)</c> 范围内。</para>
    ///     <para>The slot index, which must be within <c>[0, SlotCount)</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>该槽位的颜色图像视图。</para>
    ///     <para>The color image view of that slot.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>槽位索引越界。</para>
    ///     <para>The slot index is out of range.</para>
    /// </exception>
    internal VkImageView GetSlotView(int slot) => GetSlotResources(slot).View;

    /// <summary>
    ///     <para>获取指定槽位的图像句柄，供调用方在渲染通道之外录制外部共享图像的所有权与布局屏障。</para>
    ///     <para>Gets the image handle of the specified slot so the caller can record ownership and layout barriers for the external shared image outside the render pass.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>槽位索引，必须在 <c>[0, SlotCount)</c> 范围内。</para>
    ///     <para>The slot index, which must be within <c>[0, SlotCount)</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>该槽位导入的外部图像。</para>
    ///     <para>The imported external image of that slot.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>槽位索引越界。</para>
    ///     <para>The slot index is out of range.</para>
    /// </exception>
    internal VkImage GetSlotImage(int slot) => GetSlotResources(slot).Image;

    /// <summary>
    ///     <para>获取指定槽位的设备内存，供挂载 <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c> 使用。</para>
    ///     <para>Gets the device memory of the specified slot for mounting <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c>.</para>
    /// </summary>
    /// <param name="slot">
    ///     <para>槽位索引，必须在 <c>[0, SlotCount)</c> 范围内。</para>
    ///     <para>The slot index, which must be within <c>[0, SlotCount)</c>.</para>
    /// </param>
    /// <returns>
    ///     <para>该槽位导入的设备内存。</para>
    ///     <para>The imported device memory of that slot.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>槽位索引越界。</para>
    ///     <para>The slot index is out of range.</para>
    /// </exception>
    internal VkDeviceMemory GetSlotMemory(int slot) => GetSlotResources(slot).Memory;

    /// <summary>
    ///     <para>尝试获取一个空闲槽位；没有空闲槽位时返回 <see cref="SharedTextureFrameToken.Invalid" /> 而不阻塞。</para>
    ///     <para>Tries to acquire a free slot and returns <see cref="SharedTextureFrameToken.Invalid" /> without blocking when none is free.</para>
    /// </summary>
    /// <returns>
    ///     <para>有效令牌或 <see cref="SharedTextureFrameToken.Invalid" />。</para>
    ///     <para>A valid token or <see cref="SharedTextureFrameToken.Invalid" />.</para>
    /// </returns>
    internal SharedTextureFrameToken TryAcquireFreeSlot()
    {
        // 未创建时没有可写入的槽位，直接返回无效令牌，保持热路径无异常。
        if (!_created) return SharedTextureFrameToken.Invalid;

        return _ring.TryAcquireFreeSlot(out SharedTextureFrameToken token) ? token : SharedTextureFrameToken.Invalid;
    }

    /// <summary>
    ///     <para>把已获取并提交给消费者的槽位标记为等待归还。</para>
    ///     <para>Marks an acquired, submitted slot as awaiting consumer return.</para>
    /// </summary>
    /// <param name="token">
    ///     <para><see cref="TryAcquireFreeSlot" /> 返回且属于当前世代的令牌。</para>
    ///     <para>A token returned by <see cref="TryAcquireFreeSlot" /> belonging to the current generation.</para>
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <para>令牌不属于当前世代、槽位越界或该槽位不处于渲染中状态。</para>
    ///     <para>The token is not from the current generation, the slot is out of range, or the slot is not rendering.</para>
    /// </exception>
    internal void MarkSubmitted(SharedTextureFrameToken token) => _ring.MarkSubmitted(token);

    /// <summary>
    ///     <para>通知消费者已结束对令牌所指槽位的使用，可安全地从任意线程调用。</para>
    ///     <para>Notifies that the consumer finished the slot of the token; safe to call from any thread.</para>
    /// </summary>
    /// <param name="token">
    ///     <para>消费者持有的帧令牌。</para>
    ///     <para>The frame token held by the consumer.</para>
    /// </param>
    /// <param name="succeeded">
    ///     <para>消费者是否成功归还互斥键。</para>
    ///     <para>Whether the consumer successfully returned the mutex key.</para>
    /// </param>
    /// <returns>
    ///     <para>当前世代槽位被成功归还时为 <see langword="true" />；过期世代或未知令牌为 <see langword="false" />。</para>
    ///     <para><see langword="true" /> when a current-generation slot was returned; <see langword="false" /> for expired or unknown tokens.</para>
    /// </returns>
    internal bool CompleteFrame(SharedTextureFrameToken token, bool succeeded) => _ring.Complete(token, succeeded);

    /// <summary>
    ///     <para>把已获取但尚未提交给消费者的槽位退回空闲；录制或提交在交付前失败时使用。</para>
    ///     <para>Returns a slot that was acquired but never submitted to the consumer back to free; used when recording or submission fails before hand-off.</para>
    /// </summary>
    /// <param name="token">
    ///     <para><see cref="TryAcquireFreeSlot" /> 返回且尚未 <see cref="MarkSubmitted" /> 的令牌。</para>
    ///     <para>A token returned by <see cref="TryAcquireFreeSlot" /> that has not been passed to <see cref="MarkSubmitted" />.</para>
    /// </param>
    /// <returns>
    ///     <para>当前世代槽位被退回空闲时为 <see langword="true" />；过期世代、未知令牌或槽位已交付时为 <see langword="false" />。</para>
    ///     <para><see langword="true" /> when a current-generation slot became free; <see langword="false" /> for expired or unknown tokens and for slots already handed off.</para>
    /// </returns>
    internal bool AbandonAcquire(SharedTextureFrameToken token) => _ring.Abandon(token);

    /// <summary>
    ///     <para>判断是否还有消费者持有帧令牌。</para>
    ///     <para>Checks whether any consumer still holds a frame token.</para>
    /// </summary>
    internal bool HasOutstandingConsumers => _ring.HasOutstandingConsumers;

    /// <summary>
    ///     <para>释放共享纹理环。调用方须先确认 Vulkan 工作完成或设备已丢失，并释放宿主导入图像。</para>
    ///     <para>Releases the ring after the caller confirms Vulkan completion or device loss and releases host imports.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        if (HasOutstandingConsumers) throw new InvalidOperationException("仍有消费者持有共享纹理帧令牌。");

        DestroySlots(_slots);
        _slots = Array.Empty<SlotResources>();
        _created = false;
        _disposed = true;
    }

    private SlotResources[] CreateSlots(uint width, uint height)
    {
        SlotResources[] slots = new SlotResources[_request.BufferCount];
        int created = 0;

        try
        {
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = CreateSlot(width, height);
                created++;
            }
        }
        catch
        {
            for (int i = 0; i < created; i++) DestroySlot(slots[i]);
            throw;
        }

        return slots;
    }

    private SlotResources CreateSlot(uint width, uint height)
    {
        // 先取函数表：DeviceApi 在设备缺失时抛异常，必须在创建 D3D11 资源之前失败，避免句柄泄漏。
        VkDeviceApi deviceApi = _context.DeviceApi;

        nint handle = D3D11TextureSharing.CreateSharedTexture(_targetLuid,
                                                             (int)width,
                                                             (int)height,
                                                             _request.Format,
                                                             out nint d3d11Device,
                                                             out nint d3d11Texture);

        VkImage image = VkImage.Null;
        VkDeviceMemory memory = VkDeviceMemory.Null;
        VkImageView view = VkImageView.Null;

        try
        {
            image = CreateExternalImage(width, height);
            memory = ImportImageMemory(image, handle);

            VulkanApi.CheckResult(deviceApi.vkBindImageMemory(image, memory, 0), "绑定导入的共享纹理内存失败。");
            view = CreateImageView(image);

            return new SlotResources(image, view, memory, d3d11Device, d3d11Texture, handle);
        }
        catch
        {
            if (view.IsNotNull) deviceApi.vkDestroyImageView(view);
            if (image.IsNotNull) deviceApi.vkDestroyImage(image);
            if (memory.IsNotNull) deviceApi.vkFreeMemory(memory);
            D3D11TextureSharing.DestroySharedTexture(d3d11Device, d3d11Texture, handle);
            throw;
        }
    }

    private VkImage CreateExternalImage(uint width, uint height)
    {
        VkFormat format = ToVkFormat(_request.Format);

        VkExternalMemoryImageCreateInfo externalMemoryInfo = new()
        {
            handleTypes = VkExternalMemoryHandleTypeFlags.D3D11Texture,
        };

        VkImageCreateInfo createInfo = new()
        {
            pNext = &externalMemoryInfo,
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D(width, height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };

        VulkanApi.CheckResult(_context.DeviceApi.vkCreateImage(in createInfo, out VkImage image), "创建共享纹理外部图像失败。");
        return image;
    }

    private VkDeviceMemory ImportImageMemory(VkImage image, nint handle)
    {
        VkDeviceApi deviceApi = _context.DeviceApi;
        deviceApi.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);

        // 导入内存的类型必须同时满足两方：图像自身允许的 memoryTypeBits，以及该 NT 句柄的实际可映射类型。
        // 只用前者在部分驱动上会在分配成功后才失败，因此这里先把两者求交集。
        uint compatibleBits = IntersectHandleMemoryTypes(requirements.memoryTypeBits, handle);

        VkImportMemoryWin32HandleInfoKHR importInfo = new()
        {
            handleType = VkExternalMemoryHandleTypeFlags.D3D11Texture,
            handle = handle,
        };

        // 外部导入必须使用专用分配：先挂 DedicatedAllocateInfo，再把导入描述接到专用分配之后。
        VkMemoryDedicatedAllocateInfo dedicatedInfo = new()
        {
            pNext = &importInfo,
            image = image,
        };

        VkMemoryAllocateInfo allocateInfo = new()
        {
            pNext = &dedicatedInfo,
            allocationSize = requirements.size,
            memoryTypeIndex = FindMemoryTypeIndex(compatibleBits),
        };

        VulkanApi.CheckResult(deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory), "导入共享纹理内存失败。");
        return memory;
    }

    // 查询 NT 句柄允许的内存类型掩码并与图像需求求交集；交集为空说明该句柄无法被本设备映射，直接报错而不尝试分配。
    private uint IntersectHandleMemoryTypes(uint imageMemoryTypeBits, nint handle)
    {
        VkMemoryWin32HandlePropertiesKHR handleProperties = new();
        VkResult result = _context.DeviceApi.vkGetMemoryWin32HandlePropertiesKHR(
            VkExternalMemoryHandleTypeFlags.D3D11Texture, handle, &handleProperties);

        VulkanApi.CheckResult(result, "查询共享纹理句柄的内存类型失败。");

        uint compatible = imageMemoryTypeBits & handleProperties.memoryTypeBits;
        if (compatible == 0)
        {
            throw new NotSupportedException(
                $"共享纹理句柄允许的内存类型（0x{handleProperties.memoryTypeBits:X8}）与图像需求（0x{imageMemoryTypeBits:X8}）没有交集，无法导入。");
        }

        return compatible;
    }

    private VkImageView CreateImageView(VkImage image)
    {
        VkImageSubresourceRange range = new(VkImageAspectFlags.Color, 0, 1, 0, 1);
        VkImageViewCreateInfo createInfo = new()
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = ToVkFormat(_request.Format),
            components = VkComponentMapping.Identity,
            subresourceRange = range,
        };

        VulkanApi.CheckResult(_context.DeviceApi.vkCreateImageView(in createInfo, out VkImageView view), "创建共享纹理图像视图失败。");
        return view;
    }


    private uint FindMemoryTypeIndex(uint memoryTypeBits)
    {
        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(_context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) == 0) continue;
            if ((memoryProperties.memoryTypes[i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) != 0) return (uint)i;
        }

        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((memoryTypeBits & (1u << i)) != 0) return (uint)i;
        }

        throw new NotSupportedException("未找到可导入共享纹理的设备内存类型。");
    }

    private void RequireImportableFormat(VkFormat format)
    {
        VkInstanceApi api = _context.InstanceApi;
        VkPhysicalDevice physicalDevice = _context.PhysicalDevice;

        VkPhysicalDeviceExternalImageFormatInfo externalInfo = new()
        {
            handleType = VkExternalMemoryHandleTypeFlags.D3D11Texture,
        };

        VkPhysicalDeviceImageFormatInfo2 formatInfo = new()
        {
            pNext = &externalInfo,
            format = format,
            type = VkImageType.Image2D,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
        };

        VkExternalImageFormatProperties externalProperties = new();
        VkImageFormatProperties2 properties = new() { pNext = &externalProperties };

        VkResult result = api.vkGetPhysicalDeviceImageFormatProperties2(physicalDevice, &formatInfo, &properties);
        if (result == VkResult.ErrorFormatNotSupported)
        {
            throw new NotSupportedException($"当前物理设备不支持把 {format} 作为外部共享颜色附件导入。");
        }

        VulkanApi.CheckResult(result, $"查询外部共享图像格式能力失败（{format}）。");

        VkExternalMemoryFeatureFlags features = externalProperties.externalMemoryProperties.externalMemoryFeatures;
        if ((features & VkExternalMemoryFeatureFlags.Importable) == 0)
        {
            throw new NotSupportedException(
                $"当前物理设备的 {format} 外部内存特性缺少 Importable（实际为 {features}），不能导入 D3D11 共享纹理。");
        }
    }

    private void RequireSharedDevice(GpuAdapterIdentity compositorAdapter, GpuAdapterIdentity preferredAdapter)
    {
        if (!_context.HasDevice) throw new InvalidOperationException("Vulkan 逻辑设备尚未创建，不能创建共享纹理目标。");

        if (!D3D11TextureSharing.IsAvailable)
        {
            throw new NotSupportedException("当前系统无法加载 d3d11.dll 或 dxgi.dll，不能创建 D3D11 共享纹理。");
        }

        if (!compositorAdapter.IsAny)
        {
            GpuAdapterIdentity deviceIdentity = _context.GetDeviceAdapterIdentity();
            bool matches = compositorAdapter.HasLuid
                ? deviceIdentity.HasLuid && deviceIdentity.Luid == compositorAdapter.Luid
                : deviceIdentity.HasUuid && deviceIdentity.Uuid == compositorAdapter.Uuid;
            if (!matches)
            {
                throw new NotSupportedException(
                    $"合成器适配器（LUID 0x{compositorAdapter.Luid:X16}）与当前 Vulkan 物理设备不匹配，无法共享纹理。");
            }
        }

        if (preferredAdapter.HasLuid && compositorAdapter.HasLuid && preferredAdapter.Luid != compositorAdapter.Luid)
        {
            throw new InvalidOperationException(
                $"请求的首选适配器 LUID 0x{preferredAdapter.Luid:X16} 与合成器适配器 LUID 0x{compositorAdapter.Luid:X16} 冲突。");
        }

        if (!_context.IsDeviceCompatibleForShared(compositorAdapter))
        {
            throw new NotSupportedException(
                "当前 Vulkan 逻辑设备不满足共享纹理要求：LUID 不匹配，或未启用 VK_KHR_external_memory_win32 / VK_KHR_win32_keyed_mutex 扩展。");
        }
    }

    private ulong ResolveTargetLuid(GpuAdapterIdentity compositorAdapter)
    {
        ulong luid = compositorAdapter.HasLuid ? compositorAdapter.Luid : _context.GetDeviceAdapterIdentity().Luid;
        if (luid == 0) throw new NotSupportedException("无法确定 UI 合成器适配器 LUID，不能创建 D3D11 共享纹理。");
        return luid;
    }

    private static void RequireSupportedKinds(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind)
    {
        if (handleKind is not (SharedTextureHandleKind.None or SharedTextureHandleKind.D3D11NtHandle))
        {
            throw new NotSupportedException($"共享句柄类型 {handleKind} 当前不受支持；仅支持 D3D11NtHandle。");
        }

        if (syncKind is not (SharedTextureSyncKind.None or SharedTextureSyncKind.Win32KeyedMutex))
        {
            throw new NotSupportedException($"共享同步类型 {syncKind} 当前不受支持；仅支持 Win32KeyedMutex。");
        }
    }

    private static VkFormat ToVkFormat(SharedTexturePixelFormat format) => format switch
    {
        SharedTexturePixelFormat.B8G8R8A8UNorm => VkFormat.B8G8R8A8Unorm,
        SharedTexturePixelFormat.R8G8B8A8UNorm => VkFormat.R8G8B8A8Unorm,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Undefined shared texture pixel format."),
    };

    private SlotResources GetSlotResources(int slot)
    {
        if (!IsCreated) throw new InvalidOperationException("尚未创建共享纹理目标。");
        if ((uint)slot >= (uint)_slots.Length) throw new ArgumentOutOfRangeException(nameof(slot), slot, "槽位索引越界。");

        return _slots[slot];
    }

    private void DestroySlots(SlotResources[] slots)
    {
        for (int i = 0; i < slots.Length; i++) DestroySlot(slots[i]);
    }

    private void DestroySlot(SlotResources slot)
    {
        // 逻辑设备可能已先被销毁（登记资源由上下文在确认终态后才执行），此时 Vulkan 句柄已随之失效；
        // 但 D3D11 句柄与 NT 句柄独立于 Vulkan 设备，必须无条件释放，否则内核句柄泄漏。
        if (_context.HasDevice)
        {
            VkDeviceApi deviceApi = _context.DeviceApi;

            if (slot.View.IsNotNull) deviceApi.vkDestroyImageView(slot.View);
            if (slot.Image.IsNotNull) deviceApi.vkDestroyImage(slot.Image);
            if (slot.Memory.IsNotNull) deviceApi.vkFreeMemory(slot.Memory);
        }

        D3D11TextureSharing.DestroySharedTexture(slot.D3D11Device, slot.D3D11Texture, slot.SharedHandle);
    }

    private sealed class SlotResources
    {
        internal SlotResources(
            VkImage image, VkImageView view, VkDeviceMemory memory,
            nint d3d11Device, nint d3d11Texture, nint sharedHandle)
        {
            Image        = image;
            View         = view;
            Memory       = memory;
            D3D11Device  = d3d11Device;
            D3D11Texture = d3d11Texture;
            SharedHandle = sharedHandle;
        }

        internal VkImage        Image        { get; }
        internal VkImageView    View         { get; }
        internal VkDeviceMemory Memory       { get; }
        internal nint           D3D11Device  { get; }
        internal nint           D3D11Texture { get; }
        internal nint           SharedHandle { get; }
    }
}
