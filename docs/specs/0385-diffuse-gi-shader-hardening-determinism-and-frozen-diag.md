# Spec: Diffuse GI Shader Hardening, Spatial-Keyed Surfel Determinism, and Frozen-State Diagnostics

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2027-01-02
- **Approved:** 2027-01-02 (joint human sign-off on Spec 0385 + Plan 0385 + ADR 0412)
- **Related Plan(s):** [Plan 0385](../plans/0385-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md)
- **Related ADR(s):** [ADR 0412](../adr/0412-spatial-keyed-surfel-determinism-exact-dda-bounds-and-frozen-gi-readback.md) (amends [ADR 0407](../adr/0407-directional-roma-far-field-continuation-for-bounded-cosine-dda.md) and [ADR 0410](../adr/0410-deterministic-fibonacci-roma-axes-and-buried-origin-deferral.md))

## Summary

Resolve the remaining Wave 22 independent audit (`579e0a9f`) production GI shader, ROMA axis, and determinism findings (`P0-4`, `P1-2`, `P1-3`, `P1-4`, `P1-5`, `P1-6`, `P2-2`, `P2-6`, `P3-1`): exact BOM-DDA origin/boundary/segment-limit checks, separated Surfel AO weight denominator, `tLimit` early-out + `3n` diagonal cap for area-light shadows, decoupled `surfel_spawn` phase-jitter and pre-allocation buried-static rejection, `screen_probe_update` zero-support/unsafe-origin guards, sort-then-twist Fibonacci seed parity invariance, spatial-keyed surfel RNG/rotation determinism, and same-state frozen GPU diagnostics readback.

## Motivation / Problem Statement

Independent audit (`579e0a9f`) and follow-up diagnostics verified eight concrete production defects:

1. **64-step continuation seam wall escape (P1-2):** `traceBomDdaBounded` exits at `kTraceMaxSteps` with `tWorld` equal to the entry of the first unchecked voxel `v`. Adding `+1e-4` places the continuation origin inside a solid wall at `v`, and `traceRomaAxis` (`ceil(z - 0.5)`) can skip that wall layer and falsely return `escape`.
2. **Surfel AO denominator & short diagonal `contactR` (P1-3, P3-1):** `surfel_light.comp.slang` weights continued rays with `aoW = 1.0` in `ddaVisSum` but divides by `ddaSumW` (which uses energy weights `sW ∈ {0.0, 0.6, 0.65, 1.0}`), inflating AO (e.g. `8 / 12.8 = 0.625` vs `0.50`). It also hardcodes `cVis = 1.0` on `pastBound` even when 64 diagonal steps in a small `128³` volume cover `< contactR` (`1.155 m < 1.5 m`), and line 552 misstates `ddaIndepW` inclusion.
3. **Area-light BOM shadow missing `tLimit` early-out and `3n` diagonal cap (P1-4):** `traceAreaLightBomShadow` passes `maxSteps = 1.5n` into `traceBomDdaBounded` without stopping at `tLimit`, wasting steps past the light on short rays while still capping out before distant occluders on 3D diagonals (`<= 3n` Manhattan steps, e.g. `199` at `96³`, `268` at `128³`). Pure GI Card NEE shadows in `surfel_light.comp.slang` also lack `tLimit` termination and use `64u`.
4. **`surfel_spawn` phase-jitter coupling & mixed dynamic invalid-slot churn (P1-5):** Both 4-phase tile selection and pixel `jitter` consume `frameIdx & 3`, locking static tiles onto the same `64/256` pixels forever. Under `hasDynamicBodies`, buried static pixels far from any dynamic body still win with `deficit = 1`, allocate a slot, receive `safeOrigin.w = 0`, stay permanently `active-invalid` (`urgent` every frame), and trigger repeated allocation every 2 frames.
5. **DDA `tEnter + 1e-4` near-contact discard & ScreenProbe zero-support overwrite (P1-6):** Shifting `pStart` by `+1e-4` before the first voxel test causes empty-space origins `1–99 µm` from an occupied wall to hit on `s = 0` with `tWorld = 0` and be falsely discarded by `hit.tWorld > 0.0`. In `screen_probe_update.comp.slang`, an all-invalid supplement (`ddaSumW == 0`) overwrites valid ROMA with black and sets `stickyCooldown = 7`, while `hasValidHist` forces `finalConf = max(coverage, 0.5)` even when `gRayOriginAndConf.w <= 0.01`.
6. **Non-default Fibonacci seed parity wraparound & lower-bound unit test (P2-2):** Adding `seedTwist` before per-band `atan2` sorting wraps bands across `-π`, swapping 8-ray checkerboard parity (`seed = 12345U` drops parity `min_sep` from `33.7°` to `20.66°` and raises exact Voronoi `max_hole` to `53.66°`). The unit test's 2000-point grid underestimates exact Voronoi covering radius (`26.7°` vs exact `27.933°`).
7. **S-ADAPT multi-process non-determinism & `independent_replay` diagnostic mismatch (P0-4):** `sampleSurfelCosineDir` and `surfel_maintain`'s rotation schedule key off GPU atomic free-stack `surfelId`, causing `7.76 pp` multi-run Bias spread on `pbr_material_demo` `320×240` (`+28.0%..+35.8%`, exceeding Spec 0377's `+25%` ceiling; unbounded 512-step DDA gives `+34.36%`, confirming KL-1 shell bias rather than continuation defect). Separately, `capture_scene.cpp` captures `ww`, `ws`, and `surfel_gi` in 3 fresh `runFreshSequence` replays, causing `ws + ww = 1.042 > 1.002` invariant failures (`cornell_partition`) and `5.25%` sibling residuals.
8. **`pbr_material_demo` `80×60` dark pixels `(45,18),(44,19),(45,19)` (P2-6):** Verified root cause — at `80×60`, a `0.60 m` radius surfel near the front pole of `sid=1` (`N ≈ (0,0,1)`, where `sid=0` is behind the hemisphere so valid GI is `0.0`) covers pixels `~35°` onto the sphere flank (`dot(N_pix, N_surfel) > 0.70`) with `ws = 1.0`; this is low-res surfel disk curvature smoothing, not buried-origin failure, and vanishes as `worldRadius` shrinks at `320×240` / `1080p`.

## Goals

- Close all verified shader correctness bugs (`P1-2`–`P1-6`, `P3-1`) with `+0 B` VRAM and minimal register overhead.
- Guarantee exact spherical Voronoi full-set and 8-ray checkerboard parity isotropy across all seeds in `generateBoxProjectedRomaAxes` (`P2-2`).
- Eliminate `surfelId`-coupled RNG/rotation non-determinism and eliminate `independent_replay` diagnostic mismatches via same-state frozen readback (`P0-4`), measurably reducing multi-process S-ADAPT variance.
- Document `320×240` `pbr_material_demo` KL-1 expectation vs Spec 0377's historical `+25%` note and the `80×60` P2-6 curvature explanation honestly.

## Non-Goals

- Changing surfel `maxWorldRadius` (`0.60 m`), `16×16` tile size, or modifying Spec 0379 KL-1 conservative voxelization geometry.
- Hardware Bistro 1080p `--gate` or multi-area-light GPU timing benchmarks (`P1-7`, deferred to a gate-capable machine/driver).
- 128-frame Wave 17B temporal jitter benchmark suite (`P2-3`) or cross-process file locking (`P2-5`).
- Freezing or committing a formal GI Reference quality baseline JSON.

## Requirements

### Functional

- **R1 (Exact DDA origin test, `tMaxLimit` early-out, and continuation boundary-cell check — P1-2, P1-6a):**
  - Extend `RomaTraceHit` in [roma_trace.slang](../../shaders/diffuse_gi/roma_trace.slang) with `bool originOccupied` (shader-local struct only, `+0 B` VRAM).
  - Update `traceBomDdaBounded(..., float tMaxLimit = 1e30)`:
    - When `tEnter == 0.0` (origin inside volume), initialize `v` from exact un-shifted `origin` (never `origin + dir * 1e-4`), check `bomWords` at `v` on `s = 0` (`originOccupied = true` if occupied), and step cleanly across voxel boundaries from exact `origin` so empty-space origins `1–99 µm` before a wall return `originOccupied = false` and exact positive `tWorld`.
    - Terminate with `kTraceEscape` immediately when `tCurr > min(tExit, tMaxLimit)`.
    - When the `maxSteps` loop exhausts at voxel `v` (`tCurr <= min(tExit, tMaxLimit)`), test `bomWords` at `v` once: if occupied, return `kTraceHit` (`tWorld = max(0.0, tCurr)`, `cell = v`, `originOccupied = false`); otherwise return `kTraceMaxSteps` (`tWorld = max(0.0, tCurr)`, `cell = v`, `originOccupied = false`), ensuring the continuation origin `origin + dir * (tWorld + 1e-4)` starts inside verified-empty cell `v`.
  - In [surfel_light.comp.slang](../../shaders/diffuse_gi/surfel_light.comp.slang) and [screen_probe_update.comp.slang](../../shaders/diffuse_gi/screen_probe_update.comp.slang), replace `(romaCont || hit.tWorld > 0.0)` with `(romaCont || !hit.originOccupied)`.
- **R2 (Separate Surfel AO weight denominator & `contactR` guard — P1-3, P3-1):**
  - In [surfel_light.comp.slang](../../shaders/diffuse_gi/surfel_light.comp.slang):
    - Store `aoW` in a separate `groupshared float gRayAoWeight[16]` (or accumulate `ddaAoWeightSum` from `aoW`) and compute `ddaAo = (ddaAoWeightSum > 1e-6) ? saturate(ddaVisSum / ddaAoWeightSum) : gRomaBentAndAo.w`.
    - On `pastBound` rays, compute `float effDist = romaCont ? (hit.tWorld + contHit.tWorld) : (hit.tWorld >= contactR ? contactR : max(hit.tWorld, contactR))` — specifically, for `romaCont` hits use `smoothstep(0.08 * contactR, contactR, hit.tWorld + contHit.tWorld)` (never hardcoding `1.0` when `hit.tWorld + contHit.tWorld < contactR`), while true escapes still contribute `cVis = 1.0`.
    - Correct the line ~552 comment to accurately distinguish `ddaIndepW` (excludes continued rays, `obsW = 0`) from `ddaSumW` (includes continued rays).
- **R3 (Area-light & Pure GI Card shadow `tLimit` early-out + `3n` diagonal cap — P1-4):**
  - In [roma_trace.slang](../../shaders/diffuse_gi/roma_trace.slang), pass `tLimit` into `traceBomDdaBounded(..., maxSteps, tLimit)` inside `traceAreaLightBomShadow`.
  - In [light_surfaces.comp.slang](../../shaders/diffuse_gi/light_surfaces.comp.slang), pass `n * 3u` (`288u` at `96³`, `384u` at `128³`) as the safety cap to `traceAreaLightBomShadow` (short rays stop immediately at `tLimit`).
  - In [surfel_light.comp.slang](../../shaders/diffuse_gi/surfel_light.comp.slang) Pure GI Card NEE shadow trace, pass `tLimit` and `wp.romaInfo.x * 3u` to `traceBomDdaBounded`.
- **R4 (`surfel_spawn` jitter decoupling & mixed dynamic buried-static rejection — P1-5):**
  - In [surfel_spawn.comp.slang](../../shaders/diffuse_gi/surfel_spawn.comp.slang):
    - Decouple pixel `jitter` from tile phase bits: `uint jStep = hasDynamicBodies ? (frameIdx >> 1u) : (frameIdx >> 2u); int2 jitter = int2(int(jStep & 1u), int((jStep >> 1u) & 1u));` so every static tile visits all `256/256` pixels over 16 frames (dynamic over 8 frames).
    - When `buriedStatic` is true under `hasDynamicBodies` (`pixDynMotion == 0u`), only keep the candidate if `maxDynSlot > 0u` and the candidate is on or within `0.95 m` of a dynamic body (`findTightestDynamicBody > 0u || isPointNearDynamicBody`); reject distant buried static pixels (`candKey = 0u`) before allocation so permanently invalid `active-invalid` slots are never allocated.
- **R5 (`screen_probe_update` zero-support preservation & unsafe-origin history handling — P1-6b):**
  - In [screen_probe_update.comp.slang](../../shaders/diffuse_gi/screen_probe_update.comp.slang):
    - Only replace ROMA `currIrr` / `coverage` with cosine supplement output when `ddaSumW > 1e-6`; if all 16 supplement rays were invalid (`ddaSumW <= 1e-6`), preserve ROMA `currIrr` / `coverage` and do not latch `stickyCooldown = 7`.
    - When `hasValidHist` is true and `gRayOriginAndConf.w <= 0.01` (buried/unsafe origin), freeze `finalIrr = histIrr` without blending black into history and set `finalConf = 0.0` (instead of `max(coverage, 0.5)`) so reconstruction falls back cleanly to WorldProbe.
- **R6 (Sort-then-twist Fibonacci ROMA parity invariance & exact Voronoi test — P2-2):**
  - In [diffuse_gi_voxelizer.cpp](../../src/runtime/src/diffuse_gi_voxelizer.cpp) (`generateBoxProjectedRomaAxes`), build the 16 centered Fibonacci directions at `twist = 0.0`, sort each 4-axis band by `atan2(wz, wx)`, and *then* apply the azimuthal rotation by `seedTwist` (`cos(seedTwist)`, `sin(seedTwist)`) to `(wx, wz)`.
  - In [diffuse_gi_voxelizer_tests.cpp](../../tests/runtime/diffuse_gi_voxelizer_tests.cpp), verify exact spherical Voronoi covering radius (`<= 28.0°` full set, `<= 45.0°` per parity) and `min_sep` (`>= 20.5°` full set, `>= 33.0°` per parity) on both default seed `20261220U` and custom seed `12345U`.
- **R7 (Spatial-keyed Surfel determinism & same-state frozen diagnostics readback — P0-4, P2-6):**
  - Add a shared deterministic hash `surfelStableKey(float3 pos, uint packedNormal)` in [surfel_common.slang](../../shaders/diffuse_gi/surfel_common.slang) (quantizing `pos` at `1 cm` grid + `packedNormal` via PCG mix) and use it instead of atomic slot `surfelId`/`id` in `sampleSurfelCosineDir` ([surfel_light.comp.slang](../../shaders/diffuse_gi/surfel_light.comp.slang)) and rotation scheduling `((stableKey + frameIdx) & rotateMask) == 0u` ([surfel_maintain.comp.slang](../../shaders/diffuse_gi/surfel_maintain.comp.slang)).
  - Add `bool readOnlyDebugFreeze = false;` to `ProbeWorldGiResources` and `DeferredProbeWorldGiInput` ([diffuse_gi.h](../../src/renderer/include/atlantis/renderer/diffuse_gi.h), [diffuse_gi.cpp](../../src/renderer/src/diffuse_gi.cpp), [renderer.cpp](../../src/renderer/src/renderer.cpp)): when `true`, `makeFrameInput` binds the already-converged `probeBuffers[1 - next]` and current surfel buffers, `renderer.cpp` skips all GI compute update passes, and `advanceFrame()` becomes a no-op.
  - Update [capture_scene.cpp](../../tests/runtime/gi_reference/capture_scene.cpp) so diagnostics (`ww.f32.bin`, `ws.f32.bin`, `surfel_gi.f32.bin`) are captured from the **exact same converged `SceneRenderView`** at `diagFrame` using `readOnlyDebugFreeze = true` (`"diagnostics_replay": "same_state_frozen"`), achieving exact `ws + ww <= 1.002` consistency and eliminating 3 redundant replay sequences.
  - Add unit/shader-model tests verifying R1–R4 math/edge cases (64-step wall seam, 1–99 µm empty gap, AO weight separation, area-light `3n` diagonal + `tLimit`, `surfel_spawn` 256/256 tile coverage), verify 5-run multi-process repeatability on `pbr_material_demo` (`80×60` and `320×240`), and record exact observed metrics (including KL-1 at `320×240` and P2-6 `80×60` curvature note in [gi_reference_known_limitations.md](../../docs/architecture/gi_reference_known_limitations.md)).

### Non-functional

- **Memory:** `+0 B` GPU VRAM, zero descriptor-set or push-constant layout changes (`readOnlyDebugFreeze` is a CPU-side render-graph flag; `originOccupied` is shader-local; `gRayAoWeight[16]` adds `64 B` groupshared in `surfel_light`).
- **Performance:** Area-light shadows early-out at `tLimit` (reducing work on short/medium rays) and remain zero-cost when `areaCount == 0` (Bistro). Same-state frozen diagnostics cut `gi_reference --profile full` GPU capture time substantially. Hardware Bistro 1080p `--gate` remains explicitly open (`P1-7`).
- **Portability:** Pure Vulkan 1.0 compute shaders + C++20; VVL + Sync Validation clean on Windows RX 7900 XT and Linux Mesa `lavapipe`.

## Proposed Design

- **`shaders/diffuse_gi/roma_trace.slang`:** Add `bool originOccupied` to `RomaTraceHit`; rewrite `traceBomDdaBounded` start to exact `origin` cell when `tEnter == 0`, add `tMaxLimit` early-out, and perform the 1-voxel boundary test at `v` before returning `kTraceMaxSteps`; pass `tLimit` inside `traceAreaLightBomShadow`.
- **`shaders/diffuse_gi/surfel_common.slang`:** Add `uint surfelStableKey(float3 pos, uint packedNormal)`.
- **`shaders/diffuse_gi/surfel_light.comp.slang`:** Use `surfelStableKey` in `sampleSurfelCosineDir`, `!hit.originOccupied` guard, `tLimit` + `3n` on Pure GI Card NEE, separate `gRayAoWeight[16]` / `ddaAoWeightSum`, `contactR`-aware `cVis` on `pastBound` hits, and accurate comment.
- **`shaders/diffuse_gi/surfel_maintain.comp.slang`:** Use `surfelStableKey(s.posAndRadius.xyz, s.geomAndState.x)` in rotation schedule.
- **`shaders/diffuse_gi/surfel_spawn.comp.slang`:** Decouple `jitter` via `frameIdx >> 2u` (static) / `frameIdx >> 1u` (dynamic); reject non-dynamic buried-static candidates prior to allocation.
- **`shaders/diffuse_gi/screen_probe_update.comp.slang`:** Use `!hit.originOccupied`, guard zero-support supplement replacement (`ddaSumW > 1e-6`), and freeze history with `finalConf = 0.0` on unsafe origins.
- **`shaders/diffuse_gi/light_surfaces.comp.slang`:** Raise `traceAreaLightBomShadow` cap to `n * 3u`.
- **`src/runtime/src/diffuse_gi_voxelizer.cpp`:** Sort 4 Fibonacci bands at `twist = 0.0` before rotating `(wx, wz)` by `seedTwist`.
- **`src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/diffuse_gi.cpp`, `src/renderer/src/renderer.cpp`, `tests/runtime/gi_reference/capture_scene.cpp`:** Wire `readOnlyDebugFreeze` for same-state frozen diagnostics readback.

## Architectural Impact

Yes — updates the BOM-DDA trace boundary/origin contract, Surfel spatial-keyed determinism contract, `ProbeWorldGiResources` read-only frozen-debug contract, and sort-then-twist ROMA axis seed invariance (amending ADR 0407 and ADR 0410). Recorded in [ADR 0412](../adr/0412-spatial-keyed-surfel-determinism-exact-dda-bounds-and-frozen-gi-readback.md). No module boundary, C ABI, buffer layout, or third-party dependency changes.

## Alternatives Considered

- **Deterministic CPU prefix-allocation pass for `surfel_spawn`:** Would add an extra compute pass + prefix-sum buffer across all tiles on every frame for production; decoupling RNG and rotation schedule via `surfelStableKey` + frozen same-state diagnostics eliminates the major variance sources at `+0 B` VRAM and `+0` passes.
- **Keep `independent_replay` with relaxed `ws + ww` tolerance:** Masks genuine weight-sum bugs and triples diagnostics capture cost; same-state frozen readback gives exact `ws + ww <= 1.002` and `0%` sibling residual.

## Testing & Verification Plan

- Unit tests: `atlantis_runtime_tests "[diffuse_gi][voxelizer]"` (exact Voronoi covering radius + default/custom seed parity invariance) and `atlantis_renderer_tests "[diffuse_gi]"` (new CPU math/contract tests for R1–R4).
- GPU tests (Fatal VVL + Sync Validation): `atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"` (including 5× consecutive `[diffuse_gi][surfel]` runs).
- GI regression: `python tools/perf/run_gi_regression.py --mode headless`.
- GI Reference: `run.py --profile smoke` and `run.py --profile full` (verifying `"diagnostics_replay": "same_state_frozen"`, zero `ws + ww` failures, 4 PBR variants, 50-frame T90, 3 controls) + 5-run multi-process repeatability check on `pbr_material_demo` (`80×60` and `320×240`).
- Linux CI (`Docs & Script Hygiene`, `Linux Debug Tier 1 + Tier 2 Fatal VVL with [diffuse_gi][surfel]`, `Linux Release SDK`).

## Risks & Open Questions

- **Risk (`surfel_spawn` full 256/256 tile cycling):** Visiting all 256 pixels per tile instead of 64 may spawn slightly more surfels on fine corners (`<= 16/tile` cap unchanged); verify active surfel counts, `ws>0.05`, and NRMSE across `cornell`, `cornell_partition`, `mesh_room`, and `pbr_material_demo`.
- **Risk (`readOnlyDebugFreeze` Vulkan barriers):** Skipping compute passes must leave `currProbeRes` and surfel buffers in valid incoming `ResourceState` for the deferred lighting pass under Fatal VVL + `VK_LAYER_VALIDATE_SYNC=1`; verified directly on Windows RX 7900 XT and Linux `lavapipe`.
- **Open questions:** None.

## Out of Scope / Future Work

- Hardware Bistro 1080p `--gate` and dedicated multi-area-light GPU timing suite (`P1-7`).
- 128-frame Wave 17B temporal jitter benchmark (`P2-3`) and formal GI Reference baseline freeze after verifying Spec A + Spec B results.
