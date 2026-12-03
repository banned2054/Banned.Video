# Banned.Video

English | [简体中文](Docs/README.zh-CN.md)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Vulkan 1.1](https://img.shields.io/badge/Vulkan-1.1-AC162C)](https://www.vulkan.org/)
[![License](https://img.shields.io/badge/License-Apache_2.0-green)](./LICENSE)

**Banned.Video** aims to build a clean-room, high-quality native video rendering engine with **.NET 10 NativeAOT** and **Vulkan 1.1**. Planned features include mpv `.hook` user shaders, HDR tone mapping, debanding, and dithering.

## Status

Milestone 1 — the Vulkan 1.1 foundation and the Avalonia direct-presentation host — is **complete and verified on Windows**. Milestones 2–6 (frame upload, color pipeline, HDR, debanding, `.hook` shaders, shared-texture composition) have not started yet. The current Vulkan backend accepts Win32 surfaces only; other platforms arrive in later milestones. APIs and internals may change. See [PLAN.md](PLAN.md) for the milestone roadmap.

**Verified on Windows:**

- Vulkan 1.1 instance and device creation with capability probing; Debug builds enable the Khronos validation layer, which reports zero errors and zero warnings (confirmed with a deliberate invalid-`sType` negative control that proves the log path works).
- Win32 presentation surface created from `NativeSurfaceHandle`; swapchain creation and rebuild verified across 30 rapid consecutive resizes, minimize/restore (a 0×0 client area never creates a zero-sized swapchain), and surface detach/reattach, reusing the existing device where possible.
- Swapchain selected `B8G8R8A8_UNORM` / `SRGB_NONLINEAR` with `FIFO` presentation, two frame slots, and per-image present semaphores. The instance reports API version 1.1.0, and the device is chosen by validating presentation support against the actual surface.
- Three chained `RGBA16F` intermediate passes plus a final present pass (quadrant pattern → horizontal flip → linear 0.5 scale → sRGB encode). A real Win32 window shows the expected green/red/white/blue quadrants, and the measured linear components are 0.5029, i.e. half of the Pass 2 value.
- Five built-in GLSL 450 shaders are compiled at build time with `glslc --target-env=vulkan1.1` and embedded into the assembly, so the runtime needs no shader compiler. The generated SPIR-V was separately verified with `spirv-val --target-env=vulkan1.1`.
- Zero managed allocations on the steady-state render hot path (0 B/frame measured with `GC.GetAllocatedBytesForCurrentThread()` after warm-up, excluding rebuild frames).
- Debug and Release cold builds with zero warnings and zero errors; 17/17 NUnit tests pass.

**Pending environment verification** (not yet run; not claimed as passed):

- Cross-monitor DPI switching — the development machine has a single 96-DPI display.
- RenderDoc (or equivalent) GPU frame capture for per-pass pixel evidence.
- Application-level GPU object counts — currently substituted with external video-memory sampling.
- iOS / MoltenVK on-device presentation and packaging — an optional parallel item.

**Not yet included:**

- FFmpeg demuxing and decoding; the renderer currently draws only synthetic frames, and the frame-upload path is scheduled for Milestone 2.
- mpv `.hook` parsing and compilation.
- HDR EOTF, BT.2390 tone mapping, gamut mapping, and OETF.
- Debanding and blue-noise dithering.
- Shared-texture composition for airspace-free UI overlays.

## Design Goals

- **Native & Zero-GC Hot Path**: Targets .NET 10 NativeAOT & Trimming compatibility, leveraging `Span<T>`, SIMD, and `[GeneratedRegex]` with zero per-frame heap allocations on the render hot path.
- **Vulkan 1.1 Core Baseline** — The `Vortice.Vulkan` backend targets Vulkan 1.1 with classic `VkRenderPass`, cached `VkFramebuffer` objects, and `vkCmdPipelineBarrier`.
- **Planned High-Quality Video Pipeline**
  - `YUV/P010` staging upload (with automatic `R16_UNORM` -> `R8G8_UNORM` fallback for 10-bit frames)
  - mpv `.hook` (`LUMA`) on raw luma plane before YUV-to-RGB conversion
  - BT.601 / BT.709 / BT.2020 matrix & Limited/Full range expansion
  - Symmetric 4-tap Deband
  - mpv `.hook` (`MAIN`) multi-pass dynamic render graph in RGB space
  - ST.2084 PQ / HLG EOTF + ITU-R BT.2390 Hermite spline tone mapping + gamut mapping + OETF
  - Catmull-Rom Bicubic scaling
  - 64x64 Blue-Noise ordered dithering as the final step before 8-bit quantization
- **UI-Agnostic Presentation & Overlays**
  - `Banned.Video.Vulkan` will stay free of UI framework dependencies and communicate exclusively through the `Core` contracts (`IVideoRenderEngine`, `NativeSurfaceHandle`).
  - The thin `Banned.Video.Avalonia` adapter declares an Avalonia dependency range of `[12.2.1, 13.0.0)`. The design calls for direct Swapchain presentation first, followed by shared GPU texture composition for translucent controls, OSD, subtitles, and danmaku.
- **Cross-Platform Targets**:
  - **Windows / Linux**: Native Vulkan 1.1.
  - **Android** — API 29+ (Vulkan 1.1 baseline), with Mono AOT as an option for initial app builds and NativeAOT/Trimming compatibility as a library goal.
  - **macOS / iOS**: MoltenVK via `CAMetalLayer` initially, with room for a future native `Banned.Video.Metal` backend.
- **Clean-Room Apache-2.0** — The project will implement all color science, tone mapping, debanding, scaling, and dithering algorithms independently from public standards (ITU-R BT.2390, SMPTE ST.2084, BT.601/709/2020) without translating LGPL/GPL source code. Third-party `.hook` shaders are never bundled. Users will supply them as local files at runtime.

## Solution Layout

```text
Banned.Video.slnx
├── Banned.Video.Core        # Core rendering contracts, synthetic test bench, no graphics/UI dependencies
├── Banned.Video.Vulkan      # Vulkan 1.1 backend: context, Win32 surface, swapchain, frame sync, render passes
├── Banned.Video.Avalonia    # Thin Avalonia host adapter (VideoView via NativeControlHost)
├── Banned.Video.Sandbox     # Avalonia desktop sandbox that displays synthetic test frames (no FFmpeg required)
└── Banned.Video.Tests       # NUnit tests for the core contracts and synthetic reference pipeline
```

## Build, Test & Run

Prerequisites:

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Vulkan SDK](https://vulkan.lunarg.com/) — its `glslc` compiles the built-in shaders at build time. The build searches `VULKAN_SDK`/`VK_SDK_PATH`, then `PATH`, then the usual install roots.

```powershell
dotnet build Banned.Video.slnx -c Debug
dotnet test Banned.Video.slnx -c Debug --no-build
dotnet run --project Banned.Video.Sandbox -c Debug --no-build
```

Running the sandbox opens a Win32 window (through Avalonia `NativeControlHost`) that renders the synthetic pattern: three `RGBA16F` intermediate passes followed by the final sRGB-encoded present pass. Debug builds enable the Vulkan validation layer, and the on-screen diagnostics panel reports the selected device, instance and device API versions, swapchain format, validation error/warning counts, and steady-state per-frame allocations.

## Documentation

- [PLAN.md](PLAN.md) — Architecture boundaries, rendering pipeline, and milestone roadmap (Chinese)
- [Docs/Archive/M1-VulkanBase.md](Docs/Archive/M1-VulkanBase.md) — Archived Milestone 1 design and acceptance record (Chinese; completed)
- [AGENTS.md](AGENTS.md) — Engineering standards and clean-room rules (Chinese)

## License

Licensed under the [Apache License, Version 2.0](./LICENSE).
