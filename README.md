# Banned.Video

English | [简体中文](Docs/README.zh-CN.md)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Vulkan 1.1](https://img.shields.io/badge/Vulkan-1.1-AC162C)](https://www.vulkan.org/)
[![License](https://img.shields.io/badge/License-Apache_2.0-green)](./LICENSE)

**Banned.Video** aims to build a clean-room, high-quality native video rendering engine with **.NET 10 NativeAOT** and **Vulkan 1.1**. Planned features include mpv `.hook` user shaders, HDR tone mapping, debanding, and dithering.

## Status

Milestones 1, 2, and 3 are **complete and verified on Windows**. Milestone 1 delivered the Vulkan 1.1 foundation and the Avalonia direct-presentation host. Milestone 2 adds staging frame upload for `YUV420P` / `NV12` / `YUV420P10LE` / `P010` with stride alignment and per-format 16-bit capability probing (`R16_UNORM` for `YUV420P10LE`, plus `R16G16_UNORM` for `P010`) with automatic `R8G8_UNORM` fallback, BT.601 / BT.709 / BT.2020 matrices with Limited/Full range expansion, and Catmull-Rom bicubic scaling with aspect-preserving letterbox/pillarbox bars. Milestone 3 adds the HDR-to-SDR Stage 4 pipeline: SMPTE ST.2084 PQ EOTF/OETF and ITU-R BT.2100 HLG EOTF/OETF/OOTF, ITU-R BT.2390 PQ-domain Hermite spline roll-off, CIE 1931 BT.2020/BT.601 → BT.709 linear gamut mapping with luminance-preserving desaturation, and sRGB / BT.1886 OETF (with zero-overhead pass-through for matching SDR frames). Milestones 4–6 (debanding & dithering, `.hook` shaders, shared-texture composition) have not started yet. The current Vulkan backend accepts Win32 surfaces only; other platforms arrive in later milestones. APIs and internals may change. See [PLAN.md](PLAN.md) for the milestone roadmap.

**Verified on Windows:**

- Vulkan 1.1 instance and device creation with capability probing; Debug builds enable the Khronos validation layer, which reports zero errors and zero warnings across both SDR and HDR paths (`ValidationLayer` and `HdrValidationLayer`, confirmed with a deliberate invalid-`sType` negative control that proves the log path works).
- Win32 presentation surface created from `NativeSurfaceHandle`; swapchain creation and rebuild verified across 30 rapid consecutive resizes, minimize/restore (a 0×0 client area never creates a zero-sized swapchain), and surface detach/reattach, reusing the existing device where possible.
- Swapchain selected `B8G8R8A8_UNORM` / `SRGB_NONLINEAR` with `FIFO` presentation, two frame slots, and per-image present semaphores. The instance reports API version 1.1.0, and the device is chosen by validating presentation support against the actual surface.
- Frame upload converts `YUV420P` / `NV12` / `YUV420P10LE` / `P010` planes to source-domain ping-pong `RGBA16F` intermediates through the YUV-to-RGB pass, runs Stage 4 HDR tone mapping / gamut mapping / OETF when needed (skipping Stage 4 for matching SDR pass-through), scales to the target-sized `RGBA16F` intermediate with Catmull-Rom or bilinear filtering, and presents without a second sRGB OETF. A real Win32 window renders synthetic SMPTE bars, 10-bit PQ 0–10000 nits step charts, HLG test charts, and diagonal-grid frames.
- Five built-in GLSL 450 shaders (`fullscreen.vert`, `yuv_to_rgb.frag`, `hdr_tonemap.frag`, `scale.frag`, `present_video.frag`) are compiled at build time with `glslc --target-env=vulkan1.1` and embedded into the assembly, so the runtime needs no shader compiler. All five generated SPIR-V modules pass `spirv-val --target-env=vulkan1.1`, and `HdrToneMapPushConstants` is 80 bytes (5 × `vec4`/`ivec4`).
- SMPTE bar error stays within 1/255 for 8-bit formats and is 0/255 for 10-bit formats (`MatrixRange_Bt601_Limited` and `MatrixRange_Bt2020_Limited` gamut-mapped reference comparisons stay within `maxBarDiff=1`). Native 10-bit upload and the forced `R8G8_UNORM` fallback differ by 0 internally, with full-frame RMSE 0.018 (`YUV420P10LE`) / 0.000 (`P010`).
- PQ 14-step sampling (`Peak=10000 -> Target=203 nits`, sRGB, BT.2390 enabled) matches the CPU reference with `maxDiff=0` (`0 nits -> 0/0`, `100 nits -> 164/164`, `203 nits -> 195/195`, `1000 nits -> 241/241`, `10000 nits -> 255/255`), with identical results on `P010`.
- Catmull-Rom sharpness measures 51.53 versus 39.32 for bilinear, and letterbox/pillarbox bars render pure black. Under a forced width constraint at 2560×1600 with 150% scaling, the video view narrowed from 2070 px to the computed 652 px, stayed horizontally centered, both bars measured a maximum channel value of 0, and clearing the constraint restored the 2070 px view.
- A real-window self-check passes 72/72 in both Debug and Release (24 M2 regression checks + 16 M3 HDR checks + 32 scenario-guard, same-gamut clipping, and letterbox-constraint checks; Debug `ValidationLayer` and `HdrValidationLayer` both report 0 errors and 0 warnings).
- Zero managed allocations on the steady-state render hot path: 0 B/frame over 80 steady-state frames for both HDR (`PQ 10000 -> 203`) and SDR (measured with `GC.GetAllocatedBytesForCurrentThread()` after warm-up, excluding rebuild frames).
- Debug and Release cold builds with zero warnings and zero errors; 409/409 NUnit tests pass in both Debug and Release (45 existing + 364 M3 tests).

**Pending environment verification** (not yet run; not claimed as passed):

- Linux / Android / macOS (MoltenVK) platforms — only Windows with Vulkan 1.1 has been exercised.
- Cross-monitor DPI switching while a window is open — a static run on a 150%-scaled secondary display has been verified, but moving the window between 100% and 150% displays has not.
- RenderDoc (or equivalent) GPU frame capture for per-pass pixel evidence.
- Application-level GPU object counts — currently substituted with external video-memory sampling.
- The `R8G8_UNORM` fallback is exercised through a forced switch on hardware that supports `R16_UNORM`, not on a device that genuinely lacks the format.
- Self-checks rely on screen captures, which can be obstructed by external topmost overlays (use `--selftest-screen=<WxH>` to place the self-test window on an idle display); crash-scene capture on screenshot failure, automatic retry hardening, and GPU offscreen readback remain deferred.
- iOS / MoltenVK on-device presentation and packaging — an optional parallel item.

**Not yet included:**

- FFmpeg demuxing and decoding; the renderer consumes frames supplied through `SubmitFrame` and currently draws only synthetic frames.
- mpv `.hook` parsing and compilation.
- Debanding and blue-noise dithering.
- Shared-texture composition for airspace-free UI overlays.

## Design Goals

- **Native & Zero-GC Hot Path**: Targets .NET 10 NativeAOT & Trimming compatibility, leveraging `Span<T>`, SIMD, and `[GeneratedRegex]` with zero per-frame heap allocations on the render hot path.
- **Vulkan 1.1 Core Baseline** — The `Vortice.Vulkan` backend targets Vulkan 1.1 with classic `VkRenderPass`, cached `VkFramebuffer` objects, and `vkCmdPipelineBarrier`.
- **Planned High-Quality Video Pipeline**
  - `YUV/P010` staging upload (probes 16-bit texture support per 10-bit format: `R16_UNORM` for `YUV420P10LE`, plus `R16G16_UNORM` for `P010`, automatically falling back to `R8G8_UNORM` packed sampling when unavailable)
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

Running the sandbox opens a Win32 window (through Avalonia `NativeControlHost`) that renders synthetic video frames through the YUV-to-RGB pass, optional Stage 4 HDR tone-mapping/gamut-mapping pass (skipped for matching SDR pass-through), Catmull-Rom scaling pass, and final present pass. The sandbox exposes live controls for test pattern (SMPTE bars, PQ 0–10000 nits step chart, HLG test chart, diagonal grid), pixel format, color matrix, color range, scaling filter, `PeakNits` / `TargetNits`, `Output OETF` (`sRGB` / `BT.1886`), and BT.2390 tone mapping. Debug builds enable the Vulkan validation layer, and the on-screen diagnostics panel reports the selected device, instance and device API versions, swapchain format, active HDR/tone-mapping status, validation error/warning counts, and steady-state per-frame allocations.

For an unattended self-check instead, pass a report path (required) after `--`: `dotnet run --project Banned.Video.Sandbox -c Debug --no-build -- --selftest=selftest-report.txt`. Append `--selftest-screen=<WxH>` (for example `2560x1600`) to open the window on that display instead of the primary one. The run takes tens of seconds, writes one `[PASS]`/`[FAIL]` line per step followed by `OVERALL: PASS` or `FAIL` to the report, and exits with code 0 only on `OVERALL: PASS`.

## Documentation

- [PLAN.md](PLAN.md) — Architecture boundaries, rendering pipeline, and milestone roadmap (Chinese)
- [Docs/Archive/M1-VulkanBase.md](Docs/Archive/M1-VulkanBase.md) — Archived Milestone 1 design and acceptance record (Chinese; completed)
- [Docs/Archive/M2-FrameUploadAndScaling.md](Docs/Archive/M2-FrameUploadAndScaling.md) — Archived Milestone 2 design and acceptance record: staging frame upload, color matrix & bicubic scaling (Chinese; completed)
- [Docs/Archive/M3-HdrToneMapping.md](Docs/Archive/M3-HdrToneMapping.md) — Archived Milestone 3 design and acceptance record: HDR-to-SDR pipeline (PQ/HLG + BT.2390) (Chinese; completed)
- [AGENTS.md](AGENTS.md) — Engineering standards and clean-room rules (Chinese)

## License

Licensed under the [Apache License, Version 2.0](./LICENSE).
