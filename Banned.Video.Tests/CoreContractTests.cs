using Banned.Video.Core.Models;
using Banned.Video.Core.Services;

namespace Banned.Video.Tests;

/// <summary>
///     <para>核心契约单元测试，验证 <c>Banned.Video.Core</c> 公开接口与跨平台原生表面句柄语义。</para>
///     <para>Core contract unit tests verifying <c>Banned.Video.Core</c> public interfaces and cross-platform native surface handle semantics.</para>
/// </summary>
[TestFixture]
public sealed class CoreContractTests
{
    /// <summary>
    ///     <para>验证 <see cref="IVideoRenderEngine" /> 为公开接口。</para>
    ///     <para>Verifies that <see cref="IVideoRenderEngine" /> is a public interface.</para>
    /// </summary>
    [Test]
    public void IVideoRenderEngine_IsPublicInterface()
    {
        Type type = typeof(IVideoRenderEngine);

        Assert.That(type.IsInterface, Is.True);
        Assert.That(type.IsPublic, Is.True);
    }

    /// <summary>
    ///     <para>验证默认的 <see cref="NativeSurfaceHandle" /> 处于无效状态。</para>
    ///     <para>Verifies that a default <see cref="NativeSurfaceHandle" /> is invalid.</para>
    /// </summary>
    [Test]
    public void NativeSurfaceHandle_DefaultIsInvalid()
    {
        NativeSurfaceHandle handle = default;

        Assert.That(handle.Kind, Is.EqualTo(NativeSurfaceKind.None));
        Assert.That(handle.IsValid, Is.False);
    }

    /// <summary>
    ///     <para>验证 Win32 表面句柄要求非零的窗口句柄。</para>
    ///     <para>Verifies that a Win32 surface handle requires a non-zero window handle.</para>
    /// </summary>
    [Test]
    public void NativeSurfaceHandle_Win32RequiresNonZeroHwnd()
    {
        NativeSurfaceHandle valid   = NativeSurfaceHandle.FromWin32((nint)0x1234, (nint)0x5678);
        NativeSurfaceHandle invalid = NativeSurfaceHandle.FromWin32(nint.Zero, (nint)0x5678);

        Assert.That(valid.Kind, Is.EqualTo(NativeSurfaceKind.Win32));
        Assert.That(valid.IsValid, Is.True);
        Assert.That(invalid.IsValid, Is.False);
    }

    /// <summary>
    ///     <para>验证 Xlib 与 Wayland 表面句柄均要求主次句柄同时非零。</para>
    ///     <para>Verifies that both Xlib and Wayland surface handles require non-zero primary and secondary handles.</para>
    /// </summary>
    [Test]
    public void NativeSurfaceHandle_XlibAndWaylandRequireBothHandles()
    {
        Assert.That(NativeSurfaceHandle.FromXlib((nint)1, (nint)2).IsValid, Is.True);
        Assert.That(NativeSurfaceHandle.FromXlib((nint)1, nint.Zero).IsValid, Is.False);
        Assert.That(NativeSurfaceHandle.FromWayland((nint)1, (nint)2).IsValid, Is.True);
        Assert.That(NativeSurfaceHandle.FromWayland(nint.Zero, (nint)2).IsValid, Is.False);
    }

    /// <summary>
    ///     <para>验证 Android 与 MetalLayer 表面句柄要求非零的主句柄。</para>
    ///     <para>Verifies that Android and MetalLayer surface handles require a non-zero primary handle.</para>
    /// </summary>
    [Test]
    public void NativeSurfaceHandle_AndroidAndMetalLayerRequirePrimaryHandle()
    {
        Assert.That(NativeSurfaceHandle.FromAndroid((nint)0x100).IsValid, Is.True);
        Assert.That(NativeSurfaceHandle.FromAndroid(nint.Zero).IsValid, Is.False);
        Assert.That(NativeSurfaceHandle.FromMetalLayer((nint)0x200).IsValid, Is.True);
        Assert.That(NativeSurfaceHandle.FromMetalLayer(nint.Zero).IsValid, Is.False);
    }
}
