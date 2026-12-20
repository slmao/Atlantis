# Spec 0248 — Deferred Full-Resolution Temporal GTAO

- **Status:** Approved
- **Approval:** Joint Spec + Plan + ADR approval; Design PR #657 merged as `6dfe89dc`
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0248](../plans/0248-deferred-full-res-temporal-gtao.md)
- **Related ADR(s):** [ADR 0289](../adr/0289-deferred-full-res-temporal-gtao-and-ping-pong-history.md) (Accepted)

## Summary

Upgrade Atlantis's Windows Deferred Screen-Space Ambient Occlusion (`deferred/ao_evaluate` + `deferred/ao_resolve` in `shaders/ambient_occlusion/deferred_ambient_occlusion.slang`, wired via `Renderer`, `SceneRenderPipeline`, and `RenderGraph`) from half-resolution static depth-normal GTAO ([ADR 0226](../adr/0226-deferred-ambient-occlusion-depth-and-composition.md), [ADR 0265](../adr/0265-hdrp-gtao-formulation-and-authorable-ao-parameters.md)) to **full-resolution temporal GTAO with G-Buffer shading normals**:

1. **Full-resolution 16-step evaluation with G-Buffer normals:** Evaluate GTAO at native viewport resolution (`1920×1080` at 1080p) with 16 horizon steps/side, per-slice `saturate(gtaoIntegrateArc)` clamping (preventing grazing-angle `cos(γ) + γ sin(γ) > 1` washout), and octahedral shading normals decoded from `opaque_shading` transformed into view space via `camera.view` (falling back to depth-derived geometric normals on `DeferredAoDepth::Filtered` views so excluded casters do not leak normals).
2. **HDRP temporal slice rotation + `4×4` bilateral & temporal resolve:** Rotate 1 slice/frame across the 6-rotation × 4-offset temporal schedule on live views (`historyValid == 1`, falling back to 4 slices/frame when `historyValid == 0` for cold frames/isolated captures); resolve via HDRP `4×4` depth-bilateral spatial filtering plus reprojected bilinear history (`.g`) gated by nearest 16-bit log-depth (`.ba`) disocclusion rejection, `3×3` min/max/avg variance nudging, and adaptive feedback `lerp(0.85, 0.95, (1 − diff)²)` writing `(pow(finalVis, intensity), finalVis, packedDepth16)` so downstream `DeferredResolve` and `ssgi_compose_ao` remain unchanged.
3. **Ping-pong `Rgba8Unorm` history & RenderGraph support:** Ping-pong live Deferred AO output between two full-res `Rgba8Unorm` `RenderTarget`s (`ao_visibility_0` / `ao_visibility_1`, with `ao_raw` as full-res evaluate target; `Main` AO budget `12 → 27 MiB`, `Filtered` `22 → 38 MiB`, `kDeferredExtendedPeakBudget` `152 → 168 MiB`; `kDeferredPeakBudget` stays `144 MiB`); isolated cold captures allocate only `ao_raw` + `ao_visibility_0` with `historyValid = 0`. Narrowly refine RenderGraph's sampleable `RenderTarget` guard ([ADR 0212](../adr/0212-sampleable-offscreen-color-graph-binding.md)) to permit cross-frame persistent history reads entering in `ResourceState::ShaderRead`.

Forward AO (`shaders/ambient_occlusion/ambient_occlusion.slang`), Android shaders (`49` entries), `DeferredResolve` / `ssgi_compose_ao`, RHI, Vulkan Backend, Asset System, scene/artifact schemas, `kDeferredPeakBudget` (`144 MiB`), and all existing image-regression goldens remain untouched.

## Motivation / Problem Statement

Post-Spec-0246 (`4a5b6652`, Bistro P5.33 5-view MAE `8.1733`), pass-by-pass attribution against Unity 6.3 HDRP isolates Deferred GTAO as the largest remaining physically addressable engine gap (`−0.6233` exact counterfactual ceiling):

- **Geometric depth-normal mismatch:** Reconstructing normals from depth breaks curved and normal-mapped tangent planes (e.g., bar counter `N_g·N_b = 0.561` → `A_ao = 1.00` vs `U_ao = 0.51`, leaking specular IBL).
- **Half-res blur & missing per-slice clamp:** `960×540` 8-step evaluation + `5×5` half-res upsample blurs fine contact creases over a `10×10` footprint, while unclamped grazing-angle `gtaoIntegrateArc` (`→ 1.565`) washes out occluded slices.
- **Pre-Spec live 5-view feasibility (`P5.34`, `dEV = 0`, zero shader overrides):** On scale-matched Bistro (`r = 2.52` Ext / `2.74` Int matching Unity's `4.0 m` via measured `z_u / z_a = 1.600` Ext / `1.460` Int), live GPU `ao_vis.raw` reaches **`0.955–0.985` Pearson correlation** with Unity `ao.raw` (`V04 MAE 0.0278, bias −0.0001, corr 0.9853`; `V05 MAE 0.0295, corr 0.9791`), cuts 5-view MAE **`8.1733 → 7.3117 (−0.8616)`** (`Ext 9.1612 → 8.8968`, `Int 6.6914 → 4.9340`, `V04 6.3817 → 5.1629`, `V05 7.0011 → 4.7052`), reduces `shift1` **`5.0930 → 4.3115`**, produces `0` badHDR, and passes `216/216` `image_regression` tests with `0` golden refreshes.

## Goals

- Replace Deferred AO's half-res static depth-normal passes with full-res temporal GTAO (`deferred/ao_evaluate` + `deferred/ao_resolve`) using `opaque_shading` G-Buffer normals on `Main` depth and geometric depth fallback on `Filtered` depth.
- Support cross-frame persistent `RenderTarget` history reads entering RenderGraph in `ShaderRead` while keeping all safety invariants intact.
- Preserve deterministic single-frame cold captures (`historyValid = 0`, 4-slice evaluate, zero live-history mutation), instant parameter-edit response (invalidating history on `radius`/`maxRadiusPixels`/disable/camera-cut/scene-change/TAA-reset while applying `intensity` directly to un-powered `.g`), Forward AO bit-for-bit invariance, and Fatal-VVL cleanliness.

## Non-Goals

- Modifying Forward AO (`ambient_occlusion.slang`), Android shader manifest entries, `DeferredResolve`, `ssgi_compose`, RHI interfaces, Vulkan Backend, Asset System, or scene/camera schemas.
- Adding a Hi-Z depth mip pyramid, compute-shader AO passes, bent normals, or scene-specific parameter overrides.

## Requirements

### Functional

- **R1 (RenderGraph cross-frame sampleable `RenderTarget` history).**
  - `atlantis::render_graph::execute()` permits a sampleable `RenderTarget` bound with `incomingState == ResourceState::ShaderRead` to be read in `ShaderRead` by a pass without a same-frame writer, while continuing to reject non-sampleable targets, non-`ShaderRead` reads, and same-pass read+write.
- **R2 (Deferred AO targets, ping-pong lifetime & budgets).**
  - `AmbientOcclusionResources` owns full-res `ao_raw` (`halfTarget`), `ao_visibility_0` (`fullTarget`), live-only `ao_visibility_1` (`historyTarget`, omitted when `isolated == true`), `linearSampler`, `deferredEvaluatePipeline`, `deferredResolvePipeline`, `initialized[2]`, `next`, `frameIndex`, `valid`, `deferredFullRes`, `previousClip`, `scene`, `cameraIdentity`, `lastRadius`, and `lastMaxRadiusPixels`.
  - Deferred AO budgets update to `27 MiB` (`DeferredAoDepth::Main`; `26,738,688 B` measured at 1080p) and `38 MiB` (`DeferredAoDepth::Filtered`), and `kDeferredExtendedPeakBudget` updates `152 → 168 MiB` (`kDeferredPeakBudget` remains `144 MiB`). Atomic all-or-nothing budget refusal is preserved.
  - `SceneRenderPipeline` invalidates Deferred AO history on scene generation change, camera identity change, `radius` / `maxRadiusPixels` change, TAA reset, or AO disable, and advances ping-pong state strictly in `commitLiveView`. Isolated captures (`frame_capture.cpp` via `buildDeferredTargets(..., isolated = true, ...)`) allocate only 2 full-res targets, run with `historyValid = 0`, and never mutate live history.
- **R3 (Shader contract, manifest & bindings).**
  - `DeferredAmbientOcclusionConstants` (`static_assert(sizeof == 128)`) carries `previousClipFromCurrentView`, `projection`, `extent`, `projectionOffset`, `worldRadius`, `intensity`, `maxRadiusPixels`, `frameIndex`, `historyValid`, and `useGbufferNormal`.
  - `shaders/CMakeLists.txt` registers `deferred/ao_evaluate` (`UNIFORM_STAGES fragment`, `SAMPLER_COUNT 2`, `FRAGMENT_PUSH_BYTES 128`) and `deferred/ao_resolve` (`DEFINES ATLANTIS_AO_RESOLVE=1`, `UNIFORM_STAGES none`, `SAMPLER_COUNT 3`, `FRAGMENT_PUSH_BYTES 128`) under `GROUPS windows_deferred runtime`, staying within the existing `<= 200` total unique SPIR-V budget (`197 → 199`) and leaving `android` (`49` entries) untouched.
  - `Renderer::drawFrame` binds `cameraUniformBuffer` + depth + `opaque_shading` (`deferredRecords[1]`) to `ao_evaluate`, and depth + `ao_raw` + `ao_history_previous` (fallback `ao_raw`) to `ao_resolve`, transitioning the written `ao_visibility` target to `finalState = ShaderRead`.
- **R4 (Full-res temporal GTAO evaluation & resolve).**
  - `deferred/ao_evaluate` samples `opaque_shading` oct world normal transformed by `(float3x3)camera.view` when `useGbufferNormal != 0` (else `geometricNormalAt`), marches 16 steps/side with HDRP `fovCorr` (`0.25 · H / |proj.y|`) and `radInPx = max(16, maxRadiusPixels · sqrt(W·H / (960·540)))`, clamps each slice with `saturate(gtaoIntegrateArc)`, evaluates 1 slice/frame across the 6-rotation × 4-offset temporal schedule when `historyValid != 0` (4 slices/frame when `historyValid == 0`), and outputs `(vis, packedDepth16.xy, 1.0)`.
  - `deferred/ao_resolve` applies HDRP `4×4` depth-bilateral spatial denoise (`w = saturate(1 − (2.25 · |z_q − z_c| + 0.01))`), reprojects into `previousHistory` (bilinear `.g`, nearest 16-bit log-depth `.ba` disocclusion rejection at `5%` relative depth), applies `3×3` min/max/avg variance nudge (`lerp(2.625, 0.25, motionWeight)`) and adaptive feedback `lerp(0.85, 0.95, (1 − diff)²)`, and outputs `(pow(finalVis, intensity), finalVis, packedDepth16.xy)` with sky pixels `(1, 1, 0, 0)`.
- **R5 (Invariance, safety & verification).**
  - Forward AO (`ambient_occlusion.slang`) and all existing `tests/image_regression` goldens stay unchanged (`0` golden refreshes).
  - Windows Release Ninja, Android `arm64-v8a`, `spirv-val`, `tests/render_graph`, `tests/renderer`, `tests/shader_system`, `tests/runtime` (including Fatal-VVL GPU tests), and official `--gate` performance verification pass cleanly with `0` `NaN`/`Inf`/negative HDR pixels.

## Proposed Design

Keep all changes localized to `src/render_graph/src/execution.cpp`, `shaders/ambient_occlusion/deferred_ambient_occlusion.slang`, `shaders/CMakeLists.txt`, `src/renderer/` (`renderer.h`, `scene_render_pipeline.h`, `deferred_frame.cpp`, `view_effects.cpp`, `scene_render_pipeline.cpp`, `renderer.cpp`), `tests/render_graph/execution_tests.cpp`, and `tests/runtime/runtime_smoke_gpu_tests.cpp`. Storing un-powered `finalVis` in `.g` and 16-bit log-depth in `.ba` of the existing `Rgba8Unorm` `ao_visibility` targets avoids any extra depth-history buffer and requires zero changes to `DeferredResolve` or `ssgi_compose_ao`.

## Architectural Impact

Amends [ADR 0212](../adr/0212-sampleable-offscreen-color-graph-binding.md) (cross-frame `ShaderRead` sampleable `RenderTarget` history reads), [ADR 0225](../adr/0225-deferred-allocation-budget.md) (`kDeferredExtendedPeakBudget` `152 → 168 MiB`), [ADR 0226](../adr/0226-deferred-ambient-occlusion-depth-and-composition.md) (Deferred AO full-res targets, ping-pong history, budgets `12/22 → 27/38 MiB`, and `opaque_shading` G-Buffer normal input), and [ADR 0265](../adr/0265-hdrp-gtao-formulation-and-authorable-ao-parameters.md) (Deferred GTAO full-res 16-step per-slice clamped temporal formulation) via [ADR 0289](../adr/0289-deferred-full-res-temporal-gtao-and-ping-pong-history.md). Preserves all module boundaries with zero RHI, Vulkan Backend, Asset System, World, Connection, Remote, SDK, or Editor API changes.
