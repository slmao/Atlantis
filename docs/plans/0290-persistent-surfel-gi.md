# Plan 0290 — Persistent World-Space Surfel Diffuse GI (`DiffuseGiMode::ProbeSurfel`, Wave 10A)

- **Spec:** [Spec 0290](../specs/0290-persistent-surfel-gi.md)
- **ADR:** [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Joint Human Review:** Approved (user, 2026-12-24; Q1/Q2 confirmed as recommended)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 10A: add opt-in `DiffuseGiMode::ProbeSurfel` (`--diffuse-gi=probe-surfel`) with a `32,768`-surfel persistent world-space pool, exact 2-level prefix-sum 16×16 tile binning, blue-noise multi-surface spawning, world-seeded ROMA-2Z + Wave 7B cosine BOM-DDA + Wave 9A Near→Far lighting, and zero-new-graphics-shader per-pixel reconstruction inside `DeferredResolve` (`~17.65 MiB < 26 MiB`, `0` RHI/Vulkan/RenderGraph/C ABI changes).

## Milestones / Task Breakdown

1. **M1 — Surfel Compute Shaders & `resolve.slang` `b12`/`b13` Packing (R2, R3, R4):**
   - Add `shaders/diffuse_gi/surfel_common.slang` (`SurfelGpu` 64 B, `SurfelParams` 256 B, `computeSurfelTileBounds()`, `evaluateSurfelIrradiance()`, `ScreenProbe` `uint`/`uint4` unpackers).
   - Add `shaders/diffuse_gi/{surfel_maintain,surfel_tile_prefix,surfel_bin_scatter,surfel_spawn,surfel_light}.comp.slang` and register the 5 Windows-only compute entries in `shaders/CMakeLists.txt`.
   - Adapt `shaders/deferred_opaque_probe/resolve.slang` and `shaders/diffuse_gi/roma_common.slang` to bind `b12` (`StructuredBuffer<uint>`) & `b13` (`StructuredBuffer<uint4>`), dispatching `evaluateSurfelIrradiance()` when `(flags & 8u) != 0u` using `ddx`/`ddy(worldPosition)` geometric normal and `evaluateScreenProbeIrradiance()` when `(flags & 1u) != 0u`.
   - Update `tests/shader_system/shader_manifest_tests.cpp` (`uniqueComputeSpirv <= 13`, register the 5 new Windows compute IDs; Android group stays `56` graphics / `0` compute).
   - Compile and verify pure `OpCapability Shader` SPIR-V (`spirv-val --target-env vulkan1.0`) across all `18` GI SPIR-Vs.
2. **M2 — Renderer Resources, RenderGraph Passes & Runtime CLI Wiring (R1, R2, R3, R4):**
   - Extend `DiffuseGiMode` with `ProbeSurfel` and add `SurfelParamsGpu` / `SurfelGpu` / `DeferredProbeWorldGiInput` Surfel fields + `estimateProbeWorldBudgetBytes()` Surfel accounting in `src/renderer/include/atlantis/renderer/diffuse_gi.h` and `src/renderer/src/diffuse_gi.cpp`.
   - Update `src/renderer/src/{deferred_frame.cpp,scene_render_pipeline.cpp}` to prepare `ProbeSurfel` (mutually exclusive with `ScreenProbe`, soft-refusing `!useSurfaceCache`), write `SurfelParamsGpu` per frame (including `nearUploadRevision` & `resetPool` on scene/camera-cut invalidation), and bind `b12`/`b13` in `resolveOpaqueMaterials()`.
   - Schedule `surfel_clear` (`cmd.fillBuffer`) → `surfel_maintain` → `surfel_tile_prefix` (stages `0, 1, 2`) → `surfel_bin_scatter` → `surfel_spawn` → `surfel_light` → `DeferredResolve` in `src/renderer/src/renderer.cpp` with exact SSA resource handles aliasing physical buffers and `bloomResourceBase` tracking.
   - Wire `--diffuse-gi=probe-surfel` in `src/runtime/src/cli.cpp` (and CLI unit test if present).
3. **M3 — Unit Tests & Fatal-VVL Surfel GPU Suite (R5):**
   - Add Surfel budget/refusal unit tests to `tests/renderer/`.
   - Add `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` (registered in `tests/vulkan_backend/CMakeLists.txt`) covering: constant/black field energy conservation, multi-surface-per-tile separation, camera-pan & turn-away/turn-back offscreen persistence, thin-wall & light-switch `T90 <= 8` frames, dynamic BOM revision floating-surfel recycling, and `0` VVL errors / `0` NaN / `tileOverflowCount == 0`.
4. **M4 — Bistro / P5.34 `bistro-unity` A/B Benchmark, Visual Verification & Full Gates (R5):**
   - Run 1080p `build-prof` A/B benchmark (`Legacy`, `ProbeWorld`, `ProbeHybrid`, `ProbeSurfel`): verify `ProbeHybrid` non-regression (`<= +0.03 ms`), `ProbeSurfel` VRAM `< 26 MiB`, and compare `ProbeSurfel` vs. `ProbeHybrid` GPU time, camera-pan temporal residual, wall-sconce continuity, and multi-layer detail on P5.34 `bistro-unity`.
   - Run full regression gates: `tests/shader_system`, `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime`, `tests/image_regression -L gpu` (`163/163`), Windows Debug (`diffuse_gi` + `surfel_gi`), and Android `arm64-v8a` (`atlantis_runtime_host`).

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{surfel_common.slang,surfel_maintain.comp.slang,surfel_tile_prefix.comp.slang,surfel_bin_scatter.comp.slang,surfel_spawn.comp.slang,surfel_light.comp.slang}`, `shaders/CMakeLists.txt` | 5 Windows-only Surfel compute shaders + shared layout/binning/eval header | R2, R3 |
| `shaders/deferred_opaque_probe/resolve.slang`, `shaders/diffuse_gi/roma_common.slang` | `b12`/`b13` `uint`/`uint4` binding reuse & mutually exclusive Surfel per-pixel reconstruction (`+0` graphics SPIR-Vs) | R4 |
| `src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/{diffuse_gi.cpp,deferred_frame.cpp,scene_render_pipeline.cpp,renderer.cpp}` | `DiffuseGiMode::ProbeSurfel`, Surfel GPU buffers/pipelines, RenderGraph passes, `b12`/`b13` resolve bindings | R1, R2, R3, R4 |
| `src/runtime/src/cli.cpp` | `--diffuse-gi=probe-surfel` CLI option | R1 |
| `tests/shader_system/shader_manifest_tests.cpp`, `tests/renderer/`, `tests/vulkan_backend/{CMakeLists.txt,surfel_gi_gpu_tests.cpp}` | Manifest ceiling (`<= 13` compute), budget/refusal unit tests, Fatal-VVL Surfel GPU test suite | R4, R5 |

## Sequencing & Dependencies

`M1 (Shaders & Manifest)` → `M2 (Renderer & Runtime CLI)` → `M3 (Unit & Fatal-VVL GPU Tests)` → `M4 (Bistro/bistro-unity A/B Benchmark & Full Gates)`. Builds on merged [Spec 0287](../specs/0287-near-to-far-ray-continuation-and-dynamic-gi-sync.md).

## Verification Checklist

- [x] `R1`: `DiffuseGiMode::ProbeSurfel` & `--diffuse-gi=probe-surfel` allocate `~3.28 MiB` `DeviceLocal` Surfel buffers (no `ScreenProbe` buffers), staying at exact `18,501,056 B` (`17.64 MiB < 26 MiB`) @ 1080p Near `128³` + Far `64³` and cleanly soft-refusing `!useSurfaceCache` (`probe-surfel-surface-cache`), `enableScreenProbe && enableSurfel` (`probe-surfel-config`), and tight budget (`probe-world-budget`).
- [x] `R2`: `surfel_clear` → `surfel_maintain` → `surfel_tile_prefix` (stages `0, 1, 2`) → `surfel_bin_scatter` execute under Fatal VVL with `0` VVL hazards, exact free-list conservation (`freeTop + activeCount == 32768`), dynamic BOM floating-surfel recycling (`recycleCount > 0`), zero tile-edge seams, and `tileOverflowCount == 0`.
- [x] `R3`: `surfel_spawn` spawns `<= 1`/tile/frame with 2D checkerboard staggering and blue-noise tie-breaking (verified multi-surface-per-tile separation between foreground baffle and background wall) and `surfel_light` lights under priority + `25%` rotation budget using world-seeded Wave 7B cosine BOM-DDA + Wave 9A Near→Far continuation with clean distribution reset and light-switch `T90 <= 8` frames.
- [x] `R4`: `resolve.slang` stays at `4/4` Fragment RO SSBOs (`b12: uint`, `b13: uint4`, `+0` graphics SPIR-Vs); all `18/18` GI SPIR-Vs in both `build` and `build-prof` pass `spirv-val --target-env vulkan1.0` with pure `OpCapability Shader`; all 13 compute entries pass in `shader_manifest_tests` (Android compute group empty; note 3 pre-existing `origin/main` graphics/Android count mismatches `55/216/58` vs. `54/213/56` from Specs 0274/0281 untouched out of scope).
- [x] `R5`: Fatal-VVL `surfel_gi_gpu_tests` passes (`0` VVL, `0` NaN, `tileOverflowCount == 0`, constant `< 2%`, black `<= 1e-4`, offscreen turn-back frame-1 persistence); 1080p `build-prof` A/B benchmark confirms `ProbeHybrid` non-regression (`gpu_span p50 = 7.549 ms`, `Δ = +1.109 ms` vs. Wave 9A `+1.175 ms`, `DeferredResolve = 0.953 ms`), `ProbeSurfel` `gpu_span p50 = 8.099 ms` (`Δ = +1.659 ms`, `p95 = 8.372 ms`, all 6 Surfel compute passes `0.496 ms` vs. `ScreenProbe` `0.539 ms`, `gi_bytes = 17.64 MiB`), and P5.34 `bistro-unity` `03 Terrace` turn-back frame-1 residual `-18.4%` (`2.073 → 1.691`); Windows Release (`tests/renderer` `80/80`, `tests/vulkan_backend -L gpu` `67/67`, `tests/runtime -LE gpu` `509/509`, `tests/image_regression -L gpu` `163/163`), Windows Debug (`[diffuse_gi]` renderer + `287,856` Fatal-VVL GPU assertions), and Android `arm64-v8a` (`libatlantis_runtime_host.a`) all pass.

## Rollback Plan

Revert the PR commit(s): `Legacy`, `ProbeWorld`, `ProbeHybrid`, RHI, Vulkan Backend, RenderGraph, C ABI, Android, and `163/163` goldens are untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
