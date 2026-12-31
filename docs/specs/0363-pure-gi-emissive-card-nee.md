# Spec 0363: Pure GI Emissive Card Explicit NEE & Voxel Flag Decoupling (Wave 18)

- **Status:** Approved
- **Author:** AI Agent (Wave 18 proposal)
- **Created:** 2026-12-31
- **Related Plan(s):** [Plan 0363](../plans/0363-pure-gi-emissive-card-nee.md)
- **Approval:** Maintainer joint Spec+ADR+Plan sign-off (2026-12-31)
- **Related ADR(s):** [ADR 0396](../adr/0396-pure-gi-emissive-card-nee-and-voxel-flag-decoupling.md) (Accepted; extends [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md) D2 & [ADR 0376](../adr/0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md) D2–D3)

## Summary

Eliminate localized dark/bright Poisson speckles under high-intensity Pure GI Emissive Cards (`AffectDirect = 0, AffectGi = 1`, e.g. Cornell C3) by packing Pure GI Cards alongside direct Area Lights in existing `WorldProbeParams[2..7]` and evaluating them inside `surfel_light.comp.slang` via analytical horizon-clipped Stokes solid-angle NEE with workgroup-parallel stratified BOM-DDA visibility, while stripping card emission on flagged card voxels (`SurfaceVoxelStatic::albedoAndFlags` bit 2) to guarantee zero double-counting. Preserves `+0 B` VRAM, `+0` SPIR-V shaders, `+0` descriptors, `+0` public ABI changes, intact Specular GI card reflections, and `~0.000 ms` fast-path skip on scenes without Pure GI Cards.

## Motivation / Problem Statement

In [ADR 0376](../adr/0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md) D3, Pure GI Emissive Cards (`AffectDirect = 0, AffectGi = 1`) are excluded from `worldParamsBuf[2..7]` and injected solely as 1-voxel-thick emissive quads in `StaticVoxelSceneCache`. When a card carries `20+` linear radiance against `~0.2` room walls (`100:1` contrast) while subtending `5–10%` of a surfel's hemisphere, `16` cosine BOM-DDA rays exhibit ~25–40% zero-hit probability (dark dimples) and multi-hit spikes clipped by `ddaKnee` (energy bias), causing residual wall blotches on Cornell C3 (`HP95 = 0.0157`) even after Wave 17B.

## Goals

- Deliver analytical Stokes solid-angle diffuse irradiance with smooth BOM-DDA soft shadows for all active Pure GI Emissive Cards (`<= 16`) inside `surfel_light.comp.slang`.
- Guarantee **zero double-counting** between explicit NEE and hemisphere ROMA/cosine-DDA rays, even when a card shares a voxel with an adjacent wall, without degrading Specular GI reflections or `WorldProbe` / `light_surfaces` multi-bounce.
- Keep zero overhead (`~0.000 ms`, workgroup-uniform early-skip) when no Pure GI Emissive Cards are active, and hard-cap worst-case NEE shadow traces to `<= 4` BOM-DDA calls per thread even with `16` simultaneous cards.
- Preserve `+0 B` VRAM, `+0` shaders (`67/279/21` Desktop, `89/3` Android), `+0` descriptors (`resolve.slang` untouched at `4` SSBOs), and `+0` public C++/C/C# ABI changes.

## Non-Goals

- No direct-light shadowing for `AffectDirect = 1` analytical Area Lights inside `resolve.slang`.
- No arbitrary-mesh emissive triangle reservoir / ReSTIR GI, no new G-Buffer or full-screen denoise passes, and no `world_probe_update.comp.slang` NEE changes (low-frequency `WorldProbe` & Forward Low continue using voxelized `surfaceLitRadiance`).
- No changes to `SurfelGpu` (`64 B`), `SurfaceVoxelStatic` (`16 B`), `WorldProbeParams` (`192 B`), C ABI, or Scene schema `v27`.

## Requirements

### Functional

- **R1 — Pure GI Card Packing & Snapshot Digest:**
  - `RuntimeApplication::populateAreaLightGpuScratch()` packs every active `mergedAreaLightsScratch_` entry with `(flags & (kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi)) != 0 && intensity > 0` (up to existing `kMaxAreaLights = 16`, preserving priority order).
  - Existing direct consumers remain gated by `kAreaLightFlagAffectDirect` (`resolve.slang`, `volumetric_fog_inject.comp.slang`) and `AffectDirect | AffectGi` (`light_surfaces.comp.slang`) — verified zero direct specular/diffuse or volumetric fog change for Pure GI Cards.
  - `DiffuseGiLightingSnapshot::areaLightDigest` hashes the packed Pure GI Cards so live card movement, color, intensity, or toggle transitions drive `DiffuseGiLightingChange` cleanly.

- **R2 — Voxel Flag Decoupling (`kSurfaceVoxelFlagPureGiCard = 4u`):**
  - Reserve bit 2 (`4u`) of `SurfaceVoxelStatic::albedoAndFlags >> 24u` (`bit 0 = doubleSided`, `bit 1 = conflict`, `bit 2 = pureGiCard`).
  - Set `isPureGiCard = true` on synthesized Pure GI Emissive Card instances (`RuntimeApplication` → `StaticVoxelInstance` / `VoxelMeshInstance`), propagating `acc.flags |= 4U` identically in both `voxelizeStaticScene()` and `updateIncrementalNearVoxelScene()` (bit-identical full vs dirty-column rebuilds).
  - Keep `surfaceLitRadiance` untouched (full `emissive + indirect`) so `specular_gi_trace` reflections and `world_probe_update` / `light_surfaces` secondary bounces remain unchanged.
  - In `surfel_light.comp.slang`, when `hasPureGiCards` is true (`any active AreaLightGpu has AffectGi && !AffectDirect`), any ROMA or cosine-DDA voxel hit with `(flags & kSurfaceVoxelFlagPureGiCard) != 0u` subtracts `unpackRgb9e5(st.emissiveRgb9e5)` (`rad = max(rad - cardEmissive, 0.0)`), preventing double-counting while retaining wall indirect bounce if a voxel mixes wall + card triangles.

- **R3 — Workgroup-Parallel Stratified Stokes + BOM-DDA NEE in `surfel_light.comp.slang`:**
  - When `constOverride < 0.0`, `!unsafeOrigin`, and `hasPureGiCards`:
    - Thread 0 scans active Pure GI Cards (`0..areaCount-1`), evaluates `evaluateAreaLightRangeAndSide()` + `evaluateAreaLightProjectedSolidAngle()` at `(rayOrigin, anchorN)`, and compacts cards with `lum(E_unocc) > 1e-5` into `groupshared` (`gNeeCount <= 16`).
    - All 16 threads execute a bounded-cost lockstep visibility schedule (`raysPerCard = (gNeeCount <= 4) ? 16 : (gNeeCount <= 8 ? 8 : 4)`, strictly `<= 4` BOM-DDA traces per thread):
      - Sample R2-jittered stratified `(u, v)` points on the card rectangle; discard points below the receiver horizon (`dot(P_card - rayOrigin, anchorN) <= 1e-4`), normalizing visibility over above-horizon samples (falling back to `1.0` if horizon-clipped sliver has 0 stratified samples above horizon).
      - Trace `traceBomDdaBounded(..., rayOrigin, sDir, 64u)` when `tLimit = dist - 1.5 * voxelH > 0.25 * voxelH`; a hit at `hit.tWorld < tLimit` occludes (`vis = 0`) unless `hit.tWorld >= dist - 2.2 * voxelH` and the hit voxel carries `kSurfaceVoxelFlagPureGiCard` (card self-shell guard).
    - Accumulate `neeIrr = sum_k(E_unocc[k] * V_card[k])` (clamped finite `>= 0`).
  - Add `neeIrr` to the committed hemisphere estimator (`currIrr = hemisphereIrr + neeIrr`) and to pre-knee total luminance (`romaRawIrrLum`, `ddaRawIrrLum`) so Wave 17B `computeSurfelInstability()` compares total-vs-total apples-to-apples without spurious instability or variance-clamp artifacts; if `gNeeCount > 0` and hemisphere had no valid hits, `neeIrr` alone remains a valid candidate (`hasValidCandidate = true`).

### Non-functional

- **Performance:** `tools/perf/run_gi_regression.py --mode full` passes (`6/6`) on RX 7900 XT; Bistro 1080p High/Medium (0 Pure GI Cards) `surfel_light` P95 stays within `<= 103%` of Wave 17B (`~0.000 ms` delta).
- **Memory & Budgets:** `+0 B` resident GI VRAM across all tiers; `67/279/21` Desktop & `89/3` Android shader counts; `resolve.slang` stays `4` SSBOs.
- **Quality & Correctness:** Cornell C3 (`Pure GI Card`) green-wall `HP95` drops by `>= 50%` vs Wave 17B (`0.0157`) with preserved mean brightness (`<= 12%` drift), crisp occluder shadows behind TallBox/ShortBox, intact glossy sphere card reflections, zero double-counting, and `0` Fatal VVL errors.

## Proposed Design

1. **Voxelizer Flag (`src/runtime/include/atlantis/runtime/scene_load.h`, `src/runtime/src/diffuse_gi_voxelizer.{h,cpp}`, `src/runtime/src/runtime_application.cpp`):**
   - Add `bool isPureGiCard = false;` to `StaticVoxelInstance` and `VoxelMeshInstance`; set `true` on synthetic Pure GI Card instances; set `acc.flags |= 4U` in both full and incremental voxelizers.
   - Update `RuntimeApplication::populateAreaLightGpuScratch()` to pack both Direct and Pure-GI area lights (`(flags & (AffectDirect | AffectGi)) != 0 && intensity > 0`).
2. **Shader Helpers (`shaders/diffuse_gi/roma_common.slang`, `shaders/diffuse_gi/roma_trace.slang`):**
   - Document `bit 2 = pureGiCard` (`kSurfaceVoxelFlagPureGiCard = 4u`) in `roma_common.slang`.
   - Add `stripPureGiCardEmissive` overload/parameter on `lookupSurfaceCacheVoxel` / `evaluateSurfaceCacheHit` and an O(1) `voxelHasPureGiCardFlag()` helper for the shadow-ray self-shell check.
3. **Surfel NEE (`shaders/diffuse_gi/surfel_light.comp.slang`):**
   - Include `../common/local_light_area.slang`.
   - Stage 0/1: detect `gHasPureGiCards` (workgroup-uniform) and pass to ROMA/DDA lookups so card emission is stripped from hemisphere rays.
   - Stage 2: Thread 0 evaluates `E_unocc` for active Pure GI Cards, runs workgroup-parallel stratified BOM-DDA visibility (`<= 4` traces/thread) to produce `gNeeIrr`, adds `lum(gNeeIrr)` into `romaRawIrrLum` / `ddaRawIrrLum`, and commits `currIrr = hemisphereIrr + gNeeIrr`.

## Architectural Impact

Extends [ADR 0376](../adr/0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md) D2–D3 and [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md) D2 without altering module boundaries, public APIs, VRAM allocations, shader counts, or descriptor bindings; recorded in [ADR 0396](../adr/0396-pure-gi-emissive-card-nee-and-voxel-flag-decoupling.md).

## Alternatives Considered

- **Removing Pure GI Cards from `StaticVoxelSceneCache` entirely:** Rejected — breaks off-screen glossy card reflections in `specular_gi_trace` and breaks 2nd-bounce / fallback lighting in `world_probe_update` & Forward Low.
- **Geometric ray-rectangle intersection test inside `surfel_light` instead of bit-2 voxel flag:** Rejected — fails cleanly when a Pure GI Card sits flush against a wall (cannot separate mixed wall+card voxel emission from wall albedo without `st.emissiveRgb9e5`), whereas bit 2 + subtracting `unpackRgb9e5(st.emissiveRgb9e5)` is O(1) and exact even for mixed voxels.
- **Full ReSTIR GI / emissive triangle alias table:** Rejected as disproportionate Phase 1 complexity and VRAM overhead (`> 0 B`, new passes/buffers).

## Testing & Verification Plan

1. **CPU Unit Tests:**
   - `tests/runtime/diffuse_gi_voxelizer_tests.cpp`: verify `isPureGiCard` sets bit 2 (`4u`) identically in full `voxelizeStaticScene()` and incremental `updateIncrementalNearVoxelScene()`, leaving regular meshes bit 2 = `0` and preserving `emissiveRgb9e5`.
   - `tests/renderer/diffuse_gi_tests.cpp`: verify NEE card-scheduling budget (`1..16` cards -> `16 / 8 / 4` rays/card, always `<= 4` traces/thread) and `DiffuseGiLightingSnapshot` change detection for Pure GI Cards.
2. **Fatal-VVL GPU Tests (`tests/vulkan_backend/surfel_gi_gpu_tests.cpp` Section 12 & `[gi_baseline]`):**
   - Pure GI Emissive Card (`AffectGi` only, `AffectDirect = 0`) in closed room with occluder baffle:
     - Direct pass produces `0` direct specular/diffuse from the card (`GiOnly` carries the bounce).
     - Unoccluded wall receives bright, smooth (`stdL / meanL` significantly tighter than unflagged voxel-only) color-matched indirect light with **zero double-counting** (energy within analytical Stokes expectation).
     - Region behind opaque baffle shows clear BOM-DDA shadow attenuation (`occluded < unoccluded * 0.45`).
     - Specular GI reflection of the card remains visible (`surfaceLitRadiance` retains emission); Fatal VVL `0` errors.
3. **Hardware Benchmark & Visual Verification (RX 7900 XT):**
   - `tools/perf/run_gi_regression.py --mode full` (`6/6 PASS`), Bistro High/Medium `surfel_light` P95 parity vs Wave 17B.
   - Cornell C3 (`Pure GI Card`) before/after capture confirming sharp reduction of green-wall `HP95` speckles, intact brightness, soft box shadows, and intact sphere card reflections, plus Cornell C2 & Bistro Interior regression check.

## Risks & Open Questions

- **Risk — Energy balance between NEE Stokes integral and previous voxelized 16-ray brightness:** Analytical Stokes irradiance matches the true physical integral; previously `ddaKnee` slightly clipped bright cards. Verify C3 mean brightness stays within `<= 12%` and visually natural (no over-bright washout).
- **Risk — Grazing self-occlusion on cards `<= 2` voxels from a wall (e.g. Cornell C3 Card 2 at `0.18 m`):** Mitigated by `tLimit = dist - 1.5 * voxelH` early-pass (`<= 0.25 * voxelH -> vis = 1`) plus `kSurfaceVoxelFlagPureGiCard` self-shell guard within `2.2 * voxelH` of the card plane.

## Out of Scope / Future Work

- `GiDebugView` false-color auto-bypass of EV/Bloom/LUT (separate standalone UX bugfix).
- Arbitrary emissive-mesh importance sampling / ReSTIR GI (future phase).
