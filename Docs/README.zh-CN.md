# Banned.Video

[English](../README.md) | 简体中文

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Vulkan 1.1](https://img.shields.io/badge/Vulkan-1.1-AC162C)](https://www.vulkan.org/)
[![License](https://img.shields.io/badge/License-Apache_2.0-green)](../LICENSE)

**Banned.Video** 旨在以洁净室方式构建基于 **.NET 10 NativeAOT** 与 **Vulkan 1.1** 的原生高画质视频渲染引擎。规划功能包括 mpv `.hook` 外部着色器、HDR 色调映射、去色带和抖动。

## 项目状态

Milestone 1、Milestone 2、Milestone 3 与 Milestone 4 **已在 Windows 完成并通过验收**。M1 交付 Vulkan 1.1 底座与 Avalonia 直出宿主；M2 新增 `YUV420P` / `NV12` / `YUV420P10LE` / `P010` Staging 帧上传与 Stride 对齐、按像素格式探测 16-bit 能力（`YUV420P10LE` 需 `R16_UNORM`，`P010` 另需 `R16G16_UNORM`）并在缺失时自动回退 `R8G8_UNORM`、BT.601 / BT.709 / BT.2020 矩阵与 Limited/Full Range 展宽，以及保持宽高比的 Catmull-Rom Bicubic 缩放（Letterbox/Pillarbox 黑边）；M3 落地 Stage 4 HDR 转 SDR 核心管线：SMPTE ST.2084 PQ EOTF/OETF 与 ITU-R BT.2100 HLG EOTF/OETF/OOTF、ITU-R BT.2390 PQ 域 Hermite 样条高光滚降、CIE 1931 BT.2020/BT.601 → BT.709 线性色域映射（含保亮度去饱和），以及 sRGB / BT.1886 OETF（同域 SDR 帧直通跳过 Stage 4，零额外开销）；M4 新增面向动漫与高画质内容的两个画质阶段：单 Pass 多半径随机旋转正交对称 4 点采样 Deband（三重保边度量），以及作为最终量化步骤的洁净室 Ulichney Void-and-Cluster 64×64 蓝噪声有序抖动（逐通道显式保住 `0`/`1` 端点）。Milestone 5–6（`.hook` 着色器、共享纹理合成）尚未启动；当前 Vulkan 后端只接受 Win32 表面，其他平台在后续里程碑补齐。公开 API 与内部结构可能调整。完整路线图见 [PLAN.md](../PLAN.md)。

**Windows 已验证项：**

- Vulkan 1.1 Instance 与设备创建及能力探测；Debug 构建启用 Khronos 验证层，在 SDR 与 HDR 路径下（`ValidationLayer` 与 `HdrValidationLayer`）均实测零 Error、零 Warning（并用故意构造的非法 `sType` 做阴性对照，证明日志通路确实有效）。
- 由 `NativeSurfaceHandle` 创建 Win32 呈现表面；Swapchain 创建与重建经受住 30 次快速连续缩放、最小化/恢复（客户区为 0×0 时不会创建零尺寸 Swapchain）与表面分离/重新附着，其间按需复用已有设备。
- Swapchain 选中 `B8G8R8A8_UNORM` / `SRGB_NONLINEAR` 与 `FIFO` 呈现模式，两个帧槽，呈现 Semaphore 按图像索引分配；实例 API 版本为 1.1.0，设备按实际表面的呈现能力筛选。
- 帧上传将 `YUV420P` / `NV12` / `YUV420P10LE` / `P010` 平面经 YUV→RGB Pass 转为源分辨率域 Ping-Pong `RGBA16F` 中间纹理，按需执行 Stage 4 HDR 色调映射/色域映射/OETF（同域 SDR 直通跳过），再以 Catmull-Rom 或 Bilinear 缩放到目标尺寸的 `RGBA16F` 中间纹理，呈现时不做二次 sRGB OETF；真实 Win32 窗口渲染合成 SMPTE 彩条、10-bit PQ 0–10000 nits 阶梯图、HLG 测试图与斜线网格帧。
- 6 个内置 GLSL 450 着色器（`fullscreen.vert`、`yuv_to_rgb.frag`、`hdr_tonemap.frag`、`scale.frag`、`present_video.frag`、`deband.frag`）在构建期由 `glslc --target-env=vulkan1.1` 编译并嵌入程序集，运行时无需着色器编译器；全部 6 个 SPIR-V 模块均通过 `spirv-val --target-env=vulkan1.1` 校验，`HdrToneMapPushConstants` 为 80 字节（5 × `vec4`/`ivec4`）、`DebandPushConstants` 为 32 字节、`PresentPushConstants` 为 16 字节，呈现管线绑定两个描述符集（缩放目标 + 64×64 `R32_SFLOAT` 蓝噪声表）。
- SMPTE 彩条误差：8-bit 格式 ≤ 1/255，10-bit 格式 0/255（`MatrixRange_Bt601_Limited` / `MatrixRange_Bt2020_Limited` 经色域映射参考比对 `maxBarDiff=1`）；10-bit 原生上传与强制 `R8G8_UNORM` 回退内部差 0，全帧 RMSE 0.018（`YUV420P10LE`）/ 0.000（`P010`）。
- PQ 14 阶采样（`Peak=10000 -> Target=203 nits`，sRGB，BT.2390 开启）与 CPU 参考值 `maxDiff=0`（`0 nits -> 0/0`、`100 nits -> 164/164`、`203 nits -> 195/195`、`1000 nits -> 241/241`、`10000 nits -> 255/255`），`P010` 路径完全一致。
- Catmull-Rom 锐度实测 51.53，高于 Bilinear 的 39.32；Letterbox/Pillarbox 黑边为纯黑。在 2560×1600、150% 缩放下强制宽度约束，视频区由 2070 px 收窄至计算得到的 652 px 并保持水平居中，上下黑边最大通道值均为 0，清除约束后恢复 2070 px。
- 真窗口自检在 Debug、Release 与 NativeAOT 单文件产物下均 101/101 通过（保留全部 72 条 M2/M3 回归项 + 新增 9 条 M4 画质检查 + 5 条画质场景守卫行 + 5 条纯逻辑规则行；Debug 下 `ValidationLayer`、`HdrValidationLayer` 与 `M4_FullPipeline_ValidationLayer` 均为零 Error / 零 Warning）。
- M4 画质实测：开启抖动后暗场渐变列均值 RMSE 由 0.2851 降至 0.0585 LSB（比值 0.205，上限 0.65）、8×64 块均值 RMSE 0.0447 LSB（上限 0.08）、96.8% 的列出现垂直起伏（下限 50%）；开启 Deband 后 2-LSB 粗量化阶梯的行平均最大跃变由 0.007843 降至 0.000616（比值 0.079，上限 0.5）；高/中对比 1 px 细线文字笔画峰值衰减 ≤ 2 码、拉普拉斯锐度保留率 ≥ 0.95；静态帧跨 ≥ 20 帧逐像素最大差异 `maxDiff == 0`；4 种 `(deband.NeedsPass, toneMap.NeedsPass)` 组合均由守卫行从活状态重算两个标志后实证覆盖。
- 稳定态渲染热路径零托管分配：HDR（`PQ 10000 -> 203`）、SDR 与 Deband + 色调映射 + 抖动全管线在 80 帧稳态统计中均为 0 B/frame（预热后用 `GC.GetAllocatedBytesForCurrentThread()` 实测，已排除重建帧）。
- Debug 与 Release 全解决方案构建均零警告零错误；NUnit 单元测试在 Debug 与 Release 下均 564/564 通过（原 45 + M3 新增 364 + M4 新增 155）。

**待环境验证（尚未执行，不计为已通过）：**

- Linux / Android / macOS（MoltenVK）平台——目前仅实测 Windows + Vulkan 1.1。
- 跨显示器 DPI 运行中切换——已完成 150% 缩放副屏上的静态运行自检；窗口在 100% / 150% 显示器之间移动时的 DPI 切换仍未验证。
- RenderDoc 等 GPU 帧捕获逐 Pass 像素取证。
- 应用级 GPU 对象计数——目前以外部显存采样代替。
- `R8G8_UNORM` 回退仅在支持 `R16_UNORM` 的硬件上通过强制开关验证，未在真实缺失该格式的设备上验证。
- 自检以屏幕截屏取证，可能受外部置顶浮层遮挡（可用 `--selftest-screen=<WxH>` 把自检窗口放到空闲显示器上规避）；截屏失败现场落盘、自动重试加固与 GPU 离屏回读替代方案延后。
- iOS / MoltenVK 真机上屏与打包——可选并行项。

**尚未包含：**

- FFmpeg 解复用与解码；渲染器通过 `SubmitFrame` 接收帧，当前只绘制合成帧。
- mpv `.hook` 解析与编译。
- 去色带与蓝噪声抖动。
- 用于无 Airspace 叠加的共享纹理合成。

## 设计目标

- **原生高性能与热路径零分配** — 目标是兼容 .NET 10 NativeAOT 与 Trimming，并利用 `Span<T>`、SIMD 与 `[GeneratedRegex]` 实现每帧渲染热路径零堆分配。
- **锁定 Vulkan 1.1 核心集** — `Vortice.Vulkan` 后端以 Vulkan 1.1 为目标，采用经典 `VkRenderPass`、`VkFramebuffer` 缓存与 `vkCmdPipelineBarrier`。
- **规划中的高画质固定渲染管线**
  - `YUV/P010` Staging 上传（10-bit 按像素格式探测 16-bit 纹理能力：`YUV420P10LE` 需 `R16_UNORM`，`P010` 另需 `R16G16_UNORM`，缺失时自动回退至 `R8G8_UNORM` 打包采样）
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

运行沙盒会通过 Avalonia `NativeControlHost` 打开 Win32 窗口，渲染合成视频帧：YUV→RGB Pass、按需执行的 Stage 4 HDR 色调映射/色域映射 Pass（同域 SDR 直通跳过）、Catmull-Rom 缩放 Pass 与最终呈现 Pass 依次执行。沙盒支持实时切换测试图案（SMPTE 彩条、PQ 0–10000 nits 阶梯图、HLG 测试图、斜线网格）、像素格式、色彩矩阵、色彩范围、缩放滤镜、`PeakNits` / `TargetNits`、`Output OETF`（`sRGB` / `BT.1886`）与 BT.2390 色调映射开关。Debug 构建启用 Vulkan 验证层，界面上的诊断面板实时显示选用的设备、Instance 与设备 API 版本、Swapchain 格式、当前 HDR/色调映射状态、验证层 Error/Warning 计数以及稳定态单帧分配量。

如需改为无人值守自检，在 `--` 之后传入报告路径（必填）：`dotnet run --project Banned.Video.Sandbox -c Debug --no-build -- --selftest=selftest-report.txt`。追加 `--selftest-screen=<WxH>`（例如 `2560x1600`）可把窗口开到指定显示器而非主屏。每轮耗时数十秒，逐步向报告写入 `[PASS]`/`[FAIL]`/`[SKIP]` 行，随后是一行 `SUMMARY: <通过数> passed, <失败数> failed, <跳过数> skipped`，再以 `OVERALL: PASS` 或 `FAIL` 收尾，仅 `OVERALL: PASS` 时退出码为 0。`[SKIP]` 表示该步骤在当前会话中前提不成立（例如某项 Deband 判据要求无 hook 基线），既不计入通过也不计为失败；汇总行让这些未考核项保持可见，而不是被全绿报告掩盖。

常规检查之后，沙盒会在所选显示器上的独立视频窗口运行 20 项 M5 hook 检查。Debug 验证 Vulkan Validation Layer，默认 Release 将该项记为 `SKIP`。显式传入 `--hook` 时，报告也记录着色器编译库路径和编译次数。

## 相关文档

- [PLAN.md](../PLAN.md) — 全局架构边界、渲染管线与里程碑总表
- [Docs/Archive/M1-VulkanBase.md](Archive/M1-VulkanBase.md) — 已归档的 Milestone 1 设计与验收记录（已完成）
- [Docs/Archive/M2-FrameUploadAndScaling.md](Archive/M2-FrameUploadAndScaling.md) — 已归档的 Milestone 2 设计与验收记录：Staging 帧上传、色彩矩阵与 Bicubic 缩放（已完成）
- [Docs/Archive/M3-HdrToneMapping.md](Archive/M3-HdrToneMapping.md) — 已归档的 Milestone 3 设计与验收记录：HDR 转 SDR 核心管线（PQ/HLG + BT.2390）（已完成）
- [Docs/Archive/M4-DebandAndDithering.md](Archive/M4-DebandAndDithering.md) — 已归档的 Milestone 4 设计与验收记录：Deband 与 64×64 蓝噪声抖动（已完成）
- [AGENTS.md](../AGENTS.md) — 工程规范、洁净室约束与双语注释规范

## 许可证

本项目基于 [Apache License 2.0](../LICENSE) 开源。
