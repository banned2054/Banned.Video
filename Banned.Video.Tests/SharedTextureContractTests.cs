using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using NUnit.Framework.Constraints;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Banned.Video.Tests;

/// <summary>
///     <para>共享纹理合成呈现契约单元测试，锁定 <see cref="GpuAdapterIdentity" /> 匹配语义、帧令牌世代校验、共享目标请求参数校验顺序与接口形状。</para>
///     <para>Shared texture composition contract unit tests locking <see cref="GpuAdapterIdentity" /> matching semantics, frame token generation validation, shared target request validation order, and interface shape.</para>
/// </summary>
[TestFixture]
public sealed class SharedTextureContractTests
{
    /// <summary>
    ///     <para>锁定 <see cref="VideoPresentationMode" /> 各呈现模式的数值，避免序列化与诊断输出漂移。</para>
    ///     <para>Locks the numeric values of <see cref="VideoPresentationMode" /> so serialization and diagnostics output cannot drift.</para>
    /// </summary>
    [Test]
    public void VideoPresentationMode_LocksNumericValues()
    {
        Assert.That((int)VideoPresentationMode.DirectSwapchain, Is.Zero);
        Assert.That((int)VideoPresentationMode.SharedComposition, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>锁定 <see cref="SharedTextureHandleKind" /> 各句柄类型的数值。</para>
    ///     <para>Locks the numeric values of each <see cref="SharedTextureHandleKind" /> member.</para>
    /// </summary>
    [Test]
    public void SharedTextureHandleKind_LocksNumericValues()
    {
        Assert.That((int)SharedTextureHandleKind.None, Is.Zero);
        Assert.That((int)SharedTextureHandleKind.D3D11NtHandle, Is.EqualTo(1));
        Assert.That((int)SharedTextureHandleKind.D3D11GlobalHandle, Is.EqualTo(2));
        Assert.That((int)SharedTextureHandleKind.VulkanOpaqueNtHandle, Is.EqualTo(3));
        Assert.That((int)SharedTextureHandleKind.DmaBufFd, Is.EqualTo(4));
        Assert.That((int)SharedTextureHandleKind.IOSurfaceRef, Is.EqualTo(5));
        Assert.That((int)SharedTextureHandleKind.AHardwareBuffer, Is.EqualTo(6));
    }

    /// <summary>
    ///     <para>锁定 <see cref="SharedTextureSyncKind" /> 各同步类型的数值。</para>
    ///     <para>Locks the numeric values of each <see cref="SharedTextureSyncKind" /> member.</para>
    /// </summary>
    [Test]
    public void SharedTextureSyncKind_LocksNumericValues()
    {
        Assert.That((int)SharedTextureSyncKind.None, Is.Zero);
        Assert.That((int)SharedTextureSyncKind.Win32KeyedMutex, Is.EqualTo(1));
        Assert.That((int)SharedTextureSyncKind.VulkanOpaqueNtSemaphore, Is.EqualTo(2));
        Assert.That((int)SharedTextureSyncKind.PosixFdSemaphore, Is.EqualTo(3));
        Assert.That((int)SharedTextureSyncKind.MetalSharedEvent, Is.EqualTo(4));
    }

    /// <summary>
    ///     <para>锁定 <see cref="SharedTexturePixelFormat" /> 各像素格式的数值。</para>
    ///     <para>Locks the numeric values of each <see cref="SharedTexturePixelFormat" /> member.</para>
    /// </summary>
    [Test]
    public void SharedTexturePixelFormat_LocksNumericValues()
    {
        Assert.That((int)SharedTexturePixelFormat.B8G8R8A8UNorm, Is.Zero);
        Assert.That((int)SharedTexturePixelFormat.R8G8B8A8UNorm, Is.EqualTo(1));
    }

    /// <summary>
    ///     <para>验证 <see cref="GpuAdapterIdentity.Any" /> 不携带任何标识，且不匹配任何适配器（包括自身）。</para>
    ///     <para>Verifies <see cref="GpuAdapterIdentity.Any" /> carries no identifier and matches no adapter, including itself.</para>
    /// </summary>
    [Test]
    public void GpuAdapterIdentity_AnyCarriesNoIdentifierAndMatchesNothing()
    {
        GpuAdapterIdentity any = GpuAdapterIdentity.Any;

        Assert.That(any, Is.EqualTo(default(GpuAdapterIdentity)));
        Assert.That(any.HasLuid, Is.False);
        Assert.That(any.HasUuid, Is.False);
        Assert.That(any.IsAny, Is.True);
        Assert.That(any.Matches(any), Is.False);
        Assert.That(any.Matches(GpuAdapterIdentity.FromLuid(7)), Is.False);
        Assert.That(any.Matches(GpuAdapterIdentity.FromUuid(new byte[16])), Is.False);
    }

    /// <summary>
    ///     <para>验证双方都提供 LUID 时只按 LUID 判定：相同 LUID 匹配（即使 UUID 不同），不同 LUID 不匹配（即使 UUID 相同）。</para>
    ///     <para>Verifies that when both sides provide a LUID only the LUID decides: equal LUIDs match even with different UUIDs, and different LUIDs do not match even with equal UUIDs.</para>
    /// </summary>
    [Test]
    public void GpuAdapterIdentity_MatchesByLuidWhenBothProvideIt()
    {
        UInt128 uuid = new(0x1122334455667788UL, 0x99AABBCCDDEEFF00UL);

        GpuAdapterIdentity first  = new(0x1234, uuid);
        GpuAdapterIdentity same   = new(0x1234, UInt128.Zero);
        GpuAdapterIdentity other  = new(0x5678, uuid);

        Assert.That(first.HasLuid, Is.True);
        Assert.That(first.HasUuid, Is.True);
        Assert.That(first.IsAny, Is.False);
        Assert.That(first.Matches(same), Is.True);
        Assert.That(same.Matches(first), Is.True);
        Assert.That(first.Matches(other), Is.False);
    }

    /// <summary>
    ///     <para>验证双方 LUID 都未知时回退到 UUID 判定：相同 UUID 匹配，不同 UUID 不匹配。</para>
    ///     <para>Verifies that when both LUIDs are unknown the UUID decides: equal UUIDs match and different UUIDs do not.</para>
    /// </summary>
    [Test]
    public void GpuAdapterIdentity_FallsBackToUuidWhenLuidIsUnknown()
    {
        UInt128 uuid  = new(0x0102030405060708UL, 0x090A0B0C0D0E0F10UL);
        UInt128 other = new(0x0102030405060708UL, 0x090A0B0C0D0E0F11UL);

        GpuAdapterIdentity uuidOnly      = new(0, uuid);
        GpuAdapterIdentity sameUuid      = new(0, uuid);
        GpuAdapterIdentity differentUuid = new(0, other);

        Assert.That(uuidOnly.HasLuid, Is.False);
        Assert.That(uuidOnly.HasUuid, Is.True);
        Assert.That(uuidOnly.Matches(sameUuid), Is.True);
        Assert.That(uuidOnly.Matches(differentUuid), Is.False);
    }

    /// <summary>
    ///     <para>验证任一侧缺少可用标识时不匹配：一方有 LUID 而另一方全零、双方 UUID 都为零、以及只有单侧 UUID 的情形均返回 <see langword="false" />。</para>
    ///     <para>Verifies a missing identifier on either side never matches: one side with a LUID against an all-zero side, both UUIDs zero, and a UUID present on only one side all return <see langword="false" />.</para>
    /// </summary>
    [Test]
    public void GpuAdapterIdentity_DoesNotMatchWhenNeitherSharedIdentifierIsKnown()
    {
        UInt128 uuid = new(0x0102030405060708UL, 0x090A0B0C0D0E0F10UL);

        GpuAdapterIdentity luidOnly = GpuAdapterIdentity.FromLuid(0x1234);
        GpuAdapterIdentity uuidOnly = new(0, uuid);

        Assert.That(luidOnly.Matches(GpuAdapterIdentity.Any), Is.False);
        Assert.That(GpuAdapterIdentity.Any.Matches(luidOnly), Is.False);
        Assert.That(uuidOnly.Matches(luidOnly), Is.False);
        Assert.That(luidOnly.Matches(uuidOnly), Is.False);
        Assert.That(new GpuAdapterIdentity(0, UInt128.Zero).Matches(new GpuAdapterIdentity(5, UInt128.Zero)), Is.False);
    }

    /// <summary>
    ///     <para>验证 <see cref="GpuAdapterIdentity.FromLuid(ulong)" /> 只填充 LUID，UUID 保持未知。</para>
    ///     <para>Verifies <see cref="GpuAdapterIdentity.FromLuid(ulong)" /> fills only the LUID and leaves the UUID unknown.</para>
    /// </summary>
    [Test]
    public void GpuAdapterIdentity_FromLuidSetsOnlyLuid()
    {
        GpuAdapterIdentity identity = GpuAdapterIdentity.FromLuid(0x1122334455667788UL);

        Assert.That(identity.Luid, Is.EqualTo(0x1122334455667788UL));
        Assert.That(identity.Uuid, Is.EqualTo(UInt128.Zero));
        Assert.That(identity.HasLuid, Is.True);
        Assert.That(identity.HasUuid, Is.False);
        Assert.That(identity.IsAny, Is.False);
    }

    /// <summary>
    ///     <para>验证 <see cref="GpuAdapterIdentity.FromUuid(ReadOnlySpan{byte})" /> 按小端顺序读入 16 字节 UUID，且 LUID 保持未知。</para>
    ///     <para>Verifies <see cref="GpuAdapterIdentity.FromUuid(ReadOnlySpan{byte})" /> reads the 16-byte UUID in little-endian order and leaves the LUID unknown.</para>
    /// </summary>
    [Test]
    public void GpuAdapterIdentity_FromUuidReadsLittleEndianBytes()
    {
        byte[] bytes = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F];

        GpuAdapterIdentity identity = GpuAdapterIdentity.FromUuid(bytes);

        Assert.That(identity.Uuid, Is.EqualTo(new UInt128(0x0F0E0D0C0B0A0908UL, 0x0706050403020100UL)));
        Assert.That(identity.Luid, Is.Zero);
        Assert.That(identity.HasLuid, Is.False);
        Assert.That(identity.HasUuid, Is.True);
        Assert.That(identity.IsAny, Is.False);
    }

    /// <summary>
    ///     <para>验证 <see cref="GpuAdapterIdentity.FromUuid(ReadOnlySpan{byte})" /> 只接受恰好 16 字节的视图，其他长度抛出 <see cref="ArgumentException" />。</para>
    ///     <para>Verifies <see cref="GpuAdapterIdentity.FromUuid(ReadOnlySpan{byte})" /> accepts only a view of exactly 16 bytes and throws <see cref="ArgumentException" /> for any other length.</para>
    /// </summary>
    /// <param name="length">
    ///     <para>测试输入的字节长度。</para>
    ///     <para>Byte length of the test input.</para>
    /// </param>
    [TestCase(0)]
    [TestCase(8)]
    [TestCase(15)]
    [TestCase(17)]
    [TestCase(32)]
    public void GpuAdapterIdentity_FromUuidRejectsWrongLength(int length)
    {
        byte[] bytes = new byte[length];

        Assert.That(() => GpuAdapterIdentity.FromUuid(bytes), Throws.TypeOf<ArgumentException>());
    }

    /// <summary>
    ///     <para>验证全零 16 字节 UUID 读入后等价于 <see cref="GpuAdapterIdentity.Any" />，即"未知"。</para>
    ///     <para>Verifies an all-zero 16-byte UUID reads back as <see cref="GpuAdapterIdentity.Any" />, meaning unknown.</para>
    /// </summary>
    [Test]
    public void GpuAdapterIdentity_FromUuidAllZeroBecomesAny()
    {
        GpuAdapterIdentity identity = GpuAdapterIdentity.FromUuid(new byte[16]);

        Assert.That(identity.IsAny, Is.True);
        Assert.That(identity.HasUuid, Is.False);
        Assert.That(identity, Is.EqualTo(GpuAdapterIdentity.Any));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureFrameToken" /> 的默认实例与 <see cref="SharedTextureFrameToken.Invalid" /> 均无效，且 <c>Invalid</c> 的槽位索引为 <c>-1</c>。</para>
    ///     <para>Verifies the default instance and <see cref="SharedTextureFrameToken.Invalid" /> are both invalid, and that <c>Invalid</c> carries slot index <c>-1</c>.</para>
    /// </summary>
    [Test]
    public void SharedTextureFrameToken_DefaultAndInvalidAreInvalid()
    {
        SharedTextureFrameToken none = default;
        SharedTextureFrameToken invalid = SharedTextureFrameToken.Invalid;

        Assert.That(none.IsValid, Is.False);
        Assert.That(invalid.IsValid, Is.False);
        Assert.That(invalid.SlotIndex, Is.EqualTo(-1));
        Assert.That(invalid.Generation, Is.Zero);
    }

    /// <summary>
    ///     <para>验证帧令牌有效性只取决于正世代与非负槽位索引，覆盖边界值与符号组合。</para>
    ///     <para>Verifies frame token validity depends only on a positive generation and a non-negative slot index, covering boundary values and sign combinations.</para>
    /// </summary>
    /// <param name="generation">
    ///     <para>待测的世代值。</para>
    ///     <para>Generation value under test.</para>
    /// </param>
    /// <param name="slotIndex">
    ///     <para>待测的槽位索引。</para>
    ///     <para>Slot index under test.</para>
    /// </param>
    /// <param name="expectedValid">
    ///     <para>预期的 <see cref="SharedTextureFrameToken.IsValid" /> 结果。</para>
    ///     <para>Expected <see cref="SharedTextureFrameToken.IsValid" /> result.</para>
    /// </param>
    [TestCase(1L, 0, true)]
    [TestCase(1L, 3, true)]
    [TestCase(long.MaxValue, 3, true)]
    [TestCase(0L, 0, false)]
    [TestCase(0L, 3, false)]
    [TestCase(1L, -1, false)]
    [TestCase(-1L, 0, false)]
    [TestCase(-1L, -1, false)]
    public void SharedTextureFrameToken_IsValidRequiresPositiveGenerationAndSlot(long generation, int slotIndex, bool expectedValid)
    {
        SharedTextureFrameToken token = new(generation, slotIndex);

        Assert.That(token.IsValid, Is.EqualTo(expectedValid));
    }

    /// <summary>
    ///     <para>验证帧令牌具备按字段比较的值语义，<c>with</c> 表达式生成互不影响的新实例。</para>
    ///     <para>Verifies the frame token has field-wise value semantics and that a <c>with</c> expression yields an independent new instance.</para>
    /// </summary>
    [Test]
    public void SharedTextureFrameToken_WithExpressionPreservesValueEquality()
    {
        SharedTextureFrameToken token = new(3, 2);

        Assert.That(token with { }, Is.EqualTo(token));
        Assert.That(token with { SlotIndex = 1 }, Is.Not.EqualTo(token));
        Assert.That((token with { SlotIndex = 1 }).Generation, Is.EqualTo(token.Generation));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureTargetRequest" /> 省略全部可选参数时的默认值：BGRA8 格式、引擎选择句柄与同步类型、任意适配器、3 个槽位，并通过校验。</para>
    ///     <para>Verifies the defaults of <see cref="SharedTextureTargetRequest" /> when every optional parameter is omitted: BGRA8 format, engine-chosen handle and sync kinds, any adapter, 3 slots, passing validation.</para>
    /// </summary>
    [Test]
    public void SharedTextureTargetRequest_DefaultsAreValid()
    {
        SharedTextureTargetRequest request = new(1920, 1080);

        Assert.That(request.Format, Is.EqualTo(SharedTexturePixelFormat.B8G8R8A8UNorm));
        Assert.That(request.PreferredHandleKind, Is.EqualTo(SharedTextureHandleKind.None));
        Assert.That(request.PreferredSyncKind, Is.EqualTo(SharedTextureSyncKind.None));
        Assert.That(request.PreferredAdapter, Is.EqualTo(GpuAdapterIdentity.Any));
        Assert.That(request.BufferCount, Is.EqualTo(3));
        Assert.That(() => request.Validate(), Throws.Nothing);
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureTargetRequest.Validate" /> 拒绝非正宽高，并报告越界的那一维。</para>
    ///     <para>Verifies <see cref="SharedTextureTargetRequest.Validate" /> rejects non-positive dimensions and names the offending dimension.</para>
    /// </summary>
    /// <param name="pixelWidth">
    ///     <para>待测的目标宽度。</para>
    ///     <para>Target width under test.</para>
    /// </param>
    /// <param name="pixelHeight">
    ///     <para>待测的目标高度。</para>
    ///     <para>Target height under test.</para>
    /// </param>
    /// <param name="expectedParamName">
    ///     <para>预期的 <see cref="ArgumentOutOfRangeException.ParamName" />。</para>
    ///     <para>Expected <see cref="ArgumentOutOfRangeException.ParamName" />.</para>
    /// </param>
    [TestCase(0, 8, nameof(SharedTextureTargetRequest.PixelWidth))]
    [TestCase(-1, 8, nameof(SharedTextureTargetRequest.PixelWidth))]
    [TestCase(int.MinValue, 8, nameof(SharedTextureTargetRequest.PixelWidth))]
    [TestCase(8, 0, nameof(SharedTextureTargetRequest.PixelHeight))]
    [TestCase(8, -1, nameof(SharedTextureTargetRequest.PixelHeight))]
    [TestCase(8, int.MinValue, nameof(SharedTextureTargetRequest.PixelHeight))]
    public void SharedTextureTargetRequest_ValidateRejectsNonPositiveDimensions(int pixelWidth, int pixelHeight, string expectedParamName)
    {
        SharedTextureTargetRequest request = new(pixelWidth, pixelHeight);

        Assert.That(() => request.Validate(), ThrowsArgumentOutOfRange(expectedParamName));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureTargetRequest.Validate" /> 对正尺寸不设上限：最大 <see cref="int" /> 宽高仍通过，实际上限由后端按设备能力判定。</para>
    ///     <para>Verifies <see cref="SharedTextureTargetRequest.Validate" /> imposes no upper bound on positive dimensions: the maximum <see cref="int" /> width and height still pass, with the real limit left to the backend device capabilities.</para>
    /// </summary>
    [Test]
    public void SharedTextureTargetRequest_ValidateAcceptsLargestPositiveDimensions()
    {
        SharedTextureTargetRequest request = new(int.MaxValue, int.MaxValue);

        Assert.That(() => request.Validate(), Throws.Nothing);
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureTargetRequest.Validate" /> 只接受 <c>[2, 4]</c> 范围内的槽位数量，并报告 <c>BufferCount</c>。</para>
    ///     <para>Verifies <see cref="SharedTextureTargetRequest.Validate" /> accepts only a slot count within <c>[2, 4]</c> and names <c>BufferCount</c> otherwise.</para>
    /// </summary>
    /// <param name="bufferCount">
    ///     <para>待测的槽位数量。</para>
    ///     <para>Slot count under test.</para>
    /// </param>
    /// <param name="shouldThrow">
    ///     <para>预期是否抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Whether an <see cref="ArgumentOutOfRangeException" /> is expected.</para>
    /// </param>
    [TestCase(2, false)]
    [TestCase(3, false)]
    [TestCase(4, false)]
    [TestCase(1, true)]
    [TestCase(5, true)]
    [TestCase(0, true)]
    [TestCase(-1, true)]
    [TestCase(int.MaxValue, true)]
    public void SharedTextureTargetRequest_ValidateEnforcesBufferCountRange(int bufferCount, bool shouldThrow)
    {
        SharedTextureTargetRequest request = new(1920, 1080, BufferCount: bufferCount);

        Assert.That(() => request.Validate(),
                    shouldThrow ? ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.BufferCount)) : Throws.Nothing,
                    $"BufferCount = {bufferCount}");
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureTargetRequest.Validate" /> 只接受两种已定义像素格式，未定义值报告 <c>Format</c>。</para>
    ///     <para>Verifies <see cref="SharedTextureTargetRequest.Validate" /> accepts only the two defined pixel formats and names <c>Format</c> for undefined values.</para>
    /// </summary>
    /// <param name="format">
    ///     <para>待测的像素格式。</para>
    ///     <para>Pixel format under test.</para>
    /// </param>
    /// <param name="shouldThrow">
    ///     <para>预期是否抛出 <see cref="ArgumentOutOfRangeException" />。</para>
    ///     <para>Whether an <see cref="ArgumentOutOfRangeException" /> is expected.</para>
    /// </param>
    [TestCase(SharedTexturePixelFormat.B8G8R8A8UNorm, false)]
    [TestCase(SharedTexturePixelFormat.R8G8B8A8UNorm, false)]
    [TestCase((SharedTexturePixelFormat)99, true)]
    [TestCase((SharedTexturePixelFormat)(-1), true)]
    public void SharedTextureTargetRequest_ValidateRejectsUndefinedPixelFormat(SharedTexturePixelFormat format, bool shouldThrow)
    {
        SharedTextureTargetRequest request = new(1920, 1080, Format: format);

        Assert.That(() => request.Validate(),
                    shouldThrow ? ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.Format)) : Throws.Nothing,
                    $"{format}");
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureTargetRequest.Validate" /> 用范围检查覆盖全部已定义句柄类型，只拒绝范围外的未定义值。</para>
    ///     <para>Verifies <see cref="SharedTextureTargetRequest.Validate" /> covers every defined handle kind with a range check and rejects only out-of-range undefined values.</para>
    /// </summary>
    /// <param name="handleKind">
    ///     <para>待测的共享句柄类型。</para>
    ///     <para>Shared handle kind under test.</para>
    /// </param>
    [TestCase((SharedTextureHandleKind)99)]
    [TestCase((SharedTextureHandleKind)(-1))]
    public void SharedTextureTargetRequest_ValidateRejectsUndefinedHandleKind(SharedTextureHandleKind handleKind)
    {
        SharedTextureTargetRequest request = new(1920, 1080, PreferredHandleKind: handleKind);

        Assert.That(() => request.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.PreferredHandleKind)));
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureTargetRequest.Validate" /> 用范围检查覆盖全部已定义同步类型，只拒绝范围外的未定义值。</para>
    ///     <para>Verifies <see cref="SharedTextureTargetRequest.Validate" /> covers every defined sync kind with a range check and rejects only out-of-range undefined values.</para>
    /// </summary>
    /// <param name="syncKind">
    ///     <para>待测的同步类型。</para>
    ///     <para>Synchronization kind under test.</para>
    /// </param>
    [TestCase((SharedTextureSyncKind)99)]
    [TestCase((SharedTextureSyncKind)(-1))]
    public void SharedTextureTargetRequest_ValidateRejectsUndefinedSyncKind(SharedTextureSyncKind syncKind)
    {
        SharedTextureTargetRequest request = new(1920, 1080, PreferredSyncKind: syncKind);

        Assert.That(() => request.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.PreferredSyncKind)));
    }

    /// <summary>
    ///     <para>验证全部已定义句柄类型与同步类型组合都通过 <see cref="SharedTextureTargetRequest.Validate" />：平台可用性不属于该方法判断范围，由运行时能力查询回答。</para>
    ///     <para>Verifies every combination of defined handle and sync kinds passes <see cref="SharedTextureTargetRequest.Validate" />: platform availability is outside this method and answered by the runtime capability query.</para>
    /// </summary>
    [Test]
    public void SharedTextureTargetRequest_ValidateAcceptsAllDefinedKindsRegardlessOfPlatform()
    {
        SharedTextureHandleKind[] handleKinds = Enum.GetValues<SharedTextureHandleKind>();
        SharedTextureSyncKind[] syncKinds = Enum.GetValues<SharedTextureSyncKind>();

        foreach (SharedTextureHandleKind handleKind in handleKinds)
        {
            foreach (SharedTextureSyncKind syncKind in syncKinds)
            {
                SharedTextureTargetRequest request = new(1920, 1080, PreferredHandleKind: handleKind, PreferredSyncKind: syncKind);
                Assert.That(() => request.Validate(), Throws.Nothing, $"{handleKind} + {syncKind}");
            }
        }
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureTargetRequest" /> 没有未设置豁免：<c>default</c> 实例一律被拒绝，异常指向最先声明的 <c>PixelWidth</c>。</para>
    ///     <para>Verifies <see cref="SharedTextureTargetRequest" /> has no unset exemption: the <c>default</c> instance is always rejected, naming the first declared field <c>PixelWidth</c>.</para>
    /// </summary>
    [Test]
    public void SharedTextureTargetRequest_DefaultInstanceIsAlwaysRejected()
    {
        SharedTextureTargetRequest request = default;

        Assert.That(() => request.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.PixelWidth)));
    }

    /// <summary>
    ///     <para>
    ///         验证 <see cref="SharedTextureTargetRequest.Validate" /> 的校验顺序固定为
    ///         <c>PixelWidth</c> → <c>PixelHeight</c> → <c>BufferCount</c> → <c>Format</c> → <c>PreferredHandleKind</c> → <c>PreferredSyncKind</c>：
    ///         多字段同时非法时报告最先声明者，逐项修正后依次推进，最后全部合法时通过。
    ///     </para>
    ///     <para>
    ///         Verifies the validation order of <see cref="SharedTextureTargetRequest.Validate" /> is fixed as
    ///         <c>PixelWidth</c>, <c>PixelHeight</c>, <c>BufferCount</c>, <c>Format</c>, <c>PreferredHandleKind</c>, then <c>PreferredSyncKind</c>:
    ///         several invalid fields report the earliest declared one, repairs advance one field at a time, and the fully legal request passes.
    ///     </para>
    /// </summary>
    [Test]
    public void SharedTextureTargetRequest_ValidateReportsFieldsInDeclaredOrder()
    {
        SharedTextureTargetRequest allInvalid = new(0,
                                                   0,
                                                   (SharedTexturePixelFormat)99,
                                                   (SharedTextureHandleKind)(-1),
                                                   (SharedTextureSyncKind)(-1),
                                                   GpuAdapterIdentity.Any,
                                                   1);

        Assert.That(() => allInvalid.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.PixelWidth)));

        SharedTextureTargetRequest heightNext = allInvalid with { PixelWidth = 8 };
        Assert.That(() => heightNext.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.PixelHeight)));

        SharedTextureTargetRequest bufferNext = heightNext with { PixelHeight = 8 };
        Assert.That(() => bufferNext.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.BufferCount)));

        SharedTextureTargetRequest formatNext = bufferNext with { BufferCount = 3 };
        Assert.That(() => formatNext.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.Format)));

        SharedTextureTargetRequest handleNext = formatNext with { Format = SharedTexturePixelFormat.B8G8R8A8UNorm };
        Assert.That(() => handleNext.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.PreferredHandleKind)));

        SharedTextureTargetRequest syncNext = handleNext with { PreferredHandleKind = SharedTextureHandleKind.D3D11NtHandle };
        Assert.That(() => syncNext.Validate(), ThrowsArgumentOutOfRange(nameof(SharedTextureTargetRequest.PreferredSyncKind)));

        SharedTextureTargetRequest valid = syncNext with
        {
            PreferredSyncKind = SharedTextureSyncKind.Win32KeyedMutex,
            PreferredAdapter  = GpuAdapterIdentity.FromLuid(0x1234),
        };
        Assert.That(() => valid.Validate(), Throws.Nothing);
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotExport" /> 的有效性同时要求非负槽位索引与非零纹理句柄。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotExport" /> validity requires both a non-negative slot index and a non-zero texture handle.</para>
    /// </summary>
    [Test]
    public void SharedTextureSlotExport_IsValidRequiresIndexAndHandle()
    {
        SharedTextureSlotExport valid = new(0,
                                            (nint)0x1234,
                                            SharedTextureHandleKind.D3D11NtHandle,
                                            SharedTexturePixelFormat.B8G8R8A8UNorm,
                                            1920,
                                            1080,
                                            1,
                                            0);

        Assert.That(valid.IsValid, Is.True);
        Assert.That((valid with { TextureHandle = nint.Zero }).IsValid, Is.False);
        Assert.That((valid with { SlotIndex = -1 }).IsValid, Is.False);
        Assert.That((valid with { SlotIndex = 3, TextureHandle = (nint)0x5678 }).IsValid, Is.True);
    }

    /// <summary>
    ///     <para>验证 <see cref="SharedTextureSlotExport" /> 原样携带相互区分的消费者侧获取键与释放键，且交换两键会改变值相等性。</para>
    ///     <para>Verifies <see cref="SharedTextureSlotExport" /> carries distinct consumer-side acquire and release keys unchanged, and that swapping them changes value equality.</para>
    /// </summary>
    [Test]
    public void SharedTextureSlotExport_CarriesDistinctConsumerKeys()
    {
        SharedTextureSlotExport slot = new(1,
                                           (nint)0x4321,
                                           SharedTextureHandleKind.D3D11GlobalHandle,
                                           SharedTexturePixelFormat.R8G8B8A8UNorm,
                                           1280,
                                           720,
                                           1,
                                           0);

        Assert.That(slot.ConsumerAcquireKey, Is.EqualTo(1));
        Assert.That(slot.ConsumerReleaseKey, Is.Zero);
        Assert.That(slot.ConsumerAcquireKey, Is.Not.EqualTo(slot.ConsumerReleaseKey));
        Assert.That(slot with { ConsumerAcquireKey = 0, ConsumerReleaseKey = 1 }, Is.Not.EqualTo(slot));
    }

    /// <summary>
    ///     <para>验证 <see cref="ISharedTextureRenderEngine" /> 是公开接口并继承 <see cref="IVideoRenderEngine" />。</para>
    ///     <para>Verifies <see cref="ISharedTextureRenderEngine" /> is a public interface inheriting <see cref="IVideoRenderEngine" />.</para>
    /// </summary>
    [Test]
    public void ISharedTextureRenderEngine_InheritsIVideoRenderEngine()
    {
        Type engineType = typeof(ISharedTextureRenderEngine);

        Assert.That(engineType.IsInterface, Is.True);
        Assert.That(engineType.IsPublic, Is.True);
        Assert.That(typeof(IVideoRenderEngine).IsAssignableFrom(engineType), Is.True);
        Assert.That(engineType.GetInterfaces(), Does.Contain(typeof(IVideoRenderEngine)));
    }

    /// <summary>
    ///     <para>验证 <see cref="ISharedTextureRenderEngine.RenderSharedFrame" /> 为零参数、返回 <see cref="SharedTextureFrameToken" /> 的方法。</para>
    ///     <para>Verifies <see cref="ISharedTextureRenderEngine.RenderSharedFrame" /> is a parameterless method returning <see cref="SharedTextureFrameToken" />.</para>
    /// </summary>
    [Test]
    public void ISharedTextureRenderEngine_RenderSharedFrameReturnsTokenWithoutParameters()
    {
        Type engineType = typeof(ISharedTextureRenderEngine);

        MethodInfo? method = engineType.GetMethod(nameof(ISharedTextureRenderEngine.RenderSharedFrame), Type.EmptyTypes);

        Assert.That(method, Is.Not.Null);
        Assert.That(method!.ReturnType, Is.EqualTo(typeof(SharedTextureFrameToken)));
        Assert.That(method.GetParameters(), Is.Empty);
    }

    /// <summary>
    ///     <para>验证 <see cref="ISharedTextureRenderEngine.CompleteSharedFrame" /> 接收帧令牌与成功标志两个参数并返回 <see cref="void" />。</para>
    ///     <para>Verifies <see cref="ISharedTextureRenderEngine.CompleteSharedFrame" /> takes the frame token and success flag and returns <see cref="void" />.</para>
    /// </summary>
    [Test]
    public void ISharedTextureRenderEngine_CompleteSharedFrameTakesTokenAndOutcome()
    {
        Type engineType = typeof(ISharedTextureRenderEngine);

        MethodInfo? method = engineType.GetMethod(nameof(ISharedTextureRenderEngine.CompleteSharedFrame),
                                                  [typeof(SharedTextureFrameToken), typeof(bool)]);

        Assert.That(method, Is.Not.Null);
        Assert.That(method!.ReturnType, Is.EqualTo(typeof(void)));

        ParameterInfo[] parameters = method.GetParameters();
        Assert.That(parameters, Has.Length.EqualTo(2));
        Assert.That(parameters[0].ParameterType, Is.EqualTo(typeof(SharedTextureFrameToken)));
        Assert.That(parameters[1].ParameterType, Is.EqualTo(typeof(bool)));
    }

    /// <summary>
    ///     <para>验证 <see cref="ISharedTextureRenderEngine.GetSharedTextureSlots" /> 返回 <see cref="IReadOnlyList{T}" /> 形式的 <see cref="SharedTextureSlotExport" /> 列表且不接受参数。</para>
    ///     <para>Verifies <see cref="ISharedTextureRenderEngine.GetSharedTextureSlots" /> returns an <see cref="IReadOnlyList{T}" /> of <see cref="SharedTextureSlotExport" /> and takes no parameters.</para>
    /// </summary>
    [Test]
    public void ISharedTextureRenderEngine_GetSharedTextureSlotsReturnsSlotList()
    {
        Type engineType = typeof(ISharedTextureRenderEngine);

        MethodInfo? method = engineType.GetMethod(nameof(ISharedTextureRenderEngine.GetSharedTextureSlots), Type.EmptyTypes);

        Assert.That(method, Is.Not.Null);
        Assert.That(method!.ReturnType, Is.EqualTo(typeof(IReadOnlyList<SharedTextureSlotExport>)));
        Assert.That(method.GetParameters(), Is.Empty);
    }

    /// <summary>
    ///     <para>验证 <see cref="ISharedTextureRenderEngine.IsSharedTextureSupported" /> 接收两个枚举参数并返回 <see cref="bool" />。</para>
    ///     <para>Verifies <see cref="ISharedTextureRenderEngine.IsSharedTextureSupported" /> takes two enum parameters and returns <see cref="bool" />.</para>
    /// </summary>
    [Test]
    public void ISharedTextureRenderEngine_IsSharedTextureSupportedTakesTwoEnums()
    {
        Type engineType = typeof(ISharedTextureRenderEngine);

        MethodInfo? method = engineType.GetMethod(nameof(ISharedTextureRenderEngine.IsSharedTextureSupported),
                                                  [typeof(SharedTextureHandleKind), typeof(SharedTextureSyncKind)]);

        Assert.That(method, Is.Not.Null);
        Assert.That(method!.ReturnType, Is.EqualTo(typeof(bool)));

        ParameterInfo[] parameters = method.GetParameters();
        Assert.That(parameters, Has.Length.EqualTo(2));
        Assert.That(parameters[0].ParameterType, Is.EqualTo(typeof(SharedTextureHandleKind)));
        Assert.That(parameters[1].ParameterType, Is.EqualTo(typeof(SharedTextureSyncKind)));
    }

    /// <summary>
    ///     <para>验证 <see cref="ISharedTextureRenderEngine.IsSharedTargetAttached" /> 是只读 <see cref="bool" /> 属性。</para>
    ///     <para>Verifies <see cref="ISharedTextureRenderEngine.IsSharedTargetAttached" /> is a read-only <see cref="bool" /> property.</para>
    /// </summary>
    [Test]
    public void ISharedTextureRenderEngine_IsSharedTargetAttachedIsReadOnlyBoolean()
    {
        Type engineType = typeof(ISharedTextureRenderEngine);

        PropertyInfo? property = engineType.GetProperty(nameof(ISharedTextureRenderEngine.IsSharedTargetAttached));

        Assert.That(property, Is.Not.Null);
        Assert.That(property!.PropertyType, Is.EqualTo(typeof(bool)));
        Assert.That(property.CanRead, Is.True);
        Assert.That(property.CanWrite, Is.False);
        Assert.That(property.GetGetMethod(), Is.Not.Null);
    }

    /// <summary>
    ///     <para>验证承载共享纹理模型的 <c>Banned.Video.Core</c> 程序集没有引用任何 Vortice 图形绑定或 Avalonia UI 程序集（不区分大小写）。</para>
    ///     <para>Verifies the <c>Banned.Video.Core</c> assembly carrying the shared texture models references no Vortice graphics binding or Avalonia UI assembly (case-insensitive).</para>
    /// </summary>
    [Test]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "测试在 JIT 环境读取 Core 程序集的引用清单以守卫零图形/UI 依赖，不参与 NativeAOT 发布。")]
    public void CoreAssembly_DoesNotReferenceGraphicsOrUiAssemblies()
    {
        AssemblyName[] references = typeof(GpuAdapterIdentity).Assembly.GetReferencedAssemblies();

        foreach (AssemblyName reference in references)
        {
            Assert.That(reference.Name, Does.Not.Contain("Vortice").IgnoreCase, $"Referenced assembly: {reference.Name}");
            Assert.That(reference.Name, Does.Not.Contain("Avalonia").IgnoreCase, $"Referenced assembly: {reference.Name}");
        }
    }

    // 精确匹配异常类型并要求 ParamName 指向指定参数，避免同方法内其他字段校验抛出的同类异常蒙混通过。
    private static IResolveConstraint ThrowsArgumentOutOfRange(string expectedParamName) =>
        Throws.TypeOf<ArgumentOutOfRangeException>().With.Property(nameof(ArgumentOutOfRangeException.ParamName)).EqualTo(expectedParamName);
}