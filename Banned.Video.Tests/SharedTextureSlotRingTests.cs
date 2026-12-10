using Banned.Video.Core.Models;
using Banned.Video.Vulkan.Services;
using NUnit.Framework.Constraints;

namespace Banned.Video.Tests;

/// <summary>
///     <para>共享纹理槽位环状态机的单元测试，锁定世代隔离、槽位耗尽跳帧、过期世代归还计数与并发安全性。</para>
///     <para>Unit tests for the shared texture slot ring state machine, locking generation isolation, frame skipping on exhaustion, expired-generation return counting, and concurrency safety.</para>
/// </summary>
[TestFixture]
public sealed class SharedTextureSlotRingTests
{
    /// <summary>
    ///     <para>验证新建状态机初始世代为 <c>1</c>、全部槽位空闲，且令牌按槽位索引顺序连续分配。</para>
    ///     <para>Verifies a fresh state machine starts at generation <c>1</c> with every slot free and hands out tokens in ascending slot order.</para>
    /// </summary>
    [Test]
    public void NewRing_StartsAtGenerationOneWithAllSlotsFree()
    {
        SharedTextureSlotRing ring = new(3);

        Assert.That(ring.SlotCount, Is.EqualTo(3));
        Assert.That(ring.Generation, Is.EqualTo(1));
        Assert.That(ring.FreeCount, Is.EqualTo(3));
        Assert.That(ring.InConsumerCount, Is.Zero);
        Assert.That(ring.RetiredInConsumerCount, Is.Zero);
        Assert.That(ring.GetState(0), Is.EqualTo(SharedTextureSlotState.Free));
        Assert.That(ring.GetState(2), Is.EqualTo(SharedTextureSlotState.Free));

        for (int expected = 0; expected < 3; expected++)
        {
            Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken token), Is.True, $"slot {expected}");
            Assert.That(token.IsValid, Is.True);
            Assert.That(token.Generation, Is.EqualTo(1));
            Assert.That(token.SlotIndex, Is.EqualTo(expected));
            Assert.That(ring.GetState(expected), Is.EqualTo(SharedTextureSlotState.Rendering));
        }
    }

    /// <summary>
    ///     <para>验证槽位耗尽时返回无效令牌且不改变任何状态，归还后同一槽位可再次获取。</para>
    ///     <para>Verifies an exhausted ring returns an invalid token without changing state, and that a returned slot becomes acquirable again.</para>
    /// </summary>
    [Test]
    public void Acquire_ReturnsInvalidWithoutChangingStateWhenExhausted()
    {
        SharedTextureSlotRing ring = new(2);

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken first), Is.True);
        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken second), Is.True);
        Assert.That(ring.FreeCount, Is.Zero);

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken exhausted), Is.False);
        Assert.That(exhausted, Is.EqualTo(SharedTextureFrameToken.Invalid));
        Assert.That(ring.FreeCount, Is.Zero);
        Assert.That(ring.GetState(first.SlotIndex), Is.EqualTo(SharedTextureSlotState.Rendering));
        Assert.That(ring.GetState(second.SlotIndex), Is.EqualTo(SharedTextureSlotState.Rendering));

        ring.MarkSubmitted(first);
        Assert.That(ring.Complete(first), Is.True);
        Assert.That(ring.FreeCount, Is.EqualTo(1));

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken reused), Is.True);
        Assert.That(reused.SlotIndex, Is.EqualTo(first.SlotIndex));
        Assert.That(reused.Generation, Is.EqualTo(first.Generation));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotRing.MarkSubmitted" /> 让等待归还计数递增、空闲计数递减，并同步反映槽位状态。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.MarkSubmitted" /> raises the in-consumer count, lowers the free count, and updates the slot state.</para>
    /// </summary>
    [Test]
    public void MarkSubmitted_MovesSlotToPendingConsumer()
    {
        SharedTextureSlotRing ring = new(3);

        ring.TryAcquireFreeSlot(out SharedTextureFrameToken token);
        Assert.That(ring.InConsumerCount, Is.Zero);
        Assert.That(ring.FreeCount, Is.EqualTo(2));

        ring.MarkSubmitted(token);

        Assert.That(ring.GetState(token.SlotIndex), Is.EqualTo(SharedTextureSlotState.PendingConsumer));
        Assert.That(ring.InConsumerCount, Is.EqualTo(1));
        Assert.That(ring.FreeCount, Is.EqualTo(2));
        Assert.That(ring.RetiredInConsumerCount, Is.Zero);
    }

    /// <summary>
    ///     <para>验证过期世代令牌的 <see cref="SharedTextureSlotRing.Complete" /> 返回 <see langword="false" />，只递减过期计数而不触碰新世代槽位。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.Complete" /> on an expired-generation token returns <see langword="false" />, decrements only the retired count, and never touches new-generation slots.</para>
    /// </summary>
    [Test]
    public void Complete_OnExpiredGenerationOnlyDecrementsRetiredCount()
    {
        SharedTextureSlotRing ring = new(2);

        ring.TryAcquireFreeSlot(out SharedTextureFrameToken first);
        ring.TryAcquireFreeSlot(out SharedTextureFrameToken second);
        ring.MarkSubmitted(first);
        ring.MarkSubmitted(second);

        ring.AdvanceGeneration();

        Assert.That(ring.Generation, Is.EqualTo(2));
        Assert.That(ring.InConsumerCount, Is.Zero);
        Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(2));
        Assert.That(ring.FreeCount, Is.EqualTo(2));

        Assert.That(ring.Complete(first), Is.False);
        Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(1));
        Assert.That(ring.InConsumerCount, Is.Zero);
        Assert.That(ring.FreeCount, Is.EqualTo(2));

        Assert.That(ring.Complete(first), Is.False);
        Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotRing.AdvanceGeneration" /> 后新世代全部空闲，旧世代令牌的归还不会污染新世代槽位。</para>
    ///     <para>Verifies every slot of the new generation is free after <see cref="SharedTextureSlotRing.AdvanceGeneration" /> and that returning old tokens does not pollute new-generation slots.</para>
    /// </summary>
    [Test]
    public void AdvanceGeneration_OldTokenCannotFreeNewGenerationSlot()
    {
        SharedTextureSlotRing ring = new(2);

        ring.TryAcquireFreeSlot(out SharedTextureFrameToken old);
        ring.MarkSubmitted(old);
        ring.AdvanceGeneration();

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken current), Is.True);
        Assert.That(current.Generation, Is.EqualTo(2));
        Assert.That(current.SlotIndex, Is.EqualTo(0));

        Assert.That(ring.Complete(old), Is.False);
        Assert.That(ring.GetState(current.SlotIndex), Is.EqualTo(SharedTextureSlotState.Rendering));
        Assert.That(ring.FreeCount, Is.EqualTo(1));
        Assert.That(ring.InConsumerCount, Is.Zero);

        ring.MarkSubmitted(current);
        Assert.That(ring.Complete(current), Is.True);
        Assert.That(ring.GetState(current.SlotIndex), Is.EqualTo(SharedTextureSlotState.Free));
    }

    /// <summary>
    ///     <para>
    ///         验证在同一个引擎里依次附着共享目标（各自新建槽位环）时，前一个环迟到的归还不会释放后一个环的槽位。
    ///         场景按真实重挂顺序构造：旧环先交出一个已提交令牌，新环随后以更大的起始世代创建并占用同号槽位，
    ///         旧令牌最后才到达——若两个环都从世代 <c>1</c> 起步，这次迟到归还会把新环的在途槽位错误恢复为空闲。
    ///     </para>
    ///     <para>
    ///         Verifies a late return from a previous attachment cannot release a slot of the attachment that replaced it.
    ///         The scenario follows the real re-attach order: the old ring hands out a submitted token, the new ring is then created
    ///         with a higher starting generation and occupies the same slot index, and the old token finally arrives — had both rings
    ///         started at generation <c>1</c>, that late return would wrongly free the new ring's in-flight slot.
    ///     </para>
    /// </summary>
    [Test]
    public void StartingAt_LateTokenFromPreviousAttachmentCannotFreeSlotOfCurrentAttachment()
    {
        // 旧附着：交出令牌并提交，消费者仍在处理。
        SharedTextureSlotRing previous = new(2);
        Assert.That(previous.TryAcquireFreeSlot(out SharedTextureFrameToken stale), Is.True);
        previous.MarkSubmitted(stale);
        Assert.That(stale.Generation, Is.EqualTo(1));

        // 新附着：起始世代严格大于旧环当前世代，占用与旧令牌相同的槽位索引。
        SharedTextureSlotRing current = SharedTextureSlotRing.StartingAt(2, previous.Generation + 1);
        Assert.That(current.TryAcquireFreeSlot(out SharedTextureFrameToken live), Is.True);
        Assert.That(live.SlotIndex, Is.EqualTo(stale.SlotIndex));
        Assert.That(live.Generation, Is.GreaterThan(stale.Generation));

        current.MarkSubmitted(live);

        // 迟到的旧令牌跨环到达：不得影响新环状态。
        Assert.That(current.Complete(stale), Is.False);
        Assert.That(current.GetState(live.SlotIndex), Is.EqualTo(SharedTextureSlotState.PendingConsumer));
        Assert.That(current.InConsumerCount, Is.EqualTo(1));

        // 新环自己的令牌仍能正常归还。
        Assert.That(current.Complete(live), Is.True);
        Assert.That(current.GetState(live.SlotIndex), Is.EqualTo(SharedTextureSlotState.Free));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotRing.StartingAt" /> 按给定世代创建全空闲的环，且拒绝非正起始世代。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.StartingAt" /> creates an all-free ring at the given generation and rejects a non-positive starting generation.</para>
    /// </summary>
    [Test]
    public void StartingAt_UsesRequestedGenerationAndRejectsNonPositive()
    {
        SharedTextureSlotRing ring = SharedTextureSlotRing.StartingAt(3, 17);

        Assert.That(ring.SlotCount, Is.EqualTo(3));
        Assert.That(ring.Generation, Is.EqualTo(17));
        Assert.That(ring.FreeCount, Is.EqualTo(3));

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken token), Is.True);
        Assert.That(token.Generation, Is.EqualTo(17));

        Assert.Throws<ArgumentOutOfRangeException>(() => SharedTextureSlotRing.StartingAt(2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SharedTextureSlotRing.StartingAt(2, -5));
    }

    /// <summary>
    ///     <para>
    ///         验证"原地 resize → 分离 → 重挂 → 旧回调迟到"这一序列中，三个世代彼此不同，且最早的令牌无法归还到最新环。
    ///         三种世代推进方式（<see cref="SharedTextureSlotRing.AdvanceTo" />、分离后重建、以及再次原地 resize）
    ///         若各自独立计数，重挂就会重复拿到 resize 用过的号，让迟到的旧令牌误匹配。
    ///     </para>
    ///     <para>
    ///         Verifies that in the sequence "in-place resize, detach, re-attach, late callback", the three generations all differ and
    ///         the earliest token cannot release a slot of the newest ring. Were the three advance paths to count independently, a re-attach
    ///         would reuse the generation already spent by the resize and a stale token would match it.
    ///     </para>
    /// </summary>
    [Test]
    public void ResizeThenReattachThenLateCallback_GenerationsStayDistinct()
    {
        // 引擎侧统一的世代分配源：与 VulkanRenderEngine._sharedGenerationSeed 的用法一致。
        long seed = 0;

        // 1) 首次附着：环从分配源取第一个世代。
        SharedTextureSlotRing first = SharedTextureSlotRing.StartingAt(2, ++seed);
        Assert.That(first.TryAcquireFreeSlot(out SharedTextureFrameToken staleToken), Is.True);
        first.MarkSubmitted(staleToken);
        long firstGeneration = staleToken.Generation;

        // 2) 原地 resize：目标环切到分配源的下一个世代（不是环内 +1）。
        first.AdvanceTo(++seed);
        long resizedGeneration = first.Generation;

        // 3) 分离后重挂：新环再从分配源取下一个世代。
        SharedTextureSlotRing reattached = SharedTextureSlotRing.StartingAt(2, ++seed);
        Assert.That(reattached.TryAcquireFreeSlot(out SharedTextureFrameToken liveToken), Is.True);
        reattached.MarkSubmitted(liveToken);

        Assert.That(firstGeneration, Is.EqualTo(1));
        Assert.That(resizedGeneration, Is.EqualTo(2));
        Assert.That(liveToken.Generation, Is.EqualTo(3));
        Assert.That(liveToken.SlotIndex, Is.EqualTo(staleToken.SlotIndex));

        // 4) 旧回调迟到：既不能归还重挂后的槽位，也不能归还 resize 后的世代。
        Assert.That(reattached.Complete(staleToken), Is.False);
        Assert.That(first.Complete(staleToken), Is.False);
        Assert.That(reattached.GetState(liveToken.SlotIndex), Is.EqualTo(SharedTextureSlotState.PendingConsumer));

        // 重挂后的令牌仍能正常归还。
        Assert.That(reattached.Complete(liveToken), Is.True);
        Assert.That(reattached.GetState(liveToken.SlotIndex), Is.EqualTo(SharedTextureSlotState.Free));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotRing.AdvanceTo" /> 拒绝不大于当前世代的参数，并记录过期世代供回收。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.AdvanceTo" /> rejects a generation that does not exceed the current one and records the retired generation for reclamation.</para>
    /// </summary>
    [Test]
    public void AdvanceTo_RequiresIncreasingGenerationAndRetiresPreviousOne()
    {
        SharedTextureSlotRing ring = SharedTextureSlotRing.StartingAt(2, 5);

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken token), Is.True);
        ring.MarkSubmitted(token);

        Assert.Throws<ArgumentOutOfRangeException>(() => ring.AdvanceTo(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => ring.AdvanceTo(4));

        ring.AdvanceTo(9);
        Assert.That(ring.Generation, Is.EqualTo(9));
        Assert.That(ring.FreeCount, Is.EqualTo(2));
        Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(1));

        // 过期世代要等令牌归还后才可回收。
        Assert.That(ring.TryReclaimRetiredGeneration(out _), Is.False);
        Assert.That(ring.Complete(token), Is.False);
        Assert.That(ring.TryReclaimRetiredGeneration(out long retired), Is.True);
        Assert.That(retired, Is.EqualTo(5));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotRing.TryReclaimRetiredGeneration" /> 只在某个过期世代的归还计数为零时交出该世代，且交出的世代号与归还进度一致。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.TryReclaimRetiredGeneration" /> hands out a retired generation only once its return count reaches zero, with the handed-out generation matching that return progress.</para>
    /// </summary>
    [Test]
    public void TryReclaimRetiredGeneration_RequiresZeroPendingCount()
    {
        SharedTextureSlotRing ring = new(2);

        Assert.That(ring.TryReclaimRetiredGeneration(out long none), Is.False);
        Assert.That(none, Is.Zero);

        ring.TryAcquireFreeSlot(out SharedTextureFrameToken firstGeneration);
        ring.MarkSubmitted(firstGeneration);
        ring.AdvanceGeneration();

        ring.TryAcquireFreeSlot(out SharedTextureFrameToken secondGeneration);
        ring.MarkSubmitted(secondGeneration);
        ring.AdvanceGeneration();

        Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(2));

        Assert.That(ring.TryReclaimRetiredGeneration(out long blocked), Is.False);
        Assert.That(blocked, Is.Zero);

        // 回收顺序不要求先进先出：任一过期世代归还计数归零即可立即交出。
        Assert.That(ring.Complete(secondGeneration), Is.False);
        Assert.That(ring.TryReclaimRetiredGeneration(out long reclaimed), Is.True);
        Assert.That(reclaimed, Is.EqualTo(2));
        Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(1));

        Assert.That(ring.TryReclaimRetiredGeneration(out long stillBlocked), Is.False);
        Assert.That(stillBlocked, Is.Zero);

        Assert.That(ring.Complete(firstGeneration), Is.False);
        Assert.That(ring.TryReclaimRetiredGeneration(out long oldest), Is.True);
        Assert.That(oldest, Is.EqualTo(1));
        Assert.That(ring.RetiredInConsumerCount, Is.Zero);

        Assert.That(ring.TryReclaimRetiredGeneration(out long empty), Is.False);
        Assert.That(empty, Is.Zero);
    }

    /// <summary>
    ///     <para>验证非法令牌不会污染状态：错误槽位索引与零世代的 <see cref="SharedTextureSlotRing.MarkSubmitted" /> 抛异常，<see cref="SharedTextureSlotRing.Complete" /> 一律返回 <see langword="false" />。</para>
    ///     <para>Verifies invalid tokens never pollute state: <see cref="SharedTextureSlotRing.MarkSubmitted" /> throws for a bad slot index or zero generation, and <see cref="SharedTextureSlotRing.Complete" /> always returns <see langword="false" />.</para>
    /// </summary>
    [Test]
    public void InvalidTokens_AreRejectedWithoutStateChange()
    {
        SharedTextureSlotRing ring = new(2);

        Assert.That(() => ring.MarkSubmitted(new SharedTextureFrameToken(1, 2)), ThrowsInvalidOperation());
        Assert.That(() => ring.MarkSubmitted(new SharedTextureFrameToken(1, -1)), ThrowsInvalidOperation());
        Assert.That(() => ring.MarkSubmitted(new SharedTextureFrameToken(0, 0)), ThrowsInvalidOperation());
        Assert.That(() => ring.MarkSubmitted(SharedTextureFrameToken.Invalid), ThrowsInvalidOperation());

        // 未获取就标记提交同样非法：槽位仍是空闲而不是渲染中。
        Assert.That(() => ring.MarkSubmitted(new SharedTextureFrameToken(1, 0)), ThrowsInvalidOperation());

        Assert.That(ring.Complete(new SharedTextureFrameToken(0, 0)), Is.False);
        Assert.That(ring.Complete(SharedTextureFrameToken.Invalid), Is.False);
        Assert.That(ring.Complete(new SharedTextureFrameToken(1, 5)), Is.False);
        Assert.That(ring.Complete(new SharedTextureFrameToken(2, 0)), Is.False);
        Assert.That(ring.FreeCount, Is.EqualTo(2));
        Assert.That(ring.InConsumerCount, Is.Zero);
        Assert.That(ring.RetiredInConsumerCount, Is.Zero);

        // 已获取但未提交的槽位不能被 Complete 释放，必须先 MarkSubmitted。
        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken rendering), Is.True);
        Assert.That(ring.Complete(rendering), Is.False);
        Assert.That(ring.GetState(rendering.SlotIndex), Is.EqualTo(SharedTextureSlotState.Rendering));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotRing.GetState" /> 拒绝越界槽位索引，并接受上下边界。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.GetState" /> rejects out-of-range slot indices and accepts both boundaries.</para>
    /// </summary>
    [Test]
    public void GetState_RejectsOutOfRangeSlot()
    {
        SharedTextureSlotRing ring = new(2);

        Assert.That(() => ring.GetState(-1), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => ring.GetState(2), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(ring.GetState(0), Is.EqualTo(SharedTextureSlotState.Free));
        Assert.That(ring.GetState(1), Is.EqualTo(SharedTextureSlotState.Free));
    }

    /// <summary>
    ///     <para>验证单槽位状态机可用，且零或负槽位数量在构造时被拒绝。</para>
    ///     <para>Verifies a single-slot ring works and that zero or negative slot counts are rejected at construction.</para>
    /// </summary>
    [Test]
    public void Constructor_RejectsNonPositiveSlotCount()
    {
        Assert.That(() => new SharedTextureSlotRing(0), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => new SharedTextureSlotRing(-1), Throws.TypeOf<ArgumentOutOfRangeException>());

        SharedTextureSlotRing single = new(1);
        Assert.That(single.SlotCount, Is.EqualTo(1));
        Assert.That(single.TryAcquireFreeSlot(out SharedTextureFrameToken token), Is.True);
        Assert.That(single.TryAcquireFreeSlot(out _), Is.False);
        single.MarkSubmitted(token);
        Assert.That(single.Complete(token), Is.True);
        Assert.That(single.FreeCount, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证并发获取、提交与归还在固定循环次数后计数自洽：没有槽位被永久占用，也没有超额占用。</para>
    ///     <para>Verifies concurrent acquire, submit, and return keep counts consistent after a fixed iteration count: no slot stays occupied forever and none is over-acquired.</para>
    /// </summary>
    [Test]
    public void ConcurrentAcquireSubmitComplete_KeepsCountsConsistent()
    {
        const int slotCount = 3;
        const int iterations = 2000;

        SharedTextureSlotRing ring = new(slotCount);
        int acquired = 0;

        Parallel.For(0, iterations, _ =>
        {
            if (!ring.TryAcquireFreeSlot(out SharedTextureFrameToken token)) return;

            Interlocked.Increment(ref acquired);
            ring.MarkSubmitted(token);
            Assert.That(ring.Complete(token), Is.True);
        });

        Assert.Multiple(() =>
        {
            Assert.That(acquired, Is.GreaterThan(0));
            Assert.That(ring.FreeCount, Is.EqualTo(slotCount));
            Assert.That(ring.InConsumerCount, Is.Zero);
            Assert.That(ring.RetiredInConsumerCount, Is.Zero);
            Assert.That(ring.Generation, Is.EqualTo(1));
        });

        for (int slot = 0; slot < slotCount; slot++)
        {
            Assert.That(ring.GetState(slot), Is.EqualTo(SharedTextureSlotState.Free));
        }
    }

    /// <summary>
    ///     <para>验证并发归还过期世代令牌时每个令牌恰好被计数一次，回收世代后计数归零。</para>
    ///     <para>Verifies concurrent returns of expired-generation tokens count each token exactly once and reach zero after reclaiming the generation.</para>
    /// </summary>
    [Test]
    public void ConcurrentCompleteOfExpiredTokens_CountsEachTokenOnce()
    {
        const int slotCount = 4;

        SharedTextureSlotRing ring = new(slotCount);
        SharedTextureFrameToken[] tokens = new SharedTextureFrameToken[slotCount];

        for (int i = 0; i < slotCount; i++)
        {
            Assert.That(ring.TryAcquireFreeSlot(out tokens[i]), Is.True);
            ring.MarkSubmitted(tokens[i]);
        }

        ring.AdvanceGeneration();
        Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(slotCount));

        Parallel.For(0, slotCount, i => Assert.That(ring.Complete(tokens[i]), Is.False));

        Assert.Multiple(() =>
        {
            Assert.That(ring.RetiredInConsumerCount, Is.Zero);
            Assert.That(ring.FreeCount, Is.EqualTo(slotCount));
            Assert.That(ring.TryReclaimRetiredGeneration(out long reclaimed), Is.True);
            Assert.That(reclaimed, Is.EqualTo(1));
        });
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotRing.RestartClean" /> 把世代复位为 <c>0</c>、清空全部槽位与过期世代记录，且复位后的首次获取从世代 <c>1</c> 重新开始。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.RestartClean" /> resets the generation to <c>0</c> and clears every slot and retired-generation record, with the first acquire after the reset restarting at generation <c>1</c>.</para>
    /// </summary>
    [Test]
    public void RestartClean_ResetsGenerationAndState()
    {
        SharedTextureSlotRing ring = new(2);

        ring.TryAcquireFreeSlot(out SharedTextureFrameToken token);
        ring.MarkSubmitted(token);
        ring.AdvanceGeneration();
        Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(1));

        ring.RestartClean();

        Assert.Multiple(() =>
        {
            Assert.That(ring.Generation, Is.Zero);
            Assert.That(ring.FreeCount, Is.EqualTo(2));
            Assert.That(ring.InConsumerCount, Is.Zero);
            Assert.That(ring.RetiredInConsumerCount, Is.Zero);
            Assert.That(ring.GetState(0), Is.EqualTo(SharedTextureSlotState.Free));
            Assert.That(ring.GetState(1), Is.EqualTo(SharedTextureSlotState.Free));
        });

        // 复位后过期令牌不再有效，新获取的令牌世代为 1。
        Assert.That(ring.Complete(token), Is.False);
        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken restarted), Is.True);
        Assert.That(restarted.Generation, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotRing.Abandon" /> 把渲染中的槽位立即退回空闲，不改变等待归还与过期计数，且该槽位可再次获取。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.Abandon" /> returns a rendering slot to free immediately without changing the in-consumer or retired counts, and that the slot becomes acquirable again.</para>
    /// </summary>
    [Test]
    public void Abandon_ReturnsRenderingSlotToFree()
    {
        SharedTextureSlotRing ring = new(2);

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken token), Is.True);
        Assert.That(ring.FreeCount, Is.EqualTo(1));

        Assert.That(ring.Abandon(token), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(ring.GetState(token.SlotIndex), Is.EqualTo(SharedTextureSlotState.Free));
            Assert.That(ring.FreeCount, Is.EqualTo(2));
            Assert.That(ring.InConsumerCount, Is.Zero);
            Assert.That(ring.RetiredInConsumerCount, Is.Zero);
        });

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken reused), Is.True);
        Assert.That(reused.SlotIndex, Is.EqualTo(token.SlotIndex));
        Assert.That(reused.Generation, Is.EqualTo(token.Generation));
        Assert.That(ring.GetState(reused.SlotIndex), Is.EqualTo(SharedTextureSlotState.Rendering));
    }

    /// <summary>
    ///     <para>验证已交给消费者的槽位不能被 <see cref="SharedTextureSlotRing.Abandon" /> 弃置，仍必须由 <see cref="SharedTextureSlotRing.Complete" /> 归还。</para>
    ///     <para>Verifies a slot already handed to the consumer cannot be abandoned through <see cref="SharedTextureSlotRing.Abandon" /> and still requires <see cref="SharedTextureSlotRing.Complete" />.</para>
    /// </summary>
    [Test]
    public void Abandon_RejectsPendingConsumerToken()
    {
        SharedTextureSlotRing ring = new(2);

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken token), Is.True);
        ring.MarkSubmitted(token);

        Assert.That(ring.Abandon(token), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(ring.GetState(token.SlotIndex), Is.EqualTo(SharedTextureSlotState.PendingConsumer));
            Assert.That(ring.InConsumerCount, Is.EqualTo(1));
            Assert.That(ring.FreeCount, Is.EqualTo(1));
        });

        // 已交付槽位仍走正常归还路径。
        Assert.That(ring.Complete(token), Is.True);
        Assert.That(ring.GetState(token.SlotIndex), Is.EqualTo(SharedTextureSlotState.Free));
    }

    /// <summary>
    ///     <para>验证过期世代令牌的 <see cref="SharedTextureSlotRing.Abandon" /> 返回 <see langword="false" /> 且不触碰当前世代槽位与过期计数。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotRing.Abandon" /> on an expired-generation token returns <see langword="false" /> and touches neither current-generation slots nor the retired count.</para>
    /// </summary>
    [Test]
    public void Abandon_RejectsStaleGenerationToken()
    {
        SharedTextureSlotRing ring = new(2);

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken stale), Is.True);
        ring.MarkSubmitted(stale);
        ring.AdvanceGeneration();

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken current), Is.True);

        Assert.That(ring.Abandon(stale), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(ring.GetState(current.SlotIndex), Is.EqualTo(SharedTextureSlotState.Rendering));
            Assert.That(ring.FreeCount, Is.EqualTo(1));
            Assert.That(ring.InConsumerCount, Is.Zero);
            Assert.That(ring.RetiredInConsumerCount, Is.EqualTo(1));
        });

        // 过期令牌仍需按 Complete 归还，回收计数才会归零。
        Assert.That(ring.Complete(stale), Is.False);
        Assert.That(ring.RetiredInConsumerCount, Is.Zero);
        Assert.That(ring.TryReclaimRetiredGeneration(out long reclaimed), Is.True);
        Assert.That(reclaimed, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>失败通知归还令牌，同时禁止再次获取互斥键状态未知的槽位。</para>
    ///     <para>A failure returns the token and prevents acquisition of the slot whose mutex key is unknown.</para>
    /// </summary>
    [Test]
    public void Complete_FailedConsumerReturnsTokenAndDisablesOnlyThatSlot()
    {
        SharedTextureSlotRing ring = new(2);

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken failed), Is.True);
        ring.MarkSubmitted(failed);
        Assert.That(ring.Complete(failed, succeeded: false), Is.True);
        Assert.That(ring.Complete(failed), Is.False);

        Assert.Multiple(() =>
        {
            Assert.That(ring.HasOutstandingConsumers, Is.False);
            Assert.That(ring.FreeCount, Is.EqualTo(1));
            Assert.That(ring.GetState(failed.SlotIndex), Is.EqualTo(SharedTextureSlotState.ConsumerFailed));
        });

        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken remaining), Is.True);
        Assert.That(remaining.SlotIndex, Is.Not.EqualTo(failed.SlotIndex));
        Assert.That(ring.TryAcquireFreeSlot(out _), Is.False);
        ring.MarkSubmitted(remaining);
        Assert.That(ring.Complete(remaining), Is.True);
        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken reusable), Is.True);
        Assert.That(reusable, Is.EqualTo(remaining));
    }

    /// <summary>
    ///     <para>当前和过期世代均已归还后，消费者排空检查才通过。</para>
    ///     <para>The consumer drain check passes once both current and retired generations have returned their tokens.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void HasOutstandingConsumers_RequiresAllGenerationsToReturnTokens(bool returnCurrentFirst)
    {
        SharedTextureSlotRing ring = new(2);
        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken retired), Is.True);
        ring.MarkSubmitted(retired);
        ring.AdvanceGeneration();
        Assert.That(ring.TryAcquireFreeSlot(out SharedTextureFrameToken current), Is.True);
        ring.MarkSubmitted(current);

        Assert.That(ring.HasOutstandingConsumers, Is.True);
        ring.Complete(returnCurrentFirst ? current : retired, succeeded: false);
        Assert.That(ring.HasOutstandingConsumers, Is.True);
        ring.Complete(returnCurrentFirst ? retired : current, succeeded: false);
        Assert.That(ring.HasOutstandingConsumers, Is.False);
    }

    private static IResolveConstraint ThrowsInvalidOperation() => Throws.TypeOf<InvalidOperationException>();
}
