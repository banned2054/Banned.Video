# M6 无 Airspace UI 叠加合成呈现（Shared Texture Composition）设计

M6 在 M1–M5 的 Vulkan 1.1 渲染管线（YUV 上传、mpv `.hook`、`Deband`、HDR BT.2390 色调映射、Catmull-Rom 缩放、蓝噪声抖动）之上，落地 **跨 API 共享显存纹理合成呈现路径**，使视频成为 Avalonia 12 视觉树中的普通合成层，彻底消除 `NativeControlHost` 的 Airspace 遮挡限制，支持在视频上方直接叠加半透明控制栏、进度条、圆角裁剪与动态 OSD/弹幕。[项目总计划](../../PLAN.md#4-6-个大里程碑)

---

## 1. 目标与项目职责边界

M6 保留 M1–M5 **直出 Swapchain 模式**（`NativeControlHost`，零拷贝最低延迟），让两种呈现模式复用现有 `VulkanRenderer` 渲染管线，仅在 Stage 6（`present_video.frag` 蓝噪声抖动输出）切换呈现目标：

```text
[Stage 0 ~ Stage 5]  与现有管线完全一致，输出目标分辨率 RGBA16F
        |
[Stage 6]            Blue-Noise Dithering（present_video.frag）
        |
        +---> [直出模式]   写入 VulkanSwapchain (B8G8R8A8_UNORM / R8G8B8A8_UNORM) -> vkQueuePresentKHR
        |
        +---> [合成模式]   写入 VulkanSharedTextureTarget (B8G8R8A8_UNORM / R8G8B8A8_UNORM, 外部共享显存)
                              |  (GPU-GPU 同步：KeyedMutex / External Semaphore，零 CPU 回读)
                              v
                           Avalonia Compositor (CompositionSurfaceVisual + CompositionDrawingSurface + ICompositionGpuInterop)
                              |
                              v
                           视觉树合成（半透明控制栏、圆角裁剪、动态 OSD / 弹幕混合）
```

> [!NOTE]
> Avalonia `12.2.1` 的 `CompositionDrawingSurface.UpdateWithKeyedMutexAsync` 和 `UpdateWithSemaphoresAsync` 从 UI 线程提交，再由合成线程消费。宿主采用标准的 `CompositionSurfaceVisual` 挂载 `CompositionDrawingSurface`。

| 项目 | M6 职责与目录归属 |
| --- | --- |
| `Banned.Video.Core` | `Models/`：呈现模式枚举 `VideoPresentationMode`（`DirectSwapchain` / `SharedComposition`）、物理 GPU 匹配标识 `GpuAdapterIdentity`（LUID / UUID）、共享句柄与同步类型描述模型、`SharedTextureFrameToken`（`Generation + SlotIndex`）；`Services/`：可选能力接口 `ISharedTextureRenderEngine`（含帧交还/完成通知入口），保持零图形 API 与零 UI 依赖。 |
| `Banned.Video.Vulkan` | `Services/`：新增 `VulkanSharedTextureTarget`（多缓冲外部共享纹理环、`Generation + SlotIndex` 状态机、Win32 D3D11 NT Handle + KeyedMutex 跨 API 同步与布局/队列所有权移交）；适配 `VulkanContext`（无表面设备初始化、LUID/UUID 匹配、扩展需求校验与逻辑设备按需重建）与 `VulkanRenderEngine` / `VulkanRenderer`（Stage 6 输出目标抽象、模式切换保留当前帧/选项/`.hook` 快照）。 |
| `Banned.Video.Avalonia` | `Presentation/Controls/`：基于 `CompositionSurfaceVisual` + `CompositionDrawingSurface` + `ICompositionGpuInterop` 的合成宿主实现；升级 `VideoView` 为统一高层控件，支持 `PresentationMode` 切换与失败恢复策略，对外共享 `Engine`、`RenderOptions`、`SetHookShaders` 及诊断统计 API。 |
| `Banned.Video.Sandbox` | `Presentation/Views/MainWindow.axaml(.cs)`：新增直出/合成模式切换，在合成视频上方直接叠加半透明控制栏、进度条、圆角裁剪与动态 OSD/弹幕；`Services/SelfTestRunner.cs`：新增合成模式真窗口自检并复用现有 123 项回归。 |
| `Banned.Video.Tests` | 新增 `SharedTextureContractTests`：覆盖 `GpuAdapterIdentity` 匹配、`SharedTextureFrameToken` 世代校验、共享目标请求参数校验及边界异常行为。 |

**硬性约束**：

- **零 UI / 图形泄漏**：`Banned.Video.Core` 不得引入任何 Vulkan、Direct3D 或 Avalonia 类型；`Banned.Video.Vulkan` 严禁引用任何 UI 框架包。
- **Vulkan 1.1 核心集**：严禁使用 `VK_KHR_dynamic_rendering` 或 `VK_KHR_synchronization2`。Stage 6 写入共享纹理仍使用经典 `VkRenderPass` + `VkFramebuffer` + `vkCmdPipelineBarrier`。
- **零 CPU 纹理回读**：合成路径全程在 GPU 显存内完成渲染与跨 API 导入，禁止任何 `vkCmdCopyImageToBuffer` + CPU `WriteableBitmap` 拷贝回退冒充。
- **热路径分配约束（按 12.2.1 实测修正）**：
  - **引擎渲染热路径（`RenderSharedFrame`）**：稳态严格 **`0 B/frame`**。
  - **Avalonia 合成提交路径**：`CompositionDrawingSurface.UpdateWithKeyedMutexAsync` / `UpdateWithSemaphoresAsync` 在 Avalonia 12.2.1 内部每次调用均会分配 `TaskCompletionSource` 等对象（且 ANGLE 路径会在 GPU 内复制快照），因此**合成提交分配单独计量**，不阻断引擎 0 B/frame 与零 CPU 回读的验收门槛。
- **双语文档注释**：所有新增公开 API 必须带中英双语 `<para>` XML 文档注释，遵循 `AGENTS.md` §4 与 `Docs/code-style.md`。

---

## 2. 跨 API 共享显存、同步与交还协议

### 2.1 Windows 上 Avalonia 12.2.1 合成器与 Vulkan 1.1 的互操作路线

Avalonia 12.2.1 在 Windows 桌面端默认以 **ANGLE（OpenGL ES on Direct3D 11）** 驱动 Skia 合成，也支持显式配置 Vulkan 渲染模式。Windows 首版按以下策略推进：

1. **首版主路径（Windows 默认 GPU 后端：ANGLE + D3D11 NT Handle + KeyedMutex）**：
   - 通过 `ICompositionGpuInterop` 校验 `SupportedImageHandleTypes` 包含 `D3D11TextureNtHandle`，`GetSynchronizationCapabilities(D3D11TextureNtHandle)` 支持 KeyedMutex，且取得合成器 `DeviceLuid`。
   - Vulkan 侧定位同一 `DeviceLuid` 的物理设备（Vulkan 1.1 核心 `vkGetPhysicalDeviceProperties2` + `VkPhysicalDeviceIDProperties`）。
   - 由同 LUID 的轻量 D3D11 设备（纯 COM P/Invoke / vtable，NativeAOT 兼容）创建 `DXGI_FORMAT_B8G8R8A8_UNORM` 共享纹理（`D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX`），通过 `IDXGIResource1::CreateSharedHandle` 导出 NT `HANDLE`。
   - Vulkan 侧通过 `VK_KHR_external_memory_win32`（`VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT`）+ `VkMemoryDedicatedAllocateInfoKHR` 导入为 `VkImage`，并通过 `VK_KHR_win32_keyed_mutex` 同步。
   - Avalonia 侧调用 `ICompositionGpuInterop.ImportImage` 导入一次并缓存，帧提交时调用 `CompositionDrawingSurface.UpdateWithKeyedMutexAsync(importedImage, acquireKey: 1, releaseKey: 0)`。
2. **独立保留项（Avalonia Vulkan 合成器：Opaque NT Handle + 二元信号量）**：
   - 保留为独立验收项，不在首版闭环完成前并入默认支持范围。其完整同步闭环如下：
     - 需一对可导出的二元信号量：`renderDoneSem`（Vulkan 写完 signal → Avalonia `waitForSemaphore`）与 `consumeDoneSem`（Avalonia 读完 signal `signalSemaphore` → Vulkan 下次复用该槽位前 wait）。
     - 缺省或未跑通该双向信号量闭环前，`IsSharedTextureSupported(VulkanOpaqueNtHandle, ...)` 返回 `false`。

### 2.2 KeyedMutex 路径的图像布局与队列所有权移交

依据 Vulkan 外部图像布局规范，跨 API（D3D11 ↔ Vulkan）共享图像在释放给外部消费者前，必须满足：

- **RenderPass 结束布局**：Stage 6 渲染到共享槽位的 `VkRenderPass` 其附件 `finalLayout` 必须设为 **`VK_IMAGE_LAYOUT_GENERAL`**（不得使用 `ShaderReadOnlyOptimal` 或 `PresentSrcKHR`），`initialLayout` 在首帧/重置时为 `Undefined`（`LoadOp = Clear` 或覆盖整屏时直接 `DontCare`），后续复用可保持 `General`。
- **`VK_QUEUE_FAMILY_EXTERNAL` 所有权移交**：
  - Vulkan 开始写入共享槽位前（`Acquire` 语义）：若上次由外部消费者持有，通过 `vkCmdPipelineBarrier` 执行队列族所有权获取（`srcQueueFamilyIndex = VK_QUEUE_FAMILY_EXTERNAL`、`dstQueueFamilyIndex = GraphicsQueueFamily`、`oldLayout = Undefined` 或 `General`、`newLayout = ColorAttachmentOptimal`）。
  - Vulkan 完成 Stage 6 渲染后（`Release` 语义）：`VkRenderPass` 将图像转为 `VK_IMAGE_LAYOUT_GENERAL` 后，执行 `vkCmdPipelineBarrier` 将队列族所有权释放给外部（`srcQueueFamilyIndex = GraphicsQueueFamily`、`dstQueueFamilyIndex = VK_QUEUE_FAMILY_EXTERNAL`、`oldLayout = General`、`newLayout = General`）。
  - 在 `vkQueueSubmit` 的 `pNext` 链挂载 `VkWin32KeyedMutexAcquireReleaseInfoKHR`：Acquire Key = `0`（等待消费者归还）、Release Key = `1`（提交后移交给 Avalonia 消费者）。

### 2.3 纹理环状态机与完整交还协议（`Generation + SlotIndex`）

为防止 resize 前后的同号槽位混淆、防止消费者未完成前引擎覆写显存，以及防止 `vkDeviceWaitIdle` 遗漏消费者在途工作，纹理环采用 **`世代 (long Generation) + 槽位 (int SlotIndex)`** 双元组作为唯一帧标识 `SharedTextureFrameToken`：

```text
[Free] --RenderSharedFrame--> [Rendering] --提交--> [PendingConsumer]
[PendingConsumer] --CompleteSharedFrame(token, true)--> [Free]
[PendingConsumer] --CompleteSharedFrame(token, false)--> [ConsumerFailed]
```

1. **槽位状态**：每个槽位（默认 3 个，合法范围 `[2, 4]`）维护：
   - 当前世代的槽位在空闲、引擎录制、等待消费者归还及禁用状态之间转换。禁用槽位保留到目标重建或分离。
   - `long Generation`：每次 `AttachSharedTarget` 或 `ResizeSharedTarget` 递增全局 `CurrentGeneration`。
2. **槽位满时的跳帧策略**：
   - `RenderSharedFrame()` 轮询查找 `State == Free` 且对应引擎 Fence 已完成（非阻塞检查 `vkGetFenceStatus`）的槽位。
   - 没有可用槽位时直接跳过本帧，返回 `SharedTextureFrameToken.Invalid`（`SlotIndex = -1`）。
3. **消费完成 / 失败交还入口**：
   - Avalonia 宿主调用 `UpdateWithKeyedMutexAsync(...)` 后，在返回的 `Task` 延续中调用 `engine.CompleteSharedFrame(token, succeeded)`（需确保在 UI 线程或通过线程安全状态更新）。
   - `CompleteSharedFrame` 严格校验 `token.Generation == CurrentGeneration`：
      - 当前世代成功归还时恢复槽位可用状态。失败归还记录诊断并禁用该槽位，避免用未确认归还的 KeyedMutex 继续提交。
      - 过期世代的回报不能释放当前世代的同号槽位。引擎拒绝在还有消费者持有令牌时重建或分离共享目标。
4. **Resize / 模式切换 / 关闭时的排空协议**：
   - `vkDeviceWaitIdle` 只保证 Vulkan 引擎自己的命令完成，**无法保证 Avalonia 合成线程的 `UpdateWith*Async` 已完成**。
   - 重建或分离共享目标前，宿主按以下顺序排空。
     1. 置停止标志，不再发起新的 `RenderSharedFrame()` 与 `UpdateWith*Async()`。
     2. 异步等待在途 Avalonia 更新及槽位交还结束，在 UI 线程发起并等待导入图像释放。
     3. 在 UI 线程释放绘制表面并发起 `DetachSharedTargetAsync()`。后端处理设备等待和引擎资源释放，宿主仅在后端任务成功后确认排空。

---

## 3. 模式切换、设备重建与失败恢复

当前 `VulkanRenderEngine.DetachSurface()` 会保留逻辑设备，而 `VulkanContext.CreateDevice()` 仅启用 `VK_KHR_swapchain`（见 `VulkanRenderEngine.cs:693` 与 `VulkanContext.cs:750`）。M6 切换呈现模式时必须补齐设备兼容性检查、重建与恢复契约：

### 3.1 设备兼容性检查与按需重建

`VulkanContext` 需扩展设备能力检查（`IsDeviceCompatibleForDirect(VkSurfaceKHR)` 与 `IsDeviceCompatibleForShared(GpuAdapterIdentity, SharedTextureHandleKind, SharedTextureSyncKind)`）：

- 检查项目包括：
  1. 设备未处于不可用状态（`!IsDeviceUnusable`）。
  2. 物理设备 LUID / UUID 与目标适配器匹配（共享模式下强制要求匹配；直出模式下需支持 `surface` Present）。
  3. 逻辑设备已启用目标模式所需的全部设备扩展（例如切入共享模式时若现有逻辑设备未启用 `VK_KHR_external_memory_win32` / `VK_KHR_win32_keyed_mutex`，即使 LUID 相同也**必须销毁旧逻辑设备并重建**）。
  4. 所需队列族可用。
- **优化提示**：若硬件同时支持直出与共享扩展，可在初始化设备时一次性探测并按需启用外部内存/同步扩展，从而在同 LUID 下实现零设备重建切换；若旧设备缺少扩展或 LUID 不匹配，则走安全重建路径。

### 3.2 状态保留与失败恢复契约

- **状态保留（模式切换验收项）**：
  - 在 `DirectSwapchain` ↔ `SharedComposition` 切换及设备重建期间，`VulkanRenderEngine` 必须保留：
    1. 最近一次通过 `SubmitFrame` 提交的 CPU 帧数据（`StagingFrameUploader` 在设备重建后自动重新上传到新设备，用户无需重新推帧）；
    2. 当前生效的 `VideoRenderOptions`；
    3. 当前激活的 `HookShaderSet` 快照（新渲染器首帧自动按快照重新编译/建图）。
- **失败恢复**：
  - 若共享目标创建或 Avalonia `ImportImage` 失败（例如系统环境不支持共享纹理、适配器不匹配或驱动拒绝导入）：
    1. 立即清理已分配的半成品共享资源，不泄漏内核句柄；
    2. `VideoView` 记录可读的错误信息（`_lastError`），停止共享模式调度，**不崩溃**；
    3. 策略选项：默认保持安全的错误/停止态并暴露失败状态给宿主；若宿主显式配置允许自动回退（或用户切回 `DirectSwapchain`），可干净切回直出模式并恢复渲染。

---

## 4. `Banned.Video.Core` 公开契约草案

> [!IMPORTANT]
> 本节契约将在 **Phase 1 真窗口闭环验证通过后** 最终定稿，确保字段与同步语义完全贴合实测结果。

### 4.1 核心模型（`Banned.Video.Core/Models/SharedTextureModels.cs`）

- `VideoPresentationMode`：`DirectSwapchain = 0`、`SharedComposition = 1`
- `SharedTextureHandleKind`：`None`、`D3D11NtHandle`、`D3D11GlobalHandle`、`VulkanOpaqueNtHandle`（预留 `DmaBufFd`、`IOSurfaceRef`、`AHardwareBuffer`）
- `SharedTextureSyncKind`：`None`、`Win32KeyedMutex`、`VulkanOpaqueNtSemaphore`（预留 `PosixFdSemaphore`、`MetalSharedEvent`）
- `SharedTexturePixelFormat`：`B8G8R8A8UNorm`、`R8G8B8A8UNorm`
- `GpuAdapterIdentity`（`readonly record struct`）：携带 LUID（8 字节）与 UUID（16 字节）匹配辅助方法。
- `SharedTextureFrameToken`（`readonly record struct`）：`long Generation`、`int SlotIndex`（`IsValid => Generation > 0 && SlotIndex >= 0`）。
- `SharedTextureTargetRequest`（`readonly record struct`）：`PixelWidth`、`PixelHeight`、`Format`、`PreferredHandleKind`、`PreferredSyncKind`、`PreferredAdapter`、`BufferCount`（默认 3，范围 `[2, 4]`）。
- `SharedTextureSlotExport`（`readonly record struct`）：`SlotIndex`、`TextureHandle`、`HandleKind`、`Format`、`PixelWidth`、`PixelHeight`、`KeyedMutexAcquireKey`、`KeyedMutexReleaseKey`（以及预留的信号量句柄字段）。

### 4.2 引擎能力接口（`Banned.Video.Core/Services/ISharedTextureRenderEngine.cs`）

- `bool IsSharedTextureSupported(SharedTextureHandleKind handleKind, SharedTextureSyncKind syncKind)`
- `void AttachSharedTarget(SharedTextureTargetRequest request)`
- `void ResizeSharedTarget(int pixelWidth, int pixelHeight)`
- `void DetachSharedTarget()`
- `Task DetachSharedTargetAsync()`（消费者释放后调用，任务成功表示引擎侧资源已分离）
- `IReadOnlyList<SharedTextureSlotExport> GetSharedTextureSlots()`（仅附着/重建后调用一次）
- `SharedTextureFrameToken RenderSharedFrame()`（热路径 `0 B/frame`，槽位满返回 `Invalid`）
- `void CompleteSharedFrame(SharedTextureFrameToken token, bool succeeded)`（消费者完成/失败交还槽位）

---

## 5. `Banned.Video.Avalonia` 与 `Banned.Video.Sandbox` 设计

### 5.1 Avalonia 合成宿主（`Banned.Video.Avalonia`）

- 采用 `CompositionSurfaceVisual`（`Compositor.CreateSurfaceVisual()`）+ `CompositionDrawingSurface`（`Compositor.CreateDrawingSurface()`），通过 `ElementComposition.SetElementChildVisual(this, _surfaceVisual)` 挂载到控件视觉树，**不再使用 `CompositionCustomVisualHandler`**。
- `VideoView` 保留现有公开与内部 API（`Engine`、`SetHookShaders`、统计属性、`SetRenderPaused`、`RenderSingleFrame`），新增 `PresentationMode`（默认 `DirectSwapchain`）。
- `VideoView.DetachEngineAsync()` 在 UI 线程发起直出表面分离、共享排空和引擎解绑。同一次共享排空期间及完成后重复调用返回同一任务。由应用持有的引擎须在 `Window.Closing` 中等该任务成功后才能释放，等待期间保持窗口和 UI 调度可用。若任务失败，应用仍持有引擎，未确认安全释放的资源保留原有归属。
- 仅在 `DirectSwapchain` 模式下创建 `NativeControlHost` 子窗口；在 `SharedComposition` 模式下隐藏/分离原生子窗口，避免任何 HWND Airspace 遮挡。
- 在 `SharedComposition` 模式下：
   - DPI 缩放（`TopLevel.RenderScaling`）与 `Bounds` 变化时，宿主先异步排空旧附着，再按最新非零物理像素尺寸重挂。引擎的原地 `ResizeSharedTarget` 也要求调用方先排空消费者。
  - 每帧由 UI 线程调度 `token = sharedEngine.RenderSharedFrame()`；若 `token.IsValid`，调用 `surface.UpdateWithKeyedMutexAsync(...)` 并挂载轻量预分配回调，在 `Task` 结束时调用 `sharedEngine.CompleteSharedFrame(token, succeeded)`。
  - **诊断统计分离**：记录 `EngineAllocatedBytesLastFrame` / `MaxEngineAllocatedBytesSteadyState`（严格考核 `0 B/frame`）与合成提交统计。

### 5.2 Sandbox 验收场景与 `--selftest` 规划

- 正常关闭通过 `BeginShutdownDrain()` 终止调度并等待同一个引擎分离任务。进程确定退出时，`AbandonForProcessExit()` 停止调度和新清理，并保留已开始的排空任务与异常。
- **交互式 UI**：
  - 增加 `DirectSwapchain` / `SharedComposition` 模式切换开关。
  - 在视频上方直接叠加 Avalonia 原生 UI 层：半透明悬浮控制栏与进度条、可开关的圆角裁剪容器（`CornerRadius="24"`、`ClipToBounds="True"`）、以及动态滚动的半透明 OSD/弹幕。
- **`--selftest` 自动化验收**：
  - 保留全部 123 项 M2–M5 回归检查。
  - 新增 M6 合成专项检查：
    1. 合成模式挂载与多槽位共享成功（无 CPU 回读）；
    2. 视频上方半透明 UI 混合像素值符合理论 Alpha 混合预期（证明无 Airspace 遮挡）；
    3. 圆角裁剪容器四角裁剪正确；
    4. 引擎渲染热路径稳态 `0 B/frame`，Debug 下 Vulkan Validation Layer `0 Error / 0 Warning`；
    5. 切回直出模式后保留当前帧、选项与 `.hook` 快照，画质与回归不受影响。

---

## 6. 实施顺序（先真窗口闭环，再抽接口定稿）

为尽早验证跨 API 句柄导入与驱动同步真实行为，按以下 4 个阶段倒序推进：

1. **Phase 1：Windows 默认 GPU 后端真窗口最小闭环验证**
   - 优先打通 **ANGLE + D3D11 NT Handle + KeyedMutex** 路径：在 Vulkan 侧交替写入两种纯色到 3 槽位 D3D11 共享纹理环，通过 `CompositionSurfaceVisual` + `CompositionDrawingSurface.UpdateWithKeyedMutexAsync` 上屏。
   - 在真窗口中验证：多轮槽位复用（含 `Generation + SlotIndex` 交还）、半透明 UI 叠加、反复 Resize 与关闭排空，确认 Vulkan Validation Layer **0 Error / 0 Warning**。
2. **Phase 2：提取 Stage 6 目标、设备重建与模式切换**
   - 将 [VulkanRenderer.cs](../../Banned.Video.Vulkan/Services/VulkanRenderer.cs) 的 Stage 6 绘制目标抽象为可复用的目标视图（Swapchain / SharedTextureTarget 共用 `present_video.frag` 与抖动管线）。
   - 完善 `VulkanContext` 设备扩展/LUID 校验与按需重建，以及模式切换时的帧/选项/`.hook` 快照保留和失败恢复。
3. **Phase 3：定稿 `Core` 契约、升级 `VideoView` 与单元测试**
   - 依据 Phase 1–2 实测结果定稿 `SharedTextureModels.cs` 与 `ISharedTextureRenderEngine.cs`（带双语 XML 文档注释）。
   - 将双模式统一接入 [VideoView.cs](../../Banned.Video.Avalonia/Presentation/Controls/VideoView.cs)，并编写 `SharedTextureContractTests`。
4. **Phase 4：Sandbox 完整 UI 叠加场景、全量回归与 NativeAOT 验收**
   - 在 Sandbox 落地半透明控制栏、进度条、圆角裁剪与动态 OSD/弹幕。
   - 运行全量 NUnit、Sandbox `--selftest` 和 `win-x64` NativeAOT 真窗口自检。归档时记录 M6 专项结果和全量回归状态。
   - *独立保留项*：Avalonia Vulkan 合成器（`VulkanOpaqueNtHandle` + 双向二元信号量）待后续独立验证其完整同步闭环后再纳入支持范围。

## 7. Windows 验收记录

验证覆盖 Windows 首版的 ANGLE + D3D11 NT Handle + KeyedMutex。归档代码为 M6 本地提交系列末尾的 `7751b5f`，文件树与真窗口验收时一致。

| 检查 | 结果 |
| --- | --- |
| Debug 构建和 NUnit | 0 警告、0 错误，861/861 通过 |
| Debug 真窗口 | M6 10/10。半透明混合、圆角、通道序、共享 resize、切回直出和共享模式关窗均通过，引擎稳态 0 B/frame，Vulkan 验证层 0 错误、0 警告 |
| NativeAOT 真窗口 | M6 9 通过、1 项仅 Debug 验证层检查跳过，共享 resize 和关窗均通过 |
| Vulkan 公开接口实机检查 | 原地 resize 后导出槽位尺寸正确。在途消费者阻止 resize 和分离，失败槽位被禁用，归还后异步分离成功，验证层 0 错误、0 警告 |

两次真窗口验收均使用 2560×1600、150% 缩放的显示器。Debug 全量为 133 通过、1 失败，NativeAOT 全量为 131 通过、1 失败、2 跳过。两次进程退出码均为 `1`，唯一失败是 M4 的 `Dither_DarkGradient_OffVsOn`。M6 专项验收已完成，这条全量回归失败在 [M4 抖动回归修复计划](../M4-DitherRegressionPlan.md) 跟踪。

真实 Windows 会话结束、GPU 设备丢失以及其它合成平台尚无实机验收结果。[Phase 1 实现笔记](M6-Phase1-Notes.md)和 [2026-12-10 中止记录](M6-RunStatus-2026-12-10.md)保留各自当时的实现、故障与验证状态。
