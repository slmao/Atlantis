# ADR 0411: Spatial-Keyed Surfel Determinism, Exact BOM-DDA Bounds, and Frozen-State GI Readback

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** Atlantis Owner
- **Related Spec:** [Spec 0384](../specs/0384-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md)

## Context

The Wave 22 independent audit (`579e0a9f`) exposed four architectural/contract gaps across the Diffuse GI shaders, ROMA voxelizer, and GI Reference diagnostics pipeline:

1. **Non-deterministic slot-ID coupling & `independent_replay` diagnostics:** `surfel_light` cosine strata and `surfel_maintain` rotation scheduling keyed off GPU atomic free-stack `surfelId`, causing `7.76 pp` multi-process Bias spread at `320×240` (`pbr_material_demo`). In addition, `capture_scene.cpp` captured `ww`, `ws`, and `surfel_gi` via 3 fresh `runFreshSequence` replays, producing cross-replay `ws + ww > 1.002` invariant failures (`cornell_partition`) and `5.25%` sibling residuals.
2. **Inexact BOM-DDA origin/boundary/limit semantics:** `traceBomDdaBounded` shifted `pStart` by `+1e-4` (misclassifying `1–99 µm` empty gaps before walls as `tWorld = 0` buried origins), returned `kTraceMaxSteps` without testing the boundary voxel `v` (allowing ROMA continuation to skip a solid wall at step 64), and ignored `tLimit` in area-light shadow rays (forcing unnecessary work past the light while `1.5n` still truncated 3D diagonals).
3. **Coupled AO/energy normalization & spawn jitter:** `surfel_light` divided `aoW = 1.0` visibility sums by energy weights `ddaSumW` (`0.6`/`0.65`/`0.0`), and `surfel_spawn` reused the 4-phase tile bits for sub-tile pixel `jitter`, locking static tiles onto `64/256` pixels.
4. **Seed-dependent ROMA checkerboard parity flip (amending ADR 0410 D1):** Adding `seedTwist` before per-band `atan2` sorting wrapped azimuth bands across `-π`, degrading 8-ray `ScreenProbe` parity on non-default seeds (`12345U`: `min_sep` `33.7° -> 20.66°`, exact Voronoi `max_hole` `44.7° -> 53.7°`).

## Decision

1. **Spatial-keyed Surfel determinism (`surfelStableKey`):** Decouple `surfel_light` cosine sampling and `surfel_maintain` rotation cadence from GPU atomic slot `surfelId` by hashing quantized world position (`1 cm`) + packed octahedral normal (`surfelStableKey(pos, packedNormal)` in `surfel_common.slang`).
2. **Read-only frozen-state GI diagnostics (`ProbeWorldGiResources::readOnlyDebugFreeze`):** Add a CPU-side render-graph freeze flag to `ProbeWorldGiResources` and `DeferredProbeWorldGiInput` that skips all GI compute update passes, binds the already-converged probe/surfel buffers, and suppresses `advanceFrame()`, allowing diagnostic debug views (`WorldWeight`, `ScreenWeight`, `ScreenOnlyGi`) to read the exact same GPU state as `GiOnly` (`"diagnostics_replay": "same_state_frozen"`).
3. **Exact BOM-DDA origin/boundary/limit contract (amending ADR 0407 D1):** `traceBomDdaBounded` initializes `v` from exact un-shifted `origin` when `tEnter == 0` (reporting explicit `bool originOccupied`), terminates immediately at `min(tExit, tMaxLimit)`, and tests the exit boundary cell `v` before returning `kTraceMaxSteps`. Area-light and Pure GI Card shadows pass `tLimit` and `3n` safety caps.
4. **Independent AO denominator, decoupled spawn jitter, and sort-then-twist ROMA axes (amending ADR 0410 D1):** `surfel_light` normalizes AO by dedicated `ddaAoWeightSum` with `contactR`-aware continued distance; `surfel_spawn` shifts `jitter` to `frameIdx >> 2u` (static) / `>> 1u` (dynamic) and rejects non-dynamic buried-static candidates pre-allocation; `generateBoxProjectedRomaAxes` sorts the 4 azimuth bands at `twist = 0.0` before rotating `(wx, wz)` by `seedTwist`.

## Consequences

### Positive

- Eliminates slot-ID-induced RNG/rotation variance and eliminates cross-replay `ws + ww` / `surfel_gi` diagnostic mismatches while cutting `gi_reference --profile full` GPU capture passes by ~3×.
- Eliminates 64-step continuation wall escapes, `1–99 µm` near-contact false discards, AO denominator inflation, 3D diagonal area-light shadow leakage, static `64/256` tile lock-in, and non-default seed checkerboard parity flips at `+0 B` VRAM.

### Negative / Trade-offs

- `surfel_light` adds `64 B` of groupshared memory (`gRayAoWeight[16]`) and 1 boundary `bomWords` check on `kTraceMaxSteps` rays; `surfel_spawn` visits all `256` pixels per tile over 16 frames instead of `64`, which can slightly increase settled surfel counts within the existing `16/tile` cap.
- `surfelStableKey` decouples sampling/rotation from atomic slot indices, but GPU atomic allocation order under `spawnBudget` cap or tile `maxEntries` cap remains parallel in production.

## Alternatives Considered

- **Full deterministic prefix-sum surfel allocation in production:** Adds an extra compute pass and scratch buffer every frame; spatial-keyed RNG/rotation + frozen diagnostics captures the primary determinism win at zero pass/VRAM cost.
- **Keep `tWorld > 0.0` heuristic without `originOccupied`:** Cannot distinguish `1–99 µm` empty-space gaps from genuinely buried origins when `pStart` uses `+1e-4`.
