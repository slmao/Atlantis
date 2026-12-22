# Plan 0281 — Water Surface Pass (Depth Absorption, Shoreline Foam, Animated Ripples, C ABI v1.15, and `IWaterView`)

- **Spec:** [Spec 0281](../specs/0281-water-surface-shoreline-foam-and-animated-ripples.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** slmao, 2026-12-22, joint approval of Spec 0281 + Plan 0281 + ADR 0318 authorizing implementation through verification and PR

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement the full Vulkan 1.0 `water_surfaces` RenderGraph pass, `water_surface.slang` shader, Runtime `WaterHost` (live + capture parity), additive C ABI v1.15 (`atlantis_rt_set_water_surfaces`), and zero-allocation managed `IGameContext.Water` (`IWaterView`) defined in [Spec 0281](../specs/0281-water-surface-shoreline-foam-and-animated-ripples.md) and [ADR 0318](../adr/0318-water-surface-rendergraph-pass-and-capi-v1-15.md), with zero RHI/Vulkan backend changes and zero overhead when unused.

## Milestones / Task Breakdown

1. **M1 — Slang Water Surface Shader (`Spec 0281 R1`):**
   - Author `shaders/water_surface/water_surface.slang` implementing exact depth occlusion (`fragCoord.z > sceneDepth`), Beer-Lambert depth absorption, depth-rejected screen-space refraction, animated 4-octave flowing wave normals + subtle vertex swell, depth-difference animated shoreline/obstacle foam, Schlick Fresnel SH sky reflection, GGX directional sun specular, shoreline edge fade, and scene fog.
   - Register logical ID `"water_surface"` in `shaders/CMakeLists.txt` (`core runtime android` groups) and verify clean SPIR-V compilation + manifest entry.
2. **M2 — Renderer `WaterSurfacesInput` & RenderGraph Pass (`Spec 0281 R2`):**
   - Add `src/renderer/include/atlantis/renderer/water_surfaces.h` and `src/renderer/src/water_surfaces.cpp` (normative `176 B` `WaterSurfaceGpuRecord` & `80 B` `WaterSurfacePushConstants` with `static_assert`, static `64 × 64` unit XZ grid generator, and `recordWaterSurfaces`).
   - Wire optional `const WaterSurfacesInput* waterSurfaces = nullptr` into `FrameRenderParams` (`renderer.h`) and `SceneRenderPipeline` (`scene_render_pipeline.h/.cpp`).
   - Insert the `water_surfaces` RenderGraph pass in `Renderer::drawFrame()` (`renderer.cpp`) strictly after `projected_decals` (or opaque lighting) and strictly before `TAA`/`DoF`/`DeferredBlend`/unified late transparent composite (`water_blended_composite` / `decal_blended_composite`)/`Bloom`/`output_transform`.
3. **M3 — Runtime `WaterHost`, Live & Capture Integration (`Spec 0281 R3`):**
   - Add `src/runtime/include/atlantis/runtime/water_host.h` and `src/runtime/src/water_host.cpp` (`kMaxWaterSurfaces = 16`, atomic validation, pure-CPU frustum culling + `sortOrder` packing, lazy GPU target/pipeline/grid/SSBO allocation, `0 B` when unused).
   - Wire `WaterHost` into `RuntimeApplication` (`runtime_application.h`, `runtime_application.cpp`) and `frame_capture.cpp`, sharing Forward `preserveSampleableDepth` and non-overlapping `needBlendContinuation` ownership cleanly with `DecalHost`.
4. **M4 — Additive C ABI v1.15 & Managed `Atlantis.Engine` `IWaterView` (`Spec 0281 R4–R5`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `14u`, add `AtlantisWaterSurface` and `atlantis_rt_set_water_surfaces` in `atlantis_runtime_capi.h` and `runtime_capi.cpp`.
   - Add `src/csharp/Atlantis.Engine/WaterTypes.cs`, default `IGameContext.Water` in `Interfaces.cs`, P/Invoke bindings + `NativeWaterSurface` in `Native/NativeTypes.cs` / `NativeMethods.cs` / `NativeRuntimeBridge.cs`, and zero-alloc `LiveWaterView` in `GameHost.cs`.
5. **M5 — Unit Tests, Headless Vulkan GPU Tests, Regression & Performance Verification:**
   - Add `tests/runtime/water_host_tests.cpp` and `tests/vulkan_backend/water_surface_gpu_tests.cpp`; extend `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/runtime/capi/capi_header_c11_test.c`, and `tests/csharp/Atlantis.Engine.Tests/Program.cs`.
   - Verify `check_csharp_rules.cmake`, module boundary tests, Fatal-VVL GPU tests (`VVL_HITS = 0`), existing `tests/image_regression/`, and Bistro Release `--gate` zero regression.

## Files / Modules Touched (expected)

- **Docs (Governance):**
  - `docs/specs/0281-water-surface-shoreline-foam-and-animated-ripples.md`
  - `docs/plans/0281-water-surface-shoreline-foam-and-animated-ripples.md`
  - `docs/adr/0318-water-surface-rendergraph-pass-and-capi-v1-15.md`
  - `docs/specs/README.md`
  - `AGENTS.md` (if C ABI version note is summarized; otherwise omit if untouched)
- **Shaders:**
  - `shaders/water_surface/water_surface.slang` (new)
  - `shaders/CMakeLists.txt`
- **Atlantis Renderer:**
  - `src/renderer/include/atlantis/renderer/water_surfaces.h` (new)
  - `src/renderer/src/water_surfaces.cpp` (new)
  - `src/renderer/include/atlantis/renderer/renderer.h`
  - `src/renderer/src/renderer.cpp`
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/CMakeLists.txt`
- **Atlantis Runtime & C ABI:**
  - `src/runtime/include/atlantis/runtime/water_host.h` (new)
  - `src/runtime/src/water_host.cpp` (new)
  - `src/runtime/include/atlantis/runtime/runtime_application.h`
  - `src/runtime/src/runtime_application.cpp`
  - `src/runtime/src/frame_capture.cpp`
  - `src/runtime/CMakeLists.txt`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `src/runtime/capi/src/runtime_capi.cpp`
- **Managed `Atlantis.Engine` (C#):**
  - `src/csharp/Atlantis.Engine/WaterTypes.cs` (new)
  - `src/csharp/Atlantis.Engine/Interfaces.cs`
  - `src/csharp/Atlantis.Engine/GameHost.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- **Tests:**
  - `tests/runtime/water_host_tests.cpp` (new)
  - `tests/runtime/CMakeLists.txt`
  - `tests/vulkan_backend/water_surface_gpu_tests.cpp` (new)
  - `tests/vulkan_backend/CMakeLists.txt`
  - `tests/runtime/capi/capi_header_c11_test.c`
  - `tests/runtime/capi/runtime_capi_tests.cpp`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`

## Sequencing & Dependencies

1. M1 (`water_surface.slang`) lands first so compiled SPIR-V artifacts and shader manifest entries exist before M2/M3 GPU pipeline creation.
2. M2 (`Atlantis Renderer`) depends on M1 shader binding contract and has zero Runtime dependency.
3. M3 (`WaterHost` + `RuntimeApplication` / `frame_capture.cpp`) depends on M2 `WaterSurfacesInput`.
4. M4 (C ABI v1.15 + `Atlantis.Engine`) depends on M3 `RuntimeApplication::setWaterSurfaces`.
5. M5 runs full CPU, C11, C#, Fatal-VVL Vulkan GPU, image regression, and Bistro Release gate verification.
6. Lands cleanly on `spec/0281-water-surface-shoreline-foam` and merges to `main` **before** the follow-up `MeshLodGroup` Spec (`C ABI v1.16`) branches from merged `main`.

## Verification Checklist

- [x] Unit tests (`water_host_tests`, `renderer_module_boundary_tests`, `scene_render_pipeline_tests`, `capi_header_c11_test`, `runtime_capi_tests`, `Atlantis.Engine.Tests`): all pass with `0` regressions.
- [x] C# rules gate (`check_csharp_rules.cmake`): zero violations (`sizeof(NativeWaterSurface)` quarantined inside `Native/NativeTypes.cs`).
- [x] Headless Vulkan GPU tests (`water_surface_gpu_tests` + existing `projected_decal_gpu_tests`): depth absorption + shoreline foam + occlusion + animated ripple determinism + submerged decal under water + above-water transparent composite over water + zero-water identity on both Forward and Deferred.
- [x] Vulkan Validation Layers clean (`ATLANTIS_VULKAN_VALIDATION_FATAL=1`, `VVL_HITS = 0`).
- [x] Existing `tests/image_regression/` goldens pass unchanged.
- [ ] Release Bistro performance gate (`--gate --applies`, `--gate --json`): `--gate --applies` selects frame path (`applies: true`); `--gate --json` refused by host >10% ambient desktop CPU idle check (`exit 3`, needs clean-host run prior to merge).

## Rollback Plan

Revert the PR commit on `main`. Because C ABI v1.15 is strictly additive, `FrameRenderParams::waterSurfaces` defaults to `nullptr`, `IGameContext.Water` is a non-breaking default property, and no `.ascene`/`.amat` asset formats or existing shaders are modified, reverting cleanly restores the v1.14 baseline with zero data migration.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
