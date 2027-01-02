# Plan: Diffuse GI Shader Hardening, Spatial-Keyed Surfel Determinism, and Frozen-State Diagnostics

- **Spec:** [Spec 0384](../specs/0384-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Approved (2027-01-02)

## Objective

Implement Spec 0384 / ADR 0411 to close all remaining Wave 22 audit production shader, ROMA axis, and S-ADAPT determinism/replay findings (`P0-4`, `P1-2`–`P1-6`, `P2-2`, `P2-6`, `P3-1`).

## Milestones / Task Breakdown

1. **BOM-DDA exact origin, `tMaxLimit`, and continuation boundary check (`R1`, `R3`):**
   - Add `bool originOccupied` to `RomaTraceHit` and update `traceBomDdaBounded` + `traceAreaLightBomShadow` in `shaders/diffuse_gi/roma_trace.slang`.
   - Raise `light_surfaces.comp.slang` area-light shadow cap to `n * 3u`.
2. **Surfel determinism, AO denominator, and spawn/maintain hardening (`R1`–`R4`, `R7`):**
   - Add `surfelStableKey(float3 pos, uint packedNormal)` in `shaders/diffuse_gi/surfel_common.slang`.
   - Update `shaders/diffuse_gi/surfel_light.comp.slang`: spatial-keyed `sampleSurfelCosineDir`, `!hit.originOccupied`, Pure GI Card NEE `tLimit` + `3n`, separate `gRayAoWeight[16]` / `ddaAoWeightSum`, `contactR`-aware `cVis` on `pastBound` hits, and accurate line 552 comment.
   - Update `shaders/diffuse_gi/surfel_maintain.comp.slang`: spatial-keyed rotation schedule.
   - Update `shaders/diffuse_gi/surfel_spawn.comp.slang`: decouple `jitter` via `frameIdx >> 2u` / `>> 1u`, and reject non-dynamic buried-static pixels before allocation.
3. **ScreenProbe zero-support & unsafe-origin guards (`R1`, `R5`):**
   - Update `shaders/diffuse_gi/screen_probe_update.comp.slang`: `!hit.originOccupied`, guard zero-support supplement replacement (`ddaSumW > 1e-6`), and freeze history with `finalConf = 0.0` on unsafe origins.
4. **Sort-then-twist Fibonacci ROMA axes & exact Voronoi test (`R6`):**
   - Update `generateBoxProjectedRomaAxes` in `src/runtime/src/diffuse_gi_voxelizer.cpp` to sort bands at `twist = 0.0` before rotating by `seedTwist`.
   - Upgrade `tests/runtime/diffuse_gi_voxelizer_tests.cpp` with exact spherical Voronoi covering radius checks on default (`20261220U`) and custom (`12345U`) seeds.
5. **Same-state frozen diagnostics readback (`R7`):**
   - Add `bool readOnlyDebugFreeze = false;` to `ProbeWorldGiResources` and `DeferredProbeWorldGiInput` (`src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/diffuse_gi.cpp`, `src/renderer/src/renderer.cpp`).
   - Update `tests/runtime/gi_reference/capture_scene.cpp` to capture `gi`, `ww`, `ws`, and `surfel_gi` from the same converged `SceneRenderView` (`"diagnostics_replay": "same_state_frozen"`).
6. **Tests & docs (`R7`):**
   - Add R1–R4 model/contract unit tests in `tests/renderer/diffuse_gi_tests.cpp`.
   - Update `docs/architecture/gi_reference_known_limitations.md` (document `320×240` KL-1 expectation vs Spec 0377 `+25%` note and `80×60` P2-6 curvature note) and register Spec 0384 in `docs/specs/README.md`.
7. **Build & full verification:**
   - Rebuild shaders + Release binaries; run unit tests, Fatal VVL + Sync GPU `[diffuse_gi]` (including 5× `[diffuse_gi][surfel]`), `run_gi_regression.py --mode headless`, `gi_reference/run.py --profile smoke` & `--profile full`, and 5-run multi-process repeatability check on `pbr_material_demo` (`80×60` and `320×240`).

## Files / Modules Touched (expected)

- `shaders/diffuse_gi/roma_trace.slang`
- `shaders/diffuse_gi/light_surfaces.comp.slang`
- `shaders/diffuse_gi/surfel_common.slang`
- `shaders/diffuse_gi/surfel_spawn.comp.slang`
- `shaders/diffuse_gi/surfel_maintain.comp.slang`
- `shaders/diffuse_gi/surfel_light.comp.slang`
- `shaders/diffuse_gi/screen_probe_update.comp.slang`
- `src/runtime/src/diffuse_gi_voxelizer.cpp`
- `src/renderer/include/atlantis/renderer/diffuse_gi.h`
- `src/renderer/src/diffuse_gi.cpp`
- `src/renderer/src/renderer.cpp`
- `tests/runtime/gi_reference/capture_scene.cpp`
- `tests/runtime/diffuse_gi_voxelizer_tests.cpp`
- `tests/renderer/diffuse_gi_tests.cpp`
- `docs/architecture/gi_reference_known_limitations.md`
- `docs/specs/0384-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md`
- `docs/plans/0384-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md`
- `docs/adr/0411-spatial-keyed-surfel-determinism-exact-dda-bounds-and-frozen-gi-readback.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

Depends on merged [Spec 0383](../specs/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md) (`PR #831`) for strict comparator validation, 4-variant PBR `full` coverage, and Linux Tier 2 `[diffuse_gi][surfel]` CI.

## Verification Checklist

- [x] Unit tests (`R1`–`R4`, `R6`): `atlantis_runtime_tests "[diffuse_gi][voxelizer]"` (`15,608` assertions, exact Voronoi + `20261220U`/`12345U` parity) and `atlantis_renderer_tests "[diffuse_gi]"` (`1,418` assertions) pass.
- [x] Headless GPU + Fatal VVL + Sync (`R1`–`R7`): `ATLANTIS_VVL_FATAL=1 VK_LAYER_VALIDATE_SYNC=1 atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"` (`556,101` assertions) and 5× consecutive `[diffuse_gi][surfel]` (all `89,640` assertions) pass with zero VVL/Sync errors.
- [x] GI regression (`R1`–`R7`): `python tools/perf/run_gi_regression.py --mode headless` passes (`shader_system_budgets` + `headless_gi_baseline_gpu`).
- [x] GI Reference (`R7`): `run.py --profile smoke` (Fatal VVL + Sync) and `--profile full` exit `0` with `"diagnostics_replay": "same_state_frozen"` across all 20/20 bundles (`max(ws+ww) = 1.000000`, `max|gi - surfel_gi|@ws=1 = 0.000000e+00`); 5-run `pbr_material_demo` `S-ADAPT` repeatability is bit-for-bit identical at `80×60` (`+16.63%`, `0.00 pp`) and `320×240` (`+18.25%`, `0.00 pp`, `max_px_diff = 0`).
- [ ] Linux CI: `Docs & Script Hygiene`, `Linux Debug (Tier 1 + Tier 2 Fatal VVL with [diffuse_gi][surfel])`, and `Linux Release SDK` all green.

## Rollback Plan

Revert the PR commit; no persistent asset formats, GPU buffer layouts, or C ABI signatures change.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md). Hardware Bistro 1080p `--gate` remains explicitly disclosed as unmeasured on this driver (`P1-7`).
