# Plan 0365: Analytic Area Light Occlusion & Soft Shadows Across Surface Cache, Volumetric Fog, and Deferred Resolve (Wave 19)

- **Spec:** [Spec 0365](../specs/0365-analytic-area-light-occlusion-and-soft-shadows.md)
- **ADR:** [ADR 0398](../adr/0398-zero-vram-area-light-occlusion-bom-dda-and-screen-penumbra.md)
- **Status:** Approved
- **Author:** AI Agent (Wave 19 proposal)
- **Joint Human Review:** Maintainer joint sign-off on Spec 0365 + ADR 0398 + Plan 0365 (2027-01-01), authorizing implementation through verification and PR

## Objective

Implement Spec 0365 / ADR 0398 (R1–R3): add read-only `bomWords` BOM-DDA Area Light occlusion to `light_surfaces.comp.slang` (Near & Far, Desktop & Android) and `volumetric_fog_inject.comp.slang`, add 4-tap stratified screen-space Area Light soft shadows to `deferred_opaque_probe/resolve.slang`, and verify zero VRAM/shader/ABI/Bistro regressions under Fatal VVL.

## Milestones / Task Breakdown

1. **M1 — Renderer Binding & RenderGraph Synchronization Plumbing (R1–R2):**
   - `src/renderer/src/diffuse_gi.cpp`: extend `lightBindings` from `7` to `8` (`binding 7 = StorageBuffer` for `bomWords`).
   - `src/renderer/include/atlantis/renderer/volumetric_fog.h` & `src/renderer/src/volumetric_fog.cpp`: add `kVolFogFlagHasBom = 1U << 5`, extend `injectBindings` from `8` to `9` (`binding 8 = StorageBuffer`), and add defaulted `bool hasBom = false` parameter on `VolumetricFogResources::prepareFrame()` setting `kVolFogFlagHasBom`.
   - `src/renderer/src/scene_render_pipeline.cpp`: compute `hasBom` (`activePw && activePw->useSurfaceCache && activePw->bomUploaded`) in `prepareLiveView()` and forward to `view.volumetricFog.prepareFrame()`.
   - `src/renderer/src/renderer.cpp`: add RenderGraph `ComputeShaderRead` dependencies on `*bomRes` (`light_surfaces`), `*farBomRes` (`far_light_surfaces`), and `*pwBomRes` (`volumetric_fog_inject`) whenever present, and bind `input.bomBuffer` / `*f.bomBuffer` / `(activeProbeWorldGi && activeProbeWorldGi->useSurfaceCache ? activeProbeWorldGi->bomBuffer : vf.dummyWorldSlotBuffer)`.

2. **M2 — Slang Shaders: Shared BOM-DDA Helper, Surface Cache, Volumetric Fog & Deferred Resolve (R1–R3):**
   - `shaders/diffuse_gi/roma_trace.slang`: add compact `traceAreaLightBomShadow()` helper (`traceBomDdaBounded(..., 48u)`).
   - `shaders/diffuse_gi/light_surfaces.comp.slang`: declare `[[vk::binding(7, 0)]] StructuredBuffer<uint> bomWords;`, include `roma_trace.slang`, and multiply step 2b `AffectDirect | AffectGi` Area Light irradiance by deterministic 2-tap stratified BOM-DDA visibility.
   - `shaders/volumetric_fog/volumetric_fog_common.slang` & `shaders/volumetric_fog/volumetric_fog_inject.comp.slang`: add `kVolFogFlagHasBom`, declare `[[vk::binding(8, 0)]] StructuredBuffer<uint> bomWords;`, include `../diffuse_gi/roma_trace.slang`, and attenuate step 3 Area Light froxel scattering by 1-tap BOM-DDA visibility (temporal IGN-jittered when `temporalBlend > 0`, card center when `0`).
   - `shaders/deferred_opaque_probe/resolve.slang`: add `evaluateAreaLightScreenShadow()` (`4` stratified quadrants × `12` IGN-jittered depth steps with adaptive ray-travel thickness `0.16..2.2 m`) and multiply `evaluateAreaLightDirectPbr()` by soft visibility.

3. **M3 — CPU & Fatal-VVL GPU Verification Tests:**
   - `tests/renderer/diffuse_gi_tests.cpp`: add unit tests for `kVolFogFlagHasBom` flag packing, stratified Area Light rectangle sampling bounds, and adaptive screen-shadow thickness invariants.
   - `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`: add Fatal-VVL GPU test verifying direct-light screen-space soft shadow attenuation behind an opaque baffle and Surface Cache BOM-DDA bounce occlusion under an `AffectDirect | AffectGi` Area Light (while preserving all existing Section 10/11/12 assertions).
   - `tests/vulkan_backend/foliage_vfx_fog_gi_gpu_tests.cpp`: add Fatal-VVL GPU test verifying Area Light volumetric beam occlusion behind an opaque wall/baffle with `kVolFogFlagHasBom` enabled and `0` VVL errors.

4. **M4 — Build, Regression Gate, Hardware Benchmark & Visual Check:**
   - Build Release targets (`build` & `build-prof`) and verify SPIR-V compilation clean.
   - Run `atlantis_renderer_tests`, `atlantis_shader_system_tests` (`67/279/21` Desktop, `89/3` Android), `atlantis_vulkan_backend_gpu_tests "[surfel],[gi_baseline],[diffuse_gi],[specular_gi],[volumetric_fog],[foliage_vfx_fog_gi]"`, and `tools/perf/run_gi_regression.py --mode full` (`6/6 PASS`).
   - Run `atlantis_runtime --gate --applies` and capture Cornell C2 (Area Direct+GI), Cornell Area-Light Volumetric Fog, Cornell C3, and Bistro Exterior/Interior to visually verify soft penumbra shadows, occluded volumetric shafts, and zero regressions.

## Files / Modules Touched (expected)

- `src/renderer/src/diffuse_gi.cpp`
- `src/renderer/include/atlantis/renderer/volumetric_fog.h`
- `src/renderer/src/volumetric_fog.cpp`
- `src/renderer/src/scene_render_pipeline.cpp`
- `src/renderer/src/renderer.cpp`
- `shaders/diffuse_gi/roma_trace.slang`
- `shaders/diffuse_gi/light_surfaces.comp.slang`
- `shaders/volumetric_fog/volumetric_fog_common.slang`
- `shaders/volumetric_fog/volumetric_fog_inject.comp.slang`
- `shaders/deferred_opaque_probe/resolve.slang`
- `tests/renderer/diffuse_gi_tests.cpp`
- `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`
- `tests/vulkan_backend/foliage_vfx_fog_gi_gpu_tests.cpp`
- `docs/specs/0365-analytic-area-light-occlusion-and-soft-shadows.md` *(status update upon approval)*
- `docs/adr/0398-zero-vram-area-light-occlusion-bom-dda-and-screen-penumbra.md` *(status update upon approval)*
- `docs/plans/0365-analytic-area-light-occlusion-and-soft-shadows.md` *(status update upon approval)*
- `docs/specs/README.md` & `docs/adr/README.md` *(index updates upon approval)*

## Sequencing & Dependencies

- Prerequisite: Wave 18 ([Spec 0363](../specs/0363-pure-gi-emissive-card-nee.md) / PR #806) and PR #808 — already merged on `main` (`31d131fa`).
- Order: Maintainer joint sign-off on Spec 0365 + ADR 0398 + Plan 0365 → M1 → M2 → M3 → M4 → PR → Human merge.

## Verification Checklist

- [x] Unit tests: `atlantis_renderer_tests` (6,148 assertions in 84 cases) and `atlantis_shader_system_tests` (2,932 assertions in 53 cases; `67/279/21` Desktop, `89/3` Android) pass.
- [x] Headless GPU tests: `atlantis_vulkan_backend_gpu_tests "[surfel],[gi_baseline],[diffuse_gi],[specular_gi],[foliage_vfx_fog_gi]"` pass (532,580 assertions in 11 cases, Fatal VVL `0` errors).
- [x] Hardware regression: `tools/perf/run_gi_regression.py --mode full` passes (`6/6 PASS`, `+0 B` VRAM: Diffuse `19,519,232 B`, Specular `31,327,488 B`, `upload_bytes p50 = 0.0`, Bistro `gpu_span_ms p50 = 9.083 ms <= 9.234 ms`).
- [x] Visual check: Cornell C2 shows smooth variable-width soft penumbra direct shadows behind boxes/spheres (`TallBox shadow zone 0.303 -> 0.228`, `GreenWall HP95 = 0.0078`), Surface Cache blocks behind-partition GI leaks (`shadowedLeftGi < litRightGi * 0.35`), Area Light Volumetric Fog beams stop cleanly at solid occluders (`baffleLeft < openLeft * 0.35`), and Cornell C3 (`HP95 = 0.0078`) / Bistro show zero regression.
- [x] Performance gate: `atlantis_runtime --gate --applies` checked and documented in PR.
- [ ] CI: Linux Headless CI green on PR.

## Rollback Plan

Revert the single Wave 19 commit/PR cleanly (`git revert <sha>`); Wave 18 and PR #808 remain intact with zero schema, ABI, asset, or layout migration to unwind.

## Definition of Done

Standard [docs/process/definition-of-done.md](../process/definition-of-done.md); no deltas.
