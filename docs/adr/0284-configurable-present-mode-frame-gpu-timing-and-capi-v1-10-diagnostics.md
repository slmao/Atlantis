# ADR 0284: Configurable `PresentMode`, Opt-In 2-Timestamp Frame GPU Timer, and Additive C ABI v1.10 Diagnostics/Capture

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20, chat joint sign-off with Spec 0243 and Plan 0243
- **Related Spec:** [Spec 0243](../specs/0243-capi-frame-capture-render-stats-and-present-mode.md)
- **Extends:** [ADR-0016](0016-presentation-acquire-present-and-recreation-contract.md), [ADR-0115](0115-rhi-instrumentation-boundary.md), [ADR-0117](0117-benchmark-host-json-schema-and-baseline-comparison.md), [ADR 0239](0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0274](0274-structured-playtest-trace-and-sdk-phase02-readiness.md), [ADR 0279](0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md)

Follow [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

Standalone C# games built on the precompiled Atlantis Windows SDK (`ATLANTIS_PROFILING=OFF`) currently hit three structural barriers during performance benchmarking and visual QA:

1. `VulkanPresentation` fixes swapchain creation to `VK_PRESENT_MODE_FIFO_KHR` (ADR-0117 D2/D6), capping standalone frame timing at display VSync (~60 Hz / `16.68 ms`).
2. `VulkanDevice`'s existing `GpuTimingPool` is compiled only under `ATLANTIS_PROFILING=ON` and tied to `atlantis::profile::deliverGpuRegions()`, while `Renderer::FrameDrawStats` is never surfaced past `RuntimeApplication::runFrame()`. Furthermore, `HudHost`, `UiRenderHost`, and `frame_capture.cpp` allocate helper command lists while a main frame command list is open, so naive command-list-level timestamp injection would violate Vulkan query-pool exclusivity.
3. `RuntimeApplication::captureImage()` already renders a RenderGraph-readback PNG (including UI/HUD), yet is unreachable without launching `atlantis_runtime --listen` and a loopback Remote client. Meanwhile, `AtlantisRuntimeConfig` enforces strict `struct_size == sizeof(AtlantisRuntimeConfig)`, so adding startup fields directly to that struct would break binary compatibility with C ABI `v1.0–v1.9` callers.

## Decision

1. **Backend-agnostic `rhi::PresentMode` with `Fifo` default and deterministic fallback:**
   - Introduce `atlantis::rhi::PresentMode { Fifo, Mailbox, Immediate }`, `SwapchainMetadata::presentMode`, and non-pure `Presentation::setPreferredPresentMode(PresentMode)` (deferring swapchain recreation to the next `acquireNextTarget()` with zero Vulkan calls in the setter).
   - Negotiate modes via pure-CPU `detail::selectPresentMode()`: `Fifo` stays unconditional (zero extra surface queries); `Mailbox` falls back to `Fifo`; `Immediate` falls back to `Mailbox` then `Fifo`. `atlantis_runtime --benchmark` and `--gate` retain `PresentMode::Fifo` unchanged.
2. **Dedicated opt-in 2-timestamp frame GPU timer on `rhi::Device` / `rhi::CommandList` (`default: false`):**
   - Keep `GpuTimingPool` (`ATLANTIS_PROFILING=ON`) completely untouched. Add non-pure `Device::supportsFrameGpuTiming()` / `setFrameGpuTimingEnabled(bool)` / `lastCompletedGpuFrameMs()` and `CommandList::beginFrameTiming()` / `endFrameTiming()`.
   - When enabled on a timestamp-capable Vulkan queue, lazily create one separate 2-query `VK_QUERY_TYPE_TIMESTAMP` `VkQueryPool`. Only `RuntimeApplication::runFrame()` invokes `beginFrameTiming()` (strictly after helper upload command lists drain and outside any rendering scope) and `endFrameTiming()` (immediately before `submit()`). `VulkanDevice::waitAndReleaseRetainedSubmission()` reads the 2 timestamps on the existing single-frame-in-flight fence wait with zero extra GPU synchronization. When disabled (`default`), zero pool is created and zero Vulkan commands are recorded.
3. **Additive C ABI v1.10 (`1.10.0`) with frozen `AtlantisRuntimeConfig`:**
   - Keep `AtlantisRuntimeConfig` untouched for 100% binary compatibility with `v1.0–v1.9`. Add 4 additive owner-thread exports (`atlantis_rt_set_present_mode`, `atlantis_rt_set_gpu_timing_enabled`, `atlantis_rt_get_render_stats`, `atlantis_rt_capture_frame_png`) and fixed 80-byte zero-padding `AtlantisRenderStats`.
   - `atlantis_rt_capture_frame_png` reuses `RuntimeApplication::captureImage()` (adding Deferred `UiRenderHost`/`HudHost` parity and atomic UTF-8 temp-file-and-rename PNG output) rather than introducing a parallel capture pipeline.
4. **Zero-allocation managed `IGameContext.Diagnostics` & additive `atlantis.game_timing/1`:**
   - Expose `IRenderDiagnostics` on `IGameContext` via a default-implemented no-op property, add `GameHostOptions.PresentMode` (`Fifo` default) and `EnableGpuTiming` (`true` default), track GPU frame percentiles in a preallocated `FrameTimeHistogram` (`0 B/frame`), and append truthful nullable GPU/draw-stat fields to `atlantis.game_timing/1` (JSON `null` whenever no valid GPU sample exists).

## Consequences

### Positive

- Standalone games and automated benchmarks can measure true uncapped frame times (`Immediate`/`Mailbox`), GPU frame duration, CPU-vs-present split, and main/shadow/UI draw counts using only the standard Release SDK (`ATLANTIS_PROFILING=OFF`).
- Zero performance overhead or behavioral change on `atlantis_runtime --benchmark`, `--gate`, existing golden tests, or `v1.0–v1.9` C ABI binaries.
- Single-call in-process PNG capture eliminates external `atlantis_runtime --listen` + `atlantis repl` scaffolding for visual QA.
- Cleanly generalizes to Android (graceful `FIFO` fallback and honest `gpu_timing_supported = 0` when timestamps are unavailable).

### Negative / Trade-offs

- Frame GPU timing reports the most recently GPU-completed frame (1-frame lag during steady state) rather than stalling the CPU to measure the in-flight frame.
- `atlantis_rt_capture_frame_png` performs a synchronous offscreen render + `waitIdle()` (identical to `RuntimeApplication::captureImage()`), so callers should invoke it only for visual QA/screenshots rather than every gameplay frame.

## Alternatives Considered

- **Extend `AtlantisRuntimeConfig` directly:** Rejected — breaks `struct_size` binary compatibility for `v1.0–v1.9` callers and prevents runtime VSync toggling.
- **Ship `ATLANTIS_PROFILING=ON` in the precompiled SDK:** Rejected — adds unnecessary per-pass query and zone-recording overhead to every standalone game.
- **Inject timestamps unconditionally inside `VulkanDevice::createCommandList()`:** Rejected — overlaps with helper upload command lists (`HudHost`/`UiRenderHost`) opened during `runFrame()`, causing VVL query-pool conflicts.
- **Swapchain `TRANSFER_SRC` direct readback:** Rejected — not guaranteed on every WSI surface and duplicates `RuntimeApplication::captureImage()`'s proven RenderGraph readback path.
