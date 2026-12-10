# M6 Phase 1 实现笔记（共享纹理合成基础设施）

本文件只记录本轮已落地的代码 API 与**尚未验证**项。设计依据见 `Docs/M6-SharedTextureComposition.md` §2。

## 已实现 API

### `Banned.Video.Vulkan/Utils/D3D11TextureSharing.cs`（internal static unsafe partial）

- `IsAvailable`：`d3d11.dll` 与 `dxgi.dll` 均可加载时为 `true`；非 Windows 恒为 `false`。
- `CreateSharedTexture(ulong adapterLuid, int width, int height, SharedTexturePixelFormat format, out nint device, out nint texture)` → `nint`（NT HANDLE）。
  按 LUID 精确匹配 `IDXGIFactory1` 适配器，不匹配即抛 `InvalidOperationException`（不回退默认适配器）。
- `DestroySharedTexture(nint device, nint texture, nint handle)`：关闭 NT 句柄后依次 `Release` 纹理与设备。

关键常量：`DriverType=UNKNOWN(0)`（pAdapter 非空时的强制要求）、`Flags=0x20`(BGRA)、
`MiscFlags=0x800|0x100`(SHARED_NTHANDLE|SHARED_KEYEDMUTEX)、`BindFlags=0x8|0x20`、
`CreateSharedHandle` 的 `dwAccess=0x10000000`(GENERIC_ALL)。
COM vtable 索引：`ID3D11Device::CreateTexture2D = 5`（已按 Windows SDK 10.0.26100.0 `d3d11.h` 逐个方法计数核对，
IUnknown 0-2 + 40 个 ID3D11Device 方法 → 索引 0-42）；`IDXGIFactory1::EnumAdapters1 = 12`、
`IDXGIAdapter1::GetDesc1 = 10`、`IDXGIResource1::CreateSharedHandle = 13`。

### `Banned.Video.Vulkan/Services/VulkanSharedTextureTarget.cs`

`SharedTextureSlotRing`（internal sealed，无 Vulkan 类型，单独可测）：
`SlotCount` / `Generation` / `InConsumerCount` / `RetiredInConsumerCount` / `FreeCount` / `GetState(int)` /
`TryAcquireFreeSlot(out SharedTextureFrameToken)` / `MarkSubmitted` / `Complete` / `AdvanceGeneration` /
`TryReclaimRetiredGeneration(out long)` / `RestartClean`。
全部方法由单个 `object` 锁保护；过期世代按**每槽位在途标记**记录，同一令牌重复归还不重复扣减。

`VulkanSharedTextureTarget`（internal sealed unsafe，`IDisposable`）：
常量 `DefaultSlotCount=3`、`MinSlotCount=2`、`MaxSlotCount=4`、
`EngineAcquireKey=0`、`EngineReleaseKey=1`、`ConsumerAcquireKey=1`、`ConsumerReleaseKey=0`。
成员：`IsCreated` / `SlotCount` / `Generation` / `VkTargetFormat` / `Width` / `Height` / `HandleKind` / `SyncKind` /
`Create(in SharedTextureTargetRequest, GpuAdapterIdentity)` / `Resize(uint,uint)` / `Destroy()` /
`GetSlotExports()` / `GetSlotView(int)` / `GetSlotMemory(int)` / `TryAcquireFreeSlot()` / `MarkSubmitted(token)` /
`CompleteFrame(token)` / `InConsumerCount` / `HasRetiredSlots` / `TryReclaimRetiredSlots()` / `Dispose()`。

仅支持 `D3D11NtHandle` + `Win32KeyedMutex`；其他组合抛 `NotSupportedException`。
`Resize` / `Destroy` 前若当前代仍有在途消费者，整代资源转入 `_retiredSets` 而不销毁；
`Destroy` 时无法确认归还的资源改走 `VulkanContext.RetainPendingResources`。

### `Banned.Video.Vulkan/Services/VulkanContext.cs`（仅新增）

- `CanUseSharedTextures`：任一候选设备同时具备图形队列与 `VK_KHR_external_memory_win32` + `VK_KHR_win32_keyed_mutex`。
- `InitializeDeviceWithoutSurface(GpuAdapterIdentity preferredAdapter, bool requireKeyedMutex)`：
  不启用 `VK_KHR_swapchain`；LUID 无匹配时抛 `InvalidOperationException` 并列出各候选 LUID。
- `GetDeviceAdapterIdentity()` → `GpuAdapterIdentity`（按 `_physicalDevice` 在候选中查 LUID/UUID）。
- `IsDeviceCompatibleForShared(GpuAdapterIdentity)`、`HasEnabledDeviceExtension(string)`。
- `DeviceCandidate` 现携带 `Luid` / `Uuid` / `LuidValid`，由 `vkGetPhysicalDeviceProperties2` +
  `VkPhysicalDeviceIDProperties`（`VkStructureType.PhysicalDeviceIdProperties`）填充。
- `CreateDevice` 的扩展清单由 `_enableSharedDeviceExtensions` / `_keyedMutexEnabled` 决定；`DestroyDevice` 复位两标志。

### `Banned.Video.Vulkan/Services/RenderPassCache.cs`（仅新增）

- `GetPresentExternal(VkFormat)`：`initialLayout`/`finalLayout` 均为 `VkImageLayout.General`，
  subpass 颜色引用仍为 `ColorAttachmentOptimal`。

### `Banned.Video.Tests/SharedTextureSlotRingTests.cs`

12 个 NUnit 用例，覆盖初始状态、槽位耗尽、提交/归还计数、过期世代隔离与回收、非法令牌、
并发 Acquire/Mark/Complete、并发过期归还、`RestartClean` 复位。

## 未验证项（本轮不跑真 GPU / 不启窗口）

1. D3D11 NT 句柄与 Vulkan `VkImportMemoryWin32HandleInfoKHR` 的真实导入未在硬件上执行，P/Invoke 与 vtable 仅通过编译与静态核对。
2. `VkMemoryDedicatedAllocateInfo` + `ImportMemoryWin32HandleInfoKHR` 的 pNext 链顺序、`externalMemoryFeatures` 的
   `DedicatedOnly` 分支未实测；当前只强制要求 `Importable`。
3. `VK_QUEUE_FAMILY_EXTERNAL` 所有权获取/释放屏障、`VkWin32KeyedMutexAcquireReleaseInfoKHR` 挂载属于渲染器侧，
   本文件未实现（`VulkanRenderer` 由另一位写手负责）。
4. Validation Layer 零 Error / 零 Warning 未验证。
5. `Resize`/`Destroy` 的“消费者 Task 全部结束”等待由宿主保证；本类型只做资源转交，未内置超时兜底。
6. `D3D11CreateDevice` 未显式传特性级别数组，依赖运行时默认列表（不含 11_1）。