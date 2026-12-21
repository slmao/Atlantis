# Spec 0270 — Async Background Scrolling, Zero-Pop Probe Carry-Over, Multi-Bounce β, and Dynamic Transform GI Sync

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Approval:** Approved (user, 2026-12-21; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0270](../plans/0270-async-scrolling-multibounce-and-dynamic-roma-gi.md)
- **Related ADR(s):** [ADR 0307](../adr/0307-async-scrolling-multibounce-and-dynamic-roma-gi.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 6 of Atlantis's ROMA-2Z real-time diffuse GI pipeline on Windows Deferred: moves `128³` scrolling re-voxelization onto a pure-CPU background worker (`AsyncDiffuseGiScroller`, `< 0.05 ms` main-thread dispatch), preserves converged overlapping `WorldProbe` radiance & moments across volume scrolls with **zero extra shaders / `0 B` extra VRAM**, enables energy-conserving multi-bounce GI (`β = 0.5` default) + full 16-ray `ScreenProbe` tracing, and tracks dynamic opaque transform edits/animations so moving geometry updates GI bounce and occlusion automatically.

## Motivation / Problem Statement

Wave 5 ([Spec 0269](0269-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md)) cut 1080p Bistro `ProbeHybrid` VRAM to `11.43 MiB` (`+1.228 ms` GPU span) with `128³` scrolling, revealing four remaining production gaps:
1. Scrolling calls `recenterVoxelScene()` synchronously on the main render thread, causing a multi-millisecond CPU hitch on every `3 m` step.
2. Every scroll wipes both `WorldProbe` buffers and resets `ScreenProbe` history, causing visible probe pop across the ~70% overlapping region.
3. Default `β = 0.0` omits multi-bounce bounce-fill in deep shadowed interiors, and `rayCount = 8` leaves half of every 16-thread `screen_probe_update` workgroup masked idle with checkerboard shimmer.
4. Moving an opaque entity at runtime (Editor/CLI/Gameplay) does not update the voxelized surface cache until a full scene reload.

## Goals

- Eliminate main-thread scroll hitches via a pure-CPU `AsyncDiffuseGiScroller` worker (`0` threads / `0 B` on `Legacy`, deterministic wait on `captureImage()`).
- Preserve converged overlapping `WorldProbe` slots across grid-snapped scrolls and in-place refreshes (`0` new shaders, `0 B` extra VRAM, smooth `1.5`-cell outer domain fade).
- Enable energy-conserving multi-bounce (`β = 0.5`, `albedo <= 0.85` bounce clamp) and full 16-ray `ScreenProbe` tracing on real scenes without exceeding `kDeferredGiBudget = 26 MiB` or materially regressing Bistro 1080p GPU frame time.
- Automatically detect and asynchronously re-voxelize moved opaque/alpha-masked renderables overlapping the active GI volume.

## Non-Goals

- GPU rasterized voxelization, skinned skeletal bone-pose voxelization, or far-field second GI cascade (future work).
- Raising `kDeferredGiBudget` (`26 MiB`), raising shader manifest ceilings (`<= 213` graphics, `<= 8` compute, `android == 56`), Forward/Android GI, or modifying any `Legacy` golden/baseline.

## Requirements

### Functional

- **R1 (Async Background Scrolling Worker).**
  - Add `AsyncDiffuseGiScroller` (`src/runtime/src/diffuse_gi_scroller.{h,cpp}`), lazily started only when `diffuseGiMode_ != Legacy` (`0` threads / `0 B` on `Legacy`).
  - Worker touches only immutable `std::shared_ptr<const StaticVoxelSceneCache>` (ADR-0004: zero RHI/World access), coalesces pending requests to the latest target, cancels/discards stale `sceneGeneration` outputs on reload/shutdown, and joins cleanly in its destructor.
  - `RuntimeApplication::runFrame()` polls completed uploads and dispatches new recenter requests non-blockingly (`< 0.05 ms`); `captureImage()` drains pending scroll work deterministically before readback.

- **R2 (Zero-Pop Scroll-Time World Probe Carry-Over & Smooth Boundary Fade).**
  - Pack signed 8-bit integer probe-grid shift `(dx, dy, dz)` into bits `[8..31]` of `WorldProbeParams::surfaceCacheInfo.w` (`WorldProbeParams` remains `192 B`).
  - On same-scene scroll or in-place refresh (`same gridDims`, `same spacing`, `|dCell| < gridDims`), `ProbeWorldGiResources::uploadSceneSurfaceCache()` preserves converged `prevProbeBuffer()`, uploads new `initialSlots` only into `currProbeBuffer()`, keeps `ScreenProbe` history intact, and sets `pendingScrollShift = dCell`.
  - On the transition frame (`scrollShift != 0`, `updateStride = 1`), `world_probe_update.comp.slang` carries over converged radiance/moments from `prevSlots[g + dCell]` when in-bounds and within `0.35 * spacing`; `light_surfaces.comp.slang` offsets `prevSlots` lookup origin by `-dCell * spacing`.
  - Widen `evaluateWorldProbeIrradiance()` outer `domainFade` from `0.5` cells to `1.5` cells.

- **R3 (Multi-Bounce `β = 0.5` Default & Full 16-Ray Screen Probes).**
  - Set default real-scene `multiBounceBeta = 0.5f` on `ProbeWorldGiResources` (keeping explicit override API for tests/tuning) and clamp bounce albedo to `min(albedo, float3(0.85))` in `light_surfaces.comp.slang` (`β·ρ <= 0.425 < 1.0`, guaranteed convergent with `0` NaN/Inf).
  - Set real-scene `ProbeHybrid` `ScreenProbe` default `rayCount = 16` (activating all 16 threads in the existing workgroup, zero checkerboard aliasing; analytical Cornell tests keep explicit ray-count control).

- **R4 (Dynamic Opaque-Transform GI Sync).**
  - Store `EntityId` on `StaticVoxelInstance` and share the mesh geometry map via `std::shared_ptr<const MeshMap>` inside `StaticVoxelSceneCache` (retained for all non-`Legacy` scenes).
  - Each frame (`diffuseGiMode_ != Legacy`), check extracted opaque/alpha-masked renderables against cached instances for `>= 0.25 m` translation or `>= 0.05` matrix delta overlapping the active volume (old or new bounds); when dirty, build a lightweight instance-only snapshot and dispatch a non-blocking async rebuild (`dCell = (0,0,0)` so probes blend smoothly without flashing).

### Non-functional

- **Performance & VRAM:** `0 B` extra GPU VRAM (`11.43 MiB < 26 MiB` @ 1080p `128³` `ProbeHybrid`); main-thread scroll dispatch `< 0.05 ms`; Bistro 1080p `build-prof` total GI GPU delta remains competitive (`~1.3–1.4 ms` with multi-bounce `β = 0.5` + 16-ray Screen Probes).
- **Purity & Compatibility:** Pure `OpCapability Shader` SPIR-V (`0` `Int16`/`Float16`); zero new shaders (all manifest ceilings unchanged); `0` NaN/Inf; Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression -L gpu` (`163/163`) all pass under Fatal VVL.

## Proposed Design

- **Shaders:** Update `shaders/diffuse_gi/{roma_common.slang,light_surfaces.comp.slang,world_probe_update.comp.slang}` (packed `scrollShift` decode, carry-over history lookup, `-dCell * spacing` prev-origin offset, `min(albedo, 0.85)` bounce clamp, `1.5`-cell `domainFade`). Zero new shaders.
- **Renderer:** Update `src/renderer/include/atlantis/renderer/diffuse_gi.h` & `src/renderer/src/{diffuse_gi.cpp,deferred_frame.cpp,scene_render_pipeline.cpp}` (`pendingScrollShift`, preserve-history upload path, `multiBounceBeta = 0.5f` default for surface-cache scenes, `rayCount = 16` for real-scene `ProbeHybrid`).
- **Runtime:** Add `src/runtime/src/diffuse_gi_scroller.{h,cpp}` (registered in `src/runtime/CMakeLists.txt`); extend `src/runtime/include/atlantis/runtime/{scene_load.h,runtime_application.h}` and `src/runtime/src/{diffuse_gi_voxelizer.h,diffuse_gi_voxelizer.cpp,scene_load.cpp,runtime_application.cpp,frame_capture.cpp}` with shared mesh map, `EntityId` tracking, async scroll/dirty-transform dispatch, and deterministic capture drain.

## Architectural Impact

Adds one pure-CPU background worker (`AsyncDiffuseGiScroller` in `src/runtime/`, obeying ADR-0004), inline GPU probe-grid shift carry-over via unused `WorldProbeParams` bits, default real-scene multi-bounce `β = 0.5` + 16-ray Screen Probes, and dynamic transform sync. Recorded in [ADR 0307](../adr/0307-async-scrolling-multibounce-and-dynamic-roma-gi.md). Zero RHI/Vulkan/RenderGraph API changes, zero new shaders, `0 B` extra VRAM.

## Alternatives Considered

See [ADR 0307](../adr/0307-async-scrolling-multibounce-and-dynamic-roma-gi.md).

## Testing & Verification Plan

- **CPU tests (`tests/runtime/diffuse_gi_voxelizer_tests.cpp`, `tests/renderer/diffuse_gi_tests.cpp`):**
  - `AsyncDiffuseGiScroller`: non-blocking dispatch, rapid-request coalescing, stale `sceneGeneration` discard, deterministic `waitIfPending()` & clean destructor join (`0` leaks/hangs).
  - Dynamic transform dirty detection (`>= 0.25 m` / `>= 0.05` triggers rebuild; `< 0.25 m` or outside-volume moves do not) and shared-mesh snapshot isolation.
  - Packed `scrollShift` encoding/decoding & `0 B` VRAM budget unchanged.
- **Fatal-VVL GPU tests (`tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp`):**
  - **Scroll carry-over parity:** Mid-run `128³` scroll preserves overlapping probe irradiance immediately on frame 1 (no zero-drop flash) while newly entered border probes populate cleanly (`0` VVL errors, `0` NaN/Inf).
  - **Multi-bounce `β = 0.5` stability & light-off decay + 16-ray Screen Probe:** Preserves existing `β ∈ {0.0, 0.5, 1.0}` monotonicity & finite convergence (`albedo = 1.0` clamped to `0.85`).
  - **Dynamic blocker/emitter move:** Moving a wall/blocker instance and re-uploading with `dCell = (0,0,0)` measurably changes probe occlusion/bounce with `0` VVL errors.
- **Bistro 1080p benchmark & `bistro-unity/unity_interior` visual verification:**
  - Re-benchmark Bistro 1080p (`build-prof`: Legacy, `ProbeWorld` `β=0.5`, `ProbeHybrid` `β=0.5` + 16-ray ROMA-2Z vs. BOM-DDA) and verify `bistro-unity/unity_interior` multi-bounce richness, smooth post-scroll capture, and dynamic entity move GI reaction via `control.step --capture`.
- **Regression gates:** Windows Debug/Release, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/shader_system`, `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime`, `tests/image_regression -L gpu` (`163/163`), and `spirv-val --target-env vulkan1.0` (`OpCapability Shader` only).

## Risks & Open Questions

- **Q1 (Default real-scene multi-bounce `β = 0.5` + 16-ray `ScreenProbe`):** Enable `β = 0.5` (with `albedo <= 0.85` bounce clamp) and full 16-ray `ScreenProbe` tracing by default for real-scene `ProbeWorld`/`ProbeHybrid` (keeping `β` configurable and analytical Cornell tests exact; expected `~+0.10–0.15 ms` GPU cost, `0 B` extra VRAM)? **(Recommended: yes)**
- **Q2 (Async worker `AsyncDiffuseGiScroller` + `0.25 m` dynamic opaque transform tracking):** Run both `3 m` camera scrolling and `>= 0.25 m` in-volume opaque transform updates on one lazy pure-CPU worker thread (`0` threads on `Legacy`, zero-pop probe carry-over on scroll)? **(Recommended: yes)**

## Out of Scope / Future Work

- GPU rasterized dynamic/skinned skeletal mesh voxelization, multi-cascade far-field GI volume (`64 m+`), and dynamic material/emissive runtime edits without reload.
