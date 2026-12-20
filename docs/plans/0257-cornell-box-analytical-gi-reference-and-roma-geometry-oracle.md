# Plan 0257 — Cornell Box Analytical GI Reference and ROMA Geometry Oracle

- **Spec:** [Spec 0257](../specs/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Joint Human Review:** Approved (slmao, 2026-12-20; joint approval of Spec 0257 + Plan 0257 authorizing implementation)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement the GPU-independent C++20 Cornell Box analytical scene description, CPU ROMA/DDA geometry oracle, `32×32` area-light direct radiance generator, and offline single-bounce linear GI reference suite defined in [Spec 0257](../specs/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md), ready for reuse by Spec 0258's GPU ROMA GI tests.

## Milestones / Task Breakdown

1. **M1 — Canonical Cornell Scene & Dual-Camera Fixture (R1):**
   - Implement `cornell_scene.{h,cpp}` with exact room/box/optional-partition oriented rectangles (`0..16` stable surface IDs), linear Lambertian albedos, `1.30 × 1.05 m` overhead emitter rectangle + emitter-patch mask, exact ray-rectangle intersection, conservative rectangle-vs-voxel SAT overlap, and locked `CamFront` / `CamOffscreenRed` camera matrices.
2. **M2 — Deterministic BOM, Axis Table & ROMA-1Z/2Z/DDA Oracle (R2):**
   - Port and structure `roma_geometry_oracle.{h,cpp}` from `Cornell_ROMA_ProbeCheck.cpp`: packed bit-column BOM (`64/96/128`), deterministic stratified hemisphere axis table (seed `20261220u`), full-corner orthographic bounds, ROMA-1Z/2Z column builder (both lazy per-query and full-axis export for GPU parity), BOM-DDA reference, bit-scan self-tests, and 17×17 surface-ID confusion statistics.
3. **M3 — Analytical Area-Light Direct Radiance Maps & Single-Bounce Reference Renderer (R3, R4):**
   - Implement `cornell_lighting_reference.{h,cpp}`: deterministic 4×4 stratified rectangular area-light direct irradiance with analytical occlusion, `32×32` (and optional `64×64`) per-face `LdirectOut` linear/FP16-quantized maps, constant-field/black-field integrator checks, and fixed-seed cosine-weighted single-bounce path tracer outputting linear Direct, GI-only, Depth, World Normal, Surface ID, and region-mean stats.
4. **M4 — Catch2 Unit Suite & Opt-In Standalone Exporter (R1–R5):**
   - Add `tests/renderer/diffuse_gi_oracle/cornell_gi_oracle_tests.cpp` registered in `tests/renderer/CMakeLists.txt` (CPU-only, no `gpu` label, `< 5 s` Release runtime).
   - Add `EXCLUDE_FROM_ALL` CLI `atlantis_cornell_gi_reference` (`cornell_gi_reference_main.cpp`) exporting linear `.bin`/preview `.ppm` + provenance `.json` for `CamFront` and `CamOffscreenRed` into a caller-specified output directory.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `tests/renderer/diffuse_gi_oracle/cornell_scene.{h,cpp}` | Canonical 17-rectangle Cornell Box geometry, optional thin partition, materials, emitter mask, SAT overlap, `CamFront`/`CamOffscreenRed` | R1 |
| `tests/renderer/diffuse_gi_oracle/roma_geometry_oracle.{h,cpp}` | Packed BOM (`64/96/128`), axis generator (`20261220u`), ROMA-1Z/2Z builder/tracer, BOM-DDA tracer, 17×17 surface-ID confusion stats, GPU-upload export buffers | R2 |
| `tests/renderer/diffuse_gi_oracle/cornell_lighting_reference.{h,cpp}` | 4×4 stratified area-light direct irradiance, `32×32`/`64×64` surface radiance maps, FP32/FP16 constant/black invariants, single-bounce path tracer + region stats | R3, R4 |
| `tests/renderer/diffuse_gi_oracle/cornell_gi_oracle_tests.cpp` | GPU-independent Catch2 test suite covering bit-scan, `128³` 2Z FN/FP/late-hit gates, surface-ID confusion, direct-map finiteness, constant/black invariants, and ROI `1,024 vs 2,048 spp` convergence | R1–R4 |
| `tests/renderer/diffuse_gi_oracle/cornell_gi_reference_main.cpp` | `EXCLUDE_FROM_ALL` CLI exporter writing linear reference buffers, diagnostic previews, and JSON metadata for `CamFront` & `CamOffscreenRed` | R4 |
| `tests/renderer/CMakeLists.txt` | Register `atlantis_cornell_gi_oracle`, `atlantis_cornell_gi_oracle_tests`, and `EXCLUDE_FROM_ALL` `atlantis_cornell_gi_reference` | R5 |

## Sequencing & Dependencies

`M1` → `M2` & `M3` (independent after M1) → `M4`. Completely independent of [Spec 0256](../specs/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md) and may be implemented and merged in parallel.

## Verification Checklist

- [ ] `R1`: `cornell_gi_oracle_tests` validates all 17 surface IDs, emitter-patch masking, box guard-band exclusion (`1,144` volume probes), and confirms red wall lies outside `CamOffscreenRed` frustum while tall box red-facing side is visible.
- [ ] `R2`: Bit-scan edge tests pass for `N ∈ {64, 96, 128}`; `128³` ROMA-2Z volume FN < `0.1%`, FP < `3%`, late-hit > `2h` < `1%` reproduce `Cornell_ROMA_Results.csv`; 17×17 surface-ID confusion matrix sums match hit counts exactly; packed BOM + axis + column export buffers round-trip cleanly.
- [ ] `R3`: All 17 `32×32` direct radiance maps are finite, non-negative, zero on back/occluded faces, properly masked on the ceiling emitter patch, and scale linearly with unit light intensity.
- [ ] `R4`: Constant-field $L_0$ error `< 0.1%` (FP32) / `< 1%` (FP16), black-field literal `0` (`0` NaN/Inf); `1,024 vs 2,048 spp` region means agree within `< 1%` with red/green bleed on the expected white-box faces; `atlantis_cornell_gi_reference` exports complete buffers + provenance JSON for `CamFront` and `CamOffscreenRed`.
- [ ] `R5`: Windows Debug & Release Ninja builds pass with `0` warnings; `ctest -LE gpu` (including `module_boundary_tests`) passes; zero production files, shaders, assets, or goldens modified.

## Rollback Plan

Revert the PR commit(s): removes `tests/renderer/diffuse_gi_oracle/` and its `tests/renderer/CMakeLists.txt` registration with zero impact on engine libraries, assets, or goldens.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: documentation/test-only C++20 oracle with no GPU or frame-path changes, so image-regression and `--gate` checks are N/A (`atlantis_runtime --gate --applies` confirms non-applicability).
