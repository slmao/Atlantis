# Plan 0341: GPU-Instanced Foliage & Groundcover Scatter System

- **Spec:** [Spec 0341](../specs/0341-gpu-instanced-foliage-scatter.md) | **Status:** Approved (slmao, 2026-12-27) | **Author:** slmao

## Objective

Ship Spec 0341 (GPU compute-culled 4-species procedural multi-blade foliage scatter, single `drawIndexedIndirect` inside Deferred `OpaqueRecords` with class `6.0` foliage GI & `WindHost` sway, C ABI `v1.31`, C# SDK `IGameContext.Foliage`) with clean Fatal-VVL verification, Tidefront V0.10c dense riverbank/meadow/roadside foliage integration, and final V0.9 vs V0.10 visual polish + HTML review report.

## Milestones

1. **Shaders & Manifest (R1, R2):** Add `shaders/foliage_scatter/{foliage_scatter_common.slang,foliage_scatter_cull.comp.slang,foliage_scatter.slang}` (Deferred `materialClass = 6.0` + Forward variants), register in `shaders/CMakeLists.txt`, update `tests/shader_system/shader_manifest_tests.cpp` (`<= 66` VS, `<= 272` total graphics, `<= 19` compute, `67` Android unchanged).
2. **Renderer & RenderGraph Pass (R3):** Add `DeferredFoliageScatterInput` + `FoliageScatterPushConstants` in `src/renderer/{include/atlantis/renderer,src}/{deferred_frame,renderer,scene_render_pipeline}.*`; record `FoliageScatterCull` compute pass before `OpaqueRecords` (with `fillBuffer(0)` + buffer barriers) and single `drawIndexedIndirect` inside `OpaqueRecords` (and Forward fallback).
3. **Runtime `FoliageFieldHost`, C ABI `v1.31` & C# SDK (R4):** Implement `FoliageFieldHost` (`src/runtime/{include/atlantis/runtime,src}/foliage_field_host.*`), wire into `runtime_application.cpp` + `frame_capture.cpp`, add C ABI `v1.31` (`AtlantisFoliageSpeciesV1`, `AtlantisFoliageFieldV1`, `atlantis_rt_set/clear_foliage_field`) in `src/runtime/capi/`, and add C# `FoliageFieldTypes.cs` + `IGameContext.Foliage` + native bridge (`_abiMinor >= 31u`).
4. **Engine Verification:** Unit tests (`FoliageFieldHost`, `shader_manifest_tests`, C11 `v1.31`, `project_model` `1.30.`, C# `HeadlessFoliageFieldView` `0 B` alloc), Fatal-VVL GPU test (`tests/vulkan_backend/foliage_scatter_gpu_tests.cpp`), all 169 goldens unchanged, Linux CI docs-hygiene check.
5. **Tidefront V0.10c Foliage Integration & Item 3 Final Polish:** Bake 4-species density map (meadow grass, riverbank reeds, roadside/fence weeds, field-edge wheat stalks) in `bake_v010_terrain.py`, register via `IGameContext.Foliage` in `EstuaryModule.cs`, verify live Fatal VVL (`0` errors) + RenderDoc + multi-angle screenshots, complete P2 atmosphere/detail polish & V0.9 vs V0.10 comparison HTML report, and open PR.

## Files Touched (expected)

- `shaders/{CMakeLists.txt,foliage_scatter/{foliage_scatter_common.slang,foliage_scatter_cull.comp.slang,foliage_scatter.slang}}`
- `src/renderer/{include/atlantis/renderer,src}/{deferred_frame,renderer,scene_render_pipeline}.*`
- `src/runtime/{CMakeLists.txt,include/atlantis/runtime/{foliage_field_host,runtime_application}.h,src/{foliage_field_host,runtime_application,frame_capture}.cpp}`
- `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}`
- `src/csharp/Atlantis.Engine/{FoliageFieldTypes.cs,Interfaces.cs,GameHost.cs,Native/{NativeMethods,NativeTypes,NativeRuntimeBridge}.cs}`
- `tests/{shader_system,runtime,runtime/capi,tools/project_model,vulkan_backend,csharp}/`

## Sequencing & Dependencies

M1 → M2 → M3 → M4 → M5 (Compute & tuft shaders → RenderGraph pass → Runtime/CAPI/C# host → Engine Fatal-VVL verification → Tidefront integration & P2 report).

## Verification Checklist

- [x] `spirv-val` clean for `foliage_scatter_cull.comp.slang` and Deferred/Forward tuft shaders; `atlantis_shader_system_tests` pass.
- [x] Unit tests: `FoliageFieldHost` validation, C11 `v1.31`, `project_model` `1.30.`, C# `HeadlessFoliageFieldView` (`0 B` steady-state alloc).
- [x] Fatal-VVL GPU tests: compute scatter + `drawIndexedIndirect` inside Deferred `OpaqueRecords`, foliage class `6.0` shading, wind sway, distance fade, and clean `clear()`.
- [x] All 169 `atlantis_image_regression_gpu_tests` unchanged; Linux CI docs-hygiene link check clean.
- [x] Live Tidefront V0.10c 4-species grass/reeds/weeds/wheat verified with Fatal VVL (`0` errors), RenderDoc (`1` indirect draw), screenshots, and updated V0.9 vs V0.10 HTML review report.

## Rollback & DoD

Revert cleanly (strictly additive; `0` RHI changes; legacy C ABI `v1.15`–`v1.30` and disabled path untouched). Follows [definition-of-done.md](../process/definition-of-done.md).
