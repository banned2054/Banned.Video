# M1 Vulkan 1.1 底座与 Avalonia 直出

M1 在 Windows 的 Avalonia 沙盒里跑通合成图案从三个 `RGBA16F` 中间 Pass 到 Swapchain 的呈现链路。验收覆盖 Vulkan 1.1 能力探测、窗口生命周期、GPU 同步和资源回收。iOS 真机上屏与打包是总计划中的可选并行验证项。 [项目总计划](../PLAN.md#4-6-个大里程碑)

## 1. 项目职责与接口

| 项目 | M1 职责 |
| --- | --- |
| `Banned.Mpv.Core` | 定义 `IVideoRenderEngine`、`NativeSurfaceHandle` 和 `SyntheticTestBench` 的 M1 图案参数。接口仅传递平台句柄值和物理像素尺寸。 |
| `Banned.Mpv.Vulkan` | 使用 `Vortice.Vulkan` 实现设备探测、Swapchain、同步、纹理池、RenderPass 和绘制。 |
| `Banned.Mpv.Avalonia` | `MpvVideoView` 通过 `NativeControlHost` 管理宿主句柄、转换尺寸并转发呈现生命周期。 |
| `Banned.Mpv.Sandbox` | 组装后端与控件，以合成图案作为验收输入，并输出诊断信息。 |

`Vulkan` 和 `Avalonia` 分别引用 `Core`，由 `Sandbox` 组装。M1 沿用现有公开方法签名，按以下顺序推进设备和呈现表面的初始化。 [渲染接口](../Banned.Mpv.Core/IVideoRenderEngine.cs) · [原生句柄](../Banned.Mpv.Core/NativeSurfaceHandle.cs)

| 接口 | M1 行为 |
| --- | --- |
| `Initialize` | 初始化 Loader、Instance 与 Debug 诊断，枚举候选设备。 |
| `AttachSurface` | 接收有效原生句柄和正的像素尺寸，创建 `VkSurfaceKHR`，检查实际表面的呈现队列支持，然后完成 Device、Queue 和呈现资源的建立。 |
| `RenderFrame` | 在设备和呈现目标均就绪时推进一帧。 |
| `Resize` | 接收变化后的物理像素尺寸，由渲染方合并重建请求。 |
| `DetachSurface` / `Dispose` | 先停止新帧并回收呈现资源，再释放对应的表面或设备。部分初始化失败也走同一清理路径。 |

`IsInitialized` 在逻辑设备与共享资源初始化成功后为真。宿主另外根据表面是否附着和窗口是否可见来开启或暂停帧调度。提交、尺寸调整和卸载通过同一条串行路径推进。宿主拥有原生控件句柄，后端拥有 Vulkan 对象。卸载时先分离 `VkSurfaceKHR`，再由宿主销毁原生控件。重新附着时对新表面重新探测呈现队列和能力，满足条件时复用已有设备。

## 2. 设备、表面与尺寸

- Windows 启用 `VK_KHR_surface`、`VK_KHR_win32_surface` 和设备侧 `VK_KHR_swapchain`。`MpvVideoView` 为 Win32 表面提供有效的 `HWND` 与对应 `HINSTANCE`。Debug 另启用 `VK_LAYER_KHRONOS_validation` 和 `VK_EXT_debug_utils`，缺失时明确报告并暂停验收。 [Win32 表面规范](https://docs.vulkan.org/refpages/latest/refpages/source/VkWin32SurfaceCreateInfoKHR.html)
- 先查询 Loader 支持的实例版本，再以 Vulkan 1.1 创建 Instance。筛选 API 版本至少为 1.1、满足所需纹理用法的物理设备，并基于实际表面查询呈现队列。优先选择同时支持图形和呈现的队列族。队列族分离时，M1 的 Swapchain 图像使用 `VK_SHARING_MODE_CONCURRENT`。
- `RGBA16F` 对应 `VK_FORMAT_R16G16B16A16_SFLOAT`。中间纹理同时用于 color attachment 和 sampled image，按实际 tiling 和 usage 组合探测设备能力。Swapchain 从支持的格式和色彩空间组合中选择 SDR 的 `B8G8R8A8_UNORM` 或 `R8G8B8A8_UNORM`，呈现模式使用 `FIFO`。能力不足时，诊断应给出具体的队列、格式或用法。 [图像用法查询](https://docs.vulkan.org/refpages/latest/refpages/source/vkGetPhysicalDeviceImageFormatProperties.html) · [表面格式查询](https://docs.vulkan.org/refpages/latest/refpages/source/vkGetPhysicalDeviceSurfaceFormatsKHR.html)
- 宿主按 `Bounds × RenderScaling` 计算物理尺寸，监听尺寸和 DPI 变化。首次有效尺寸到来后附着表面。最小化或得到 `0×0` 时暂停获取图像，恢复后按最新的有效尺寸重建。Swapchain 使用平台给定的 `currentExtent`，可自定时按 `minImageExtent` 和 `maxImageExtent` 限制请求尺寸。图像数按表面能力决定，渲染仍使用两个帧槽。

## 3. 渲染通路与着色器

`SyntheticTestBench` 提供固定调色板与图案参数，由首个全屏三角形 Pass 生成图案。三个中间目标都写入 `RGBA16F`，最后单独绘制到 Swapchain。

| Pass | 输出 |
| --- | --- |
| 1 | 左上红、右上绿、左下蓝、右下白的四象限。 |
| 2 | 采样 Pass 1，水平翻转。 |
| 3 | 采样 Pass 2，将线性 RGB 乘以 `0.5`。 |
| Swapchain | 采样 Pass 3，在 SDR `UNORM` 输出时编码为 sRGB。显示结果从左上起按行是绿、红、白、蓝，四个象限的线性分量是 Pass 2 的一半。 |

`VulkanTexturePool` 按尺寸和帧槽复用中间纹理，每个帧槽独享写入目标。`RenderPassCache` 复用相同附件配置的 `VkRenderPass`，`VkFramebuffer` 和实际附件视图、尺寸具有相同的生命周期。使用经典 RenderPass 与 `vkCmdPipelineBarrier`，把前一 Pass 的 color attachment 写入同步到后一 Pass 的 fragment shader 采样，并维护对应的图像布局。

内置 GLSL 450 在构建期以 `glslc --target-env=vulkan1.1` 编译。Windows 构建优先从 `VULKAN_SDK` 下的 `Bin` 查找工具，其次从 `PATH` 查找。找不到工具或编译失败时报告原因。`.spv` 写入 `obj/` 并嵌入 `Banned.Mpv.Vulkan` 程序集。运行时从程序集读取 SPIR-V。 [glslc 参数](https://chromium.googlesource.com/external/github.com/google/shaderc/%2B/HEAD/glslc/README.asciidoc)

## 4. 帧同步与 Swapchain 重建

1. 每个帧槽持有 CommandBuffer、提交 Fence 和图像获取 Semaphore。复用前等待该槽上次提交完成，再获取 Swapchain 图像。提交时等待图像获取 Semaphore，最后发信号给**按 Swapchain 图像索引分配**的呈现 Semaphore。`vkQueuePresentKHR` 等待该 Semaphore。重新获取同一图像并完成对应获取同步后，才复用它的呈现 Semaphore。 [Khronos 的 Semaphore 复用说明](https://docs.vulkan.org/guide/latest/swapchain_semaphore_reuse.html)
2. 获取或呈现返回 `VK_ERROR_OUT_OF_DATE_KHR` 时申请重建。获取失败时保留帧槽 Fence 的可用状态。获取返回 `VK_SUBOPTIMAL_KHR` 时仍可完成当前帧，再申请重建。Fence 紧邻提交前重置。提交失败时停止帧调度并报告错误，避免继续等待该 Fence。
3. 尺寸变化或 Swapchain 失效时，合并重建请求，停止向旧 Swapchain 提交新帧。等旧帧的 GPU 工作结束后回收相关渲染资源。旧 Swapchain 和尚在使用的呈现 Semaphore 按 Khronos 的退休 Swapchain 方案延后到新 Swapchain 首次呈现确认完成后回收。停机采用 Vulkan 1.1 的 idle 清理路径，先停调度，再按依赖顺序释放。 [Khronos 的重建示例及回收说明](https://docs.vulkan.org/samples/latest/samples/api/swapchain_recreation/README.html)

## 5. 验收

Windows 必验。记录 GPU、驱动、实例和物理设备 API 版本、选用的 Swapchain 格式，以及验证日志。安装 SDK 后，用以下命令确认工具可见。M1 实现后，从仓库根目录构建并启动沙盒。

```powershell
glslc --version
vulkaninfo --summary
dotnet build Banned.Mpv.slnx -c Debug
dotnet test Banned.Mpv.slnx -c Debug --no-build
dotnet run --project Banned.Mpv.Sandbox -c Debug --no-build
```

| 验收项 | 通过标准 |
| --- | --- |
| 构建与加载 | Debug 构建零错误、零警告，NUnit 测试通过。构建输出包含面向 1.1 的嵌入 SPIR-V，从已构建输出启动能直接加载这些资源。 |
| 多 Pass 上屏 | 屏幕显示预期象限位置和亮度。诊断或 GPU 帧捕获可辨认三个 `RGBA16F` 中间 Pass 和最终 Swapchain Pass，翻转与亮度减半均可验证。 |
| 尺寸与 DPI | 连续拖曳调整大小、最小化/恢复，在不同缩放比例的显示器之间移动，图案恢复呈现并覆盖当前物理尺寸。最小化期间无零尺寸 Swapchain 创建。 |
| 同步与回收 | 缩放、恢复、分离和重新附着期间，验证层零 Error、零 Warning，应用无卡死。相同尺寸运行时图像与显存分配计数趋于稳定，窗口恢复稳定后退役资源得到回收。 |
| 热路径分配 | 完成预热且尺寸稳定时，在渲染线程测量连续提交的帧，`GC.GetAllocatedBytesForCurrentThread()` 的差值为零。 |

iOS 可选并行验证使用真机和 MoltenVK，将同一套嵌入着色器呈现到 `CAMetalLayer`。验证开发签名安装、冷启动和前后台切换后的恢复。记录设备、iOS 与 MoltenVK 版本和结果，完成状态以 Windows 必验项为准。 [MoltenVK 集成指南](https://github.com/KhronosGroup/MoltenVK/blob/main/Docs/MoltenVK_Runtime_UserGuide.md)
