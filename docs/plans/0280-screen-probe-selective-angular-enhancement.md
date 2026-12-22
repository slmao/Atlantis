# Plan 0280 — Selective Stratified Cosine Angular Enhancement for Screen Probe GI (Wave 7B)

- **Spec:** [Spec 0280](../specs/0280-screen-probe-selective-angular-enhancement.md)
- **ADR:** [ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user, 2026-12-22; Q1/Q2 confirmed as recommended)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 7B: eliminate localized-emitter 16-axis angular undersampling (`5.38` P95 error identified in Spec 0278) inside `screen_probe_update.comp.slang` via selective, temporally-jittered 16-ray bounded stratified cosine BOM-DDA (`maxSteps = 64`, ROMA far-field continuation, 3-bit sticky cooldown in `ScreenProbeAnchor::normalAndSurface.y`) with `0 B` extra VRAM, `0` new shaders, and `<= +0.12 ms` @ 1080p.

## Milestones / Task Breakdown

1. **M1 — Bounded BOM-DDA & Stratified Cosine Hemisphere Helper (R1):**
   - Add `kTraceMaxSteps = 4u` and `traceBomDdaBounded(..., uint maxSteps)` in `shaders/diffuse_gi/roma_trace.slang` (existing `traceBomDda` forwards with `n * 3u`).
   - Add pure `OpCapability Shader` orthonormal basis + R2-jittered `4×4` stratified cosine hemisphere direction generator in `shaders/diffuse_gi/screen_probe_update.comp.slang`.
2. **M2 — Workgroup-Uniform Selective Supplement & Sticky Cooldown (R1, R2):**
   - In `shaders/diffuse_gi/screen_probe_update.comp.slang` (`WORLD_PROBE_SURFACE_CACHE` path): perform reprojected history lookup before supplement decision so Thread 0 reads `prevCooldown = (prev.normalAndSurface.y >> 17u) & 7u`, broadcast `gSupplementAndRomaIrr` via `groupshared`, and trigger all 16 threads on `highVariance || prevCooldown > 0 || ((tileX + tileY * 2 + frameIdx) & 3) == 0`.
   - On triggered tiles, trace 16 bounded cosine BOM-DDA rays (`maxSteps = 64`) with `currRomaIrr / kRomaPi` continuation on `kTraceMaxSteps`, replace `currIrr` with the unbiased cosine estimate (retaining outlier clamp), and pack updated 3-bit `cooldown` into `normalAndSurface.y` bits `[17..19]`. Keep analytical Cornell path unchanged.
   - Verify `13/13` GI SPIR-Vs remain pure `OpCapability Shader` (`spirv-val --target-env vulkan1.0` + `spirv-dis`).
3. **M3 — Attribution Oracle & Fatal-VVL GPU Tests (R3):**
   - Extend `tests/renderer/diffuse_gi_oracle/roma_geometry_oracle.{h,cpp}`, `cornell_gi_oracle_tests.cpp`, and `tests/runtime/diffuse_gi_voxelizer_tests.cpp` to verify `>= 65%` P95 positive error reduction vs. fixed 16-axis ROMA-2Z via 4-frame R2-jittered 16-ray stratified cosine BOM-DDA.
   - Extend `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` (Sub-check K) with a small localized emitter placed between fixed ROMA axes under `128³` `ProbeHybrid`, verifying discovery, non-zero capture, stability across frames `4..12`, `0` VVL errors, and `0` NaN/Inf.
4. **M4 — Bistro 1080p Benchmark, Warm-Lit Interior Verification & Full Gates (R1–R3):**
   - Re-benchmark Bistro 1080p (`build-prof`: `ProbeHybrid` GPU delta `<= +0.12 ms` vs. Wave 7A, `11.43 MiB` unchanged) and inspect warm-lit `bistro-unity/unity_interior` wall-sconce bounce & temporal stability (`f4..f16`).
   - Run Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression -L gpu` (`163/163`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/roma_trace.slang` | `kTraceMaxSteps`, `traceBomDdaBounded(..., maxSteps)` | R1 |
| `shaders/diffuse_gi/screen_probe_update.comp.slang` | R2 `4×4` cosine hemisphere sampler, workgroup-uniform selective supplement (`high-variance \| sticky \| 1/4 discovery`), ROMA far-field continuation, 3-bit sticky cooldown in `normalAndSurface.y[17..19]` | R1, R2 |
| `tests/renderer/diffuse_gi_oracle/{roma_geometry_oracle.h,roma_geometry_oracle.cpp,cornell_gi_oracle_tests.cpp}`, `tests/runtime/diffuse_gi_voxelizer_tests.cpp` | 4-frame stratified cosine vs. fixed 16-axis P95 error reduction assertions | R3 |
| `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` | Sub-check K: between-axes localized emitter discovery & temporal stability under Fatal VVL | R3 |

## Sequencing & Dependencies

`M1 (Bounded DDA & Sampler)` → `M2 (Selective Supplement & Sticky Cooldown)` → `M3 (Oracle & GPU Tests)` → `M4 (Bistro Benchmark, Interior Visuals & Full Gates)`. Builds on merged [Spec 0278](../specs/0278-screen-probe-continuous-reconstruction-safe-origin-and-roma-diagnostics.md).

## Verification Checklist

- [x] `R1`: `traceBomDdaBounded(..., 64)` + R2 `4×4` stratified cosine hemisphere sampling with `currRomaIrr / kRomaPi` continuation produces pure `OpCapability Shader` SPIR-V across all `13/13` GI SPIR-Vs (`0` new shaders, `0 B` extra VRAM).
- [x] `R2`: Selective workgroup-uniform trigger (`high-variance | sticky | 1/4 discovery`) and 3-bit sticky cooldown (`normalAndSurface.y[17..19]`) eliminate both false hotspots and missed small emitters without `15 Hz` flicker (`0` VVL errors, `0` NaN/Inf; `atlantis_vulkan_backend_gpu_tests "[diffuse_gi]"`: `278,679/278,679` assertions in 5 cases).
- [x] `R3`: Oracle 4-frame stratified cosine slashes Cornell thin-partition P95 positive error by **`-83.5%`** (`5.3759 → 0.8868`, P99 `5.7848 → 1.3036`, `-77.5%`, mean `0.7252` within `1.2%` of exact triangle ref `0.7167`); interior surface-cache attribution `meanLum = 0.3857` vs `0.4026` (`4.2%`, `mae < 0.08`, `posP95 = 0.2066`); Sub-check K discovers between-axes small emitter cleanly with stable `f8..f12`; warm-lit `bistro-unity/unity_interior` monotonically converges (`sconce_steady_vs_f16`: `f4=0.0417 → f12=0.0183 / 255`, peak `1.14 LSB`, `dining_sconce_wall` seam `0.9100/1.1496`).
- [x] Full gates: Bistro 1080p `build-prof` (`ProbeHybrid` ROMA-2Z: `gpu_span_ms` Δ `+1.290 ms` vs. Legacy, `gpu_busy_ms` Δ `+2.583 ms` [`+0.042 ms <= +0.12 ms` vs. Wave 7A `+2.541 ms`], `screen_probe_update 0.244 ms` [`2.38×` faster than full BOM-DDA `0.580 ms`], `DeferredResolve 1.158 ms`, `11.43 MiB` unchanged), Windows Release (`tests/renderer` `78/78`, `tests/vulkan_backend -L gpu` `61/61`, `tests/runtime -L gpu` `114/114`, `tests/image_regression -L gpu` `163/163`), Windows Debug GI unit tests (`34` + `114,886` + `10,888` assertions), and Android `arm64-v8a` (`atlantis_runtime_host`) all pass.

## Rollback Plan

Revert the PR commit(s): `Legacy`, `ProbeWorld`, RHI, RenderGraph, C++ APIs, buffer layouts, shader counts, and `163/163` goldens are untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
