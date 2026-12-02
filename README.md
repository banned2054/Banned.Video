# Banned.Mpv

English | [简体中文](Docs/README.zh-CN.md)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Vulkan 1.1](https://img.shields.io/badge/Vulkan-1.1-AC162C)](https://www.vulkan.org/)
[![License](https://img.shields.io/badge/License-Apache_2.0-green)](./LICENSE)

**Banned.Mpv** is a clean-room, high-quality native video rendering engine built with **.NET 10 NativeAOT** and **Vulkan 1.1**, designed to be compatible with mpv `.hook` user shaders and modern HDR / debanding / dithering pipelines.

> **Status**: Early development (architecture skeleton & core contracts ready; Milestone 1 in progress). APIs and internals are subject to change. See [PLAN.md](PLAN.md) for the milestone roadmap.

## Design Goals

- **Native & Zero-GC Hot Path**: Targets .NET 10 NativeAOT & Trimming compatibility, leveraging `Span<T>`, SIMD, and `[GeneratedRegex]` with zero per-frame heap allocations on the render hot path.
- **Vulkan 1.1 Core Baseline**: Uses `Vortice.Vulkan` strictly within the Vulkan 1.1 core profile (classic `VkRenderPass` / `VkFramebuffer` cache and `vkCmdPipelineBarrier`) for broad hardware and driver compatibility.
- **High-Quality Video Pipeline**:
  - `YUV/P010` staging upload (with automatic `R16_UNORM` -> `R8G8_UNORM` fallback for 10-bit frames)
  - mpv `.hook` (`LUMA`) on raw luma plane before YUV-to-RGB conversion
  - BT.601 / BT.709 / BT.2020 matrix & Limited/Full range expansion
  - Symmetric 4-tap Deband
  - mpv `.hook` (`MAIN`) multi-pass dynamic render graph in RGB space
  - ST.2084 PQ / HLG EOTF + ITU-R BT.2390 Hermite spline tone mapping + gamut mapping + OETF
  - Catmull-Rom Bicubic scaling
  - 64x64 Blue-Noise ordered dithering as the final step before 8-bit quantization
- **UI-Agnostic & Overlay-Ready**:
  - `Banned.Mpv.Vulkan` has zero UI framework dependencies and communicates strictly through `Core` contracts (`IVideoRenderEngine`, `NativeSurfaceHandle`).
  - First-party Avalonia 12+ integration lives in the thin `Banned.Mpv.Avalonia` adapter, supporting both direct Swapchain presentation and planned zero-airspace shared GPU texture composition for semi-transparent UI/OSD/subtitle overlays.
- **Cross-Platform Targets**:
  - **Windows / Linux**: Native Vulkan 1.1.
  - **Android**: API 29+ (Vulkan 1.1 baseline; Mono AOT supported for initial app builds while keeping libraries NativeAOT/Trimming-compatible).
  - **macOS / iOS**: MoltenVK via `CAMetalLayer` initially, with room for a future native `Banned.Mpv.Metal` backend.
- **Clean-Room Apache-2.0**: All color science, tone mapping, debanding, scaling, and dithering algorithms are implemented independently from public standards (ITU-R BT.2390, SMPTE ST.2084, BT.601/709/2020) without translating LGPL/GPL source code. Third-party `.hook` shaders are never bundled and are loaded by users at runtime.

## Solution Layout

```text
Banned.Mpv.slnx
├── Banned.Mpv.Core        # Zero graphics/UI dependency core (contracts, color math, .hook parser, RPN, synthetic frames)
├── Banned.Mpv.Vulkan      # Vulkan 1.1 rendering backend (zero UI framework references)
├── Banned.Mpv.Avalonia    # Thin Avalonia 12+ UI host adapter
├── Banned.Mpv.Sandbox     # Avalonia quality-verification sandbox (synthetic test bench, no FFmpeg required)
└── Banned.Mpv.Tests       # NUnit unit tests
```

## Build & Test

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

```powershell
dotnet build Banned.Mpv.slnx
dotnet test Banned.Mpv.slnx --no-build
```

## Documentation

- [PLAN.md](PLAN.md) — Architecture boundaries, rendering pipeline, and milestone roadmap (Chinese)
- [AGENTS.md](AGENTS.md) — Engineering standards and clean-room rules (Chinese)

## License

Licensed under the [Apache License, Version 2.0](./LICENSE).
