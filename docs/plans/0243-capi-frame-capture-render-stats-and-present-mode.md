# Plan 0243 — C ABI Frame Capture, Main-View Render Telemetry, and Configurable Swapchain Present Mode

- **Spec:** [Spec 0243](../specs/0243-capi-frame-capture-render-stats-and-present-mode.md)
- **ADR:** [ADR 0284](../adr/0284-configurable-present-mode-frame-gpu-timing-and-capi-v1-10-diagnostics.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Joint Human Review:** slmao, 2026-12-20, chat joint sign-off approving Spec 0243, Plan 0243, and ADR 0284 and authorizing implementation through verification and review-ready PR

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement backend-agnostic `PresentMode` negotiation (`Fifo`/`Mailbox`/`Immediate`), opt-in lightweight 2-timestamp frame GPU timing and `RenderFrameStats` snapshot capture, additive C ABI v1.10 (`1.10.0`) exports (present mode, GPU timing, render stats, atomic UTF-8 PNG frame capture), managed `IGameContext.Diagnostics` + additive `atlantis.game_timing/1` reporting, and `--present-mode` CLI wiring in `atlantis_project` and the blank C# template.

## Files / Modules Touched (expected)

| File | Change | Maps to |
|---|---|---|
| `src/rhi/include/atlantis/rhi/types.h` | Add `enum class PresentMode : std::uint8_t { Fifo, Mailbox, Immediate }` and `PresentMode presentMode = PresentMode::Fifo;` on `SwapchainMetadata` | R1 |
| `src/rhi/include/atlantis/rhi/presentation.h` | Add non-pure virtual `setPreferredPresentMode(PresentMode)` (default no-op) | R1 |
| `src/rhi/include/atlantis/rhi/device.h` | Add non-pure virtual `supportsFrameGpuTiming()`, `setFrameGpuTimingEnabled(bool)`, `lastCompletedGpuFrameMs()` | R2 |
| `src/rhi/include/atlantis/rhi/command_list.h` | Add non-pure virtual `beginFrameTiming()` and `endFrameTiming()` | R2 |
| `src/vulkan_backend/include/atlantis/vulkan_backend/vulkan_backend.h` | Add default parameter `rhi::PresentMode preferredPresentMode = rhi::PresentMode::Fifo` on `createPresentation()` | R1 |
| `src/vulkan_backend/src/vulkan_presentation.h`, `src/vulkan_backend/src/vulkan_presentation.cpp` | Implement pure-CPU `detail::selectPresentMode()`, `setPreferredPresentMode()`, conditional `vkGetPhysicalDeviceSurfacePresentModesKHR` negotiation, `metadata_.presentMode`, and `profile::DeviceInfo::presentMode` sync | R1 |
| `src/vulkan_backend/src/vulkan_device.h`, `src/vulkan_backend/src/vulkan_device.cpp`, `src/vulkan_backend/src/vulkan_command_list.h`, `src/vulkan_backend/src/vulkan_command_list.cpp` | Cache timestamp capability unconditionally; lazily allocate 2-query `VkQueryPool` when `setFrameGpuTimingEnabled(true)`; stamp queries `0`/`1` inside `beginFrameTiming()`/`endFrameTiming()`; collect on existing fence wait in `waitAndReleaseRetainedSubmission()` | R2 |
| `src/runtime/include/atlantis/runtime/bootstrap_config.h` | Add `rhi::PresentMode presentMode = rhi::PresentMode::Fifo;` | R1 |
| `src/runtime/include/atlantis/runtime/ui_render_host.h` | Add `batchCount() const noexcept` accessor | R2 |
| `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp` | Add `RenderFrameStats` struct, `setPreferredPresentMode()`, `activePresentMode()`, `setFrameGpuTimingEnabled()`, `lastRenderStats()`; wire `beginFrameTiming()`/`endFrameTiming()` and CPU split timing in `runFrame()` | R1, R2 |
| `src/runtime/src/frame_capture.cpp` | Add `UiRenderHost`/`HudHost` parity on Deferred `sceneScreenshot` path and atomic UTF-8 PNG file write helper usable by C ABI | R3 |
| `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` | Bump ABI to `1.10.0`; add `AtlantisPresentMode`, 80-byte `AtlantisRenderStats`, and 4 additive exports (`atlantis_rt_set_present_mode`, `atlantis_rt_set_gpu_timing_enabled`, `atlantis_rt_get_render_stats`, `atlantis_rt_capture_frame_png`) | R3 |
| `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`, `NativeTypes.cs`, `NativeRuntimeBridge.cs` | Bump `ExpectedAbiMinor = 10u`; add 4 `[LibraryImport]` P/Invokes, 80-byte `NativeRenderStats`, and bridge wrappers | R4 |
| `src/csharp/Atlantis.Engine/RenderDiagnostics.cs` (new), `Interfaces.cs`, `GameTypes.cs`, `FrameTiming.cs`, `GameHost.cs` | Add `PresentMode`, `RenderFrameStats`, `IRenderDiagnostics` (`IGameContext.Diagnostics`), `GameHostOptions.PresentMode`/`EnableGpuTiming`, zero-alloc render-stats & GPU-time histogram tracking in `GameHost`, additive `atlantis.game_timing/1` fields | R4 |
| `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h`, `src/tools/project_cli/src/project_cli.cpp` | Add `--present-mode <fifo\|mailbox\|immediate>` to `run`/`test` and forward to launcher | R5 |
| `templates/blank_csharp/src/Launcher/Program.cs` | Parse `--present-mode <fifo\|mailbox\|immediate>` into `GameHostOptions.PresentMode` | R5 |
| `tests/rhi/types_tests.cpp`, `tests/vulkan_backend/presentation_logic_tests.cpp`, `tests/vulkan_backend/vulkan_presentation_gpu_tests.cpp` | Unit + live Vulkan GPU tests for `PresentMode` fallback, runtime switching, and 2-timestamp frame GPU timer | R1, R2 |
| `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp` | Strict C11 layout/linkage checks and live Vulkan C ABI v1.10 tests (present mode, GPU timing, render stats, PNG capture) | R3 |
| `tests/csharp/` (existing engine/host test suite) | Managed layout, `atlantis.game_timing/1` JSON, live `Diagnostics` capture + uncapped `Immediate` + `0 B/frame` verification, `csharp: rules` | R4 |
| `tests/tools/project_cli/project_cli_tests.cpp`, `tests/tools/project_model/project_model_tests.cpp` | `--present-mode` CLI tests and update `atlantis_doctor` live probe check to `atlantis_runtime_capi 1.10.` | R5 |
| `docs/sdk-quickstart.md` | Document `--present-mode`, `IGameContext.Diagnostics`, frame capture, and `atlantis.game_timing/1` telemetry fields | R5 |

## Milestones / Task Breakdown

1. **M1 — RHI & Vulkan Backend `PresentMode` + Lightweight 2-Timestamp Frame Timer (R1, R2):**
   - Extend `rhi::types.h`, `presentation.h`, `device.h`, `command_list.h`, `vulkan_backend.h`, `vulkan_presentation.*`, `vulkan_device.*`, and `vulkan_command_list.*`.
   - Keep `PresentMode::Fifo` and `frameGpuTimingEnabled = false` as strict defaults (zero extra Vulkan work on untouched paths).
   - Add pure-CPU `selectPresentMode()` unit tests and live Vulkan GPU tests (`VVL_HITS=0`).
2. **M2 — Runtime Telemetry, Capture Parity & C ABI v1.10 (`1.10.0`) (R1, R2, R3):**
   - Add `RenderFrameStats`, present-mode/GPU-timing controls, `UiRenderHost::batchCount()`, and CPU/GPU split measurements in `RuntimeApplication::runFrame()`.
   - Ensure Deferred `sceneScreenshot` parity for `UiRenderHost`/`HudHost` and atomic UTF-8 PNG writing for C ABI capture.
   - Expose the 4 additive C ABI v1.10 exports + 80-byte `AtlantisRenderStats` and verify with strict C11 header + live Vulkan C API tests (`VVL_HITS=0`).
3. **M3 — Managed `Atlantis.Engine`, `atlantis_project` CLI, Blank Template & Full Verification (R4, R5):**
   - Implement `RenderDiagnostics.cs`, `NativeMethods`/`NativeTypes`/`NativeRuntimeBridge` v1.10 bindings, `GameHost` integration, and additive `atlantis.game_timing/1` fields (`0 B/frame`).
   - Add `--present-mode` in `project_cli` and `templates/blank_csharp/src/Launcher/Program.cs`, update `project_model_tests.cpp` (`1.10.`), and update `docs/sdk-quickstart.md`.
   - Build Release + Debug, stage `atlantis_windows_sdk_dist`, run unit/GPU/C#/image-regression/relocated-SDK E2E suites (`VVL_HITS=0`), and execute the performance gate (`atlantis_runtime --gate --applies` + Release profiling `--gate --json`).

## Sequencing & Dependencies

- **M1 before M2:** `RuntimeApplication` and `RuntimeCapi` depend on `rhi::PresentMode`, `Presentation::setPreferredPresentMode()`, and `Device`/`CommandList` frame timing hooks.
- **M2 before M3:** `Atlantis.Engine` (`ExpectedAbiMinor = 10u`) binds directly against `atlantis_runtime_capi` `1.10.0` exports.
- No new third-party dependencies or NuGet packages.

## Verification Checklist

- [x] `R1` unit & GPU tests: `selectPresentMode()` fallback matrix passes (`presentation_logic_tests`: `427 assertions in 121 test cases` + `atlantis_rhi_tests`: `169 assertions in 28 test cases`, Release + Debug); live Vulkan swapchain creation and runtime `Fifo` → `Immediate` → `Fifo` transition pass with `VVL_HITS=0` (`vulkan_presentation_gpu_tests`: `38/39` passed + `1` profiling-only skipped in Release `build`; `4/4` profiling `[gpu_timing]` + `VulkanPresentation` passed in `build-prof`).
- [x] `R2` GPU timing & stats: `frameGpuTimingEnabled = false` executes zero extra Vulkan calls; `frameGpuTimingEnabled = true` produces positive finite `gpuFrameMs` on timestamp-capable GPU (`AMD Radeon RX 7900 XT`, driver `2.0.424` / Vulkan `1.4.367`) without colliding with UI/HUD texture uploads (`VVL_HITS=0`).
- [x] `R3` C ABI v1.10: `capi_header_c11_test.c` verifies `1.10.0`, `sizeof(AtlantisRenderStats) == 80`, and all 4 new function pointers; `runtime_capi_tests` (`6/6` Release + `6/6` Debug) verifies present mode, render stats (`main_pass_draws`, `submitted_draw_items`, `cpu_frame_ms`, `gpu_frame_ms`), and PNG capture (valid PNG + error codes) with `VVL_HITS=0`.
- [x] `R4` Managed SDK: `NativeRenderStats` layout parity, `atlantis.game_timing/1` JSON (`null` GPU fields when invalid), live `GameHost` `PresentMode.Immediate` + `CaptureFramePng` + `0 B/frame` steady-state allocations, and `csharp: rules` pass (`43/43` `csharp: rules` + `csharp: engine *` CTests passed atop PR #651, `VVL_HITS=0`).
- [x] `R5` CLI, template, docs & relocated SDK E2E: `project_cli_tests` (`257 assertions in 10 test cases`, Release + Debug), `project_model_tests` (`203 assertions in 8 test cases`, `1.10.0` live probe), relocated `atlantis-sdk-win-x64` E2E proof (`--present-mode immediate` negotiated `immediate` at `0.35 ms` p50 / `0.095 ms` mean GPU vs `--present-mode fifo` `16.55 ms` p50, 186,857-byte PNG via `CaptureFramePng`, zero-SDK `publish`, `VVL_HITS=0`), and `BROKEN_LINKS=0`.
- [x] Regression & performance gate: existing `image_regression_gpu_tests` stay bit-identical (`163/163` passed, `VVL_HITS=0`); `atlantis_runtime --gate --applies` (`applies: true`, 18 matched paths) + Release profiling `atlantis_runtime --gate --json` executed (`protocol.conformant: true`, `verdict: "incomparable"`, `exit_code: 5` due to host driver `2.0.424` / Vulkan `1.4.367` differing from committed `amd-radeon-rx-7900-xt-windows-60hz` baseline `2.0.416` / `1.4.359`; no baseline files modified).

## Rollback Plan

Revert the implementation PR cleanly: `rhi::PresentMode` / frame timing hooks, C ABI v1.10 exports, `IRenderDiagnostics`, and `--present-mode` CLI flags are purely additive and leave `AtlantisRuntimeConfig`, `asset_catalog.txt`, binary asset formats, and existing goldens untouched.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md). Performance gate applies (`src/rhi/`, `src/vulkan_backend/`, `src/runtime/`) and must be executed and reported in the implementation PR.
