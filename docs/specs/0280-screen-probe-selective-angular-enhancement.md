# Spec 0280 — Selective Stratified Cosine Angular Enhancement for Screen Probe GI (Wave 7B)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Approval:** Approved (user, 2026-12-22; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0280](../plans/0280-screen-probe-selective-angular-enhancement.md)
- **Related ADR(s):** [ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md) (amends [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md) D3 & builds on [ADR 0315](../adr/0315-screen-probe-continuous-reconstruction-and-adaptive-geometric-origin.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 7A ([Spec 0278](0278-screen-probe-continuous-reconstruction-safe-origin-and-roma-diagnostics.md)) proved via fixed-point attribution that **`99.7%` of localized-emitter P95/P99 GI error (`5.38` vs. `0.015` voxel error)** stems from fixed 16-direction angular undersampling rather than ROMA-2Z bit-scan accuracy or Screen Probe caching. Wave 7B attacks this exact bottleneck inside the existing `screen_probe_update.comp.slang` (`0 B` extra VRAM, `0` new shaders, `0` RHI/C++ API changes) via **selective, temporally-jittered 16-ray stratified cosine-weighted BOM-DDA** with bounded step count (`maxSteps = 64`), energy-conserving ROMA far-field continuation, and flicker-free sticky-tile tracking packed into unused bits `[17..19]` of `ScreenProbeAnchor::normalAndSurface.y`.

## Motivation / Problem Statement

Fixed 16-axis ROMA-2Z evaluates the same 16 hemisphere directions every frame on every tile:
1. **False hotspots (over-estimation):** When one fixed axis directly hits a small bright emitter (wall sconce, pendant bulb, narrow sunlit aperture), it receives `~1/16` solid-angle weight instead of its true `< 1/128` solid angle, producing persistent `5.38` P95 error spikes that temporal accumulation cannot average out.
2. **Missed small emitters (under-estimation):** When a small bright emitter sits between the 16 fixed axes, adjacent tiles permanently miss its bounce.
3. **Full-screen BOM-DDA is too costly:** Running unbounded 16-ray BOM-DDA (`384` max steps) on 100% of tiles costs `0.516 ms` (`+0.380 ms` vs. ROMA-2Z's `0.136 ms`), even though `75–85%` of tiles see smooth ambient hemispheres where 16-axis ROMA-2Z is already within `2.6%` of 128-ray cosine reference.

## Goals

- Cut localized-emitter fixed-point P95/P99 angular error by `>= 65%` vs. fixed 16-axis ROMA-2Z while eliminating both false hotspots and missed small emitters.
- Keep smooth ambient tiles on ultra-fast ROMA-2Z so Bistro 1080p `ProbeHybrid` GPU delta stays `<= +0.12 ms` vs. Wave 7A (`1.353 ms`), with `0 B` extra VRAM (`11.43 MiB` unchanged) and `0` new shaders.
- Prevent `15 Hz` switching flicker between ROMA-2Z and cosine BOM-DDA via sticky cooldown tracking (`normalAndSurface.y` bits `[17..19]`).

## Non-Goals

- Far-field second GI cascade (`64×32×64 m`) — handled separately in Wave 8 (next Spec).
- Persistent Surfel GI cache (closed as NO-GO by Spec 0278).
- Modifying `Legacy`, `ProbeWorld`, `WorldProbe` shaders, RHI/RenderGraph/C++ renderer APIs, buffer sizes, shader counts, or any of the `163/163` goldens.

## Requirements

### Functional

- **R1 (Bounded Cosine BOM-DDA with ROMA Far-Field Continuation).**
  - Add `traceBomDdaBounded(..., uint maxSteps)` in `shaders/diffuse_gi/roma_trace.slang` returning `kTraceHit`, `kTraceEscape` (exited volume AABB), or `kTraceMaxSteps` (unobstructed ray reached `maxSteps` still inside AABB).
  - Add a deterministic, pure-`OpCapability Shader` stratified `4×4` cosine-weighted hemisphere generator in `shaders/diffuse_gi/screen_probe_update.comp.slang` using R2 quasi-random temporal jitter indexed by `(tileX, tileY, frameIndex)` and an orthonormal tangent basis (`anchorN`).
  - When a bounded cosine ray returns `kTraceMaxSteps` (unobstructed beyond `maxSteps = 64`), substitute the tile's already-computed ROMA-2Z hemispherical radiance `currRomaIrr / kRomaPi` as its far-field continuation radiance — preserving energy outdoors while preventing sky leaks indoors.

- **R2 (Selective High-Variance + Sticky Discovery Trigger, Zero Extra VRAM).**
  - On the real-scene surface-cache path (`WORLD_PROBE_SURFACE_CACHE`, `wp.surfaceCacheInfo.z == 0u`, `sp.temporalAndFilter.w < 0.0`), all 16 threads first trace the 16 fixed ROMA-2Z rays and reduce `currRomaIrr`, `q75`, and `maxLum` as in Wave 7A.
  - Pack a 3-bit `stickyAngularCooldown` (`0..7`) into unused bits `[17..19]` of `ScreenProbeAnchor::normalAndSurface.y` (`0 B` extra VRAM; bit 16 valid, bits `[0..7]` material class, bits `[8..15]` pixel offset unchanged).
  - Before dispatching supplement rays, Thread 0 reads the reprojected previous anchor's `prevCooldown` and triggers a workgroup-uniform 16-ray bounded stratified cosine BOM-DDA pass (`maxSteps = 64`, 100% SIMD utilization across all 16 threads) when **any** of three conditions holds:
    1. **High angular variance (false hotspot):** `nValid >= 4 && maxLum > max(q75 * 2.5, 0.75)`;
    2. **Sticky angular tile:** `prevCooldown > 0u` (reprojected tile previously detected angular mismatch);
    3. **Periodic discovery (missed small emitter):** `((tileX + tileY * 2u + frameIdx) & 3u) == 0u` (`25%` of tiles/frame; `100%` probed every 4 frames).
  - When triggered, replace `currIrr` with the unbiased 16-ray cosine BOM-DDA estimate `kRomaPi * mean(rad)` (with gentle outlier clamp `rayKnee` retained), set `cooldown = 7u` if high-variance or `|lum(ddaIrr) - lum(romaIrr)| > max(0.30 * lum(romaIrr), 0.15)`, otherwise decrement `max(prevCooldown, 1u) - 1u`. Preserve exact analytical Cornell path parity (`!WORLD_PROBE_SURFACE_CACHE`).

- **R3 (Angular Accuracy, Stability & Performance Verification).**
  - Extend `tests/renderer/diffuse_gi_oracle/roma_geometry_oracle.{h,cpp}` & `cornell_gi_oracle_tests.cpp` and `tests/runtime/diffuse_gi_voxelizer_tests.cpp` to verify that temporally accumulated (`4`-frame) 16-ray stratified cosine BOM-DDA cuts localized-emitter P95 positive error by `>= 65%` vs. fixed 16-axis ROMA-2Z.
  - Extend `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp` with a small localized bright emitter placed **between** the 16 fixed ROMA axes (`128³` `ProbeHybrid`), verifying under Fatal VVL that Wave 7B discovers and converges cleanly with zero NaN/Inf, zero VVL errors, and smooth temporal stability across frames `4..12`.
  - Capture warm-lit `bistro-unity/unity_interior` before/after sconce-wall visuals + temporal flicker check and re-benchmark Bistro 1080p `build-prof` (`ProbeHybrid` GPU delta `<= +0.12 ms` vs. Wave 7A, `11.43 MiB` unchanged).

### Non-functional

- **Performance & VRAM:** `0 B` extra VRAM (`11.43 MiB < 26 MiB`); Bistro 1080p `ProbeHybrid` GPU p50 delta `<= +0.12 ms` vs. Wave 7A (`screen_probe_update` stays `>= 2.0×` faster than full BOM-DDA).
- **Purity & Compatibility:** Pure `OpCapability Shader` SPIR-V (`13/13` GI SPIR-Vs, `0` `Int16`/`Float16`); `0` new shaders; `ScreenProbeAnchorGpu` (`48 B`) / `ScreenProbeParamsGpu` (`224 B`) / `WorldProbeParamsGpu` (`192 B`) and all RHI/RenderGraph/C++ APIs unchanged; Windows Debug/Release, Android `arm64-v8a`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression -L gpu` (`163/163`) pass under Fatal VVL.

## Proposed Design

- **Shaders:** Add `kTraceMaxSteps` + `traceBomDdaBounded()` in `shaders/diffuse_gi/roma_trace.slang`; add stratified R2 cosine hemisphere sampling, workgroup-uniform selective trigger (`high-variance | sticky | 1/4 discovery`), ROMA far-field continuation, and 3-bit sticky cooldown in `shaders/diffuse_gi/screen_probe_update.comp.slang`.
- **Tests:** Add 4-frame stratified cosine attribution checks to `roma_geometry_oracle.{h,cpp}`, `cornell_gi_oracle_tests.cpp`, and `diffuse_gi_voxelizer_tests.cpp`; add between-axes small-emitter discovery & stability Fatal-VVL GPU check to `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp`.

## Architectural Impact

Refines [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md) D3 (hybrid ROMA-2Z + selective bounded stratified cosine BOM-DDA in `screen_probe_update.comp.slang` with 3-bit sticky metadata in `ScreenProbeAnchor::normalAndSurface.y`); recorded in [ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md). Zero RHI, Vulkan Backend, RenderGraph, C++/C API, VRAM, or shader-count changes.

## Risks & Open Questions

- **Q1 (Bounded step count `maxSteps = 64`):** Use `maxSteps = 64` (`~4–8 m` on `128³` `16×8×16 m`) with ROMA far-field continuation (`currRomaIrr / kRomaPi`), keeping `screen_probe_update <= 0.25 ms` @ 1080p? **(Recommended: yes)**
- **Q2 (Discovery cadence `1/4` + 3-bit sticky cooldown `7`):** Probe non-flagged tiles at `1/4` tiles/frame (`66 ms` full sweep @ 60 Hz) and lock discovered high-contrast tiles for `7` frames so localized sconces never pulse at 15 Hz? **(Recommended: yes)**

## Out of Scope / Future Work

- Wave 8 far-field second GI cascade (`64×32×64 m`, next Spec `0281`).
- Runtime emissive hot-update and GPU dynamic/skinned mesh voxelization.
