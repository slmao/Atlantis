# Plan 0301 — Surfel GI Tile Depth-Mask Culling, Log-Depth Resolve Filtering & Uncontaminated Spatial Smoothing (Wave 10B)

- **Spec:** [Spec 0301](../specs/0301-surfel-gi-tile-depth-culling-and-spatial-smoothing.md)
- **ADR:** [ADR 0336](../adr/0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Joint Human Review:** Approved (user, 2026-12-24; Q1/Q2 confirmed as recommended)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 10B: cut `ProbeSurfel` `DeferredResolve` overhead via per-tile `[zMin, zMax] + 32-bit depthSliceMask` culling and 16-bit packed log-depth tags in `surfelTileIndex`, and eliminate low-light circular disk blotches via `0.25 MiB` `surfelRawIrr` + uncontaminated `surfel_spatial_filter` + `surfel_spawn` coplanar neighbor seeding (`18.02 MiB < 26 MiB`, `+2` Windows-only compute shaders, `+0` graphics SPIR-Vs, `0` RHI/Vulkan/RenderGraph/C ABI changes).

## Milestones / Task Breakdown

1. **M1 — Shared Depth-Mask / Log-Depth Helpers & New Compute Shaders (R1, R2, R3):**
   - Update `shaders/diffuse_gi/surfel_common.slang` with `encodeSurfelLogDepth8()`, `surfelPassesBackfaceAndSizeCull()`, `surfelDiskOverlapsTile()`, `surfelOverlapsTileDepth()`, and `evaluateSurfelIrradiance()` log-depth early-reject (passing `depth` from `shaders/deferred_opaque_probe/resolve.slang`).
   - Add `shaders/diffuse_gi/surfel_tile_depth.comp.slang` and `shaders/diffuse_gi/surfel_spatial_filter.comp.slang`; register both Windows-only compute shaders in `shaders/CMakeLists.txt` and `tests/shader_system/shader_manifest_tests.cpp` (`uniqueComputeSpirv <= 16`).
   - Update `shaders/diffuse_gi/{surfel_maintain,surfel_bin_scatter,surfel_spawn,surfel_light}.comp.slang` for tile depth-mask culling, 16-bit log-depth entry packing, `surfelRawIrr` raw-history split, and coplanar spawn neighbor seeding.
   - Compile and verify all `20/20` GI SPIR-Vs pass `spirv-val --target-env vulkan1.0` with pure `OpCapability Shader`.
2. **M2 — Renderer Buffer Layout & RenderGraph Pass Wiring (R1, R2, R3):**
   - Update `src/renderer/include/atlantis/renderer/diffuse_gi.h` and `src/renderer/src/diffuse_gi.cpp`: add `surfelTileDepthPipeline`, `surfelSpatialFilterPipeline`, `surfelRawIrrBuffer` (`0.25 MiB`), expand `surfelTileScratchBuffer` (`+4 × totalTiles` uints), update `estimateProbeWorldBudgetBytes()`, `minSsbos` (`12U` for Surfel), and `tuning` (`11.0 px`, `spawnThreshold = 0.38`).
   - Update `src/renderer/src/renderer.cpp` to schedule `surfel_clear` → `surfel_tile_depth` → `surfel_maintain` → `surfel_tile_prefix` → `surfel_bin_scatter` → `surfel_spawn` → `surfel_light` → `surfel_spatial_filter` → `DeferredResolve` with exact SSA handles and `bloomResourceBase` count.
3. **M3 — Unit & Fatal-VVL GPU Tests (R4):**
   - Update Surfel VRAM budget checks in `tests/renderer/`.
   - Extend `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` covering tile depth-cull entry reduction, zero entries on sky tiles, thin-wall & multi-surface isolation under `surfel_spatial_filter`, low-light variance smoothing, constant `< 2%`, black `<= 1e-4`, light-switch `T90 <= 8`, turn-back persistence, `0` VVL, `0` NaN, and `tileOverflowCount == 0`.
4. **M4 — Bistro 1080p Benchmark, P5.34 Visual Check & Full Gates (R4):**
   - Run Bistro 1080p `build-prof` A/B benchmark (`Legacy`, `ProbeWorld`, `ProbeHybrid`, `ProbeSurfel`), verify `DeferredResolve` & whole-frame speedup, `ProbeHybrid` non-regression (`<= +0.03 ms`), and `gi_bytes <= 18.5 MiB`.
   - Visually verify P5.34 `bistro-unity` Exterior (`01/02/03`) and Interior (`04/05/06 >6m Scrolled` ceiling smoothness) and turn-back Frame-1 persistence.
   - Run full gates: `tests/shader_system`, `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime`, `tests/image_regression -L gpu` (`163/163`), Windows Debug (`[diffuse_gi]` + GPU), and Android `arm64-v8a` (`atlantis_runtime_host`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{surfel_common.slang,surfel_tile_depth.comp.slang,surfel_maintain.comp.slang,surfel_bin_scatter.comp.slang,surfel_spawn.comp.slang,surfel_light.comp.slang,surfel_spatial_filter.comp.slang}`, `shaders/deferred_opaque_probe/resolve.slang`, `shaders/CMakeLists.txt` | Tile depth-mask culling, 16-bit log-depth entry tags, `surfelRawIrr` split, spawn neighbor seeding, coplanar spatial filter | R1, R2, R3 |
| `src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/{diffuse_gi.cpp,renderer.cpp}` | `+2` pipelines, `surfelRawIrrBuffer`, expanded `surfelTileScratchBuffer`, updated RenderGraph passes & budget | R1, R2, R3 |
| `tests/shader_system/shader_manifest_tests.cpp`, `tests/renderer/`, `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` | Manifest compute ceiling (`<= 16`), budget unit tests, extended Fatal-VVL GPU assertions | R4 |

## Sequencing & Dependencies

`M1 (Shaders & Manifest)` → `M2 (Renderer & RenderGraph)` → `M3 (Unit & Fatal-VVL GPU Tests)` → `M4 (Benchmark, Visuals & Full Gates)`. Builds on merged [Spec 0290](../specs/0290-persistent-surfel-gi.md) and `origin/main` (`695e9796`).

## Verification Checklist

- [x] `R1`: `surfel_tile_depth` fuses transient counter clear and writes `[zMin, zMax, depthSliceMask32, valid]` into `surfelTileScratch` (`+128 KiB`); `surfel_maintain` and `surfel_bin_scatter` share exact oriented disk half-depth + disk-AABB + backface/size culling predicates (`counted == written`, `0` entries on sky tiles, occluded behind-wall surfels culled `< 25%`).
- [x] `R2`: `surfelTileIndex` packs oriented disk `[zMinQ:8, zMaxQ:8]` in bits `[16..31]` (`+0 B`); `resolve.slang` early-rejects cross-depth surfels before fetching `surfelPoolBuf` and decouples geometric `ws` coverage from `rel` amplitude while keeping `4/4` Fragment RO SSBOs and `+0` graphics SPIR-Vs.
- [x] `R3`: `surfelRawIrr` (`0.25 MiB`) keeps raw EMA uncontaminated; `surfel_spawn` uses 3-partition `updateQueue`, 4-phase stagger, per-tile clutter cap (`>= 16`), and coplanar neighbor seeding; `surfel_spatial_filter` (scoped to `updateQueue`) removes low-light circular disk blotches via disjoint `.irradianceAndStats.xy` writes without leaking across thin walls/corners (`stdL/meanL < 0.22`) or hurting light-switch `T90 <= 8`.
- [x] `R4`: `20/20` GI SPIR-Vs pure `OpCapability Shader`; `18.02 MiB < 26 MiB`; Bistro 1080p `DeferredResolve` `1.570 -> 1.138 ms` (`-27.5%`), all 7 Surfel compute passes `0.516 ms` (`< ScreenProbe 0.561 ms`), `ProbeSurfel` vs. `ProbeHybrid` gap `+0.185 ms` (`8.147` vs. `7.962 ms`), `ProbeHybrid` non-regressed (`DeferredResolve 0.978 ms`); P5.34 `06 >6m Scrolled` ceiling visually clean (`turnback_frame1 1.682 < 1.872`); Release (`shader_system 59/59`, `renderer 80/80`, `vulkan_backend -L gpu 73/73`, `runtime_capi 8/8`, `image_regression -L gpu 165/165`), Debug (`[diffuse_gi]` `287,874` Fatal-VVL assertions), and Android `arm64-v8a` (`libatlantis_runtime_host.a`) green.

## Rollback Plan

Revert the PR commit(s): `ProbeSurfel` returns to Wave 10A; `Legacy`, `ProbeWorld`, `ProbeHybrid`, RHI, Vulkan Backend, RenderGraph, C ABI, Android, and `163/163` goldens are untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
