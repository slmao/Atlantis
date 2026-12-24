# Spec 0290 — Persistent World-Space Surfel Diffuse GI (`DiffuseGiMode::ProbeSurfel`, Wave 10A)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Approval:** Approved (user, 2026-12-24; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0290](../plans/0290-persistent-surfel-gi.md)
- **Related ADR(s):** [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md) (extends [ADR 0297](../adr/0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md), [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md), [ADR 0315](../adr/0315-screen-probe-continuous-reconstruction-and-adaptive-geometric-origin.md), [ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md), [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md), [ADR 0324](../adr/0324-near-to-far-ray-continuation-and-dynamic-voxel-sync.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 10A introduces an opt-in, mutually exclusive **Persistent World-Space Surfel GI** mode (`DiffuseGiMode::ProbeSurfel`, CLI `--diffuse-gi=probe-surfel`) built directly atop Atlantis's Wave 9A dual-cascade ROMA-2Z + `SurfaceCache` + `WorldProbe` foundation. It replaces `ProbeHybrid`'s single-anchor-per-16×16-tile `ScreenProbe` cache with a persistent `32,768`-surfel world-space pool (`64 B`/surfel), conservative 16×16 projected screen-tile binning, blue-noise under-covered spawning (supporting multiple depth/normal surfaces per tile), world-seeded Wave 7B stratified cosine BOM-DDA + Wave 9A Near→Far ray continuation, and per-pixel $C^1$ zero-boundary reconstruction directly inside `DeferredResolve` — with **`0` RHI/Vulkan/RenderGraph/C ABI changes**, **`+0` graphics SPIR-Vs**, **`4/4` Vulkan 1.0 Core Fragment RO SSBOs**, and **`~17.65 MiB < 26 MiB`** total VRAM @ 1080p Near `128³` + Far `64³`.

## Motivation / Problem Statement

Wave 9A `ProbeHybrid` eliminated 16 px tile seams, fixed-axis angular hotspots, and far-field sky leaks, but `ScreenProbe` retains two structural limits inherent to a screen-aligned `16×16` single-anchor grid:
1. **Camera-motion anchor sliding & disocclusion lag:** Each `16×16` tile picks one screen-space pixel every frame; panning or turning shifts sample positions across static surfaces and forces newly re-exposed walls to re-converge from scratch.
2. **Single-surface-per-tile mixing:** When thin foreground geometry (railings, table edges, lamp brackets, window mullions) shares a `16×16` tile with a background wall, only one surface owns the tile anchor while the other falls back to lower-frequency `WorldProbe`.

Persisting surfels in world space (EA GIBS / `Atlantis_Wave7_Surfel_GI_Prototype.md`) anchored on Wave 9A's already-solved angular/far-field tracer directly removes both limits while allowing clean A/B comparison against `ProbeHybrid` on the exact same `SurfaceCache`, `ROMA-2Z`, and `WorldProbe` dual cascades.

## Goals

- Deliver `DiffuseGiMode::ProbeSurfel` (`--diffuse-gi=probe-surfel`) reusing shared Near/Far `WorldProbe` + `ROMA-2Z` + `SurfaceCache` and mutually exclusive with `Legacy`, `ProbeWorld`, and `ProbeHybrid` (never double-counting lighting).
- Persist up to `32,768` world-space surfels with offscreen retention (`180` frames), BOM-checked floating-surfel recycling on dynamic scene revisions, multi-surface-per-tile spawning (`<= 1`/tile/frame with blue-noise tie-breaking), and zero-seam conservative 16×16 tile binning.
- Light surfels under a bounded priority-scheduled budget (`4,096` default / `8,160` max surfels/frame, reserving `25%` rotation quota) using 16-ray ROMA-2Z + Wave 9A Near→Far continuation + Wave 7B world-seeded stratified cosine BOM-DDA with distribution-clean sample-count reset.
- Reconstruct per-pixel Surfel irradiance directly inside existing `deferred/resolve_gi_*` fragment shaders (`b10..b13`, `+0` graphics SPIR-Vs) via $C^1$ zero-boundary `k*k` disk kernel, free `ddx`/`ddy` pixel geometric normal, two-sided plane error, and unnormalized support `Cs` blending seamlessly into Near/Far `WorldProbe`.
- Verify quantitative A/B metrics against Wave 9A `ProbeHybrid` (multi-surface tile separation, camera-pan & turn-around temporal residual, Cornell thin-wall/light-switch `T90 <= 8` frames, P5.34 `bistro-unity` visuals, and 1080p `build-prof` GPU p50/p95 & VRAM `< 26 MiB`).

## Non-Goals

- Modifying RHI, Vulkan Backend, RenderGraph, C ABI v1.18, `Atlantis.Editor`, Android build/shaders (`0` compute shaders on Android), `Legacy`, `ProbeWorld`, or any of the `163/163` existing goldens.
- Adding `dispatchIndirect`, G-Buffer attachments, full-resolution intermediate GI targets, `4×4` per-surfel local hemisphere depth moments, or per-entity rigid-body surfel attachment (evaluated as Wave 10B only if Wave 10A real-GPU data motivates them).
- Feeding Surfel irradiance back into `light_surfaces` or multi-bounce recursion (`WorldPrev` remains the sole acyclic multi-bounce source).

## Requirements

### Functional

- **R1 (Mode, Budget & Zero-RHI Resource Layout).**
  - Add `DiffuseGiMode::ProbeSurfel` (`src/renderer/include/atlantis/renderer/diffuse_gi.h`) and `--diffuse-gi=probe-surfel` (`src/runtime/src/cli.cpp`). Require `useSurfaceCache == true` (soft refusal `"probe-surfel-surface-cache"` otherwise).
  - Do not allocate `ScreenProbe` buffers in `ProbeSurfel` mode. Allocate `DeviceLocal` Surfel buffers (`surfelPool`: `32,768 × 64 B = 2.000 MiB`; `surfelMeta`: `16`-uint counters + `32,768` free stack + `8,192` update queue = `0.156 MiB`; `surfelTileIndex`: `16`-uint header + `2·tiles` table + `262,144` IDs = `1.063 MiB` @ 1080p; `surfelTileScratch`: `2·tiles + 256` uints = `0.063 MiB` @ 1080p) plus `256 B` `HostVisible` `surfelParamsBuffer` — total Surfel addition `~3.28 MiB`, keeping Near `128³` + Far `64³` `ProbeSurfel` at `~17.65 MiB < 26 MiB` (`kDeferredGiBudget`).
  - Keep existing `WorldProbeDebugMode` (`Final`, `GiOnly`, `WorldWeight`, `ScreenWeight` = Surfel support `Cs`, `ScreenOnlyGi` = Surfel-only GI) working cleanly in `ProbeSurfel`.

- **R2 (Persistent Lifecycle, Underflow-Safe Free List & Exact Tile Binning).**
  - Add shared header `shaders/diffuse_gi/surfel_common.slang` defining `SurfelGpu` (`64 B`, `4 × uint4`), `SurfelParams` (`256 B`), shared `computeSurfelTileBounds()` (identical conservative sphere-to-16×16-tile rect clamped to `<= 8×8` tiles max footprint), and `evaluateSurfelIrradiance()`.
  - Schedule a `surfel_clear` pass (`cmd.fillBuffer` on transient counters & tile counts, `0` shaders) followed by:
    1. `diffuse_gi/surfel_maintain` (`surfel_maintain.comp.slang`, `6` SSBOs): handles `resetPool` (cold start / scene reload), commits previous frame's monotonic `allocCursor` into `freeTop`, recycles expired offscreen (`> 180` frames, or `> 60` when occupancy `> 80%`), out-of-Near-volume, or BOM-verified floating surfels on dynamic `nearUploadRevision` change, projects surviving `hasValidIrr` surfels to `tileCounts[t]`, and enqueues dirty/sticky/low-sample (up to `75%` of `maxUpdatesPerFrame`) plus rotating background surfels (`25%` reserved quota) into `updateQueue`.
    2. `diffuse_gi/surfel_tile_prefix` (`surfel_tile_prefix.comp.slang`, `4` SSBOs, `4 B` push constant `stage = 0|1|2`): exact 2-level exclusive prefix sum over `min(tileCounts[t], 64)`, tracks `tileOverflowCount` and sets per-tile overflow bit 31 when clamped, stamps the `16`-uint resolve header + `(offset, count)` table into `surfelTileIndex`, and clears `tileWriteCursor`.
    3. `diffuse_gi/surfel_bin_scatter` (`surfel_bin_scatter.comp.slang`, `4` SSBOs): scatters every visible `hasValidIrr` surfel into all overlapping tiles via unique `offset + InterlockedAdd(tileWriteCursor[t], 1)` slots (zero tile-boundary seams, zero write races).

- **R3 (Multi-Surface Blue-Noise Spawning & World-Seeded Surfel Lighting).**
  - `diffuse_gi/surfel_spawn` (`surfel_spawn.comp.slang`, `3` samplers + `6` SSBOs = `9` bindings, `8×8` threads per 16×16 tile with 4-frame rotating 2×2 pixel jitter): evaluates current surfel coverage from `surfelTileIndex` + `surfelPool`, selects the single most under-covered valid Near receiver (`cov < 0.35`) via blue-noise tie-breaker (`groupshared` reduction, max 1 spawn/tile/frame), allocates via underflow-safe monotonic `allocCursor < freeSnapshot`, computes edge/discontinuity-shrunk perspective world radius (`12 px` target, `[0.08, 0.75] m`), depth-derived `geoN`, and BOM-checked `safeOrigin`, writes new `SurfelGpu`, and appends to `updateQueue` Priority 0 so it is lit on the same frame and binned across all overlapping tiles on the next frame.
  - `diffuse_gi/surfel_light` (`surfel_light.comp.slang`, `1` sampler + `11` SSBOs = `12` bindings, `16` threads/surfel, fixed dispatch `maxUpdatesPerFrame` with early-exit `groupId.x >= updateCount`): traces 16-ray ROMA-2Z + Wave 9A `evaluateNearToFarContinuation` + Wave 7B selective bounded stratified cosine BOM-DDA (`maxSteps = 64` + `evaluateNearToFarContinuationFast`) keyed by `(surfelId, frameIdx)` (camera-invariant seed). Resets effective sample count cleanly when switching from ROMA-only to unbiased cosine accumulation (`isCosineMode` flag) or when `litVersion != lightingVersion` (fast `T90 <= 8` frame light response).

- **R4 (Zero-New-Graphics-Shader Fragment Reconstruction in `DeferredResolve`).**
  - Update `shaders/deferred_opaque_probe/resolve.slang` + `shaders/diffuse_gi/roma_common.slang` so Fragment RO SSBOs stay `4/4` (`b10` `WorldProbeParams`, `b11` `WorldProbeSlot`, `b12` `StructuredBuffer<uint>` `screenOrSurfelIndexBuf`, `b13` `StructuredBuffer<uint4>` `screenOrSurfelDataBuf`).
  - Gate `ScreenProbe` (`(flags & 1u) != 0`) and `ProbeSurfel` (`(flags & 8u) != 0`) mutually exclusively. In Surfel mode, compute `pixelGeoN` from existing `ddx`/`ddy(worldPosition)`, evaluate wave-uniform tile candidates with $C^1$ zero-boundary `k*k`, two-sided plane error `max(|dot(d, sN)|, |dot(d, pixelGeoN)|)`, smooth normal gate, overflow attenuation, and unnormalized support `Cs` blending smoothly into Near/Far `WorldProbe` (`ws = Cs * blendScale * nearFade`, `ww = (1 - ws) * Cw`, `wb = 1 - ws - ww`).
  - Update `shaders/CMakeLists.txt` (`+5` Windows-only compute shaders, `+0` graphics shaders, `0` Android shaders) and `tests/shader_system/shader_manifest_tests.cpp` (`uniqueComputeSpirv.size() <= 13`).

- **R5 (Unit, Fatal-VVL GPU, Quantitative A/B & Performance Verification).**
  - Add renderer budget/config unit tests (`tests/renderer/`) verifying `ProbeSurfel` Near+Far `<= 18 MiB < 26 MiB`, small-scene `<= 14 MiB`, and clean refusal when `!useSurfaceCache`.
  - Add Fatal-VVL GPU test suite (`tests/vulkan_backend/surfel_gi_gpu_tests.cpp`) verifying: (a) constant-field energy conservation (`< 2%` error) & black-field zero (`0` NaN/Inf), (b) multi-surface-per-tile separation (foreground thin baffle + background wall sharing a 16×16 tile), (c) camera pan & turn-away/turn-back offscreen persistence (low temporal residual, zero tile seams), (d) thin-wall blocking & light-switch `T90 <= 8` frames, (e) dynamic BOM revision floating-surfel recycling, and (f) zero VVL errors & `tileOverflowCount == 0`.
  - Run Bistro / P5.34 `bistro-unity` 1080p `build-prof` A/B benchmark (`Legacy`, `ProbeWorld`, `ProbeHybrid`, `ProbeSurfel`), confirming `ProbeHybrid` non-regression (`<= +0.03 ms`), `ProbeSurfel` VRAM `< 26 MiB`, and quantitative pan-residual + visual A/B comparison.

### Non-functional

- **VRAM & Performance:** `ProbeSurfel` Near `128³` + Far `64³` @ 1080p `<= 18.5 MiB < 26 MiB`; `ProbeHybrid` GPU p50 delta `<= +0.03 ms` vs. Wave 9A (`+1.175 ms`); `Legacy` & `ProbeWorld` `+0 B / +0 ms`.
- **Purity & Compatibility:** Pure `OpCapability Shader` SPIR-V (`spirv-val --target-env vulkan1.0`) across all `18` GI SPIR-Vs (`+5` Windows compute, `+0` graphics, `0` Android); `0` RHI/Vulkan Backend/RenderGraph/C ABI changes; Windows Release/Debug, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/shader_system`, `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime`, and `tests/image_regression -L gpu` (`163/163`) pass under Fatal VVL.

## Proposed Design

- **Shaders:** Add `shaders/diffuse_gi/{surfel_common.slang,surfel_maintain.comp.slang,surfel_tile_prefix.comp.slang,surfel_bin_scatter.comp.slang,surfel_spawn.comp.slang,surfel_light.comp.slang}`; adapt `b12`/`b13` in `shaders/deferred_opaque_probe/resolve.slang` + `shaders/diffuse_gi/roma_common.slang` to `StructuredBuffer<uint>` / `StructuredBuffer<uint4>` (`+0` graphics SPIR-Vs).
- **Renderer:** Extend `DiffuseGiMode` & `ProbeWorldGiResources` (`src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/{diffuse_gi.cpp,deferred_frame.cpp,scene_render_pipeline.cpp,renderer.cpp}`) with optional Surfel resources, RenderGraph passes (`surfel_clear` → `surfel_maintain` → `surfel_tile_prefix` → `surfel_bin_scatter` → `surfel_spawn` → `surfel_light` → `DeferredResolve`), and `b12`/`b13` binding selection.
- **Runtime:** Wire `--diffuse-gi=probe-surfel` in `src/runtime/src/cli.cpp` (reusing existing `RuntimeApplication` surface-cache/scrolling/dynamic-sync hooks automatically since `diffuseGiMode_ != Legacy`).

## Architectural Impact

Extends Atlantis's Diffuse GI stack with an opt-in persistent world-space Surfel cache mutually exclusive with `ScreenProbe` while preserving the Vulkan 1.0 Core 4-SSBO Fragment boundary via `uint`/`uint4` typed SSBO aliasing on `b12`/`b13` and RenderGraph physical-buffer aliasing across sequential compute passes; recorded in [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md). Zero RHI, Vulkan Backend, RenderGraph, or C ABI changes.

## Alternatives Considered

See [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md).

## Risks & Open Questions

- **Q1 (`b12`/`b13` `uint`/`uint4` Reuse in `resolve_gi_*` vs. Dedicated `resolve_surfel_*` Variants):** Reuse the existing 6 `deferred/resolve_gi_*` fragment shaders by typing `b12` as `StructuredBuffer<uint>` and `b13` as `StructuredBuffer<uint4>` (`+0` graphics SPIR-Vs, `4/4` Fragment RO SSBOs, `+0 B` intermediate RT), gated on `ProbeHybrid` `<= +0.03 ms` non-regression? **(Recommended: yes)**
- **Q2 (Wave 10A Scope & Update Budget):** Ship Wave 10A as static + BOM-invalidated dynamic persistent Surfel GI (`32,768` surfels, `4,096` default / `8,160` max updates/frame, world-seeded Wave 7B cosine BOM-DDA + Wave 9A Near→Far continuation, `--diffuse-gi=probe-surfel`), deferring optional `4×4` local depth moments, per-entity rigid tracking, and C ABI/Editor exposure to Wave 10B pending Wave 10A real-GPU measurements? **(Recommended: yes)**

## Out of Scope / Future Work

- Wave 10B: optional `4×4` local hemisphere depth moments (`+2.0 MiB`), per-entity rigid-body surfel tracking, and C ABI / Editor UI exposure if Wave 10A A/B results justify promotion.
