# Plan: Diffuse GI Deterministic Rotation, Exact BOM-DDA, Dynamic Spawn & Temporal Test Hardening (Wave 23 PR B)

- **Spec:** [Spec 0391](../specs/0391-diffuse-gi-deterministic-rotation-dda-spawn-and-tests.md)
- **ADR:** [ADR 0416](../adr/0416-bitmap-cursor-surfel-rotation-exact-dda-and-frozen-diag-scope.md)
- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Joint Human Review:** Approved (`slmao`, 2027-01-02)

## Objective

Implement Wave 23 PR B (`P1-1`, `P1-2`, `P1-3`, `P1-4`, `P1-6`, `P2-1`, `P2-2`, `P2-3`, `P2-4`) cleanly with red-first negative tests (`B00`, `B11`–`B14`, `B21`–`B26`, `B31`–`B32`, `B41`–`B45`, `B51`–`B52`, `B61`–`B62`), zero new VRAM/dispatches, and verification under PR A's hardened GI Reference gate.

## Milestones / Task Breakdown

1. **B0 — Headless `[diffuse_gi]` restoration (`R0`, `P1-6`):**
   - Add `.finalColorState = ResourceState::TransferSource` in `tests/vulkan_backend/specular_gi_gpu_tests.cpp`.
   - Verify `[diffuse_gi][surfel]` and `[diffuse_gi]` run clean with Fatal VVL + Sync.
2. **B1 — Deterministic candidate bitmap + persistent cursor rotation (`R1`, `P1-1`):**
   - Add `kMetaRotateCursor = 13u` and `kMetaRotateBitmapBase = kMetaUpdateQueueBase + 7168u` in `shaders/diffuse_gi/surfel_common.slang`.
   - Update `surfel_tile_depth.comp.slang` (exclude `meta[13]` from per-frame clear, reset only on pool/scene reset, stride-clear `1024` bitmap uints when `B > 0`), `surfel_maintain.comp.slang` (`InterlockedOr` into bitmap), and `surfel_tile_prefix.comp.slang` stage 1 (load registers -> `AllMemoryBarrierWithGroupSync()` -> popcount exclusive scan -> cyclic-rank write + cursor update + `kMetaUpdateRotateCount` publish).
   - Add `B11`–`B14` CPU ring-order + GPU full-pool/queue/cursor/aliasing tests.
3. **B2 — Exact slab-clipped BOM-DDA (`R2`, `P1-2`):**
   - Harden `traceBomDdaBounded` in `shaders/diffuse_gi/roma_trace.slang` (normalized direction, parallel slab test, exact `tEnter` entry, simultaneous tie-crossing, `max(tCurr, tEnter) < min(tNext, tExit, tMaxLimit)`, interior-only `originOccupied`, unified seam cell check).
   - Add test-only compute harness including production `roma_trace.slang` + independent FP64 ray-AABB oracle covering `B21`–`B26` and seeded random octant sweeps (`64/96/128`).
4. **B3 — Dynamic `surfel_spawn` decoupling & `surfelStableKey` mixing (`R3`, `P1-3`, `P2-3`):**
   - Decouple `regular` (`inQuadPhase`, `frameIdx >> 2u`) and `fast` (`hasDynamicBodies && checkerboard && !regular`, `cov < 0.05`) in `shaders/diffuse_gi/surfel_spawn.comp.slang`.
   - Replace XOR combination in `surfelStableKey` (`shaders/diffuse_gi/surfel_common.slang`) with sequential avalanche mixing.
   - Add `B31`–`B32` coverage & hash-separation tests.
5. **B4 — Wave 17B temporal evaluator & injected negative tests (`R4`, `P1-4`):**
   - Extract pure temporal/motion/light-step evaluator in `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`, add border/peak/per-frame-`meta[12]`/all-8-motion-frames/independent-steady-`Y1`/two-sided-band/blackout checks, and add `B41`–`B45` negative fault tests.
6. **B5 — Scoped frozen diagnostics & zero-support vs valid-black (`R5`, `P2-1`, `P2-4`):**
   - Add RAII freeze guard in `tests/runtime/gi_reference/capture_scene.cpp` and explicit Deferred-ProbeWorld/ProbeSurfel-only guard in `diffuse_gi.cpp` / `renderer.cpp` / `scene_render_pipeline.cpp` (rejecting Hybrid / uninitialized views).
   - Fix zero-support vs valid-black handling in `shaders/diffuse_gi/screen_probe_update.comp.slang` and `shaders/diffuse_gi/surfel_light.comp.slang`.
   - Add `B51` (zero-byte GI buffer diff across reordered frozen reads + Hybrid refusal) and `B52` (zero-support vs valid-black recovery) tests.
7. **B6 — Bounded total displacement & edge-only seam pullback on CPU reference (`R6`, `P2-2`):**
   - Update `offsetPrimaryBounceOrigin` (`cornell_scene.h`) and edge-proximity callers (`cornell_lighting_reference.cpp`, `triangle_reference.cpp`, `reference_scene.cpp`); add `B61`–`B62` tests and verify `ref_digest` impact against the committed AMD baseline.
8. **Verification, docs & PR:**
   - Run full native CPU/GPU suites (Fatal VVL + Sync), PR A's hardened `run.py --profile full --baseline ... --require-baseline`, and `run_gi_regression.py`.
   - Mark Spec 0391 / Plan 0391 `Approved` and ADR 0416 `Accepted`, update `docs/specs/README.md` & `docs/adr/README.md` (preserving CRLF), push, open PR, and verify Linux CI 5/5 green.

## Files / Modules Touched (expected)

- `shaders/diffuse_gi/surfel_common.slang`
- `shaders/diffuse_gi/surfel_tile_depth.comp.slang`
- `shaders/diffuse_gi/surfel_maintain.comp.slang`
- `shaders/diffuse_gi/surfel_tile_prefix.comp.slang`
- `shaders/diffuse_gi/surfel_spawn.comp.slang`
- `shaders/diffuse_gi/surfel_light.comp.slang`
- `shaders/diffuse_gi/screen_probe_update.comp.slang`
- `shaders/diffuse_gi/roma_trace.slang`
- `tests/vulkan_backend/roma_trace_test.comp.slang` & `tests/vulkan_backend/CMakeLists.txt` (test-only compute fixture including production `roma_trace.slang` & `surfel_common.slang`, keeping `shader_manifest.json` and SDK bundles clean)
- `src/renderer/include/atlantis/renderer/diffuse_gi.h`
- `src/renderer/src/diffuse_gi.cpp`
- `src/renderer/src/renderer.cpp`
- `src/renderer/src/scene_render_pipeline.cpp`
- `tests/renderer/diffuse_gi_oracle/cornell_scene.h`
- `tests/renderer/diffuse_gi_oracle/cornell_lighting_reference.cpp`
- `tests/renderer/diffuse_gi_oracle/triangle_reference.cpp`
- `tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp`
- `tests/renderer/diffuse_gi_tests.cpp`
- `tests/runtime/gi_reference/capture_scene.cpp`
- `tests/runtime/gi_reference/reference_scene.cpp`
- `tests/runtime/gi_reference/reference_scene_tests.cpp`
- `tests/vulkan_backend/specular_gi_gpu_tests.cpp`
- `tests/vulkan_backend/surfel_gi_gpu_tests.cpp`
- `docs/specs/0391-diffuse-gi-deterministic-rotation-dda-spawn-and-tests.md`
- `docs/plans/0391-diffuse-gi-deterministic-rotation-dda-spawn-and-tests.md`
- `docs/adr/0416-bitmap-cursor-surfel-rotation-exact-dda-and-frozen-diag-scope.md`
- `docs/specs/README.md`
- `docs/adr/README.md`

## Sequencing & Dependencies

Depends on merged Wave 23 PR A ([Spec 0389](../specs/0389-gi-reference-gate-integrity.md), `4f500eba`). Wave 23 PR C (hardware qualification, multi-area-light stress fixture, KL-1 doc update) follows after PR B merges.

## Verification Checklist

- [x] `B00` (`R0`): `[diffuse_gi][surfel]` (6/6) and `[diffuse_gi]` (15/15, `588,870` assertions) pass with zero skips and zero Fatal VVL / Sync errors.
- [x] `B11`–`B14` (`R1`): CPU ring-order + GPU `surfel_tile_depth` 1x1 stride-clear & `surfel_tile_prefix` stage 1 (`64+64+1`, warmup `B=0`, `8192/6144/2048` tail-aliasing, `OpControlBarrier Device+UniformMemory|WorkgroupMemory|AcquireRelease`) pass; `+0 B` VRAM, `+0` dispatches confirmed.
- [x] `B21`–`B26` (`R2`): Production `roma_trace.slang` GPU differential test matches FP64 ray-AABB oracle across all fixed counterexamples and `1,450+` seeded random octant rays (`64/96/128`, cubic + anisotropic).
- [x] `B31`–`B32` (`R3`): Dynamic `surfel_spawn` `256/256` coverage across all 4 tile parities (`17×19` edge-safe) and `surfelStableKey` GPU/CPU bit-exact parity + collision separation pass.
- [x] `B41`–`B45` (`R4`): Wave 17B temporal evaluator passes live 128f / 8-frame post-motion / independent-`Y1` light-step GPU runs and rejects all 5 injected faults (`B41`–`B45`).
- [x] `B51`–`B52` (`R5`): Frozen diagnostics readback shows `0`-byte mutation across all 10 GI buffers (reordered passes), rejects `ProbeHybrid` & uninitialized views, and separates zero-support from valid-black on both `surfel_light` and `screen_probe_update`.
- [x] `B61`–`B62` (`R6`): CPU bounce-origin thin-occluder & tight-`openDist` (`1.2 µm`) tests + coplanar-diagonal & corner-seam assertions pass (`atlantis_gi_reference_tests` 359,918 assertions, `atlantis_gi_reference_scene_tests` 84 assertions); `ref_digest` shifts on all 5 `full` cases with `< 0.0008%` (`< 8 ppm`) `ref_mean_Y` delta (committed AMD baseline preserved untouched for Wave 23 PR C qualification).
- [x] End-to-end GI Reference & Linux CI: PR A's hardened `run.py --profile full --baseline ... --require-baseline` ran on RX 7900 XT (`Tool: pass`, `Reference: ok`, `T90 = 1`, `Controls 3/3 pass`, `Approved Baseline: True`, `Exit: 3` strictly due to expected `R6` `ref_digest` change), `test_compare.py` `20/20` pass, `run_gi_regression.py` passes, `git diff --check` clean, and Linux CI verified on PR.

## Rollback Plan

Revert the PR commit (or individual milestone commits inside PR B); zero baseline JSON files, asset formats, or C ABI signatures are modified.

## Definition of Done

Follows [docs/process/definition-of-done.md](../process/definition-of-done.md).
