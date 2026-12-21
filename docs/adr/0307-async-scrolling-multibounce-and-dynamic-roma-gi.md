# ADR 0307 — Async Background Scrolling, Zero-Pop Probe Carry-Over, Multi-Bounce β, and Dynamic Transform GI Sync

- **Status:** Accepted
- **Date:** 2026-12-21
- **Spec:** [Spec 0270](../specs/0270-async-scrolling-multibounce-and-dynamic-roma-gi.md)

## Context

Wave 5 ([Spec 0269](../specs/0269-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md) / [ADR 0306](0306-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md)) delivered 1080p Bistro `128³` `ProbeHybrid` GI in `11.43 MiB` (`+1.228 ms` total GPU span) with grid-snapped camera-following scrolling, leaving four clear runtime & visual gaps:

1. **Synchronous scroll hitch:** `RuntimeApplication::maybeScrollDiffuseGiVolume()` invokes `recenterVoxelScene()` synchronously on the main render thread, causing a multi-millisecond CPU hitch whenever the camera crosses the `3 m` hysteresis threshold.
2. **Scroll-time probe reset pop:** `uploadSceneSurfaceCache()` overwrites both `WorldProbe` ping-pong buffers and resets `ScreenProbe` history on every scroll, discarding ~65–75% of overlapping converged probes and causing visible pop/re-warmup flashes.
3. **Single-bounce darkness & 8-ray checkerboard shimmer:** Real-scene GI defaults to single-bounce (`β = 0.0`), leaving deep shadowed interiors under-lit despite `light_surfaces.comp.slang` already supporting multi-bounce `β`; `screen_probe_update` launches 16-thread workgroups with 8 SIMD lanes masked idle (`rayCount = 8`), causing checkerboard shimmer and slower post-teleport convergence.
4. **Static-only geometry cache:** Moving/editing an opaque renderable via Editor/CLI/Gameplay does not refresh the local voxel surface cache without a full scene reload.

## Decision

1. **D1 — Pure-CPU `AsyncDiffuseGiScroller` worker (`src/runtime/`).**
   - Add `AsyncDiffuseGiScroller` (`src/runtime/src/diffuse_gi_scroller.{h,cpp}`), lazily instantiated only when `diffuseGiMode_ != Legacy` (`0` threads / `0 B` on `Legacy`).
   - Strictly obeys ADR-0004 (no RHI, Vulkan, or World access on the worker thread): reads an immutable `std::shared_ptr<const StaticVoxelSceneCache>` whose mesh geometry map is itself shared (`std::shared_ptr<const MeshMap>`), coalesces rapid requests into a single latest pending slot, stamps jobs with `sceneGeneration` so reload/shutdown discards stale outputs cleanly, and joins deterministically in its destructor.
   - `runFrame()` polls completed uploads and dispatches new scroll/dirty-transform requests in `O(1)` (`< 0.05 ms`); offline `captureImage()` calls `waitIfPending()` for deterministic capture parity.

2. **D2 — Zero-pop World Probe temporal carry-over via packed `surfaceCacheInfo.w` shift.**
   - Pack the signed 8-bit integer probe-grid shift `(dx, dy, dz)` into unused bits `[8..31]` of `WorldProbeParams::surfaceCacheInfo.w` (**zero new shaders, `0 B` extra VRAM, `WorldProbeParams` remains `192 B`**).
   - On a same-scene scroll or in-place dynamic refresh (`same gridDims`, `same spacing`, `|dCell| < gridDims`), `uploadSceneSurfaceCache()` leaves the converged `prevProbeBuffer()` intact on GPU, uploads fresh `initialSlots` only into `currProbeBuffer()`, retains `ScreenProbe` history, and sets `pendingScrollShift = dCell`.
   - On that single transition frame (`updateStride = 1`), `world_probe_update.comp.slang` reads new `posAndFlags` from `currSlots[slotIdx]` and carries over converged radiance & distance moments from `prevSlots[g + dCell]` whenever `oldG` is in-bounds and `length(prevPos - newPos) < 0.35 * spacing`; `light_surfaces.comp.slang` shifts its `prevSlots` lookup origin by `-dCell * spacing` so multi-bounce stays world-aligned. Widen outer `domainFade` from `0.5` to `1.5` cells for seamless far-field IBL blending.

3. **D3 — Energy-conserving multi-bounce (`β = 0.5` default) & 16-ray Screen Probes.**
   - Default real-scene surface-cache GI to `multiBounceBeta = 0.5f` (with `min(albedo, float3(0.85))` bounce-albedo clamp in `light_surfaces.comp.slang` → spectral radius `β·ρ <= 0.425 < 1.0`, guaranteeing unconditional finite convergence; configurable on `ProbeWorldGiResources` so Wave 4 `β ∈ {0.0, 0.5, 1.0}` tests stay exact).
   - Default real-scene `ProbeHybrid` `ScreenProbe` tracing to `rayCount = 16` (activating the 8 previously masked-idle lanes of the existing 16-thread workgroup for `~+0.03–0.05 ms`, delivering `2×` rays/frame and zero checkerboard flicker; analytical Cornell tests retain explicit ray-count control).

4. **D4 — Dynamic opaque-transform GI sync via `AsyncDiffuseGiScroller`.**
   - Record `EntityId` on `StaticVoxelInstance` and retain `StaticVoxelSceneCache` for all non-`Legacy` scenes (small & large).
   - Each frame (`diffuseGiMode_ != Legacy`), scan extracted renderables against cached transforms for instances overlapping the active volume (`>= 0.25 m` translation or `>= 0.05` matrix delta); when dirty, build a lightweight instance-only snapshot (reusing the shared mesh map, `0` mesh copy) and submit an async rebuild with `dCell = (0,0,0)` so probes smoothly converge toward updated bounce & occlusion without stalling `runFrame()`.

## Consequences

- **Positive:** Eliminates main-thread scroll hitches (`< 0.05 ms` dispatch), eliminates scroll probe pop via ~70% probe carry-over, adds rich energy-conserving multi-bounce GI and 2× cleaner 16-ray Screen Probes, and enables real-time GI updates when opaque objects move — all with **`0` new shaders**, **`0 B` extra GPU VRAM** (`11.43 MiB < 26 MiB`), and **zero RHI/Vulkan/RenderGraph API changes**.
- **Negative / Trade-offs:** Adds one background worker thread when `diffuseGiMode != Legacy` (`0` threads on `Legacy`); dynamic geometry updates have 1-job background latency (~15–40 ms) rather than per-frame GPU rasterization (explicitly kept out of scope to stay inside `26 MiB` and Vulkan 1.0 simplicity); `light_surfaces` with `β = 0.5` and 16-ray `screen_probe_update` add ~0.10–0.15 ms GPU time.
- **Zero regression:** `Legacy` (`0 B / 0 ms / 0 threads`), Forward, Android (`android == 56`), shader manifest ceilings (`<= 213` graphics, `<= 8` compute), and `163/163` goldens remain untouched.

## Alternatives Considered

- **GPU rasterized dynamic voxelization pass:** Rejected for Wave 6 — requires new render passes/pipelines, conservative-raster or 3-axis projection complexity, and extra GPU VRAM; CPU async worker reuses the exact tested SAT voxelizer with `0` GPU shader/VRAM cost.
- **Separate `world_probe_shift.comp.slang` compute pass for scroll carry-over:** Rejected — adds a 9th compute shader (`uniqueCompute` ceiling bump) and an extra compute barrier when packing `int8[3]` into unused `surfaceCacheInfo.w` bits achieves the exact same shift inline inside `world_probe_update.comp.slang` for `0` extra shaders and `0` extra passes.
- **Higher `β >= 0.8` multi-bounce default:** Rejected — risks over-brightening high-albedo interiors and slow light-off decay; `β = 0.5` with `albedo <= 0.85` clamp balances rich indoor color bleed with fast convergence (`<= 4` iterations to 97% steady state).
