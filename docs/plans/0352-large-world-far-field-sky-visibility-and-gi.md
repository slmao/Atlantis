# Plan 0352: Large-World Far-Field Sky Visibility & Long-Range Terrain/Foliage GI (Wave 16C)

- **Status:** Approved
- **Spec:** [Spec 0352](../specs/0352-large-world-far-field-sky-visibility-and-gi.md)
- **ADR:** [ADR 0386](../adr/0386-packed-far-field-dual-layer-horizon-sky-visibility-and-macro-bounce.md)
- **Joint Human Review:** Approved (owner, 2026-12-29; joint sign-off authorizing implementation through verification and review-ready PR)
- **Branch:** `spec/0352-large-world-far-field-sky-visibility-and-gi`

## Ordered Task Breakdown

### Task 1 — GPU Data Layouts, Budget Math & Host Packing (`src/renderer/`)
- **Files:**
  - `src/renderer/include/atlantis/renderer/diffuse_gi.h` (bump `kProbeParamsBufferSlots` `8 -> 9`; add `kWorldProbeFlagHasFarField = 1U << 4`, `FarFieldSkyGiHeaderGpu` 192 B, `FarFieldSkyGiData`, `SceneSurfaceCacheUpload::farField`, `farFieldSlotCount` on `estimateProbeWorldBudgetBytes` & `ProbeWorldGiResources::prepare`, `writeFarFieldParams()`)
  - `src/renderer/src/diffuse_gi.cpp` (allocate tail slots in `probeBuffers[0/1]`, pack/upload `FarFieldSkyGiData` to both ping-pong buffers in `uploadSceneSurfaceCache()`, write slot `[8]` in `writeFarFieldParams()`, stamp `kWorldProbeFlagHasFarField` flag when active)
  - `src/renderer/src/deferred_frame.cpp` & `src/renderer/src/scene_render_pipeline.cpp` (pass `farFieldSlotCount` into `ProbeWorldGiResources::prepare()` for Deferred & Forward `ProbeWorld`, detect slot-count changes on scene switch, call `writeFarFieldParams()` with frame sun/sky lighting)

### Task 2 — CPU Dual-Layer Far-Field Rasterizer, 8-Azimuth Horizon March & Async Recenter (`src/runtime/`)
- **Files:**
  - `src/runtime/include/atlantis/runtime/scene_load.h` (add `bool doubleSided = false` to `StaticVoxelInstance`)
  - `src/runtime/src/diffuse_gi_voxelizer.h` & `src/runtime/src/diffuse_gi_voxelizer.cpp` (add `doubleSided` to `VoxelMeshInstance`, implement `buildFarFieldSkyGi()` dual-layer `[groundY, roofTopY]` + `roofCoverage` + `canopyDensity` + linear `albedoRgb8` + 8-azimuth horizon march + `V_sky_open` / `V_sky_under`; auto-build in `buildSceneSurfaceCacheUpload()` for scenes `> 12 x 8 x 12 m` at `128x128` Desktop / `64x64` Mobile)
  - `src/runtime/src/diffuse_gi_scroller.h`, `src/runtime/src/diffuse_gi_scroller.cpp`, `src/runtime/src/runtime_application.cpp` (preserve `farField` across Near/Far async scroll merges; asynchronously recenter `farField` when world span `> 512 m` and camera travels `> 64 m`)

### Task 3 — Unified Far-Field Shader Evaluation & 5-Consumer Wiring (`shaders/`)
- **Files:**
  - `shaders/diffuse_gi/roma_common.slang` (add `kWorldProbeFlagHasFarField`, `FarFieldSkyGiHeader`, `FarFieldSkyGiSample`, `loadFarFieldHeader()`, `loadFarFieldCell()`, `evaluateFarFieldSkyGi()`, `evaluateFarFieldRayEscape()`; wire Far-Field reflection horizon occlusion into `evaluateWorldProbeDualCascadeReflection()`)
  - `shaders/deferred_opaque_probe/resolve.slang` (evaluate `evaluateFarFieldSkyGi()` inside cold branch `receivesGi && totalGiWeight < 0.999` to occlude fallback diffuse/specular sky IBL, add sun-lit macro terrain bounce, and drive distant foliage canopy occlusion + warm back-scatter)
  - `shaders/pbr_ibl/pbr_ibl.slang` & `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang` (apply `evaluateFarFieldSkyGi()` under `ATLANTIS_TRANSPARENT_GI` when `worldDiff.a < 0.999` for Forward `ProbeWorld` Low/Mobile and transparent PBR)
  - `shaders/diffuse_gi/world_probe_update.comp.slang` (route Far-cascade `slotOffset > 0` `kTraceEscape` rays through `evaluateFarFieldRayEscape()` for both radiance and `gRaySkyEscape`)
  - `shaders/volumetric_fog/volumetric_fog_inject.comp.slang` (modulate fallback `skyAmbIrr` with Far-Field `skyVis` and `macroBounceIrr` beyond `+/-32 m`)
  - `shaders/diffuse_gi/specular_gi_trace.comp.slang` (apply `evaluateFarFieldRayEscape()` to sky-escaping glossy rays beyond `+/-32 m`)

### Task 4 — CPU, GPU Fatal-VVL, Open-World Leak, Android & Bistro Verification (`tests/`)
- **Files:**
  - `tests/renderer/diffuse_gi_tests.cpp` (update `kProbeParamsBufferSlots = 9` budget delta `+192 B`; test `FarFieldSkyGiHeaderGpu` 192 B layout, `packedSlotCount`, Desktop `< 26 MiB` & Mobile `< 3.0 MiB` budgets)
  - `tests/runtime/diffuse_gi_voxelizer_tests.cpp` (synthetic open-plateau / deep-canyon / closed-cave-overhang / porous-forest-canopy / directional-azimuth / small-scene-skip unit tests for `buildFarFieldSkyGi()`)
  - `tests/runtime/capi/runtime_capi_tests.cpp` (live headless GPU `[spec0352]` tests on `160 m x 160 m` open-world scene: Deferred High `ProbeSurfel` & Forward Low `ProbeWorld` sky-leak elimination at `48 m` cave/canyon vs open plateau, warm wall bounce, and distant foliage canopy occlusion under Debug `ATLANTIS_VVL_FATAL=1`)

## Verification Checklist

- [ ] `atlantis_shader_system_tests` (`VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3` unchanged, SPIR-V `spirv-val` clean) — R4
- [ ] `atlantis_renderer_tests` (`[diffuse_gi]`) & `atlantis_runtime_tests` (`[diffuse_gi_voxelizer]`) — R1, R2
- [ ] `tests/runtime/capi` (Release & Debug `ATLANTIS_VVL_FATAL=1`, `0` VVL errors, `[spec0352]` Deferred High & Forward Low open-world `48 m` leak tests) — R3, R4
- [ ] `tests/vulkan_backend -L gpu` & `tests/image_regression` (`0` golden regressions) — R4
- [ ] `build-android` (`arm64-v8a` Clang `-Wall -Wextra -Werror`, `0` warnings / `0` errors) — R4
- [ ] Bistro `1920x1080` Deferred High (`build-prof`): `gpu_span_ms p50` delta `<= +0.15 ms`, GI VRAM `<= 20.0 MiB`, `upload_bytes = 0` — R4
- [ ] GitHub Actions Linux Headless CI (`5/5` green) — R4
