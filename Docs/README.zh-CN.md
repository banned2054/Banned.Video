# Banned.Video

[English](../README.md) | 简体中文

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Vulkan 1.1](https://img.shields.io/badge/Vulkan-1.1-AC162C)](https://www.vulkan.org/)
[![License](https://img.shields.io/badge/License-Apache_2.0-green)](../LICENSE)

**Banned.Video** 旨在以洁净室方式构建基于 **.NET 10 NativeAOT** 与 **Vulkan 1.1** 的原生高画质视频渲染引擎。规划功能包括 mpv `.hook` 外部着色器、HDR 色调映射、去色带和抖动。

## 项目状态

Milestone 1（Vulkan 1.1 底座与 Avalonia 直出宿主）**已在 Windows 完成并通过验收**。Milestone 2–6（帧上传、色彩管线、HDR、去色带、`.hook` 着色器、共享纹理合成）尚未启动；当前 Vulkan 后端只接受 Win32 表面，其他平台在后续里程碑补齐。公开 API 与内部结构可能调整。完整路线图见 [PLAN.md](../PLAN.md)。

**Windows 已验证项：**

- Vulkan 1.1 Instance 与设备创建及能力探测；Debug 构建启用 Khronos 验证层，实测零 Error、零 Warning（并用故意构造的非法 `sType` 做阴性对照，证明日志通路确实有效）。
- 由 `NativeSurfaceHandle` 创建 Win32 呈现表面；Swapchain 创建与重建经受住 30 次快速连续缩放、最小化/恢复（客户区为 0×0 时不会创建零尺寸 Swapchain）与表面分离/重新附着，其间按需复用已有设备。
- Swapchain 选中 `B8G8R8A8_UNORM` / `SRGB_NONLINEAR` 与 `FIFO` 呈现模式，两个帧槽，呈现 Semaphore 按图像索引分配；实例 API 版本为 1.1.0，设备按实际表面的呈现能力筛选。
- 三个 `RGBA16F` 中间 Pass 串联后接最终呈现 Pass（四象限图案 → 水平翻转 → 线性乘 0.5 → sRGB 编码）。真实 Win32 窗口实测绿/红/白/蓝四象限，线性分量为 0.5029。
- 5 个内置 GLSL 450 着色器在构建期由 `glslc --target-env=vulkan1.1` 编译并嵌入程序集，运行时无需着色器编译器；生成的 SPIR-V 另经 `spirv-val --target-env=vulkan1.1` 校验。
- 稳定态渲染热路径零托管分配（预热后用 `GC.GetAllocatedBytesForCurrentThread()` 实测 0 B/frame，已排除重建帧）。
- Debug 与 Release 冷构建均零警告零错误；NUnit 测试 17/17 通过。

**待环境验证（尚未执行，不计为已通过）：**

- 跨显示器 DPI 切换——当前开发机只有单显示器、96 DPI。
- RenderDoc 等 GPU 帧捕获逐 Pass 像素取证。
- 应用级 GPU 对象计数——目前以外部显存采样代替。
- iOS / MoltenVK 真机上屏与打包——可选并行项。

**尚未包含：**

- FFmpeg 解复用与解码；渲染器当前只绘制合成帧，帧上传通路属于 Milestone 2。
- mpv `.hook` 解析与编译。
- HDR EOTF、BT.2390 色调映射、色域映射与 OETF。
- 去色带与蓝噪声抖动。
- 用于无 Airspace 叠加的共享纹理合成。

## 设计目标

- **原生高性能与热路径零分配** — 目标是兼容 .NET 10 NativeAOT 与 Trimming，并利用 `Span<T>`、SIMD 与 `[GeneratedRegex]` 实现每帧渲染热路径零堆分配。
- **锁定 Vulkan 1.1 核心集** — `Vortice.Vulkan` 后端以 Vulkan 1.1 为目标，采用经典 `VkRenderPass`、`VkFramebuffer` 缓存与 `vkCmdPipelineBarrier`。
- **规划中的高画质固定渲染管线**
  - `YUV/P010` Staging 上传（10-bit 自动探测 `R16_UNORM` 并在缺失时回退至 `R8G8_UNORM` 打包采样）
  - 作用于原始亮度平面的 mpv `.hook`（`LUMA`，位于 YUV→RGB 转换之前）
  - BT.601 / BT.709 / BT.2020 色彩矩阵与 Limited/Full Range 展宽
  - 随机对称 4 点采样 Deband 去色带
  - 作用于 RGB 域的 mpv `.hook`（`MAIN`）多 Pass 动态渲染图
  - ST.2084 PQ / HLG EOTF + ITU-R BT.2390 PQ 域 Hermite 样条色调映射 + 色域映射 + OETF
  - Catmull-Rom Bicubic 缩放
  - 64×64 蓝噪声有序抖动（写入最终 8-bit 呈现目标前的最后一步）
- **UI 框架解耦与无遮挡叠加**
  - `Banned.Video.Vulkan` 将保持零 UI 框架依赖，仅通过 `Core` 定义的 `IVideoRenderEngine` 与 `NativeSurfaceHandle` 交互。
  - 薄适配层 `Banned.Video.Avalonia` 声明的 Avalonia 依赖版本范围为 `[12.2.1, 13.0.0)`。计划先实现 Swapchain 直出，再通过共享显存合成叠加半透明控制栏、OSD、字幕和弹幕。
- **五平台目标**
  - **Windows / Linux**：原生 Vulkan 1.1。
  - **Android** — 参考 API 29+（Vulkan 1.1 基线），首版应用计划可选 Mono AOT，共享库以兼容 NativeAOT 与 Trimming 为目标。
  - **macOS / iOS**：过渡期共用 MoltenVK（经 `CAMetalLayer`），并为后期原生 `Banned.Video.Metal` 后端保留无侵入扩展边界。
- **洁净室 Apache-2.0** — 所有色彩科学、色调映射、去色带、缩放与抖动算法将依据公开标准（ITU-R BT.2390、SMPTE ST.2084、BT.601/709/2020）独立实现，不翻译 LGPL/GPL 源码。仓库不打包第三方 `.hook` 脚本，由用户在运行时自行加载本地文件。

## 解决方案结构

```text
Banned.Video.slnx
├── Banned.Video.Core        # 核心渲染契约与合成测试台，零图形 API 与零 UI 依赖
├── Banned.Video.Vulkan      # Vulkan 1.1 后端：上下文、Win32 表面、Swapchain、帧同步、渲染通道
├── Banned.Video.Avalonia    # Avalonia 薄宿主适配层（基于 NativeControlHost 的 VideoView）
├── Banned.Video.Sandbox     # Avalonia 桌面沙盒，显示合成测试图案（不依赖 FFmpeg）
└── Banned.Video.Tests       # 核心契约与合成参考管线的 NUnit 测试
```

## 构建、测试与运行

前置依赖：

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Vulkan SDK](https://vulkan.lunarg.com/) — 其 `glslc` 在构建期编译内置着色器。构建依次在 `VULKAN_SDK`/`VK_SDK_PATH`、`PATH` 与常见安装根目录中查找该工具。

```powershell
dotnet build Banned.Video.slnx -c Debug
dotnet test Banned.Video.slnx -c Debug --no-build
dotnet run --project Banned.Video.Sandbox -c Debug --no-build
```

运行沙盒会通过 Avalonia `NativeControlHost` 打开 Win32 窗口，渲染合成图案：三个 `RGBA16F` 中间 Pass 后接最终 sRGB 编码呈现 Pass。Debug 构建启用 Vulkan 验证层，界面上的诊断面板实时显示选用的设备、Instance 与设备 API 版本、Swapchain 格式、验证层 Error/Warning 计数以及稳定态单帧分配量。

## 相关文档

- [PLAN.md](../PLAN.md) — 全局架构边界、渲染管线与里程碑总表
- [Docs/Archive/M1-VulkanBase.md](Archive/M1-VulkanBase.md) — 已归档的 Milestone 1 设计与验收记录（已完成）
- [AGENTS.md](../AGENTS.md) — 工程规范、洁净室约束与双语注释规范

## 许可证

本项目基于 [Apache License 2.0](../LICENSE) 开源。
