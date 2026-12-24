# Spec 0301 — Surfel GI Tile Depth-Mask Culling, Log-Depth Resolve Filtering & Uncontaminated Spatial Smoothing (Wave 10B)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Approval:** Approved (user, 2026-12-24; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0301](../plans/0301-surfel-gi-tile-depth-culling-and-spatial-smoothing.md)
- **Related ADR(s):** [ADR 0336](../adr/0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md) (extends [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 10B closes the two concrete quality and performance gaps observed in Wave 10A (`DiffuseGiMode::ProbeSurfel`, Spec 0290 / PR #707) on Bistro 1080p and P5.34 `bistro-unity`:
1. **`DeferredResolve` fragment bottleneck (`+0.617 ms` vs. `ProbeHybrid`):** Wave 10A bins every frustum-visible surfel without consulting `sceneDepth`, filling `16×16` tiles with occluded behind-wall and back-facing surfels. Wave 10B adds per-tile `[zMin, zMax] + 32-bit depthSliceMask` culling (`surfel_tile_depth`), exact disk-vs-tile-AABB + conservative backface culling, and 16-bit log-depth interval tags packed into the upper 16 unused bits of each `surfelTileIndex` entry (`+0 B` tile index, `+0` Frag SSBOs) so silhouette pixels skip cross-depth surfels before touching `surfelPool`.
2. **Dark-interior circular disk blotches & slow teleport fill:** Observed on P5.34 `bistro-unity` `06 >6m Scrolled` ceilings due to independent per-surfel Monte Carlo variance and cold-start spawning. Wave 10B splits raw temporal EMA history into a `0.25 MiB` `surfelRawIrr` buffer, adds an uncontaminated coplanar bilateral filter (`surfel_spatial_filter`) writing display irradiance back into `surfelPool.irradianceAndStats.xy`, and warm-seeds newly spawned surfels from coplanar tile neighbors inside `surfel_spawn`.

Total VRAM addition @ 1080p is **`+0.375 MiB`** (`17.64 → 18.02 MiB < 26 MiB`), with **`+2` Windows-only pure Vulkan 1.0 compute shaders**, **`+0` graphics SPIR-Vs**, **`4/4` Fragment RO SSBOs**, and **`0` RHI/Vulkan/RenderGraph/C ABI/Android/ProbeHybrid changes**.

## Goals

- Cut `ProbeSurfel` `DeferredResolve` p50 GPU time on Bistro 1080p from `1.570 ms` toward `<= 1.25 ms` (whole-frame `ProbeSurfel Δ <= +1.38 ms`) while keeping all Surfel compute passes combined `<= 0.65 ms`.
- Eliminate visible circular surfel disk blotches on uniform low-light interior surfaces (e.g. P5.34 `bistro-unity` `06 >6m Scrolled` ceiling) without blurring across corners, thin walls, or multi-surface edges, and without degrading light-switch `T90 <= 8` frames or `180°` turn-back persistence.
- Keep Near `128³` + Far `64³` `ProbeSurfel` total VRAM `<= 18.5 MiB < 26 MiB` (`+0.375 MiB` vs. Wave 10A) and `ProbeHybrid` / `ProbeWorld` / `Legacy` at `0` regression.

## Non-Goals

- Modifying RHI, Vulkan Backend, RenderGraph, C ABI, `Atlantis.Editor`, Android build/shaders (`0` compute on Android), `Legacy`, `ProbeWorld`, `ProbeHybrid`, or any of the `163/163` goldens.
- Adding `4×4` per-surfel local hemisphere depth moments (`+2 MiB`), per-entity rigid-body surfel attachment, or Specular GI (tracked separately).

## Requirements

### Functional

- **R1 (Per-Tile Depth Bounds & 32-Bit Depth-Slice Mask Culling).**
  - Expand `surfelTileScratch` by `4 × totalTiles` `uint`s (`+130,560 B` @ 1080p) at offset `depthBase = 2 * totalTiles + 256` storing `uint4(asuint(zMin), asuint(zMax), depthSliceMask32, validFlag)`.
  - Add Windows-only compute shader `diffuse_gi/surfel_tile_depth` (`surfel_tile_depth.comp.slang`, `1` depth sampler + `2` SSBOs, `[numthreads(8, 8, 1)]` covering `16×16` tiles via `2×2` pixel blocks) scheduled after `surfel_clear` and before `surfel_maintain`. Reduces valid (`hwDepth < 1.0`) linear view depth into `[zMin, zMax]` and a 32-bit occupancy slice bitmask (`depthSliceMask32 = 0` on pure sky tiles).
  - Add shared helpers in `shaders/diffuse_gi/surfel_common.slang` called identically by `surfel_maintain` and `surfel_bin_scatter`:
    - `surfelPassesBackfaceAndSizeCull()`: conservative backface rejection (`dot(sN, camPos - pos) < -0.85 * dist - radius`) and sub-pixel clutter suppression (`projRadiusPx < 1.5` skipped from tile binning without premature pool eviction).
    - `surfelDiskOverlapsTile()` & `surfelOverlapsTileDepth()`: exact disk-vs-tile-AABB check and `[zView - r, zView + r]` overlap against tile `[zMin, zMax]` + `depthSliceMask32` (with conservative `zPad = max(0.02 * zMin, 0.02)` for coplanar flat tiles).
  - Preserve frustum-based offscreen lifetime retention (`s.geomAndState.z = frameIdx`) for surfels inside the frustum even if temporarily occluded, while prioritizing depth-visible surfels in `updateQueue`.

- **R2 (Zero-Byte Packed Log-Depth Tag in `surfelTileIndex` & Fast Resolve Early-Reject).**
  - Pack `8-bit` quantized log-depth `[zMinQ, zMaxQ]` (`[0.05 m .. 128 m]`, `~3.1%`/step) into bits `[16..23]` and `[24..31]` of each `surfelTileIndex` entry in `surfel_bin_scatter` (`surfelId` stays in bits `[0..15]`, `+0 B` VRAM).
  - Update `evaluateSurfelIrradiance()` in `surfel_common.slang` (and its call site in `resolve.slang` passing existing linear `depth`) to compute `pixLogZ` once per pixel and skip entries where `pixLogZ < zMinQ || pixLogZ > zMaxQ` before fetching `surfelPoolBuf`. Keep `4/4` Fragment RO SSBOs and `+0` graphics SPIR-Vs.

- **R3 (Uncontaminated `surfelRawIrr` Split, Coplanar Spatial Filter & Spawn Neighbor Seeding).**
  - Allocate `DeviceLocal` `surfelRawIrrBuffer` (`32,768 × 8 B = 262,144 B` = `0.25 MiB`, `uint2` packing `half4(rawIrr.rgb, rawRel)`), zero-cleared at init and accounted in `estimateProbeWorldBudgetBytes()`.
  - Update `surfel_light` (`1` sampler + `12` SSBOs `<= 16`, `b12 = surfelRawIrr`) to read/write raw temporal EMA history in `surfelRawIrr[gSurfelId]` and mirror to `surfelPool[gSurfelId].irradianceAndStats.xy`. Update `minSsbos` check for `enableSurfel` to `12U`.
  - Update `surfel_spawn` (`3` samplers + `7` SSBOs `<= 16`, `b9 = surfelRawIrr`) to accumulate coplanar same-normal (`nDot > 0.80`, `planeErr < planeTol`, matching `litVersion`) neighbor irradiance from `surfelRawIrr` during its existing coverage loop and warm-seed newly allocated surfels when `seedW >= 0.15` (setting `kSurfelFlagHasValidIrr` if `seedW >= 0.20` while keeping `kSurfelFlagDirty` for immediate same-frame trace). Tune default `tuning` (`targetRadiusPx = 11.0`, `spawnThreshold = 0.38`) to close inter-surfel gaps cleanly.
  - Add Windows-only compute shader `diffuse_gi/surfel_spatial_filter` (`surfel_spatial_filter.comp.slang`, `4` SSBOs, `[numthreads(64, 1, 1)]`) scheduled after `surfel_light` and before `DeferredResolve`. For each active visible lit surfel `i` (passing through unchanged when `constOverride >= 0.0`), gathers coplanar neighbors from `surfelTileIndex[tileOf(pos_i)]` (`dot(n_i, n_j) > 0.85`, two-sided `planeErr < 0.18 * max(r_i, r_j)`, `dist < 2.2 * max(r_i, r_j)`, matching `litVersion`), applies coplanar Gaussian + firefly-clamped bilateral filtering over `surfelRawIrr`, and writes ONLY `surfelPool[i].irradianceAndStats.x` and `.y` (disjoint member stores, zero race with geometry reads, zero temporal history contamination).

- **R4 (Verification, Regression & Quantitative A/B Gates).**
  - Update `shaders/CMakeLists.txt` (`+2` Windows-only compute shaders) and `tests/shader_system/shader_manifest_tests.cpp` (`uniqueComputeSpirv.size() <= 16`; Android group `63` graphics / `0` compute unchanged).
  - Update renderer budget unit tests (`tests/renderer/`) and extend Fatal-VVL `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` with: (a) depth-cull reduction assertion (`totalTileEntries` strictly smaller behind occluders & zero on sky tiles), (b) thin-wall & multi-surface isolation under `surfel_spatial_filter`, (c) spatial-variance reduction / constant-field `< 2%` / black-field `<= 1e-4` / light-switch `T90 <= 8` frames / turn-back persistence, and (d) `0` VVL errors, `0` NaN, `tileOverflowCount == 0`.
  - Run Bistro 1080p `build-prof` A/B benchmark (`Legacy`, `ProbeWorld`, `ProbeHybrid`, `ProbeSurfel`) and P5.34 `bistro-unity` visual capture (verifying `06 >6m Scrolled` ceiling smoothness & `ProbeHybrid` non-regression `<= +0.03 ms`).

### Non-functional

- **VRAM & Performance:** Near+Far `ProbeSurfel` @ 1080p `<= 18.5 MiB < 26 MiB` (`18.02 MiB`); `DeferredResolve` p50 reduced materially vs. Wave 10A `1.570 ms`; `ProbeHybrid` non-regression `<= +0.03 ms`; `Legacy` / `ProbeWorld` `+0 B / +0 ms`.
- **Purity & Compatibility:** Pure `OpCapability Shader` SPIR-V (`spirv-val --target-env vulkan1.0`) across all `20` GI SPIR-Vs; `0` RHI/Vulkan/RenderGraph/C ABI/Android changes; full Release/Debug/Android/Fatal-VVL/163-golden gates green.

## Architectural Impact

Extends [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md) with per-tile depth-slice culling packed into `surfelTileScratch`, 16-bit log-depth entry tags inside `b12`, and a `0.25 MiB` `surfelRawIrr` raw-history buffer enabling race-free coplanar spatial filtering without adding Fragment SSBOs or graphics SPIR-Vs; recorded in [ADR 0336](../adr/0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md).

## Risks & Open Questions

- **Q1 (`surfelRawIrr` + `surfel_spatial_filter` Split vs. Full `2.0 MiB` Ping-Pong Pool):** Use `0.25 MiB` `surfelRawIrr` (`uint2`) + disjoint `.irradianceAndStats.xy` writes in `surfel_spatial_filter` (saving `1.75 MiB` VRAM while keeping raw EMA uncontaminated and `b13` single-buffer)? **(Recommended: yes)**
- **Q2 (Scope Ceiling):** Keep Wave 10B strictly scoped to Tile Depth-Mask Culling + Packed Log-Depth Resolve + Uncontaminated Coplanar Spatial Filter & Neighbor Seeding (deferring `4×4` local depth moments, Editor/C ABI exposure, and Specular GI to subsequent specs)? **(Recommended: yes)**
