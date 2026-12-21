# ADR 0306 — DeferredResolve GI Merge (Option B), Screen Probe Edge-Stopping Filter, and Scrolling 128³ Local Volume

- **Status:** Accepted
- **Date:** 2026-12-21
- **Spec:** [Spec 0269](../specs/0269-deferred-resolve-gi-merge-screen-probe-filter-and-scrolling-local-volume.md)

## Context

Wave 4 ([Spec 0265](../specs/0265-real-scene-roma-voxelization-surface-cache-and-bistro-gi.md) / [ADR 0302](0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md)) proved ROMA-2Z real-scene GI on 1080p Bistro (`1.433 ms` `ProbeHybrid`, **3.27×** faster tracing than BOM-DDA, `23.36 MiB < 26 MiB`), and exposed three concrete bottlenecks from real Bistro / `bistro-unity` profiling and visual inspection:

1. **Standalone composition overhead:** `world_probe_compose` consumes **`1.014 ms`** (71% of GI GPU time) and **`15.82 MiB`** (`1920×1080` `Rgba16Float` `composition` target, 67.7% of GI VRAM) solely to re-read G-buffer + HDR + DFG + fog a second time.
2. **Screen Probe emissive variance:** On dense indoor scenes (`bistro-unity/unity_interior`) with bright lampshades, raw 8-ray `16×16` Screen Probe tiles without spatial anchor pre-filtering or firefly suppression exhibit visible 16×16 blotches (whereas `ProbeWorld` is smooth).
3. **Static local volume & screenshot parity:** Wave 4 fixes a `12×6×12 m @ 96³` volume around the initial camera look point, and `RuntimeApplication::captureImage()` builds a default `BootstrapConfig` (`Legacy`) so `control.step --capture` bypasses active `ProbeWorld`/`ProbeHybrid` GI.

## Decision

1. **D1 — Option B: Merge Probe GI composition directly into `DeferredResolve`.**
   - Add `#if PROBE_DIFFUSE_GI` to `shaders/deferred_opaque_probe/resolve.slang` binding the existing fragment RO SSBOs `b10..b13` (`probeParamsBuf`, `probeSlots`, `screenParamsBuf`, `screenAnchors` — zero overlap with `resolve.slang`'s max texture binding `b9`), with a single uniform flag `(surfaceCacheInfo.w & 1u)` toggling Screen Probe fusion (`ProbeWorld` binds `paramsBuffer` as dummy on `b12..b13`, keeping `0 B` Screen Probe allocation).
   - Repurpose `ResolvePush::padding` (offset `76`) as `giDebugMode` (`0..4`: `Final`, `GiOnly`, `WorldWeight`, `ScreenWeight`, `ScreenOnlyGi`) — **zero push-constant growth (`80 B` unchanged)**.
   - Replace the 4 standalone `deferred/{world,hybrid}_probe_compose{,_ao}` variants (`world_probe_compose.frag.slang`) with 6 merged `deferred/resolve_gi_{0,1,2,3,5,7}` fragment variants (`+6 - 4 = +2` graphics SPIR-Vs → `uniqueVertex+Fragment <= 213`; `uniqueVertex <= 54` and `android == 56` unchanged).
   - Remove `ProbeWorldGiResources::composition` (`HdrColorTarget`, **`-15.82 MiB` @ 1080p**). In `renderer.cpp`, schedule GI compute passes (`roma_rotate` → `light_surfaces` → `world_probe_update` → `screen_probe_update` → `screen_probe_filter`) after `OpaqueRecords`/`shadow`/`point_shadow` and **before** `DeferredResolve`, writing final direct + IBL + GI directly into `hdrResource`. `Legacy` `deferred/resolve_{0,1,2,3,5,7}` remains byte-for-byte untouched.

2. **D2 — Two-stage Screen Probe firefly suppression & edge-stopping spatial anchor filter.**
   - Inside `screen_probe_update.comp.slang` (`WORLD_PROBE_SURFACE_CACHE=1` and `constOverride < 0`), apply robust per-tile ray firefly soft-compression (relative to tile ray median) and temporal variance clamping (`histLum ± 3σ` via existing `lumMoments`).
   - Add one Windows-only compute shader `shaders/diffuse_gi/screen_probe_filter.comp.slang` (`diffuse_gi/screen_probe_filter`, `uniqueCompute <= 8`, `[numthreads(8, 8, 1)]`) reading raw `currScreenProbeBuffer` and writing a dedicated `filteredScreenProbeBuffer` (`0.375 MiB` @ 1080p) via a 5×5 same-plane/normal/depth/material-class edge-stopping joint-bilateral filter + 3×3 neighbor firefly clamp (disabled when `constOverride >= 0` so constant-field invariants stay exact, and leaving `currScreenProbeBuffer` pristine for temporal history with zero recursive blur).

3. **D3 — Upgrade large-scene local volume to `128³` (`16×8×16 m`) with grid-snapped camera-following scrolling.**
   - With `-15.82 MiB` freed by D1, upgrade large-scene default (`WorldProbeGridConfig::bistroLocal128()`) to `128³` (`16×8×16 m`, `16×8×16 = 2,048` World Probes @ `1.0 m` spacing, `<= 196,608` surface records): 1080p `ProbeHybrid` total VRAM drops from `23.36 MiB` → **`~11.6 MiB`** (`< 45%` of `kDeferredGiBudget = 26 MiB`). Overflow fallback chain: `128³` → `96³` → `64³` → `probe-gi-surface-overflow`.
   - Runtime caches static scene instances with world AABBs (`StaticVoxelSceneCache`, built **only** when `diffuseGiMode != Legacy`). When camera focus moves `>= 3.0 * spacing` (`3 m`) from `volumeCenter` on large scenes, Runtime snaps the new center to exact `WorldProbe` spacing, AABB-culls & re-voxelizes only overlapping instances, uploads cleanly, and runs atomic 16-axis `roma_rotate` + 2-frame full-grid warmup (`0` stale-axis ghosting).

4. **D4 — Offline screenshot parity (`RuntimeApplication::captureImage()`).**
   - Forward `diffuseGiMode_` and active `diffuseGiSurfaceCache_` into `captureNormalFrames()` for `sceneScreenshot` when `renderPathRequest_ == RenderPath::Deferred && diffuseGiMode_ != Legacy` (warming up GI probes before readback); `Legacy` capture stays untouched.

## Consequences

- **Positive:** Cuts 1080p GI VRAM in half (`23.36 MiB` → `~11.6 MiB`) while doubling volume coverage (`12×6×12 m @ 96³` → `16×8×16 m @ 128³`), eliminates the `1.014 ms` standalone compose pass (targeting `< 1.0 ms` total 1080p Bistro `ProbeHybrid` GI!), fixes `bistro-unity` interior `ProbeHybrid` blotches without sacrificing thin-partition sharpness, enables full-street camera traversal, and makes `control.step --capture` render real Probe GI.
- **Negative / Trade-offs:** Net `+2` Windows Deferred fragment SPIR-Vs (`<= 213`) and `+1` Windows Compute SPIR-V (`<= 8`); camera-triggered re-voxelization runs synchronously on the scroll frame (AABB-culled to local `16×8×16 m`, `0` work while stationary; async worker re-voxelization remains future work if needed).
- **Zero regression:** `Legacy` Deferred, Forward, Android (`android == 56`), and `163/163` image goldens remain untouched.

## Alternatives Considered

- **Keep standalone `world_probe_compose` and raise `kDeferredGiBudget` above `26 MiB`:** Rejected — wastes `15.82 MiB` and `1.014 ms`/frame on redundant G-buffer/DFG/fog work.
- **In-place ping-pong filtering on `currScreenProbeBuffer`:** Rejected — feeds spatial blur back into temporal history causing progressive ghosting; a dedicated `0.375 MiB` `filteredScreenProbeBuffer` keeps temporal history sharp.
- **Incremental 4-axis/frame ROMA rotation after volume shift:** Rejected — causes 3 frames of mismatched old-center vs. new-center axis traces (ghost hits); atomic 16-axis rotation (~0.35 ms once per `3 m` travel) is flicker-free.
