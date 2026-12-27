# Plan 0335: Realistic Water — Ripple Normals, Flowmap, Planar Reflection & Shore Wetness

- **Spec:** [Spec 0335](../specs/0335-water-normal-flowmap-planar-reflection-and-wetness.md) | **Status:** Approved (slmao, 2026-12-27; renumbered from 0332/0366 on merge with `main`) | **Author:** slmao

## Objective

Ship Spec 0335 (mipmapped ripple normals + flowmap + caustics, water-only planar reflection, `DeferredResolve` shore wetness, C ABI `v1.27` + C# SDK) with clean VVL, unit/GPU/golden tests, and Tidefront V0.10 RenderDoc verification.

## Milestones

1. **Shaders (`shaders/` — R1, R3, R5):** Update `water_surface.slang` (6 samplers, `240 B` record, `96 B` push, dual-layer/flowmap normals, planar composite, caustics), `deferred_opaque_probe/resolve.slang` (`128 B` push, shore wetness), and `shaders/CMakeLists.txt`.
2. **Renderer (`src/renderer/` — R1, R4, R5):** Update `water_surfaces.{h,cpp}`, `deferred_frame.h`, nullable `PlanarReflectionInput::receiverPipeline`, `WaterPlanarRequest` + LOD/above-water/budget culling in `view_effects.cpp` / `scene_render_pipeline.{h,cpp}`, and `renderer.cpp` RenderGraph edges.
3. **Runtime (`src/runtime/` — R2, R4, R5):** Extend `WaterHost` (texture handles + mip upload, built-in 256×256 ripple map, batch pipeline pool, `primaryPlanarRequest`, `primaryWetnessState`) and wire into `RuntimeApplication`.
4. **C ABI `v1.27` & C# SDK (`src/runtime/capi/`, `src/csharp/Atlantis.Engine/` — R6):** Add `AtlantisWaterSurfaceV3` + texture hooks, bump minor to `27`, update `WaterTypes.cs` / `NativeBridge.cs` / `GameHost.cs`.
5. **Verification & Tidefront Check:** Run unit, fatal-VVL GPU, 169 golden, and C# SDK tests; reinstall Windows SDK and verify Tidefront V0.10 VVL, RenderDoc, and visual screenshots.

## Files Touched (expected)

- `shaders/{water_surface/water_surface.slang,deferred_opaque_probe/resolve.slang,CMakeLists.txt}`
- `src/renderer/include/atlantis/renderer/{water_surfaces.h,deferred_frame.h,renderer.h,scene_render_pipeline.h}`
- `src/renderer/src/{water_surfaces.cpp,renderer.cpp,scene_render_pipeline.cpp,view_effects.cpp}`
- `src/runtime/include/atlantis/runtime/{water_host.h,runtime_application.h}` & `src/runtime/src/{water_host.cpp,runtime_application.cpp}`
- `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}`
- `src/csharp/Atlantis.Engine/{WaterTypes.cs,NativeBridge.cs,GameHost.cs}`
- `tests/runtime/water_host_tests.cpp`, `tests/vulkan_backend/water_surface_gpu_tests.cpp`, `tests/renderer/`

## Sequencing & Dependencies

M1 → M2 → M3 → M4 → M5 (shader layouts → Renderer wiring → Runtime host → C ABI/C# → verification).

## Verification Checklist

- [ ] `spirv-val` clean for `water_surface`, `deferred/water_surface_gi`, and `deferred_opaque_probe/resolve` variants.
- [ ] Unit tests: struct layouts, `WaterHost` texture lifecycle/batching/validation/planar+wetness selection.
- [ ] Fatal-VVL GPU tests: normal/flowmap, Deferred water planar reflection, shoreline wetness, legacy `v1.15`/`v1.25` parity.
- [ ] All 169 `atlantis_image_regression_gpu_tests` unchanged; `Atlantis.Engine` C# tests pass.
- [ ] Live Tidefront V0.10 VVL (`0` errors) + RenderDoc + visual check.

## Rollback & DoD

Revert commit(s) cleanly (`v1.15`/`v1.25` unchanged, new fields default `0.0`). Follows [definition-of-done.md](../process/definition-of-done.md).
