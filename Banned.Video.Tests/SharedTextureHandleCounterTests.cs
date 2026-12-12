using Banned.Video.Vulkan.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>验证共享纹理句柄关闭失败不会被后续成功释放掩盖。</para>
///     <para>Verifies that later successful releases cannot hide a shared-texture handle close failure.</para>
/// </summary>
[TestFixture]
public sealed class SharedTextureHandleCounterTests
{
    /// <summary>
    ///     <para>注入关闭结果，核对空句柄、正常归还和失败余额。</para>
    ///     <para>Injects close results to check null handles, successful returns and outstanding balances.</para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void Close_OnlySuccessfulCallsReduceOutstandingHandles(bool firstSucceeds)
    {
        List<nint> attempts = [];
        var counter = new SharedTextureHandleCounter(handle =>
        {
            attempts.Add(handle);
            return handle != 1 || firstSucceeds;
        });
        counter.Created(0);
        counter.Close(0);
        counter.Created(1);
        counter.Created(2);
        Assert.That(counter.Snapshot, Is.EqualTo((2L, 0L, 0L)));
        counter.Close(1);
        counter.Close(2);
        Assert.That(attempts, Is.EqualTo(new nint[] { 1, 2 }));
        Assert.That(counter.Snapshot, Is.EqualTo(firstSucceeds ? (2L, 2L, 0L) : (2L, 1L, 1L)));
    }
}
