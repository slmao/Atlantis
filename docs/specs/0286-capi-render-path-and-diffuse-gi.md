# Spec 0286 — C ABI v1.18 Runtime Render Path & Diffuse GI Selection (`atlantis_rt_create_ex` and `GameHostOptions`)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-23
- **Approval:** Approved (user, 2026-12-23; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0286](../plans/0286-capi-render-path-and-diffuse-gi.md)
- **Related ADR(s):** [ADR 0323](../adr/0323-capi-v1-18-render-options-and-managed-host-selection.md) (extends [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0284](../adr/0284-configurable-present-mode-frame-gpu-timing-and-capi-v1-10-diagnostics.md), [ADR 0289](../adr/0289-deferred-full-res-temporal-gtao-and-ping-pong-history.md), [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Exposes Atlantis's existing `BootstrapConfig::renderPath` (`Forward` / `Deferred`) and `BootstrapConfig::diffuseGiMode` (`Legacy` / `ProbeWorld` / `ProbeHybrid`) controls to managed C# games and pure-C11 hosts via an additive **C ABI v1.18** entry point (`atlantis_rt_create_ex` + 16-byte `AtlantisRenderOptions`) and additive `GameHostOptions` properties in `Atlantis.Engine`, while keeping `AtlantisRuntimeConfig` and `atlantis_rt_create` 100% ABI-frozen for v1.0–v1.17 callers and making zero shader, RHI, Vulkan Backend, RenderGraph, Renderer, or asset-format changes.

## Motivation / Problem Statement

Atlantis already ships a full Windows Deferred G-Buffer pipeline (`Spec 0228`, `0246`, `0248`), full-resolution temporal GTAO, perceptual variance TAA (`Spec 0234`), 4-cascade 5×5 Tent PCF CSM (`Spec 0230`, `0239`), WaterSurface (`Spec 0281`), ProjectedDecals (`Spec 0274`), MeshLodGroup (`Spec 0283`), and two-cascade ROMA-2Z real-time Diffuse GI (`Spec 0269`–`0284`), and stages all 175 SPIR-V shaders into `atlantis-sdk-win-x64/shaders/shader_manifest.json`.

However, `atlantis_rt_create()` in `src/runtime/capi/src/runtime_capi.cpp` currently leaves `boot.renderPath` unset (`std::nullopt`, defaulting to `Forward`) and `boot.diffuseGiMode` at `DiffuseGiMode::Legacy`. Because `AtlantisRuntimeConfig` is validated by exact `struct_size`, managed C# games hosted via `Atlantis.Engine.GameHost` cannot opt into Deferred rendering (full-res temporal GTAO, multi-bounce SSGI, or two-cascade ROMA-2Z `ProbeWorld` / `ProbeHybrid` GI) without breaking the C ABI.

## Goals

- Allow pure-C11 callers and managed C# `Atlantis.Engine` games to opt into `RenderPath.Deferred` and `DiffuseGiMode.ProbeWorld` / `ProbeHybrid` (or explicit `Forward`) at runtime creation time.
- Keep `AtlantisRuntimeConfig` and `atlantis_rt_create()` byte-for-byte ABI-frozen for all v1.0–v1.17 callers, and keep default `GameHostOptions` behavior identical (`RenderPath.Default`, `DiffuseGiMode.Legacy`).
- Load all Deferred, GTAO, TAA, and Diffuse GI shaders cleanly from the SDK's existing `shader_manifest.json` without needing any additional paths, shaders, or SDK manifest changes.
- Verify live Vulkan execution and `atlantis_rt_capture_frame_png` parity under Fatal Vulkan Validation Layers (`VVL = 0`) for both `Deferred + Legacy` and `Deferred + ProbeHybrid` / `ProbeWorld`.

## Non-Goals

- Runtime mid-session switching between Forward and Deferred or between Diffuse GI modes (render-path and GI selection remain startup-time `BootstrapConfig` choices, matching `atlantis_runtime --render-path / --diffuse-gi`).
- Modifying RHI, Vulkan Backend, RenderGraph, Renderer, shaders, scene/asset schemas, `AtlantisRuntimeConfig`, `AtlantisRenderStats`, or `atlantis_project` packaging formats.
- Enabling Deferred rendering on Android (where `ATLANTIS_DEFERRED_FRAME` is intentionally off; `RuntimeApplication` safely runs `Forward` while preserving C ABI header/symbol parity).
- Adding new NuGet packages or breaking AOT/trim compatibility in `Atlantis.Engine`.

## Requirements

### Functional

- **R1 (Additive C ABI v1.18 Types & Entry Point).**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `17u` to `18u` (`1.18.0`) in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`.
  - Keep `AtlantisRuntimeConfig` and `atlantis_rt_create()` strictly unchanged in layout and behavior.
  - Add pure-C11 enums and a 16-byte fixed-layout struct:
    - `AtlantisRenderPath`: `ATLANTIS_RENDER_PATH_DEFAULT = 0`, `ATLANTIS_RENDER_PATH_FORWARD = 1`, `ATLANTIS_RENDER_PATH_DEFERRED = 2`.
    - `AtlantisDiffuseGiMode`: `ATLANTIS_DIFFUSE_GI_LEGACY = 0`, `ATLANTIS_DIFFUSE_GI_PROBE_WORLD = 1`, `ATLANTIS_DIFFUSE_GI_PROBE_HYBRID = 2`.
    - `AtlantisRenderOptions`: `{ uint32_t struct_size; uint32_t render_path; uint32_t diffuse_gi_mode; uint32_t reserved; }` (`sizeof == 16`, `struct_size` at offset 0).
  - Add `ATLANTIS_CAPI_API int32_t atlantis_rt_create_ex(const AtlantisRuntimeConfig* config, const AtlantisRenderOptions* render_options, AtlantisRuntime** out_rt);`.
  - Passing `render_options == NULL` behaves identically to `atlantis_rt_create(config, out_rt)`.

- **R2 (Strict Validation & `BootstrapConfig` Mapping in `runtime_capi.cpp`).**
  - Refactor `atlantis_rt_create` and `atlantis_rt_create_ex` onto a shared internal helper so there is no duplicated runtime-creation code.
  - Validate `render_options` when non-null:
    - Reject `struct_size != sizeof(AtlantisRenderOptions)` or `reserved != 0u` with `ATLANTIS_RESULT_INVALID_ARGUMENT`.
    - Reject out-of-range `render_path` (`> 2u`) or `diffuse_gi_mode` (`> 2u`) with `ATLANTIS_RESULT_INVALID_ARGUMENT`.
    - Reject `diffuse_gi_mode != ATLANTIS_DIFFUSE_GI_LEGACY` when `render_path != ATLANTIS_RENDER_PATH_DEFERRED` with `ATLANTIS_RESULT_INVALID_ARGUMENT` and a descriptive `atlantis_rt_last_error()` message.
  - Map valid options directly onto `BootstrapConfig::renderPath` (`std::nullopt` / `RenderPath::Forward` / `RenderPath::Deferred`) and `BootstrapConfig::diffuseGiMode` (`Legacy` / `ProbeWorld` / `ProbeHybrid`), relying on `BootstrapConfig::shaderManifestPath` (`shader_manifest.json`) to resolve all Deferred/AO/TAA/GI SPIR-V artifacts.

- **R3 (Managed `Atlantis.Engine` Surface & Backward-Compatible Dispatch).**
  - Add backend-agnostic public enums `RenderPath` (`Default = 0u, Forward = 1u, Deferred = 2u`) and `DiffuseGiMode` (`Legacy = 0u, ProbeWorld = 1u, ProbeHybrid = 2u`) in `src/csharp/Atlantis.Engine/RenderDiagnostics.cs`.
  - Add additive properties `RenderPath` (default `RenderPath.Default`) and `DiffuseGiMode` (default `DiffuseGiMode.Legacy`) on `GameHostOptions` (`src/csharp/Atlantis.Engine/GameTypes.cs`).
  - Validate enum ranges and the `DiffuseGiMode != Legacy` requires `RenderPath == Deferred` invariant early in `GameHost.Run()` (`src/csharp/Atlantis.Engine/GameHost.cs`), returning `ExitInitOrConfigError` with a clear diagnostic before native startup.
  - Keep all `unsafe` / `sizeof` / `[LibraryImport]` code quarantined under `src/csharp/Atlantis.Engine/Native/` (`NativeRenderOptions`, `atlantis_rt_create_ex`, `NativeRuntimeBridge.Create`).
  - In `NativeRuntimeBridge.Create()`: when `RenderPath == Default && DiffuseGiMode == Legacy`, continue calling `atlantis_rt_create` so default callers remain compatible with v1.11–v1.17 native DLLs; when non-default options are requested, verify native ABI minor `>= 18u` (failing cleanly if older) and call `atlantis_rt_create_ex`.

- **R4 (C11, Fatal-VVL Live Vulkan, Project-Model & Managed Verification).**
  - Update `tests/runtime/capi/capi_header_c11_test.c` to enforce `minor >= 18u`, `sizeof(AtlantisRenderOptions) == 16u`, field offsets, and `&atlantis_rt_create_ex` C11 linkage.
  - Extend `tests/runtime/capi/runtime_capi_tests.cpp` to verify:
    - Argument validation (`struct_size`, `reserved`, out-of-range enums, `ProbeWorld`/`ProbeHybrid` with `Default`/`Forward` rejected, `render_options == NULL` accepted).
    - Live Vulkan `ATLANTIS_RENDER_PATH_DEFERRED + ATLANTIS_DIFFUSE_GI_LEGACY` startup, frame execution, `atlantis_rt_capture_frame_png` producing a valid non-empty PNG, and clean shutdown under Fatal VVL (`VVL = 0`).
    - Live Vulkan `ATLANTIS_RENDER_PATH_DEFERRED + ATLANTIS_DIFFUSE_GI_PROBE_HYBRID` startup, frame execution, `atlantis_rt_capture_frame_png` producing a valid non-empty PNG, and clean shutdown under Fatal VVL (`VVL = 0`).
  - Update `tests/tools/project_model/project_model_tests.cpp` for `atlantis_runtime_capi 1.18.`.
  - Add pure-managed `render-options` tests in `tests/csharp/Atlantis.Engine.Tests/Program.cs` (and register in `tests/csharp/CMakeLists.txt`) verifying default values, invalid enum refusal, `ProbeHybrid + Forward` early refusal (`ExitInitOrConfigError`), and `NativeRenderOptions` 16-byte layout parity.
  - Pass `tests/csharp/check_csharp_rules.cmake` (LF line endings, `unsafe`/`sizeof` quarantine).

### Non-functional

- **Zero Steady-State Overhead:** `0 B/frame` managed allocation impact and zero per-frame native boundary crossings added (startup-only selection).
- **Zero Regression:** Existing `atlantis_rt_create` callers, Forward rendering, `163/163` image-regression goldens, Android `arm64-v8a` builds, and all existing C#/C++ unit and GPU tests remain unaffected.

## Proposed Design

- **Pure-C11 Header (`atlantis_runtime_capi.h`):** Keep `AtlantisRuntimeConfig` untouched; append `AtlantisRenderPath`, `AtlantisDiffuseGiMode`, `AtlantisRenderOptions` (16 B), and `atlantis_rt_create_ex`.
- **C API Bridge (`runtime_capi.cpp`):** Extract `createRuntimeInternal(const AtlantisRuntimeConfig*, const AtlantisRenderOptions*, AtlantisRuntime**)` called by both `atlantis_rt_create` (with `nullptr`) and `atlantis_rt_create_ex`. When `render_options` is non-null, validate struct size, reserved word, enum bounds, and GI-requires-Deferred before setting `boot.renderPath` and `boot.diffuseGiMode`.
- **Managed Host (`Atlantis.Engine`):** Expose `RenderPath` & `DiffuseGiMode` next to `PresentMode` in `RenderDiagnostics.cs`, add default-valued properties on `GameHostOptions`, validate in `GameHost.Run`, and dispatch to `atlantis_rt_create_ex` from `NativeRuntimeBridge.Create` only when non-default options are requested (after checking native ABI `>= 1.18`).

## Architectural Impact

Extends the pure-C11 Runtime C ABI boundary established in [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md) and the frozen-`AtlantisRuntimeConfig` additive extension pattern of [ADR 0284](../adr/0284-configurable-present-mode-frame-gpu-timing-and-capi-v1-10-diagnostics.md) with an additive startup-options parameter struct (`atlantis_rt_create_ex`, C ABI v1.18), recorded in [ADR 0323](../adr/0323-capi-v1-18-render-options-and-managed-host-selection.md). Introduces no new module dependencies, shaders, RHI/Vulkan/RenderGraph/Renderer APIs, threads, or NuGet packages.

## Risks & Open Questions

- **Q1 (Freeze `AtlantisRuntimeConfig` via `atlantis_rt_create_ex`):** Keep `AtlantisRuntimeConfig` 100% ABI-frozen and add `atlantis_rt_create_ex(config, render_options, out_rt)` instead of growing `AtlantisRuntimeConfig`? **(Recommended: yes)**
- **Q2 (Fail fast when Probe GI is requested without Deferred):** Return `ATLANTIS_RESULT_INVALID_ARGUMENT` (and `ExitInitOrConfigError` in C# `GameHost`) if `ProbeWorld`/`ProbeHybrid` is paired with `Default`/`Forward`, rather than silently falling back to `Legacy`? **(Recommended: yes)**

## Out of Scope / Future Work

- Live mid-session Forward ↔ Deferred switching.
- Exposing additional runtime debug overrides (`--render-path` / `--diffuse-gi` CLI forwarding in `atlantis_project`) if later requested as a separate scoped task.
