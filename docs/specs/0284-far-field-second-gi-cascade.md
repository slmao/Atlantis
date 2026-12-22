# Spec 0284 — Far-Field Second ROMA-2Z Diffuse GI Cascade (`64×32×64 m`) (Wave 8)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Approval:** Approved (user, 2026-12-22; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0284](../plans/0284-far-field-second-gi-cascade.md)
- **Related ADR(s):** [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md) (extends [ADR 0297](../adr/0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md), [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md), [ADR 0307](../adr/0307-async-scrolling-multibounce-and-dynamic-roma-gi.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 8 extends Atlantis's real-time ROMA-2Z diffuse GI coverage on large scenes (such as Bistro exterior/interior) from the single `16×8×16 m` local volume to a two-cascade clipmap (**Near `16×8×16 m` `128³`** + **Far `64×32×64 m` `64³`**, `4×` linear range / `64×` volume) while strictly preserving Vulkan 1.0 core Fragment RO SSBO limits (`<= 4`), `0` new shaders, `0` new threads, `0` RHI/Vulkan Backend/RenderGraph API changes, and staying well inside `kDeferredGiBudget` (`+4.05 MiB` VRAM → `15.48 MiB < 26 MiB` @ 1080p `ProbeHybrid`).

## Motivation / Problem Statement

Through Wave 7B ([Spec 0280](0280-screen-probe-selective-angular-enhancement.md)), real-scene `ProbeWorld` / `ProbeHybrid` covers a single `16×8×16 m` volume (`8 m` radius around the camera focus). On large outdoor streets or deep architectural halls (e.g., Bistro street at `15–35 m`), surfaces beyond `8 m` fall back abruptly to unoccluded sky IBL — losing distant building bounce, alley occlusion, and streetlamp indirect lighting. Adding a coarse `64×32×64 m` second cascade (`64³`, `4.0 m` probe spacing) bridges `8 m → 32 m` continuously using less than one-third of our remaining `14.57 MiB` VRAM headroom.

## Goals

- Provide seamless `ScreenProbe → Near WorldProbe (16×8×16 m, 1 m spacing) → Far WorldProbe (64×32×64 m, 4 m spacing) → Sky/IBL` diffuse GI for large scrollable scenes (`span > 12×8×12 m`).
- Keep small scenes (Cornell, `pbr_materials_showcase`) and `Legacy` at `0 B` extra VRAM and `0 ms` extra GPU cost (`hasFarCascade = false`).
- Reuse existing `roma_rotate`, `light_surfaces`, and `world_probe_update_scene` shaders (`0` new shaders), existing `b10..b13` Fragment RO SSBO bindings (`4 <= 4`), and existing `AsyncDiffuseGiScroller` worker (`0` new threads) with independent Near (`3 m`) and Far (`8 m`) zero-pop scrolling.

## Non-Goals

- Adding a 3rd cascade (`> 64 m`), GPU dynamic/skinned mesh voxelization, or runtime emissive material hot-update.
- Adding new shaders, RHI/Vulkan Backend/RenderGraph/C ABI changes, or modifying `Legacy` or any of the `163/163` existing goldens.

## Requirements

### Functional

- **R1 (Two-Cascade Packed Buffer Layout & Zero-New-Binding Resolve).**
  - Add `WorldProbeGridConfig::bistroFar64()` (`64×32×64 m`, `64³`, `16×8×16 = 2,048` probes, `spacing = 4.0 m`, `maxSurfaceRecords = 65,536`, `dMax = 8.0 m`, `normalBias = 0.40 m`, `viewBias = 0.20 m`) and optional `farCascade` (`std::shared_ptr<SceneSurfaceCacheUpload>`) on `SceneSurfaceCacheUpload`.
  - Pack Cascade 0 (`[0..nearSlots-1]`) and Cascade 1 (`[nearSlots..nearSlots+farSlots-1]`) consecutively inside the existing ping-pong `probeBuffers[0..1]` (`b11`), and pack `[Near WorldProbeParams, Far WorldProbeParams]` (`2 × 192 B = 384 B`) inside the existing `paramsBuffer` (`b10`, with `surfaceCacheInfo.w` bit 2 `0x4u` = `hasFarCascade`). Keep Fragment RO SSBO count strictly `<= 4` (`b10..b13`).
  - Pass `slotOffset` via unused `WorldProbeParams::romaInfo.w` (`0` for Near, `nearSlots` for Far) into `light_surfaces.comp.slang` and `world_probe_update.comp.slang` (`0` new shaders).
  - In `shaders/deferred_opaque_probe/resolve.slang` + `roma_common.slang`: evaluate Near `WorldProbe` at `slotOffset = 0u`; only when `worldIrr.a < 0.999 && (wp.surfaceCacheInfo.w & 4u) != 0u`, evaluate Far `WorldProbe` (`probeParamsBuf[1]`, `slotOffset = wp.gridDimsAndTotal.w`) and composite continuously (`farW = (1 - nearA) * farA`, preserving `0.000 ms` extra fragment cost inside the near core).

- **R2 (Far-Field Compute Passes & Disjoint Zero-WAW Execution).**
  - Extend `ProbeWorldGiResources` and `DeferredProbeWorldGiInput` with optional Cascade 1 GPU resources (`farBomBuffer`, `farAxisBuffer`, `farRomaBuffer`, `farColumnOffsetsBuffer`, `farSurfaceStaticBuffer`, `farSurfaceLitBuffer`, `farParamsBuffer`, staggered stride `8` → `256` far probes/frame, `β = 0.5`).
  - In `Renderer::drawFrame()` (`src/renderer/src/renderer.cpp`): when `farCascade` is active, schedule `far_roma_rotate` (dirty frames only) and `far_light_surfaces` (reusing `lightSurfacesPipeline`), and execute both Near (`[0..2047]`) and Far (`[2048..4095]`) dispatches inside `world_probe_update` (strictly disjoint slot ranges → zero WAW hazard under Fatal VVL).
  - Support independent Near-only vs. Far-only uploads in `uploadSceneSurfaceCache()` via offset `copyBuffer(..., dstOffset)` into `probeBuffers[next]`, preserving converged probe history and zero-pop scroll carry-over on **both** cascades independently.

- **R3 (Shared Async Background Scrolling & Capture Parity).**
  - In `buildSceneSurfaceCacheUpload()` (`src/runtime/src/diffuse_gi_voxelizer.cpp`): for large scrollable scenes (`scrollable == true`), also build the initial `64³` `64×32×64 m` Far cascade snapped to `4.0 m` spacing (`baseFarConfig` stored in `StaticVoxelSceneCache`).
  - Extend `AsyncDiffuseGiScroller` (`0` extra threads) and `RuntimeApplication` (`maybeScrollDiffuseGiVolume`, `syncDynamicDiffuseGi`) so Near scrolls independently every `>= 3.0 m` (`snap = 1 m`) reusing the unchanged Far `shared_ptr`, while Far scrolls asynchronously every `>= 8.0 m` (`2×` Far spacing, `snap = 4 m`) or on large (`>= 1.0 m`) in-volume dynamic moves, with deterministic drain in `captureImage()`.

- **R4 (Unit, Fatal-VVL GPU, Real-Scene & Performance Verification).**
  - Add renderer/runtime unit tests verifying `< 16 MiB` combined Near+Far `128³+64³` `ProbeHybrid` budget, independent Near vs. Far scroll snap/carry-over, and `0 B` Far overhead on small scenes.
  - Add Fatal-VVL GPU test (`tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp`, Sub-check L) placing an emitter and receiver **outside** Near (`8 m` radius, e.g. at `14–20 m`) but **inside** Far (`32 m` radius), verifying real far-field bounce (`GiOnly`), smooth Near→Far transition across the `7–10 m` border, zero-pop Far scroll carry-over, `0` VVL errors, and `0` NaN/Inf.
  - Capture Bistro exterior long-street view (`15–30 m`) before/after (Near-only vs. Near+Far) and benchmark Bistro 1080p `build-prof` (`Legacy`, `ProbeWorld`, `ProbeHybrid`).

### Non-functional

- **VRAM & Performance:** Far Cascade 1 adds `<= 4.25 MiB` (`ProbeHybrid` total `~15.48 MiB < 26 MiB` `kDeferredGiBudget`); Bistro 1080p `ProbeHybrid` GPU p50 delta `<= +0.25 ms` vs. Wave 7B (`+1.290 ms` baseline); `Legacy` & small scenes stay `+0 B / +0 ms`.
- **Purity & Compatibility:** Pure `OpCapability Shader` SPIR-V (`13/13` GI SPIR-Vs unchanged, `0` new shaders); `0` RHI/Vulkan Backend/RenderGraph/C ABI changes; Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression -L gpu` (`163/163`) pass under Fatal VVL.

## Proposed Design

- **Shaders:** Add `slotOffset` parameter to `evaluateWorldProbeIrradiance()` (`roma_common.slang`), read `params.romaInfo.w` as `slotOffset` in `light_surfaces.comp.slang` & `world_probe_update.comp.slang`, and add Near→Far cascade compositing (`worldIrr.a < 0.999 && (flags & 4u) != 0`) in `resolve.slang`.
- **Renderer:** Add `bistroFar64()`, optional Far cascade buffers/state in `ProbeWorldGiResources` & `DeferredProbeWorldGiInput`, offset probe-slot upload & independent Near/Far carry-over in `diffuse_gi.cpp`, `far_roma_rotate` / `far_light_surfaces` / dual-cascade `world_probe_update` in `renderer.cpp`, and Far param updates in `scene_render_pipeline.cpp` & `deferred_frame.cpp`.
- **Runtime:** Build initial Far `64³` cascade for scrollable scenes in `diffuse_gi_voxelizer.cpp`, carry `farCascade` through `StaticVoxelSceneCache` / `AsyncDiffuseGiScroller` (`0` extra threads), and trigger independent Near (`>= 3 m`) vs. Far (`>= 8 m`) scrolling in `runtime_application.cpp`.

## Architectural Impact

Extends [ADR 0297](../adr/0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md), [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md), and [ADR 0307](../adr/0307-async-scrolling-multibounce-and-dynamic-roma-gi.md) with a two-cascade packed `WorldProbe` SSBO layout (`b10`/`b11`) and independent Near/Far async scrolling; recorded in [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md). Zero RHI, Vulkan Backend, RenderGraph, C ABI, shader-count, or descriptor-limit changes.

## Risks & Open Questions

- **Q1 (Far Cascade 1 dimensions & resolution):** `64×32×64 m` at `64³` (`1.0 m` XZ / `0.5 m` Y voxels, `16×8×16` probes @ `4.0 m` spacing, `65,536` max surface records = `+4.05 MiB`, staggered `1/8` update stride)? **(Recommended: yes)**
- **Q2 (Independent Far scroll cadence):** Trigger Far async re-voxelization when camera focus moves `>= 8.0 m` (`2×` Far spacing) while Near keeps its `>= 3.0 m` cadence (sharing the single `AsyncDiffuseGiScroller` worker and reusing the unchanged Far `shared_ptr` on Near-only scrolls)? **(Recommended: yes)**

## Out of Scope / Future Work

- Third cascade (`> 64 m`), GPU dynamic/skinned mesh voxelization, and runtime emissive material hot-update.
