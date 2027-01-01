# Spec: Diffuse GI Safe-Origin Guard, Area-Light Shadow Cap, and Uniform Fibonacci ROMA Axes

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0382](../plans/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md)
- **Approval:** Human joint sign-off (2027-01-02; R5 KL-1 clarification approved 2027-01-02, reviewing PR pending)
- **Related ADR(s):** [ADR 0410](../adr/0410-deterministic-fibonacci-roma-axes-and-buried-origin-deferral.md)

## Summary

Fix three root-caused production Diffuse GI quality defects identified via GI Reference error decomposition: (1) dead-black corner surfels caused by static buried-origin fallthrough and `s = 0` BOM-DDA self-hits, (2) 48-step Manhattan truncation of area-light BOM shadows in `light_surfaces.comp.slang` causing `28%–82%` shadow leakage behind occluders, and (3) severe angular aliasing and a floor-direction void in the single seeded-random 16-axis ROMA set replaced by a band-azimuth-sorted deterministic Fibonacci hemisphere lattice.

## Motivation / Problem Statement

Pixel-level decomposition of the `full` GI Reference suite (`cornell`, `cornell_partition`, `mesh_room`) established three production defects affecting arbitrary resolutions:

1. **Buried static surfel dead-black disks (`S-ADAPT`):** In `computeSurfelSafeOrigin` / `computeMaintainSafeOrigin` (and `computeSafeSurfaceOrigin` in `screen_probe_update`), when a static surface pixel sits inside an adjacent perpendicular surface's conservative BOM voxel layer (e.g. tall-box bottom in floor layer `vy = 3`, ceiling corner in green-wall layer `vx = 92`), all four normal-offset probes `offs[0..3]` stay occupied. Unlike the dynamic-body branch (`conf = 0.0`), the static branch falls through with `chosen = 0.5*h` (still occupied) and `conf = 0.5`, bypassing `unsafeOrigin`. `S-ADAPT` `traceBomDdaBounded` immediately self-hits at `s = 0` (`tWorld = 0`), triggers the backface guard (`float4(0,0,0,0.65)`), commits `ddaIrr = (0,0,0)` with `ws = 1.0`, and permanently latches `keepProbing = true` via `validMismatch`. Just `15` pixels (`0.4%`) cause `10.1%` of `cornell` `S-ADAPT` squared error (`3.8%` in `mesh_room`, `2.4%` in `cornell_partition`).
2. **48-step area-light BOM shadow truncation (`light_surfaces.comp.slang:135`):** `traceAreaLightBomShadow(..., 48u)` counts Manhattan voxel steps and treats `kTraceMaxSteps` as unoccluded (`1.0`). At `96³`, rays from the shadowed floor/walls behind the tall box need `49–83` Manhattan steps to reach the box; `82.4%` of the shadowed back wall, `45.5%` of the shadowed red wall, and `28.2%` of the shadowed floor are falsely lit in `surfaceLitRadiance`, inflating dark-corner GI by `12–21×` (`cornell` `Dark Exc p95 = 28.8%`).
3. **16-axis random ROMA angular aliasing (`generateBoxProjectedRomaAxes`):** The single `xorshift32(20261220)` 4×4 draw has a `36.0°` spherical covering hole (`min_sep = 14.0°`, `sumW_err = 22.1%`) with `0/16` axes pointing from the back wall to the center of the floor. This causes `+97%..+130%` bright spikes and `-67%` color holes in `W-DDA`/`W-ROMA`, and `-15%` back-wall darkening on `mesh_room` `S-ADAPT` where `70%–96%` of cosine rays exceed `64` steps and snap to the 16 ROMA axes.

## Goals

- Eliminate `s = 0` buried-origin dead-black surfels and screen probes on static concave corners while preserving dynamic-body behavior.
- Eliminate area-light surface-cache shadow truncation across `64³–128³` volumes.
- Replace the seeded-random 16-axis ROMA draw with a deterministic centered Fibonacci hemisphere lattice (band-azimuth-sorted for 8-ray `ScreenProbe` checkerboard parity) with zero runtime or VRAM cost.
- Verify measurable NRMSE, dark-excess, and back-wall bias reductions across `cornell`, `cornell_partition`, and `mesh_room` with VVL clean and zero regressions on `pbr_material_demo`, `offscreen_red`, T90, and control experiments.

## Non-Goals

- Changing surfel `maxWorldRadius`, `16×16` tile size, or 4-phase spawn cadence (low-res `80×60` coverage holes are not modified to avoid distorting `1080p` budgets).
- Adding per-probe random rotation or increasing ROMA axis count beyond 16.
- Modifying `traceAreaLightBomShadow`'s `1.5 * voxelH` receiver/emitter margin or KL-1 voxel-shell acceptance rules.
- Modifying `volumetric_fog_inject.comp.slang`.

## Requirements

### Functional

- **R1 (Static buried-origin deferral & spawn avoidance):**
  - In [surfel_spawn.comp.slang](../../shaders/diffuse_gi/surfel_spawn.comp.slang) (`computeSurfelSafeOrigin`), [surfel_maintain.comp.slang](../../shaders/diffuse_gi/surfel_maintain.comp.slang) (`computeMaintainSafeOrigin`), and [screen_probe_update.comp.slang](../../shaders/diffuse_gi/screen_probe_update.comp.slang) (`computeSafeSurfaceOrigin`), initialize fallback `conf = 0.0` so static origins where all `occ[0..3]` are occupied report `conf = 0.0` (matching the dynamic-body path).
  - In `surfel_spawn.comp.slang`, when `constOverride < 0.0` and `!pixDynMotion`, reject candidate pixels whose static `offs[0..3]` are all occupied in `bomWords` so the tile reduction picks an adjacent unobstructed pixel instead of wasting a slot on a permanently buried corner (when `hasDynamicBodies` is true, demote priority rather than blocking dynamic spawns); and when `safeOrigin.w <= 0.01`, never set `kSurfelFlagHasValidIrr` via neighbor seeding.
  - In `screen_probe_update.comp.slang`, gate cosine supplement execution on `gRayOriginAndConf.w > 0.01` so buried screen probes defer cleanly via `coverage = 0.0`.
- **R2 (`s = 0` occupied-origin defense-in-depth in cosine DDA):** In [surfel_light.comp.slang](../../shaders/diffuse_gi/surfel_light.comp.slang) and [screen_probe_update.comp.slang](../../shaders/diffuse_gi/screen_probe_update.comp.slang), if a non-continued `traceBomDdaBounded` hit returns `hit.tWorld <= 0.0` (ray originated inside an occupied BOM voxel), discard the ray (`sW = 0.0`, `obsW = 0.0`) rather than committing a `0.65`-weight backface-black sample.
- **R3 (Area-light BOM shadow step cap):** In [light_surfaces.comp.slang](../../shaders/diffuse_gi/light_surfaces.comp.slang), replace the hardcoded `48u` step cap in `traceAreaLightBomShadow` with `max(n + (n >> 1u), 96u)` (`144u` at `96³`, `192u` at `128³`, `96u` at `64³`).
- **R4 (Deterministic Fibonacci 16-axis ROMA lattice):** In [diffuse_gi_voxelizer.cpp](../../src/runtime/src/diffuse_gi_voxelizer.cpp) (`generateBoxProjectedRomaAxes`, preserving its existing C++ signature), generate the 16 hemisphere axes via a centered Fibonacci lattice (`cosTheta_k = (k + 0.5) / 16.0`, `phi_k = (k + 0.5) * goldenAngle + seedTwist` with `seedTwist = 0.0` for default seed `20261220U`, and deterministic `[0, 2π)` twist for custom seeds), then sort each 4-axis elevation band (`k ∈ [4b, 4b+3]`) by azimuth `atan2(wz, wx)` so `ScreenProbe`'s 4×4 checkerboard parity `((tid >> 2) + (tid & 3)) & 1` alternates azimuth in every elevation band.
- **R5 (Quantitative acceptance targets):**
  - Zero dead-black surfels (`ws > 0.5 && gpuY < 0.002 && refY > 0.01`) on `cornell`, `cornell_partition`, and `mesh_room` `S-ADAPT`.
  - `cornell/front` `Dark Exc p95` reduced by `>= 30%` relative to pre-change (`28.8%`) and `S-ADAPT` / `W-DDA` `NRMSE` improved on both `cornell/front` and `mesh_room/front`.
  - `mesh_room/front` `S-ADAPT` back-wall (`sid=0`) darkening improved substantially (from `-15.2%` toward `0%`).
  - `pbr_material_demo` (`S-ADAPT`), `cornell/offscreen_red`, `cornell_light_step` (`T90`, convergence), and all 3 control experiments (`constant_field`, `zero_light`, `light_scale_2x`) remain passing with no bias regression `> 3 pp`. On `pbr_material_demo`, `W-ROMA`/`W-DDA` unmasks the [KL-1](../architecture/gi_reference_known_limitations.md) conservative `96³` voxel-shell + `0.56 m` probe-grid overestimation (`+27.6% / +29.4%`) previously cancelled by the legacy random-axis `-25.4%` angular-hole underestimation (Fibonacci `fib(0°)` matches 512-ray voxel-shell integration within `+0.6%`) and is documented under KL-1 rather than overfit via a scene-specific twist.
  - Unit tests verify Fibonacci 16-axis full-set and 8-ray parity isotropy (`min_sep >= 20°`, `max_hole <= 28°`, both 8-ray parities `min_sep >= 30°`, `max_hole <= 45°`).

### Non-functional

- **Performance:** Zero extra runtime cost for R1, R2, and R4 (`surfel_spawn` adds 4 L1-cached `bomWords` reads only on eligible low-coverage candidate threads). R3 increases worst-case `light_surfaces.comp.slang` shadow steps from `48` to `144` only when `areaCount > 0` and only on unoccluded/far-occluded rays (early-outs on near hit or volume exit; zero cost when `areaCount == 0`).
- **Memory:** Zero VRAM, buffer-layout, or push-constant changes.
- **Portability:** Pure Vulkan 1.0 compute shaders + C++20; identical on Windows, Android, and Linux headless (`lavapipe`).

## Proposed Design

- **Shaders:** Update `computeSurfelSafeOrigin` / candidate check in `surfel_spawn.comp.slang`, `computeMaintainSafeOrigin` in `surfel_maintain.comp.slang`, `computeSafeSurfaceOrigin` / supplement gate / `tWorld <= 0.0` guard in `screen_probe_update.comp.slang`, `tWorld <= 0.0` guard in `surfel_light.comp.slang`, and `maxSteps = max(n + (n >> 1u), 96u)` in `light_surfaces.comp.slang`.
- **Voxelizer:** Replace the `xorshift32` 4×4 loop in `generateBoxProjectedRomaAxes` with the centered Fibonacci hemisphere + per-band azimuth sort, preserving `boxSpan` and `RomaAxisGpu` packing.
- **Tests:** Add CPU unit tests in `tests/runtime/diffuse_gi_voxelizer_tests.cpp` for Fibonacci 16-axis + 8-ray parity isotropy and determinism; run existing GPU `[diffuse_gi]` tests (including Wave 17B, ScreenProbe, Surfel, and GI regression) under Fatal VVL + Sync Validation.

## Architectural Impact

Yes — modifies the deterministic 16-axis ROMA direction distribution contract in `diffuse_gi_voxelizer` and the static buried-origin deferral / `s = 0` ray-rejection contract across Surfel and ScreenProbe GI shaders. Recorded in [ADR 0410](../adr/0410-deterministic-fibonacci-roma-axes-and-buried-origin-deferral.md). No module boundary, public API signature, buffer layout, or third-party dependency changes.

## Alternatives Considered

- **Tangential normal escape in `computeSurfelSafeOrigin`:** Moving a static surfel sideways into empty space decouples its ray origin from its anchor plane and risks leaking across thin corners; rejecting buried spawn pixels and setting `conf = 0.0` is simpler and leak-free.
- **Icosahedron+Dodecahedron (32-vertex) canonical axes:** Lower `min_sep` (`10.8°` vs `20.7°`) and larger covering hole (`32.4°` vs `26.7°`) than Fibonacci hemisphere, and performed worse on both `cornell` and `mesh_room` benchmarks.
- **Per-probe rotated BOM-DDA directions in `world_probe_update`:** Would diverge `W-DDA` from `W-ROMA` and add per-probe temporal noise without helping `W-ROMA` or Spec 0377 continuation; deferred to future work if needed.

## Testing & Verification Plan

- Unit tests: `atlantis_runtime_tests "[diffuse_gi][voxelizer]"` (new Fibonacci 16-axis + 8-ray parity isotropy & seed determinism tests) and `atlantis_renderer_tests "[diffuse_gi]"`.
- GPU headless tests with `ATLANTIS_VVL_FATAL=1` and `VK_LAYER_VALIDATE_SYNC=1`: `atlantis_vulkan_backend_tests "[diffuse_gi]"` (covering WorldProbe, ScreenProbe, Surfel, Wave 17B, and GI regression).
- GI Reference full profile (on top of Spec 0381): `python tools/perf/gi_reference/run.py --profile full` verifying R5 targets and zero dead-black surfels.
- GI regression script: `python tools/perf/run_gi_regression.py --mode headless`.

## Risks & Open Questions

- **Risk (Wave 17B / GPU test thresholds):** Changing ROMA axes alters ray-hit alignment in synthetic GPU tests (`surfel_gi_gpu_tests`, `screen_probe_hybrid_gpu_tests`, `gi_regression_baseline_gpu_tests`). Must run full `[diffuse_gi]` GPU suite with VVL/sync validation and inspect any sensitivity rather than assuming pass.
- **Risk (`light_surfaces` cost on multi-area-light scenes):** `maxSteps = 144` only runs on area-light scenes (`areaCount > 0`); Bistro has zero area lights (`areaCount == 0`, zero cost).
- **Open questions:** None.

## Out of Scope / Future Work

- Per-probe rotated directions for `W-DDA` world probes.
- Locking an approved GI Reference quality baseline after Specs 0381–0382 land.
