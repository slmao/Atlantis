# Spec 0352: Large-World Far-Field Sky Visibility & Long-Range Terrain/Foliage GI (Wave 16C)

- **Status:** Approved
- **Date:** 2026-12-29
- **Author:** AI Agent
- **Joint Human Review:** Approved (owner, 2026-12-29; joint Spec 0352 + ADR 0386 + Plan 0352 sign-off authorizing implementation through verification and review-ready PR)
- **Related:** [ADR 0386](../adr/0386-packed-far-field-dual-layer-horizon-sky-visibility-and-macro-bounce.md), [Plan 0352](../plans/0352-large-world-far-field-sky-visibility-and-gi.md), [Spec 0260](0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md), [Spec 0284](0284-far-field-second-gi-cascade.md), [Spec 0309](0309-hybrid-specular-gi.md), [Spec 0336](0336-foliage-vfx-and-fog-worldprobe-gi.md), [Spec 0338](0338-gi-quality-tiers.md), [Spec 0341](0341-gpu-instanced-foliage-scatter.md), [Spec 0345](0345-android-lightweight-probe-world-gi.md), [Spec 0349](0349-froxel-volumetric-fog-and-light-beams.md)

## Problem

Atlantis's `WorldProbe` GI covers `16 x 8 x 16 m` (Near) and `64 x 32 x 64 m` (Far, `+/-32 m`) on Desktop Medium/High, and only `12 x 6 x 12 m` (`+/-6 m`, Near-only) on Mobile/Forward Low ([Spec 0345](0345-android-lightweight-probe-world-gi.md)). In large open worlds spanning `64 m .. 512 m+`, four leak and quality defects appear beyond `24 m` (and beyond `6 m` on Low):

1. **Unoccluded Sky-IBL Leak & Boundary Halo (`>24 m`):** Once `WorldProbe` `domainFade` drops toward `0`, `resolve.slang` and Forward `pbr_ibl` fall back to `100%` raw `camera.irradianceSh` and unoccluded `environmentSampler` specular IBL — causing distant canyons, cave mouths, overhangs, building interiors, and dense forest floors to glow with raw sky light and creating a scrolling bright halo at the Far cascade edge.
2. **Far-Cascade Escape Leak (`20..32 m`):** In `world_probe_update.comp.slang`, rays escaping the `+/-32 m` Far BOM unconditionally sample raw `skyEnvCube`, leaking sky light through distant ridges, buildings, or forest walls standing just outside `32 m`.
3. **Distant Terrain & Foliage Flatness (`>24 m`):** Distant terrain (`deferred/terrain_splat`, `deferred/terrain_splat_array`) loses macro horizon occlusion and sun-lit ground bounce; distant foliage (`foliage_scatter` Deferred class `6.0` and double-sided tree meshes) loses canopy self-occlusion and warm back-scatter once `evaluateWorldProbeBackfaceFast()` exits the Far cascade.
4. **Distant Volumetric Fog & Specular Reflections (`32..256 m`):** Froxel fog ([Spec 0349](0349-froxel-volumetric-fog-and-light-beams.md)) and glossy specular fallback beyond `+/-32 m` fall back to unoccluded sky ambient/cubemap inside shadowed valleys, caves, and forests.

## Goals

1. **Dual-Layer Macro Sky-Visibility & Bounce Field (`FarFieldSkyGi`):** Build a compact 2D world-space field (`128 x 128` Desktop, `64 x 64` Mobile/Low) covering `[64 m, 512 m]` XZ span with dual-layer elevation (`groundY`, `roofTopY`), overhead coverage (`roofCoverage`, `canopyDensity`), linear macro albedo, analytical 8-azimuth hemispherical sky visibility, under-roof/under-canopy sky visibility, and 8-direction quantized horizon elevations.
2. **Zero New Descriptor Bindings, Shaders, or RHI Changes:** Pack `FarFieldSkyGi` cells into the tail of `probeBuffers[0/1]` (`32 x 16 B` cells per `576 B` `WorldProbeSlot`) and its `192 B` header into `paramsBuffer[8]` (`kProbeParamsBufferSlots = 9`), gated by `kWorldProbeFlagHasFarField = 1u << 4`. Preserves Vulkan 1.0 `maxPerStageDescriptorStorageBuffers = 4` on `resolve.slang`, `+0` shader variants (`VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3`), and zero RHI/Vulkan/RenderGraph changes.
3. **Unified Leak Elimination Across All 5 Consumers:** Couple `FarFieldSkyGi` seamlessly into:
   - Deferred resolve (`resolve.slang`, cold branch `totalGiWeight < 0.999` covering distant terrain, cliffs, architecture, caves/overhangs, and distant foliage canopy self-occlusion + warm back-scatter).
   - Forward `ProbeWorld` & Transparent PBR (`pbr_ibl.slang`, `pbr_ibl_normal_map.slang` under `ATLANTIS_TRANSPARENT_GI`) — extending Mobile/Low GI sky occlusion and bounce from `6 m` to `256..512 m`.
   - Far Cascade ray-escape continuation (`world_probe_update.comp.slang` when `slotOffset > 0`) — replacing raw sky escape with macro horizon bounce and accurate `gRaySkyEscape`.
   - Distant Froxel Volumetric Fog (`volumetric_fog_inject.comp.slang`) and Specular GI / reflection fallback (`specular_gi_trace.comp.slang`, `evaluateWorldProbeDualCascadeReflection`).
4. **Zero Overhead on Small Scenes & Strict Budgets:** Small scenes (`<= 12 x 8 x 12 m`, e.g. Cornell Box) allocate `0` Far-Field slots (`0 B` VRAM, bit-exact unchanged). Large scenes stay well under `kDeferredGiBudget` (`+0.5625 MiB` Desktop -> `~19.5 MiB <= 26 MiB`; `+0.141 MiB` Mobile -> `~2.96 MiB < 3.0 MiB`) and add `<= +0.15 ms` on Bistro `1920x1080` Deferred High.

## Non-Goals

- Adding a third 3D ROMA-2Z voxel cascade or ray-traced hardware acceleration structures.
- Changing C ABI version (`v1.36.0` unchanged; Wave 16D owns GI debug/telemetry C ABI extensions) or `.scene.txt`/`.ascene` asset schemas.
- Modifying Legacy (`DiffuseGiMode::Legacy` / `GiQualityTier::Off`) rendering or golden baselines.
- Adding new Forward-only terrain/foliage shader permutations outside existing `ATLANTIS_TRANSPARENT_GI` / Deferred paths.

## Requirements

### R1 — CPU Dual-Layer Far-Field Builder & Async Open-World Recentering (`src/runtime/`)

- Add `FarFieldSkyGiData` (`dimX`, `dimZ`, `boundsMinXZ`, `boundsMaxXZ`, `minY`, `maxY`, `sceneGeneration`, `uploadRevision`, `std::vector<std::array<std::uint32_t, 4>> cells`) and `std::shared_ptr<FarFieldSkyGiData> farField` on `SceneSurfaceCacheUpload`.
- Add `bool doubleSided = false` to `VoxelMeshInstance` and `StaticVoxelInstance` (populated from `MaterialAssetData::doubleSided`) so double-sided vegetation/tree meshes classify as porous foliage canopy rather than opaque rock ceiling.
- Implement `buildFarFieldSkyGi()` in `diffuse_gi_voxelizer.{h,cpp}`:
  - Grid size: `128 x 128` (`512` packed slots) for Desktop (`!mobilePreset`), `64 x 64` (`128` packed slots) for Mobile/Low (`mobilePreset`).
  - World XZ fit: scene bounds padded by 1 cell, clamped to `[64 m, 512 m]` span; if scene span `> 512 m`, center a `512 m x 512 m` window on camera focus (snapped to cell size) and rebuild asynchronously in `AsyncDiffuseGiScroller` alongside Far scroll when focus moves `> 64 m` from window center.
  - Skip automatically (`farField == nullptr`) on small scenes (`span <= 12 x 8 x 12 m`) unless explicitly requested.
  - Per-cell dual-layer rasterization of opaque/alpha-cutout triangles:
    - `groundY`: lowest upward-facing (`ny > 0.25`) surface Y (fallback: min surface Y).
    - `roofTopY`: highest solid surface Y in cell.
    - `roofCoverage` (`[0, 1]`): overhead occluder coverage above `groundY + 1.2 m` (downward-facing solid ceiling `~1.0`, porous double-sided canopy `~0.60`, open ground `0.0`).
    - `canopyDensity` (`[0, 1]`): area fraction from double-sided/foliage triangles.
    - Area-weighted linear diffuse `albedoRgb8`.
    - Optional folding of active `FoliageFieldConfig` macro ground-canopy density & albedo when present.
  - 8-azimuth horizon march (`k = 0..7` every `45 deg`, radius `R = 24` cells):
    - `sinTheta_k = max_{r=1..R} clamp((roofTopY(c + r*d_k) - (groundY(c) + 0.5)) / sqrt((r*step)^2 + dy^2), 0, 1)`, packed into 8 x 4-bit nibbles (`word 3`).
    - Exact analytical cosine-weighted open-ground sky visibility: `V_sky_open = (1/8) * sum_k (1 - sinTheta_k^2)`.
    - Under-roof/under-canopy sky visibility `V_sky_under` accounting for `roofCoverage` and 8-azimuth lateral roof-edge opening (`sideOpen`), approaching `~0` in deep caves/interiors and `~0.35..0.5` under porous tree canopies.
  - CPU build latency target: `<= 10 ms` on scene load for `128 x 128`, `0 ms/frame` steady state.
- Preserve `farField` across Near/Far async scroll merges in `RuntimeApplication` just like `farCascade`.

### R2 — Packed GPU Layout & Host Lifecycle (`src/renderer/`)

- Bump `kProbeParamsBufferSlots` from `8U` to `9U` (`1,728 B`, `+192 B`); define `FarFieldSkyGiHeaderGpu` (`sizeof == 192`, occupying slot `[8]`) and `kWorldProbeFlagHasFarField = 1U << 4`.
- Extend `ProbeWorldGiResources::prepare(...)` and `estimateProbeWorldBudgetBytes(...)` with optional `std::uint32_t farFieldSlotCount = 0U`:
  - `probeBuffers[0/1]` append `farFieldSlotCount * sizeof(WorldProbeSlotGpu)` bytes after Near + Far slots.
  - `uploadSceneSurfaceCache()` packs `farField->cells` (`32` cells per `WorldProbeSlotGpu`: cells `0..15` in `irradiance[0..31]`, cells `16..31` in `distanceMoments[0..63]`) and uploads identically to **both** `probeBuffers[0]` and `probeBuffers[1]` (untouched by `world_probe_update` dispatch `gridDimsAndTotal.w`).
  - `writeFarFieldParams(...)` updates slot `[8]` of `paramsBuffer` (and `farParamsBuffer` when `farCascadeEnabled`) each frame with live sun direction/color/intensity, sky SH ambient irradiance, `blackSky`, and bounds/grid metadata (`0 B` heap alloc).
  - Stamp `kWorldProbeFlagHasFarField` in `surfaceCacheInfo[3]` ONLY when `farFieldUploaded` is true so legacy/dummy buffers never touch slot `[8]` or the tail of `probeSlots`.

### R3 — Unified Shader Evaluation & Consumer Integration (`shaders/`)

- Implement in `shaders/diffuse_gi/roma_common.slang` (pure Vulkan 1.0 `OpCapability Shader`):
  - `loadFarFieldHeader()`, `loadFarFieldCell()` (shift/mask indexing, zero division/modulo).
  - `evaluateFarFieldSkyGi(probeParamsBuf, probeSlots, worldPos, worldN, isFoliage)`:
    - Height-aware 2x2 bilinear lookup interpolating `skyVisOpen` vs `skyVisUnder` via `worldPos.y` against `[groundY, roofTopY]` and `roofCoverage`.
    - Elevation-adjusted horizon relaxation when `worldPos.y > groundY` and normal-aligned directional azimuth horizon occlusion from the 8 packed nibbles (cliff face looking into ridge occluded; facing open valley lit).
    - Energy-conserving sun-lit macro ground/wall bounce irradiance `macroBounceIrr`, plus distant foliage canopy self-occlusion and warm sun-lit back-scatter when `isFoliage == true`.
  - `evaluateFarFieldRayEscape(probeParamsBuf, probeSlots, rayOrigin, dir, skyRad, outEscapedSky)`:
    - Tests `dir.y` against interpolated azimuth horizon elevation and overhead roof occlusion; returns lit macro bounce radiance with `outEscapedSky = 0.0` when occluded, or `skyRad` with `outEscapedSky = 1.0` when clear.
- Wire into the 5 existing GPU consumers (`+0` shader permutations):
  1. `shaders/deferred_opaque_probe/resolve.slang`: inside cold branch `receivesGi && totalGiWeight < 0.999`, occlude fallback diffuse SH IBL + add `macroBounceIrr` + attenuate fallback `specularVis` + provide distant foliage canopy occlusion & warm back-scatter beyond `+/-32 m`.
  2. `shaders/pbr_ibl/pbr_ibl.slang` & `pbr_ibl_normal_map.slang` (`ATLANTIS_TRANSPARENT_GI`): occlude fallback diffuse/specular IBL + add `macroBounceIrr` when `worldDiff.a < 0.999` (extends Forward Low/Mobile GI beyond `+/-6 m`).
  3. `shaders/diffuse_gi/world_probe_update.comp.slang`: when `slotOffset > 0` (Far Cascade) and `hit.status == kTraceEscape`, route through `evaluateFarFieldRayEscape()` for both `rad` and `gRaySkyEscape`.
  4. `shaders/volumetric_fog/volumetric_fog_inject.comp.slang`: when `volGi.a < 0.999`, modulate fallback `skyAmbIrr` by Far-Field `skyVis` and `macroBounceIrr`.
  5. `shaders/diffuse_gi/specular_gi_trace.comp.slang` & `evaluateWorldProbeDualCascadeReflection()`: apply Far-Field horizon occlusion on sky-escaping glossy rays beyond `+/-32 m`.

### R4 — Zero-Regression, Cross-Platform & Performance Contracts

- Shader manifest budgets unchanged: `VS <= 66`, `VS + FS <= 274`, `CS <= 21`, Android `88 / 3`.
- Small scenes (`<= 12 x 8 x 12 m`) and Legacy (`GI Off`): `0 B` extra VRAM, `0` extra work, `0` golden regressions (`tests/image_regression`).
- Bistro `1920x1080` Deferred High (`build-prof`, RX 7900 XT): `gpu_span_ms p50` delta `<= +0.15 ms`, total Diffuse GI VRAM `<= 20.0 MiB` (`< 26 MiB`), `upload_bytes = 0`.
- Mobile `mobileLocal64` + `64 x 64` Far-Field: total VRAM `< 3.0 MiB`.
- `0` VVL errors under Debug `ATLANTIS_VVL_FATAL=1`; Android `arm64-v8a` Clang `-Werror` builds with `0` warnings; Linux Headless CI passes `5/5`.

## Architectural Impact

- **ADR required:** [ADR 0386](../adr/0386-packed-far-field-dual-layer-horizon-sky-visibility-and-macro-bounce.md).
- **Module boundaries:** Preserved (`RHI`, `VulkanBackend`, `RenderGraph`, `AssetSystem`, `World`, `Connection`, `Authoring`, `Remote`, `CLI`, `Editor`, `MCP`, C ABI `v1.36.0`, and `Atlantis.Engine` untouched).

## Acceptance Criteria

1. **CPU Unit Tests (`diffuse_gi_voxelizer_tests`, `diffuse_gi_tests`):**
   - `FarFieldSkyGiData` / `FarFieldSkyGiHeaderGpu` layout (`192 B`, `32` cells/slot) and budget math (`<= 26 MiB` Desktop, `< 3.0 MiB` Mobile).
   - Synthetic canyon/cave/open-plateau/forest-canopy rasterization & 8-azimuth horizon math: open hilltop `V_sky_open > 0.90`, deep canyon `V_sky_open < 0.45`, closed cave under roof `V_sky_under < 0.10`, porous canopy `0.25 < V_sky_under < 0.70`, directional horizon nibbles distinguish blocked vs open compass azimuths, small scene `<= 12 m` returns `nullptr`.
2. **GPU Physical Correctness (`runtime_capi_tests`, Debug `ATLANTIS_VVL_FATAL=1` = `0` errors):**
   - Open-world `160 m x 160 m` scene with a shadowed canyon/overhang cave at `48 m` (`>32 m` Far cascade), an open plateau at `48 m`, and distant foliage canopy at `45 m`:
     - Deferred High (`ProbeSurfel`): `48 m` cave/canyon floor is measurably darker (sky leak eliminated) than both `GI Off` and the `48 m` open plateau; sunlit warm canyon walls shift shadowed floor tint warmer than dark walls; `45 m` foliage under canopy shows measurable canopy occlusion.
     - Forward Low (`ProbeWorld` + `mobileLocal64`): `48 m` cave/canyon floor (`>> 6 m` Near volume) is measurably darker than `GI Off` and `48 m` open plateau.
3. **Regression, Android & Performance:** `shader_manifest_tests`, `vulkan_backend -L gpu`, `image_regression`, `build-android` (`0` warnings), Bistro `1920x1080` Deferred High (`<= +0.15 ms`), and Linux CI `5/5` pass.
