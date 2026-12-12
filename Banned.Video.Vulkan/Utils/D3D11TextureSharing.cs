using System.Runtime.InteropServices;
using Banned.Video.Core.Models;
using Banned.Video.Vulkan.Services;

namespace Banned.Video.Vulkan.Utils;

/// <summary>
///     <para>在指定 LUID 的适配器上创建轻量 D3D11 设备与 2D 共享纹理，并导出可通过 NT 句柄跨 API 导入的纹理句柄。</para>
///     <para>Creates a lightweight D3D11 device and a 2D shared texture on the adapter identified by LUID, and exports a texture handle importable across APIs through an NT handle.</para>
/// </summary>
/// <remarks>
///     <para>
///         本类型只做 COM vtable 与 Win32 入口的薄封装，不引入 Direct3D 托管绑定：D3D11 设备、纹理与工厂句柄都以原始指针传递，
///         由调用方按 <see cref="DestroySharedTexture" /> 的约定释放。适配器按 LUID 精确匹配，匹配失败直接抛异常而不回退默认适配器，
///         因为回退会破坏 Vulkan 物理设备与 D3D11 设备之间的显存共享前提。纹理固定为单 Mip、单层、单采样，
///         并同时带 <c>SHARED_NTHANDLE</c> 与 <c>SHARED_KEYEDMUTEX</c> 标记，使 Win32 Keyed Mutex 与 NT 句柄导出可共存。
///     </para>
///     <para>
///         This type is a thin wrapper over COM vtables and Win32 entry points and takes no managed Direct3D binding: the D3D11 device,
///         texture, and factory handles travel as raw pointers, released by the caller under the <see cref="DestroySharedTexture" />
///         contract. Adapters are matched exactly by LUID and a mismatch throws instead of falling back to the default adapter, because
///         such a fallback would break the shared-memory premise between the Vulkan physical device and the D3D11 device. Textures are
///         single-mip, single-layer, and single-sample with both <c>SHARED_NTHANDLE</c> and <c>SHARED_KEYEDMUTEX</c> set, so Win32 keyed
///         mutex synchronization and NT handle export coexist.
///     </para>
/// </remarks>
internal static unsafe partial class D3D11TextureSharing
{
    private const string D3D11LibraryName = "d3d11.dll";
    private const string DxgiLibraryName = "dxgi.dll";
    private const string Kernel32LibraryName = "kernel32.dll";

    // D3D11_CREATE_DEVICE_BGRA_SUPPORT：BGRA 纹理是交换链与合成器最常用的 8-bit 布局。
    private const uint CreateDeviceBgraSupport = 0x20;

    // 显式传入非空适配器时 DriverType 只能是 D3D_DRIVER_TYPE_UNKNOWN，否则 D3D11CreateDevice 返回 E_INVALIDARG。
    private const uint DriverTypeUnknown = 0;
    private const uint SdkVersion = 7;

    private const uint BindShaderResource = 0x8;
    private const uint BindRenderTarget = 0x20;
    private const uint MiscSharedKeyedMutex = 0x100;
    private const uint MiscSharedNtHandle = 0x800;

    // DXGI_FORMAT_B8G8R8A8_UNORM = 87、DXGI_FORMAT_R8G8B8A8_UNORM = 28（dxgiformat.h）。
    private const int DxgiFormatB8G8R8A8Unorm = 87;
    private const int DxgiFormatR8G8B8A8Unorm = 28;

    // 导出 NT 句柄时请求 GENERIC_ALL；读写访问标志由资源创建侧的 KeyedMutex 语义保证。
    private const uint GenericAll = 0x10000000;

    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const int DxgiErrorUnsupported = unchecked((int)0x887A0004);
    private const int NoInterface = unchecked((int)0x80004002);
    private const int NotImplemented = unchecked((int)0x80004001);

    // COM vtable 索引（0 基）：IUnknown 的 QueryInterface 0、Release 2；
    // ID3D11Device 的 CreateTexture2D 5（IUnknown 3 个 + CreateBuffer 3 + CreateTexture1D 4）；
    // IDXGIFactory1 的 EnumAdapters1 12；IDXGIAdapter1 的 GetDesc1 10；IDXGIResource1 的 CreateSharedHandle 13。
    private const int UnknownQueryInterface = 0;
    private const int UnknownRelease = 2;
    private const int DeviceCreateTexture2D = 5;
    private const int FactoryEnumAdapters1 = 12;
    private const int AdapterGetDesc1 = 10;
    private const int Resource1CreateSharedHandle = 13;

    private static readonly Guid IID_IDXGIFactory1 = new("770AAE78-F26F-4DBA-A829-253C83D1B387");
    private static readonly Guid IID_IDXGIResource1 = new("30961379-4609-4A41-998E-54FE567EE0C1");

    private static readonly bool s_available = ProbeAvailability();
    private static readonly SharedTextureHandleCounter s_handles = new(CloseHandle);

    /// <summary>
    ///     <para>获取进程内共享纹理 NT 句柄的累计创建、成功关闭和失败次数。</para>
    ///     <para>Gets process-wide creation, successful close and failure counts for shared-texture NT handles.</para>
    /// </summary>
    internal static (long Created, long Closed, long Failed) HandleCounts => s_handles.Snapshot;

    /// <summary>
    ///     <para>获取当前系统是否可加载 <c>d3d11.dll</c> 与 <c>dxgi.dll</c>；非 Windows 平台恒为 <see langword="false" />。</para>
    ///     <para>Gets whether <c>d3d11.dll</c> and <c>dxgi.dll</c> can be loaded; always <see langword="false" /> on non-Windows platforms.</para>
    /// </summary>
    internal static bool IsAvailable => s_available;

    /// <summary>
    ///     <para>在指定 LUID 的适配器上创建一张共享 2D 纹理并导出 NT 句柄。</para>
    ///     <para>Creates a shared 2D texture on the adapter identified by LUID and exports its NT handle.</para>
    /// </summary>
    /// <param name="adapterLuid">
    ///     <para>目标适配器 LUID（<c>DXGI_ADAPTER_DESC1::AdapterLuid</c> 按小端合成的 64 位值）。</para>
    ///     <para>Target adapter LUID (the 64-bit value assembled little-endian from <c>DXGI_ADAPTER_DESC1::AdapterLuid</c>).</para>
    /// </param>
    /// <param name="width">
    ///     <para>纹理宽度（像素），必须为正。</para>
    ///     <para>Texture width in pixels; must be positive.</para>
    /// </param>
    /// <param name="height">
    ///     <para>纹理高度（像素），必须为正。</para>
    ///     <para>Texture height in pixels; must be positive.</para>
    /// </param>
    /// <param name="format">
    ///     <para>纹理像素格式，仅支持两种 8-bit UNORM 四通道格式。</para>
    ///     <para>Texture pixel format; only the two 8-bit four-channel UNORM formats are supported.</para>
    /// </param>
    /// <param name="device">
    ///     <para>输出：创建设备的 <c>ID3D11Device</c> 指针，由调用方在销毁纹理时一并释放。</para>
    ///     <para>Output: the creating <c>ID3D11Device</c> pointer, released together with the texture by the caller.</para>
    /// </param>
    /// <param name="texture">
    ///     <para>输出：共享纹理的 <c>ID3D11Texture2D</c> 指针，由调用方在销毁时释放。</para>
    ///     <para>Output: the shared texture's <c>ID3D11Texture2D</c> pointer, released by the caller on destruction.</para>
    /// </param>
    /// <returns>
    ///     <para>纹理的 NT 句柄；调用方持有并在销毁时通过 <see cref="CloseHandle" /> 关闭。</para>
    ///     <para>The texture's NT handle, owned by the caller and closed through <see cref="CloseHandle" /> during destruction.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>宽高非正或像素格式未定义。</para>
    ///     <para>Width or height is non-positive, or the pixel format is undefined.</para>
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <para>平台缺少共享能力或没有匹配 LUID 的适配器。</para>
    ///     <para>The platform lacks sharing support or no adapter matches the requested LUID.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>DXGI 或 D3D11 调用发生其他错误。</para>
    ///     <para>A DXGI or D3D11 call failed for another reason.</para>
    /// </exception>
    internal static nint CreateSharedTexture(
        ulong adapterLuid, int width, int height, SharedTexturePixelFormat format, out nint device, out nint texture)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        int dxgiFormat = format switch
        {
            SharedTexturePixelFormat.B8G8R8A8UNorm => DxgiFormatB8G8R8A8Unorm,
            SharedTexturePixelFormat.R8G8B8A8UNorm => DxgiFormatR8G8B8A8Unorm,
            _                                      => throw new ArgumentOutOfRangeException(nameof(format), format, "Undefined shared texture pixel format."),
        };

        if (!IsAvailable) throw new NotSupportedException("当前系统无法加载 d3d11.dll 或 dxgi.dll，不能创建共享纹理。");

        device = 0;
        texture = 0;

        nint factory = 0;
        nint adapter = 0;
        nint immediateContext = 0;
        nint resource = 0;
        nint textureLocal = 0;
        nint deviceLocal = 0;
        nint handle = 0;
        bool succeeded = false;

        try
        {
            Guid factoryIid = IID_IDXGIFactory1;
            ThrowIfFailed(CreateDXGIFactory1(&factoryIid, out factory), "创建 IDXGIFactory1");

            adapter = FindAdapter(factory, adapterLuid);

            // 传入适配器时 DriverType 必须为 UNKNOWN；特性级别留空让运行时使用默认列表。
            ThrowIfFailed(D3D11CreateDevice(adapter,
                                            DriverTypeUnknown,
                                            0,
                                            CreateDeviceBgraSupport,
                                            0,
                                            0,
                                            SdkVersion,
                                            out deviceLocal,
                                            out _,
                                            out immediateContext),
                          $"在 LUID 0x{adapterLuid:X16} 上创建 D3D11 设备");

            D3D11Texture2DDesc description = new()
            {
                Width          = (uint)width,
                Height         = (uint)height,
                MipLevels      = 1,
                ArraySize      = 1,
                Format         = dxgiFormat,
                SampleDesc     = new DxgiSampleDesc { Count = 1, Quality = 0 },
                Usage          = 0,
                BindFlags      = BindRenderTarget | BindShaderResource,
                CpuAccessFlags = 0,
                MiscFlags      = MiscSharedNtHandle | MiscSharedKeyedMutex,
            };

            var createTexture2D = (delegate* unmanaged[Stdcall]<nint, D3D11Texture2DDesc*, void*, nint*, int>)
                VTableSlot(deviceLocal, DeviceCreateTexture2D);
            ThrowIfFailed(createTexture2D(deviceLocal, &description, null, &textureLocal), "创建 D3D11 共享纹理");

            Guid resourceIid = IID_IDXGIResource1;
            ThrowIfFailed(QueryInterface(textureLocal, &resourceIid, out resource), "查询 IDXGIResource1");

            var createSharedHandle = (delegate* unmanaged[Stdcall]<nint, void*, uint, nint, nint*, int>)
                VTableSlot(resource, Resource1CreateSharedHandle);
            int result = createSharedHandle(resource, null, GenericAll, 0, &handle);
            s_handles.Created(handle);
            ThrowIfFailed(result, "导出 D3D11 共享纹理 NT 句柄");

            succeeded = true;
        }
        finally
        {
            Release(resource);
            Release(immediateContext);
            Release(adapter);
            Release(factory);

            if (!succeeded)
            {
                s_handles.Close(handle);
                Release(textureLocal);
                Release(deviceLocal);
            }
        }

        device = deviceLocal;
        texture = textureLocal;
        return handle;
    }

    /// <summary>
    ///     <para>释放共享纹理的全部原生对象：先关闭 NT 句柄，再释放纹理与设备。</para>
    ///     <para>Releases every native object of a shared texture: closes the NT handle first, then releases the texture and the device.</para>
    /// </summary>
    /// <param name="device">
    ///     <para>创建纹理的 <c>ID3D11Device</c> 指针；为 <c>0</c> 时忽略。</para>
    ///     <para>The creating <c>ID3D11Device</c> pointer; ignored when <c>0</c>.</para>
    /// </param>
    /// <param name="texture">
    ///     <para>共享纹理的 <c>ID3D11Texture2D</c> 指针；为 <c>0</c> 时忽略。</para>
    ///     <para>The shared texture's <c>ID3D11Texture2D</c> pointer; ignored when <c>0</c>.</para>
    /// </param>
    /// <param name="handle">
    ///     <para><see cref="CreateSharedTexture" /> 返回的 NT 句柄；为 <c>0</c> 时忽略。</para>
    ///     <para>The NT handle returned by <see cref="CreateSharedTexture" />; ignored when <c>0</c>.</para>
    /// </param>
    internal static void DestroySharedTexture(nint device, nint texture, nint handle)
    {
        s_handles.Close(handle);
        Release(texture);
        Release(device);
    }

    private static bool ProbeAvailability()
    {
        if (!OperatingSystem.IsWindows()) return false;

        bool hasD3D11 = NativeLibrary.TryLoad(D3D11LibraryName, out nint d3d11);
        if (hasD3D11) NativeLibrary.Free(d3d11);

        bool hasDxgi = NativeLibrary.TryLoad(DxgiLibraryName, out nint dxgi);
        if (hasDxgi) NativeLibrary.Free(dxgi);

        return hasD3D11 && hasDxgi;
    }

    // 按 LUID 精确匹配适配器；EnumAdapters1 以 DXGI_ERROR_NOT_FOUND 表示枚举结束。
    private static nint FindAdapter(nint factory, ulong adapterLuid)
    {
        var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTableSlot(factory, FactoryEnumAdapters1);

        for (uint index = 0; ; index++)
        {
            nint adapter = 0;
            int result = enumAdapters1(factory, index, &adapter);
            if (result == DxgiErrorNotFound) break;
            ThrowIfFailed(result, $"枚举第 {index} 个 DXGI 适配器");

            var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)VTableSlot(adapter, AdapterGetDesc1);
            DxgiAdapterDesc1 description = default;
            int descResult = getDesc1(adapter, &description);
            if (descResult >= 0 && ReadLuid(description.AdapterLuid) == adapterLuid) return adapter;

            Release(adapter);
        }

        throw new NotSupportedException($"未找到 LUID 0x{adapterLuid:X16} 对应的 DXGI 适配器，无法创建共享纹理。");
    }

    private static ulong ReadLuid(in LuidParts luid) => ((ulong)(uint)luid.HighPart << 32) | luid.LowPart;

    // COM 约定：对象指针指向"指向 vtable 的指针"，函数地址在 vtable 里按索引排布；
    // 直接对对象指针做索引会读到对象字段而不是函数地址，调用必然非法。
    private static nint VTableSlot(nint instance, int index) => *(nint*)(*(nint*)instance + index * sizeof(nint));

    private static int QueryInterface(nint instance, Guid* iid, out nint result)
    {
        nint local = 0;
        var queryInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VTableSlot(instance, UnknownQueryInterface);
        int hr = queryInterface(instance, iid, &local);
        result = local;
        return hr;
    }

    private static void Release(nint instance)
    {
        if (instance == 0) return;

        var release = (delegate* unmanaged[Stdcall]<nint, uint>)VTableSlot(instance, UnknownRelease);
        _ = release(instance);
    }

    private static void ThrowIfFailed(int result, string operation)
    {
        if (result >= 0) return;
        if (result is DxgiErrorUnsupported or NoInterface or NotImplemented)
            throw new NotSupportedException($"{operation}不受支持，HRESULT 0x{result:X8}。");

        throw new InvalidOperationException($"{operation}失败，HRESULT 0x{result:X8}。");
    }

    [LibraryImport(D3D11LibraryName, EntryPoint = "D3D11CreateDevice", SetLastError = false)]
    private static partial int D3D11CreateDevice(
        nint adapter, uint driverType, nint software, uint flags, nint featureLevels, uint featureLevelCount,
        uint sdkVersion, out nint device, out int featureLevel, out nint immediateContext);

    [LibraryImport(DxgiLibraryName, EntryPoint = "CreateDXGIFactory1", SetLastError = false)]
    private static partial int CreateDXGIFactory1(Guid* riid, out nint factory);

    [LibraryImport(Kernel32LibraryName, EntryPoint = "CloseHandle", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiSampleDesc
    {
        internal uint Count;
        internal uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Texture2DDesc
    {
        internal uint Width;
        internal uint Height;
        internal uint MipLevels;
        internal uint ArraySize;
        internal int  Format;
        internal DxgiSampleDesc SampleDesc;
        internal uint Usage;
        internal uint BindFlags;
        internal uint CpuAccessFlags;
        internal uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidParts
    {
        internal uint LowPart;
        internal int  HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiAdapterDesc1
    {
        internal fixed char Description[128];
        internal uint VendorId;
        internal uint DeviceId;
        internal uint SubSysId;
        internal uint Revision;
        internal nuint DedicatedVideoMemory;
        internal nuint DedicatedSystemMemory;
        internal nuint SharedSystemMemory;
        internal LuidParts AdapterLuid;
        internal uint Flags;
    }
}
