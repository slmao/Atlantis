# Plan 0336: Foliage Double-Sided Transmission, VFX Particles & Height Fog WorldProbe GI (Wave 14B)

- **Status:** Approved
- **Spec:** [Spec 0336](../specs/0336-foliage-vfx-and-fog-worldprobe-gi.md)
- **ADR:** [ADR 0370](../adr/0370-foliage-gbuffer-class-volumetric-fog-and-vfx-probe-gi.md)
- **Branch:** `spec/0336-foliage-vfx-and-fog-worldprobe-gi`

## File List (Hard Scope Ceiling)

- **Shaders & Manifest:**
  - `shaders/deferred_opaque_probe/records.slang` — `isDeferredFoliageClass()` / `baseDeferredMaterialClass()` helpers.
  - `shaders/deferred_opaque_probe/resolve.slang` — foliage `-N` back-face `WorldProbe` transmission (`#if PROBE_DIFFUSE_GI`) + height fog GI (`evaluateWorldProbeFogColor`).
  - `shaders/diffuse_gi/roma_common.slang` — `evaluateWorldProbeVolumetricDualCascade()` and `evaluateWorldProbeFogColor()`.
  - `shaders/diffuse_gi/surfel_spawn.comp.slang`, `screen_probe_update.comp.slang`, `specular_gi_trace.comp.slang`, `specular_gi_compose.slang` — normalize `payload.a` via `baseDeferredMaterialClass()`.
  - `shaders/screen_space_diffuse_gi/ssgi_deferred_inputs.slang`, `ssgi_compose.slang` — normalize `payload.a` via `baseDeferredMaterialClass()`.
  - `shaders/water_surface/water_surface.slang` — apply `evaluateWorldProbeFogColor()` under `ATLANTIS_WATER_GI && kWaterFlagProbeGi`.
  - `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`, `shaders/pbr_direct_lit/pbr_direct_lit.slang`, `shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang` — apply `evaluateWorldProbeFogColor()` under `ATLANTIS_TRANSPARENT_GI`.
  - `shaders/vfx_common/vfx_lighting.slang` — `#ifdef ATLANTIS_VFX_GI` `WorldProbe` ambient (volumetric wrap for sprites/ribbons, directional for 3D meshes) + `evaluateWorldProbeFogColor()`.
  - `shaders/vfx_particle/vfx_particle.slang`, `shaders/vfx_particle_soft/vfx_particle_soft.slang`, `shaders/vfx_ribbon/vfx_ribbon.slang`, `shaders/vfx_ribbon_soft/vfx_ribbon_soft.slang`, `shaders/vfx_mesh/vfx_mesh.slang`, `shaders/vfx_gpu/vfx_gpu_particle.slang` — include `roma_common.slang` & bind `b10/b11` under `#ifdef ATLANTIS_VFX_GI`.
  - `shaders/CMakeLists.txt` — declare 6 fragment-only `windows_deferred runtime` variants (`deferred/vfx_*_gi`).
- **Renderer (`src/renderer/`):**
  - `src/renderer/src/deferred_frame.cpp` — map `mirrorBackfaceNormal` to `materialClass` `5/6/7` in opaque single & batch recorders.
  - `src/renderer/include/atlantis/renderer/vfx_particles.h` & `src/renderer/src/vfx_particles.cpp` — optional `giPipeline` fields on VFX structs + optional `giProbeParams`/`giProbeSlots` bindings on VFX record functions.
  - `src/renderer/src/renderer.cpp` — `FragmentStorageRead` edges on `*pwCurrProbeRes` for `DeferredBlend`, `vfx_soft_particles`, `vfx_gpu_particles`; pass `probeWorldGi` buffers to VFX recorders.
- **Runtime (`src/runtime/`):**
  - `src/runtime/include/atlantis/runtime/vfx_host.h` & `src/runtime/src/vfx_host.cpp` — `setGiFragmentPaths()`, lazy GI pipeline pools gated by `prepareForFrame(..., bool enableProbeGi = false)`.
  - `src/runtime/src/runtime_application.cpp` — resolve & pass 6 `deferred/vfx_*_gi` fragment SPIR-V paths; pass `enableProbeGi` from `prepared.deferred && prepared.deferred->probeWorldGi`.
  - `src/runtime/src/frame_capture.cpp` — pass `enableProbeGi` at Deferred GI capture sites and register `giPipeline` pointers in `captureLook` descriptor tracking.
- **Tests (`tests/`):**
  - `tests/shader_system/shader_manifest_tests.cpp` — update total graphics ceiling `258 -> 264`, assert all 6 `deferred/vfx_*_gi` entries (`VS <= 64`, `CS <= 18`, Android `65/0`).
  - `tests/vulkan_backend/foliage_vfx_fog_gi_gpu_tests.cpp` & `tests/vulkan_backend/CMakeLists.txt` — GPU + Fatal-VVL verification for foliage back-face transmission & furnace, height fog indoor color bleed & sky-leak suppression, and VFX sprite/soft/ribbon/mesh/GPU-particle GI.

## Ordered Execution Steps

1. **Shared Shader Helpers & Foliage Class Encoding (R1 + R2 core):**
   - Add `isDeferredFoliageClass` / `baseDeferredMaterialClass` in `records.slang`; normalize all 7 `payload.a` consumers.
   - Add `evaluateWorldProbeVolumetricDualCascade` & `evaluateWorldProbeFogColor` in `roma_common.slang`.
   - Wire foliage `-N` back-face transmission + fog GI in `resolve.slang`; encode `materialClass` `5/6/7` in `deferred_frame.cpp`.
   - Wire `evaluateWorldProbeFogColor` into `water_surface.slang` and the 4 `pbr_*` transparent GI shaders.
2. **VFX WorldProbe GI Shaders & Manifest (R3 shaders):**
   - Guard `roma_common.slang` + `b10/b11` bindings under `#ifdef ATLANTIS_VFX_GI` across the 6 VFX shaders and `vfx_lighting.slang`.
   - Declare the 6 fragment-only `deferred/vfx_*_gi` variants in `shaders/CMakeLists.txt`; update `shader_manifest_tests.cpp`.
3. **Renderer & Runtime VFX GI Integration (R3 C++):**
   - Extend `vfx_particles.h` / `vfx_particles.cpp` with optional `giPipeline` and `b10/b11` bindings.
   - Update `renderer.cpp` RenderGraph `FragmentStorageRead` edges (`DeferredBlend`, `vfx_soft_particles`, `vfx_gpu_particles`) and pass `probeWorldGi` buffers.
   - Extend `VfxHost`, `RuntimeApplication`, and `frame_capture.cpp` for lazy GI pipeline pools and capture parity.
4. **Tests & Full Verification (R4):**
   - Add `tests/vulkan_backend/foliage_vfx_fog_gi_gpu_tests.cpp` covering R1–R3 (incl. Legacy parity & furnace).
   - Run full Release/Debug/Android/SPIR-V/Bistro gates.

## Verification Checklist

- [ ] `shader_system` tests pass (`uniqueVS <= 64`, `totalGfx <= 264`, `uniqueCS <= 18`, Android `65/0`, all 6 `deferred/vfx_*_gi` entries present).
- [ ] SPIR-V 1.0 purity audit (`spirv-val --target-env vulkan1.0`, `OpCapability Shader` only) passes on all modified and new SPIR-Vs.
- [ ] `renderer` and `runtime/capi` CTest suites pass.
- [ ] `vulkan_backend -L gpu` passes (including new `foliage_vfx_fog_gi_gpu_tests` covering R1 foliage transmission + furnace, R2 fog indoor bounce + sky-leak suppression, R3 VFX sprite/soft/ribbon/mesh/GPU GI + Legacy parity).
- [ ] `image_regression -L gpu` passes `168/168` bit-identically.
- [ ] Debug Fatal-VVL passes with `0` validation errors on `foliage_vfx_fog_gi_gpu_tests`, `water_transparent_gi`, `surfel_gi`, `specular_gi`, and `runtime_capi`.
- [ ] Android `arm64-v8a` Clang `-Werror` build passes cleanly with zero manifest changes (`65/0`).
- [ ] Bistro `1920×1080` `build-prof` (`ProbeSurfel + SpecHybrid` & `ProbeSurfel + SpecOff`) `gpu_span p50` delta `<= +0.10 ms`.
