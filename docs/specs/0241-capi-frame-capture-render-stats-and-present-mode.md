# Spec 0241 — C ABI Frame Capture, Main-View Render Telemetry, and Configurable Swapchain Present Mode

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0241](../plans/0241-capi-frame-capture-render-stats-and-present-mode.md)
- **Approval:** slmao, 2026-12-20, chat joint sign-off approving Spec 0241, Plan 0241, and ADR 0282 and authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0282](../adr/0282-configurable-present-mode-frame-gpu-timing-and-capi-v1-10-diagnostics.md) (Accepted); extends [ADR-0016](../adr/0016-presentation-acquire-present-and-recreation-contract.md), [ADR-0115](../adr/0115-rhi-instrumentation-boundary.md), [ADR-0117](../adr/0117-benchmark-host-json-schema-and-baseline-comparison.md), [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0274](../adr/0274-structured-playtest-trace-and-sdk-phase02-readiness.md), [ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Extend Atlantis's RHI/Vulkan Presentation, lightweight frame GPU timing, `atlantis_runtime_capi` (`v1.10.0`), `Atlantis.Engine`, and `atlantis_project` so standalone C# games and automated QA/benchmark suites built on the precompiled SDK can:
1. Select swapchain presentation mode (`Fifo` VSync default, `Mailbox`, or uncapped `Immediate` with deterministic fallback) without breaking `atlantis_runtime --benchmark`/`--gate` defaults or `AtlantisRuntimeConfig` binary compatibility.
2. Query per-frame main-view renderer telemetry (`submittedDrawItems`, `mainPassDraws`, `mainPassCulled`, `shadowPassDraws`, `shadowPassCulled`, `uiBatchCount`, `hudCommandCount`, light counts, CPU record/submit vs present-wait split, active present mode, and lightweight 2-timestamp `gpuFrameMs` in standard Release SDK builds where `ATLANTIS_PROFILING=OFF`) at `0 B/frame` managed overhead, surfaced both live on `IGameContext.Diagnostics` and additively in `atlantis.game_timing/1`.
3. Capture PNG frames directly through C ABI (`atlantis_rt_capture_frame_png` / `IGameContext.Diagnostics.CaptureFramePng`) reusing `RuntimeApplication::captureImage()` without launching a separate `atlantis_runtime --listen` + `atlantis repl` process.

## Motivation / Problem Statement

Constructing, visually auditing, and benchmarking a real standalone game (`Tidefront`, 300–10,000 units) strictly on the Windows SDK exposed three diagnostic and profiling blind spots:
1. **VSync ceiling hides real frame costs:** `VulkanPresentation::recreateIfNeeded()` hardcodes `VK_PRESENT_MODE_FIFO_KHR` (`vulkan_presentation.cpp:431`). At 300, 1,000, and 3,000 units, `atlantis.game_timing/1` reports a flat `16.68 ms` (`nativeFrameMs`), concealing whether actual CPU+GPU work is `1.5 ms` or `16.0 ms` until a scene crosses the 60 Hz boundary.
2. **No renderer or GPU telemetry in the public SDK:** `Renderer::drawFrame()` already computes `FrameDrawStats` (`primaryDrawn`, `primaryCulled`, `shadowCasterDrawn`, `shadowCasterCulled`), and `VulkanDevice` already owns GPU timestamp capability detection under `ATLANTIS_PROFILING=ON`, yet neither reaches `atlantis_runtime_capi` or `Atlantis.Engine` in standard Release SDK builds (`ATLANTIS_PROFILING=OFF`). Games cannot observe draw-call counts, frustum culling efficiency, GPU frame time, or CPU-work vs present-wait split.
3. **No direct frame capture from standalone games:** `RuntimeApplication::captureImage()` already renders an offscreen PNG (including `UiRenderHost` and `HudHost` in Forward mode), but it is only reachable through `RuntimeControlHost` / `atlantis_runtime --listen` + `atlantis repl`. Standalone C# visual QA scripts must currently spawn a separate runtime daemon and manage loopback TCP sessions just to save a screenshot.

## Goals

- Add backend-agnostic `atlantis::rhi::PresentMode` (`Fifo`, `Mailbox`, `Immediate`) with deterministic Vulkan fallback (`Immediate → Mailbox → Fifo`, `Mailbox → Fifo`) and `PresentMode::Fifo` preserved as the default across all existing entry points.
- Provide an opt-in, ultra-lightweight 2-timestamp frame GPU timer on `rhi::Device` / `rhi::CommandList` (`default: false`, zero Vulkan calls when disabled) that works in standard Release SDK builds (`ATLANTIS_PROFILING=OFF`) without interfering with `GpuTimingPool` (`ATLANTIS_PROFILING=ON`) or adding fences/stalls.
- Expose 4 additive C ABI v1.10 (`1.10.0`) exports (`atlantis_rt_set_present_mode`, `atlantis_rt_set_gpu_timing_enabled`, `atlantis_rt_get_render_stats`, `atlantis_rt_capture_frame_png`) while keeping `AtlantisRuntimeConfig` layout and all `v1.0–v1.9` exports 100% binary-compatible.
- Expose zero-allocation `IGameContext.Diagnostics` (`IRenderDiagnostics`), additive `atlantis.game_timing/1` fields, `GameHostOptions.PresentMode` / `EnableGpuTiming`, and `--present-mode <fifo|mailbox|immediate>` in `atlantis_project run|test` and `templates/blank_csharp/`.

## Non-Goals

- Changing `atlantis_runtime --benchmark` or `--gate` default present mode (ADR-0117 D2/D6 stays `FIFO` by default; no baseline files touched).
- Exposing per-pass GPU breakdown or `VK_QUERY_TYPE_PIPELINE_STATISTICS` in C ABI v1.10 (remains `ATLANTIS_PROFILING`-only under Spec 0059).
- Adding headless offscreen swapchain-less execution to `GameHost`, video recording, or RenderDoc capture triggers in C ABI.
- Adding GPU instancing or modifying any shader, asset format, or golden PNG.

## Requirements

### Functional

- **R1 — Backend-Agnostic `PresentMode` & Deterministic Vulkan Negotiation (`src/rhi/`, `src/vulkan_backend/`, `src/runtime/`):**
  - Add `enum class PresentMode : std::uint8_t { Fifo, Mailbox, Immediate }` in `atlantis/rhi/types.h` and `PresentMode presentMode = PresentMode::Fifo;` to `rhi::SwapchainMetadata`.
  - Add non-pure virtual `void setPreferredPresentMode(PresentMode mode)` (default no-op) to `rhi::Presentation`, and an additive default parameter `rhi::PresentMode preferredPresentMode = rhi::PresentMode::Fifo` on `vulkan_backend::createPresentation(...)`.
  - In `VulkanPresentation`:
    - Pure-CPU `detail::selectPresentMode(rhi::PresentMode requested, std::span<const VkPresentModeKHR> available)` implements:
      - `Fifo` → `VK_PRESENT_MODE_FIFO_KHR` (`PresentMode::Fifo`) unconditionally (zero extra `vkGetPhysicalDeviceSurfacePresentModesKHR` call required when `requested == Fifo`).
      - `Mailbox` → `VK_PRESENT_MODE_MAILBOX_KHR` if advertised by `vkGetPhysicalDeviceSurfacePresentModesKHR`, else `VK_PRESENT_MODE_FIFO_KHR` (`PresentMode::Fifo`).
      - `Immediate` → `VK_PRESENT_MODE_IMMEDIATE_KHR` if advertised, else `VK_PRESENT_MODE_MAILBOX_KHR` if advertised, else `VK_PRESENT_MODE_FIFO_KHR` (`PresentMode::Fifo`).
    - `setPreferredPresentMode(mode)` records the request and marks `recreationNeeded_ = true` only when the preference changes (making zero Vulkan calls, matching `notifyResized()`).
    - `recreateIfNeeded()` records the actually negotiated `PresentMode` into `metadata_.presentMode` (and updates `profile::DeviceInfo::presentMode` under `ATLANTIS_PROFILING`).
  - Add `rhi::PresentMode presentMode = rhi::PresentMode::Fifo;` to `runtime::BootstrapConfig`, plus `RuntimeApplication::setPreferredPresentMode(rhi::PresentMode)` and `RuntimeApplication::activePresentMode() const noexcept`.

- **R2 — Lightweight Opt-In Frame GPU Timer & Per-Frame `RenderFrameStats` (`src/rhi/`, `src/vulkan_backend/`, `src/runtime/`):**
  - Add non-pure virtual methods with safe defaults to `rhi::Device`:
    - `bool supportsFrameGpuTiming() const noexcept` (default `false`)
    - `void setFrameGpuTimingEnabled(bool enabled) noexcept` (default no-op)
    - `std::optional<double> lastCompletedGpuFrameMs() const noexcept` (default `std::nullopt`)
  - Add non-pure virtual methods with empty defaults to `rhi::CommandList`:
    - `void beginFrameTiming()`
    - `void endFrameTiming()`
  - In `VulkanDevice` / `VulkanCommandList` (compiled unconditionally regardless of `ATLANTIS_PROFILING`):
    - Cache `timestampValidBits` and `timestampPeriodNs` from physical device/queue family at device creation (zero extra Vulkan calls when timer stays disabled).
    - Default `frameGpuTimingEnabled_ = false`. When enabled on a timestamp-capable device, lazily allocate one dedicated 2-query `VK_QUERY_TYPE_TIMESTAMP` `VkQueryPool` (`frameTimestampPool_`, destroyed on `VulkanDevice` destruction) separate from `GpuTimingPool`.
    - `beginFrameTiming()` (called ONLY on the main frame command list in `RuntimeApplication::runFrame()`, strictly outside any rendering scope and after all helper upload command lists have drained) records `vkCmdResetQueryPool(..., 0, 2)` and `vkCmdWriteTimestamp(TOP_OF_PIPE, 0)`. `endFrameTiming()` (called right before `device_->submit()`) records `vkCmdWriteTimestamp(BOTTOM_OF_PIPE, 1)`. Never invoked on isolated or helper upload command lists.
    - Inside `VulkanDevice::waitAndReleaseRetainedSubmission()` (immediately after the existing single-frame-in-flight `vkWaitForFences` succeeds — zero extra waits), read queries `0..1` via `VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT` and compute `lastCompletedGpuFrameMs_` using wrapped-counter tick arithmetic (`ticksBetween` / `ticksToNs`). If unavailable, leave previous validity unchanged or `std::nullopt` (never emit negative/NaN values).
  - In `RuntimeApplication::runFrame()`:
    - Record a plain-data `RenderFrameStats` snapshot on every presented frame (`frameIndex`, `viewportWidth`, `viewportHeight`, `activePresentMode`, `submittedDrawItems`, `mainPassDraws`, `mainPassCulled`, `shadowPassDraws`, `shadowPassCulled`, `uiBatchCount` via `UiRenderHost::batchCount()`, `hudCommandCount` via `HudHost::commandCount()`, `activeDirectionalLights`, `activePointLights`, `cpuFrameMs`, `cpuRecordSubmitMs`, `presentWaitMs`, `gpuTimingSupported`, `gpuTimingValid`, `gpuFrameMs`) and expose `RuntimeApplication::lastRenderStats() const noexcept` and `RuntimeApplication::setFrameGpuTimingEnabled(bool)`.

- **R3 — Additive C ABI v1.10 (`1.10.0`) Surface (`src/runtime/capi/`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `9u` to `10u` (`1.10.0`). Leave `AtlantisRuntimeConfig` layout and every `v1.0–v1.9` struct/function unchanged.
  - Add `AtlantisPresentMode` (`FIFO = 0`, `MAILBOX = 1`, `IMMEDIATE = 2`) and fixed-layout 80-byte `AtlantisRenderStats` (leading `uint32_t struct_size`, zero hidden padding, `static_assert(sizeof(AtlantisRenderStats) == 80)` verified in strict C11).
  - Add 4 owner-thread C functions:
    1. `atlantis_rt_set_present_mode(AtlantisRuntime* rt, uint32_t present_mode)`
    2. `atlantis_rt_set_gpu_timing_enabled(AtlantisRuntime* rt, uint8_t enabled)`
    3. `atlantis_rt_get_render_stats(const AtlantisRuntime* rt, AtlantisRenderStats* out_stats)`
    4. `atlantis_rt_capture_frame_png(AtlantisRuntime* rt, const char* path_utf8, uint32_t* out_width, uint32_t* out_height)`
  - `atlantis_rt_capture_frame_png`:
    - Rejects null/empty/`> 2048`-byte path (`INVALID_ARGUMENT`) and refuses before any frame has rendered (`REFUSED`, mapping `ControlError::NotRendering`).
    - Ensures parent directory exists (creating missing directories if non-empty), renders via `RuntimeApplication::captureImage()` (with Deferred `sceneScreenshot` parity drawing `UiRenderHost` and `HudHost` when present), and writes the PNG atomically via UTF-8 `std::filesystem::path` (temp file + rename) so Windows Unicode paths succeed and partial files are never left behind.

- **R4 — Managed `Atlantis.Engine` Diagnostics, Additive `atlantis.game_timing/1` & Zero-Alloc Querying (`src/csharp/Atlantis.Engine/`):**
  - Bump `NativeMethods.ExpectedAbiMinor` to `10u`; add quarantined `[LibraryImport]` P/Invokes in `NativeMethods.cs` and 80-byte `NativeRenderStats` in `NativeTypes.cs`.
  - Add public `PresentMode` enum, `RenderFrameStats` readonly record struct (`float? GpuFrameMs` is `null` when `!GpuTimingValid`), and `IRenderDiagnostics` exposed as `IGameContext.Diagnostics` (default-implemented with `EmptyRenderDiagnostics.Instance` so existing mocks/tests compile unmodified).
  - Add `PresentMode PresentMode { get; set; } = PresentMode.Fifo;` and `bool EnableGpuTiming { get; set; } = true;` to `GameHostOptions`. Apply both immediately after `NativeRuntimeBridge.Create()` (before frame 0's `SurfaceCreated`).
  - When `CaptureFramePng(path, out w, out h)` is called on `LiveRenderDiagnostics`, flush pending world commands (`ApplyWorldCommands()`) and call `atlantis_rt_capture_frame_png` synchronously so the captured PNG matches the latest entity/camera transforms immediately on return.
  - Extend `FrameTimingSummary` (`atlantis.game_timing/1`, additive JSON keys only) with `presentMode`, `gpuFrameMeanMs`/`gpuFrameP50Ms`/`gpuFrameP95Ms` (JSON `null` when no valid GPU samples arrived), `cpuRecordSubmitMeanMs`, `presentWaitMeanMs`, `lastMainPassDraws`, `lastMainPassCulled`, `lastShadowPassDraws`, `lastSubmittedDrawItems`, `lastUiBatchCount`, `peakMainPassDraws`, and `peakSubmittedDrawItems` — tracked with a preallocated `FrameTimeHistogram` (`0 B/frame` steady state).

- **R5 — CLI & Blank Template Wiring (`src/tools/project_cli/`, `templates/blank_csharp/`, `docs/`):**
  - Add `--present-mode <fifo|mailbox|immediate>` (case-insensitive, invalid values rejected with exit `2`) to `atlantis_project run` and `atlantis_project test`, forwarding `--present-mode <value>` to the game launcher.
  - Parse `--present-mode <fifo|mailbox|immediate>` in `templates/blank_csharp/src/Launcher/Program.cs`.
  - Update `tests/tools/project_model/project_model_tests.cpp` live `atlantis_doctor` C ABI probe check to match `atlantis_runtime_capi 1.10.` (resolving the stale `1.8.` assertion).
  - Document `PresentMode`, `IGameContext.Diagnostics`, `atlantis.game_timing/1` render telemetry, and `--present-mode` in `docs/sdk-quickstart.md`.

### Non-functional

- **Performance:** Zero extra Vulkan calls or GPU allocations when `PresentMode::Fifo` and `frameGpuTimingEnabled == false` (default on `rhi::Device`, preserving `atlantis_runtime --benchmark` and `--gate`). In C# `GameHost`, `GetRenderStats` and `FrameTimeHistogram` allocate `0 B/frame` in steady state.
- **Memory:** Dedicated frame timestamp pool is a single 2-query `VkQueryPool` allocated lazily only when `setFrameGpuTimingEnabled(true)` is called; destroyed cleanly before `vkDestroyDevice`.
- **Portability (Windows & Android, Vulkan-only):** `PresentMode` negotiation degrades deterministically to `FIFO` on Android surfaces that do not advertise `MAILBOX`/`IMMEDIATE`; GPU timestamp timing degrades cleanly to `gpu_timing_supported = 0` / `gpu_timing_valid = 0` (`null` in C#/JSON) when `timestampValidBits == 0 || timestampPeriod == 0`.
- **Vulkan Validation Layers:** `VVL_HITS=0` across `FIFO`/`MAILBOX`/`IMMEDIATE` swapchain creation & runtime switching, frame GPU timing across multi-frame runs (including frames with UI/HUD texture uploads), and C ABI PNG capture.

## Proposed Design

```mermaid
flowchart LR
    CLI["atlantis_project run/test --present-mode"] --> HOST["Atlantis.Engine GameHost / IGameContext.Diagnostics"]
    HOST -->|"C ABI v1.10 (4 additive exports)"| CAPI["atlantis_runtime_capi (1.10.0)"]
    CAPI -->|"setPreferredPresentMode"| RT["RuntimeApplication"]
    CAPI -->|"setFrameGpuTimingEnabled / lastRenderStats"| RT
    CAPI -->|"captureImage + atomic UTF-8 PNG"| CAP["frame_capture.cpp (RenderGraph readback)"]
    RT -->|"PresentMode (Fifo/Mailbox/Immediate)"| PRES["VulkanPresentation (selectPresentMode fallback)"]
    RT -->|"beginFrameTiming / endFrameTiming (main frame only)"| DEV["VulkanDevice (2-query VkQueryPool, collected on fence wait)"]
    RT -->|"FrameDrawStats + UiRenderHost + HudHost + CPU clocks"| STATS["RenderFrameStats (0 B query)"]
```

Key design invariants:
1. **`AtlantisRuntimeConfig` stays frozen:** Setting present mode and GPU timing via additive C functions right after `atlantis_rt_create()` (before frame 0's `SurfaceCreated`) avoids any `struct_size` break for `v1.0–v1.9` callers AND unlocks runtime VSync toggling for free.
2. **Main-frame-only GPU timing scope:** Calling `commandList->beginFrameTiming()` / `endFrameTiming()` solely inside `RuntimeApplication::runFrame()` (strictly after `prepareForFormat()` helper command lists and outside any `beginRendering()` scope) structurally prevents query-pool overlap with upload/capture command lists.
3. **Reuse existing RenderGraph capture path:** `atlantis_rt_capture_frame_png` delegates directly to `RuntimeApplication::captureImage()` (plus Deferred UI/HUD overlay parity and atomic UTF-8 PNG writing), avoiding any second rendering path.

## Architectural Impact

**Yes — introduces:**
1. Backend-agnostic `atlantis::rhi::PresentMode` and `Presentation::setPreferredPresentMode()` with deterministic Vulkan fallback (extending ADR-0016 and ADR-0117 without altering default `FIFO` behavior).
2. Opt-in 2-timestamp `rhi::Device` / `rhi::CommandList` frame GPU timing decoupled from `ATLANTIS_PROFILING` (extending ADR-0115 with zero cost when disabled).
3. Additive C ABI v1.10 (`1.10.0`) diagnostics/capture/present-mode contract and `IGameContext.Diagnostics` managed surface (extending ADR 0246, ADR 0274, and ADR 0279).

Recorded in [ADR 0282](../adr/0282-configurable-present-mode-frame-gpu-timing-and-capi-v1-10-diagnostics.md).

## Alternatives Considered

- **Add `present_mode` / `enable_gpu_timing` fields to `AtlantisRuntimeConfig`:** Rejected — `atlantis_rt_create()` checks exact `struct_size == sizeof(AtlantisRuntimeConfig)`; changing it breaks binary compatibility with `v1.0–v1.9` callers and cannot support runtime present-mode changes.
- **Enable `ATLANTIS_PROFILING=ON` in the Windows SDK distribution:** Rejected — pulls full profiling/zone-recording infrastructure and per-pass query overhead into every shipped game binary when standalone games only need 1 lightweight frame-level GPU timer.
- **Record frame timestamps inside `VulkanDevice::createCommandList()`:** Rejected — helper upload command lists (`HudHost`, `UiRenderHost`, `frame_capture.cpp`) run concurrently with an open main frame command list, which would cause overlapping query-pool resets and VVL errors.
- **Read back the swapchain image directly for C ABI PNG capture:** Rejected — swapchain images are created without `VK_IMAGE_USAGE_TRANSFER_SRC_BIT` (not universally supported on all surfaces), whereas `RuntimeApplication::captureImage()` already uses an RHI `OffscreenTarget` + RenderGraph `copyRenderTargetToBuffer` that works uniformly across Windows and Android.

## Testing & Verification Plan

1. **Pure-CPU unit tests:**
   - `tests/vulkan_backend/presentation_logic_tests.cpp`: `selectPresentMode()` fallback matrix (`Fifo`, `Mailbox`, `Immediate` against empty/FIFO-only/FIFO+MAILBOX/all-three surface mode lists).
   - `tests/rhi/types_tests.cpp`: `SwapchainMetadata::presentMode` default `Fifo`.
   - `tests/runtime/capi/capi_header_c11_test.c`: strict C11 verification of `ATLANTIS_CAPI_VERSION_MINOR == 10`, `sizeof(AtlantisRenderStats) == 80`, field offsets, and all 4 new function pointers.
   - `tests/tools/project_cli/project_cli_tests.cpp`: `--present-mode` CLI parsing (`fifo`/`mailbox`/`immediate`/case-insensitivity/invalid rejection).
   - `tests/csharp/`: `NativeRenderStats` 80-byte layout parity, `FrameTimingSummary` JSON serialization (including `null` GPU fields when invalid), `EmptyRenderDiagnostics` defaults, `csharp: rules` boundary check.
2. **Live Vulkan GPU + C ABI + Managed integration tests (`VVL_HITS=0`):**
   - `tests/vulkan_backend/vulkan_presentation_gpu_tests.cpp`: swapchain creation & runtime switch across `Fifo` / `Mailbox` / `Immediate` with `VVL_HITS=0` and negotiated `metadata().presentMode` verification.
   - `tests/runtime/capi/runtime_capi_tests.cpp`: live Vulkan test exercising `atlantis_rt_set_present_mode`, `atlantis_rt_set_gpu_timing_enabled`, `atlantis_rt_get_render_stats` (verifying `frame_index >= 2`, `main_pass_draws > 0`, `cpu_frame_ms > 0`, `gpu_timing_valid == 1` & `gpu_frame_ms > 0` on timestamp-capable GPU), and `atlantis_rt_capture_frame_png` (valid non-empty PNG decoded with matching viewport dimensions, plus `REFUSED` before frame 0 and `INVALID_ARGUMENT` on bad path).
   - Managed live Vulkan test (`GameHost` + `IGameContext.Diagnostics`): `PresentMode.Immediate` uncapped run, `CaptureFramePng` producing valid PNG (including HUD/UI overlay), `atlantis.game_timing/1` reporting `presentMode`, `gpuFrameP50Ms`, and `lastMainPassDraws` with `0 B/frame` steady-state GC allocation and `VVL_HITS=0`.
3. **Regression, boundary & performance gate:**
   - Existing `image_regression_gpu_tests`, `project_model_tests` (with updated `1.10.` probe), `project_cli_tests`, `vulkan_backend` GPU tests, and relocated Windows SDK E2E proof pass (`VVL_HITS=0`).
   - Run `git diff --name-only origin/main...HEAD | atlantis_runtime --gate --applies` and Release profiling `atlantis_runtime --gate --json`, reporting the exact verdict per `docs/process/performance-contract.md`.

## Risks & Open Questions

- **Driver support for `IMMEDIATE` / `MAILBOX` on windowed DXGI/Android:** Some compositors or mobile drivers expose only `FIFO` (or `FIFO` + `MAILBOX`). Deterministic fallback guarantees swapchain creation never fails, and `active_present_mode` truthfully reports the negotiated mode so benchmarks never mislabel a `FIFO` fallback run as `IMMEDIATE`.
- **1-frame GPU timing latency:** Because `VulkanDevice` is single-frame-in-flight, `gpu_frame_ms` reported right after frame `N` reflects completed frame `N-1` (`gpu_timing_valid = 0` on frame `0` unless `waitIdle()` ran). Multi-frame `atlantis.game_timing/1` histograms naturally skip invalid frames and aggregate all valid samples accurately.

## Out of Scope / Future Work

- GPU instancing for 3K–10K units (separate future rendering spec once uncapped `Immediate` + `RenderFrameStats` measurements pinpoint CPU draw-submission vs GPU rasterization bottlenecks in `Tidefront`).
- Offscreen headless `GameHost` execution without an OS window.
- Per-pass GPU timings in C ABI (if standalone games ever need pass-level GPU breakdown beyond total `gpuFrameMs`).
