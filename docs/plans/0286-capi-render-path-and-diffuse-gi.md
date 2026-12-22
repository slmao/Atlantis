# Plan 0286 — C ABI v1.18 Runtime Render Path & Diffuse GI Selection (`atlantis_rt_create_ex` and `GameHostOptions`)

- **Spec:** [Spec 0286](../specs/0286-capi-render-path-and-diffuse-gi.md)
- **ADR:** [ADR 0323](../adr/0323-capi-v1-18-render-options-and-managed-host-selection.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-23
- **Joint Human Review:** Approved (user, 2026-12-23; Q1/Q2 confirmed as recommended)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Expose Atlantis's existing `RenderPath` (`Default` / `Forward` / `Deferred`) and `DiffuseGiMode` (`Legacy` / `ProbeWorld` / `ProbeHybrid`) startup controls through additive C ABI v1.18 (`atlantis_rt_create_ex` + 16-byte `AtlantisRenderOptions`) and `Atlantis.Engine.GameHostOptions`, keeping `AtlantisRuntimeConfig` and `atlantis_rt_create` 100% ABI-frozen and verifying live Vulkan Deferred + ProbeHybrid execution and PNG capture under Fatal VVL.

## Milestones / Task Breakdown

1. **M1 — Additive C ABI v1.18 Header & Implementation (R1, R2):**
   - Update `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`: bump `ATLANTIS_CAPI_VERSION_MINOR` to `18u`, add `AtlantisRenderPath`, `AtlantisDiffuseGiMode`, 16-byte `AtlantisRenderOptions`, and `atlantis_rt_create_ex`.
   - Update `src/runtime/capi/src/runtime_capi.cpp`: refactor `atlantis_rt_create` onto shared `createRuntimeInternal`, implement strict `render_options` validation (`struct_size`, `reserved == 0`, enum ranges, GI-requires-Deferred) and `BootstrapConfig` mapping for `atlantis_rt_create_ex`.
2. **M2 — Managed `Atlantis.Engine` Options & Quarantined Interop (R3):**
   - Add `RenderPath` and `DiffuseGiMode` public enums in `src/csharp/Atlantis.Engine/RenderDiagnostics.cs`.
   - Add `GameHostOptions.RenderPath` (default `Default`) and `GameHostOptions.DiffuseGiMode` (default `Legacy`) in `src/csharp/Atlantis.Engine/GameTypes.cs`.
   - Validate `RenderPath` / `DiffuseGiMode` combinations in `GameHost.Run` (`src/csharp/Atlantis.Engine/GameHost.cs`).
   - Add 16-byte `NativeRenderOptions` (`Native/NativeTypes.cs`), `[LibraryImport]` `atlantis_rt_create_ex` (`Native/NativeMethods.cs`), and conditional ABI `>= 1.18` dispatch in `NativeRuntimeBridge.Create` (`Native/NativeRuntimeBridge.cs`).
3. **M3 — Unit, C11, Fatal-VVL Live Vulkan & Managed Verification (R4):**
   - Update `tests/runtime/capi/capi_header_c11_test.c` for v1.18 minor, `AtlantisRenderOptions` size/offsets, and `atlantis_rt_create_ex` linkage.
   - Extend `tests/runtime/capi/runtime_capi_tests.cpp` with `atlantis_rt_create_ex` argument validation + live Vulkan `Deferred + Legacy` and `Deferred + ProbeHybrid` frame & PNG capture tests under Fatal VVL.
   - Update `tests/tools/project_model/project_model_tests.cpp` for `atlantis_runtime_capi 1.18.`.
   - Add managed `render-options` tests in `tests/csharp/Atlantis.Engine.Tests/Program.cs` and register in `tests/csharp/CMakeLists.txt`.
   - Run `cmake --build` (Release), `ctest` (`runtime_capi`, `project_model`, `Atlantis.Engine.Tests`), `tests/csharp/check_csharp_rules.cmake`, and update `docs/specs/README.md`.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `docs/specs/0286-capi-render-path-and-diffuse-gi.md`, `docs/plans/0286-capi-render-path-and-diffuse-gi.md`, `docs/adr/0323-capi-v1-18-render-options-and-managed-host-selection.md`, `docs/specs/README.md` | Governance spec, plan, ADR, and index row | Governance |
| `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` | Bump minor to `18u`; add `AtlantisRenderPath`, `AtlantisDiffuseGiMode`, `AtlantisRenderOptions`, `atlantis_rt_create_ex` | R1 |
| `src/runtime/capi/src/runtime_capi.cpp` | Shared `createRuntimeInternal`, `atlantis_rt_create_ex` validation and `BootstrapConfig` mapping | R1, R2 |
| `src/csharp/Atlantis.Engine/{RenderDiagnostics.cs,GameTypes.cs,GameHost.cs}` | Public `RenderPath`/`DiffuseGiMode`, `GameHostOptions` properties, early host validation | R3 |
| `src/csharp/Atlantis.Engine/Native/{NativeTypes.cs,NativeMethods.cs,NativeRuntimeBridge.cs}` | 16 B `NativeRenderOptions`, `atlantis_rt_create_ex` P/Invoke, ABI `>= 1.18` dispatch | R3 |
| `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}` | C11 layout/linkage checks, validation tests, live Vulkan Deferred Legacy & Deferred ProbeHybrid + PNG capture tests | R4 |
| `tests/tools/project_model/project_model_tests.cpp` | Update expected `atlantis_runtime_capi 1.18.` version string | R4 |
| `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt` | Managed `render-options` validation & layout parity test | R4 |

## Sequencing & Dependencies

`M1 (C ABI v1.18)` → `M2 (Atlantis.Engine Managed Surface)` → `M3 (C11, Fatal-VVL GPU, ProjectModel & Managed Tests)`. Zero changes to Renderer, RHI, Vulkan Backend, RenderGraph, Shaders, or Asset System.

## Verification Checklist

- [x] `R1`: `capi_header_c11_test.c` compiled cleanly as strict C11 and verified `ATLANTIS_CAPI_VERSION_MINOR == 18u`, `sizeof(AtlantisRenderOptions) == 16u`, exact field offsets, untouched `AtlantisRuntimeConfig`, and `&atlantis_rt_create_ex` linkage (`runtime_capi` C11 conformance test PASS).
- [x] `R2`: `runtime_capi_tests.cpp` verified `render_options == NULL` parity, strict rejection of invalid `struct_size` / non-zero `reserved` / out-of-range enums / `ProbeWorld` or `ProbeHybrid` paired with `Default` or `Forward`, and Fatal-VVL (`VVL = 0`) live Vulkan execution + `atlantis_rt_capture_frame_png` for both `Deferred + Legacy` (`effective=deferred`, `0.45 s`) and `Deferred + ProbeHybrid` (`surface_cache=on`, `effective=deferred`, `1.22 s`) (`runtime_capi` 8/8 PASS).
- [x] `R3`: `Atlantis.Engine` built cleanly (Release, `0` warnings, AOT/trim-safe), `check_csharp_rules.cmake` passed (`30` projects, `146` pure-managed source files, `eol=lf`, `unsafe`/`sizeof` strictly in `Native/`), and `Atlantis.Engine.Tests` (`25/25` non-GPU including `render-options`, `render-diagnostics` + live `live-render-diagnostics`) passed.
- [x] `R4`: `project_model_tests` (`9/9` PASS) verified `atlantis_runtime_capi 1.18.` and all modified Release targets compiled cleanly with zero warnings (`/WX`).

## Rollback Plan

Revert the PR commit(s): `AtlantisRuntimeConfig`, `atlantis_rt_create`, Renderer, RHI, Vulkan Backend, shaders, and all existing tests/goldens are untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
