# Banned.Mpv

[English](../README.md) | 简体中文

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Vulkan 1.1](https://img.shields.io/badge/Vulkan-1.1-AC162C)](https://www.vulkan.org/)
[![License](https://img.shields.io/badge/License-Apache_2.0-green)](../LICENSE)

**Banned.Mpv** 是一个基于 **.NET 10 NativeAOT** 与 **Vulkan 1.1 核心集** 洁净室实现的原生高画质视频渲染引擎，兼容 mpv `.hook` 外部着色器与现代 HDR / 去色带 / 蓝噪声抖动管线。

> **项目状态**：早期开发中（多项目骨架与核心契约已就绪，Milestone 1 待启动）。公开 API 与内部结构仍可能调整，完整路线图见 [PLAN.md](../PLAN.md)。

## 设计目标

- **原生高性能与热路径零分配**：全面兼容 .NET 10 NativeAOT 与 Trimming，充分利用 `Span<T>`、SIMD 与 `[GeneratedRegex]`，每帧渲染热路径严格零堆分配。
- **锁定 Vulkan 1.1 核心集**：基于 `Vortice.Vulkan`，坚持经典 `VkRenderPass` / `VkFramebuffer` 缓存与标准 `vkCmdPipelineBarrier`，兼顾广泛的显卡与驱动兼容性。
- **高画质固定渲染管线**：
  - `YUV/P010` Staging 上传（10-bit 自动探测 `R16_UNORM` 并在缺失时回退至 `R8G8_UNORM` 打包采样）
  - 作用于原始亮度平面的 mpv `.hook`（`LUMA`，位于 YUV→RGB 转换之前）
  - BT.601 / BT.709 / BT.2020 色彩矩阵与 Limited/Full Range 展宽
  - 随机对称 4 点采样 Deband 去色带
  - 作用于 RGB 域的 mpv `.hook`（`MAIN`）多 Pass 动态渲染图
  - ST.2084 PQ / HLG EOTF + ITU-R BT.2390 PQ 域 Hermite 样条色调映射 + 色域映射 + OETF
  - Catmull-Rom Bicubic 缩放
  - 64×64 蓝噪声有序抖动（写入最终 8-bit 呈现目标前的最后一步）
- **UI 框架解耦与无遮挡叠加**：
  - `Banned.Mpv.Vulkan` 零 UI 框架依赖，仅通过 `Core` 定义的 `IVideoRenderEngine` 与 `NativeSurfaceHandle` 交互。
  - 首版通过薄适配包 `Banned.Mpv.Avalonia` 对接 Avalonia 12+，支持直出 Swapchain 模式与规划中的无 Airspace 共享显存合成模式，可在视频上方直接叠加半透明控制栏、OSD 与弹幕。
- **五平台覆盖**：
  - **Windows / Linux**：原生 Vulkan 1.1。
  - **Android**：参考 API 29+（Vulkan 1.1 基线；首版应用可用 Mono AOT，共享库保持 NativeAOT / Trimming 兼容）。
  - **macOS / iOS**：过渡期共用 MoltenVK（经 `CAMetalLayer`），并为后期原生 `Banned.Mpv.Metal` 后端保留无侵入扩展边界。
- **洁净室 Apache-2.0**：所有色彩科学、色调映射、去色带、缩放与抖动算法均依据公开标准（ITU-R BT.2390、SMPTE ST.2084、BT.601/709/2020）独立实现，不翻译任何 LGPL/GPL 源码；仓库不打包第三方 `.hook` 脚本，由用户在运行时自行加载本地文件。

## 解决方案结构

```text
Banned.Mpv.slnx
├── Banned.Mpv.Core        # 零图形 API 与零 UI 依赖的核心层（契约、色彩数学、.hook 解析、RPN、合成测试帧）
├── Banned.Mpv.Vulkan      # Vulkan 1.1 渲染后端（严禁引用任何 UI 框架）
├── Banned.Mpv.Avalonia    # Avalonia 12+ 薄 UI 宿主适配层
├── Banned.Mpv.Sandbox     # Avalonia 画质验收沙盒（基于合成测试帧，不依赖 FFmpeg）
└── Banned.Mpv.Tests       # NUnit 单元测试
```

## 构建与测试

前置依赖：[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

```powershell
dotnet build Banned.Mpv.slnx
dotnet test Banned.Mpv.slnx --no-build
```

## 相关文档

- [PLAN.md](../PLAN.md) — 全局架构边界、渲染管线与里程碑总表
- [AGENTS.md](../AGENTS.md) — 工程规范、洁净室约束与双语注释规范

## 许可证

本项目基于 [Apache License 2.0](../LICENSE) 开源。
