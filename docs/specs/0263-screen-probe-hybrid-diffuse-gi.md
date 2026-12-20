# Spec 0263 — Screen Probe Tile Reconstruction and ProbeHybrid Diffuse GI

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Approval:** Approved (slmao, 2026-12-21; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0263](../plans/0263-screen-probe-hybrid-diffuse-gi.md)
- **Related ADR(s):** [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Implement Wave 3 of Atlantis's real-time diffuse GI pipeline on Windows Deferred: `16×16`-tile Screen Probe anchor selection, `8`/`16`-ray outward-hemisphere ROMA tracing, reprojected temporal history validation, and same-plane spatial reconstruction blended with World Probes under `DiffuseGiMode::ProbeHybrid` — staying inside the existing `26 MiB` `kDeferredGiBudget` with zero RHI/Vulkan changes and zero regression on `Legacy`, `ProbeWorld`, Android, or goldens.

## Motivation / Problem Statement

Wave 2 ([Spec 0260](0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md)) delivered view-independent off-screen diffuse GI via a `0.5 m` World Probe grid. Near box bases, tight corners, and thin partitions (`0.5h–2.0h`), coarse world-grid interpolation leaks or blurs contact indirect lighting. Adding a compact `16×16`-tile Screen Probe layer (`0.747 MiB` @ 1080p) traced against the same ROMA volume restores high-frequency contact GI while smoothly falling back to World Probes where screen coverage is sparse or invalid.

## Goals

- Add `DiffuseGiMode::ProbeHybrid` (CLI `--diffuse-gi probe-hybrid`) while keeping `Legacy` (`0 B`) and `ProbeWorld` (`0 B` Screen Probe overhead) unchanged.
- Implement `shaders/diffuse_gi/screen_probe_update.comp.slang`: `16×16` tile surface selection (no foreground/background depth averaging), `1.5h` normal-biased `8`/`16`-ray ROMA trace, shared-memory FP32 cosine reduction, and temporal reprojection with strict geometry/light-version validation and camera-cut invalidation.
- Extend `shaders/diffuse_gi/world_probe_compose.frag.slang` with `WORLD_PROBE_HYBRID` variants reading Screen Probe SSBOs at fragment RO `bindings 12..13`, performing `2×2` (with `3×3` fallback) plane/normal/depth-aware spatial reconstruction, and blending via `ws = Cs`, `ww = (1 - Cs)·Cw`, `wb = 1 - ws - ww`.
- Verify constant/black invariants across blend weights, thin-partition/contact MAE reduction (`>= 15%` vs. `ProbeWorld`), off-screen stability (`< 5%`), camera-cut Screen-history reset (preserving World history), light-step convergence (`<= 8` frames to 90%), and `26 MiB` budget enforcement under Fatal VVL.

## Non-Goals

- Bistro static mesh voxelization, 16 B/voxel surface cache, or compute CSM relighting (Wave 4).
- Multi-bounce (`β > 0`), dynamic geometry BOM updates, adaptive 2nd anchor per tile, or Forward/Android GI.
- Modifying RHI, Vulkan Backend, RenderGraph core APIs, or any committed image-regression golden.

## Requirements

### Functional

- **R1 (`ProbeHybrid` Mode & Zero Overhead on Prior Modes).**
  - Extend `DiffuseGiMode` with `ProbeHybrid` and CLI `--diffuse-gi legacy|probe-world|probe-hybrid`.
  - `Legacy` allocates `0 B` of GI probe resources; `ProbeWorld` allocates `0 B` of Screen Probe resources; `ProbeHybrid` allocates both World + Screen Probe ping-pong buffers strictly inside `kDeferredGiBudget = 26 MiB` (`~22.43 MiB` @ 1080p) and remains mutually exclusive with legacy SSGI.

- **R2 (Screen Probe Anchor Layout & `screen_probe_update` Compute Pass).**
  - Allocate `ScreenProbeAnchorGpu` (`48 B`, `static_assert`) ping-pong `DeviceLocal` SSBOs sized to `ceil(width / 16) × ceil(height / 16)` (`8,160 × 2 × 48 B = 0.747 MiB` @ 1080p).
  - `shaders/diffuse_gi/screen_probe_update.comp.slang` (`[numthreads(16, 1, 1)]`, 1 workgroup per tile) reads G-buffer depth + `records[1..2]` (`ComputeShaderSampledRead`), picks one valid surface pixel near the tile center, traces `8` (default, `inclusionProbability = 0.5`) or `16` (`1.0`) outward-hemisphere ROMA rays from `worldPos + 1.5h·worldNormal`, reduces linear FP32 irradiance + luminance moments in shared memory, and stores pure-32-bit-`uint` packed FP16 outputs (no `Int16`/`Float16` SPIR-V capability).
  - Reprojects into the prior frame's `2×2` screen anchors using `prevViewProj`, accepting history only when normal (`dot > 0.85`), plane (`<= max(0.025 m, 0.01·depth)`), world-position (`<= max(0.15 m, 0.04·depth)`), and `lightingVersion` match and `historyValid != 0`. Camera cuts invalidate Screen history immediately while preserving World Probe history.

- **R3 (Same-Plane Spatial Reconstruction & Hybrid Composition).**
  - Compile `deferred/hybrid_probe_compose` and `deferred/hybrid_probe_compose_ao` (`WORLD_PROBE_HYBRID=1`, reusing `ambient_occlusion/ao` vertex shader, `FRAGMENT_STORAGE_BUFFER_COUNT = 4`), binding `ScreenProbeParams` at `binding 12` and active `ScreenProbeAnchor` SSBO at `binding 13`.
  - Reconstruct `Escreen` over `2×2` neighboring tiles (falling back to `3×3` when total weight is below threshold) rejecting anchors with `dot(n0, n1) <= 0.85`, plane offset `>= max(0.025 m, 0.01·depth)`, or relative depth delta `>= 10%`.
  - Compose via `ws = Cs`, `ww = (1 - Cs)·Cw`, `wb = 1 - ws - ww`, `Dnew = ws·Response(Escreen) + ww·Response(Eworld) + wb·Dbase`, `HDRout = HDRbase + fogTransmittance·(Dnew - Dbase)`, plus diagnostic debug modes (`3 = ScreenWeight`, `4 = ScreenOnlyGi`).

- **R4 (RenderGraph Sync, Lifecycle & Budget).**
  - Extend `DeferredProbeWorldGiInput` / `ProbeWorldGiResources` with optional Screen Probe buffers, pipeline, `prevViewProj` tracking, camera-cut detection, and RenderGraph `screen_probe_update` pass (transitioning depth & G-buffer `records[1..2]` cleanly to `ComputeShaderSampledRead` then `ShaderRead`, and `screenProbeBuffers[2]` with `finalState = ComputeShaderRead`).
  - Enforce `kDeferredGiBudget = 26 MiB` across combined World + Screen allocations with clean resize, mode-switch (`Legacy ↔ ProbeWorld ↔ ProbeHybrid`), and teardown under Fatal VVL.

### Non-functional

- **Accuracy & Stability:** Constant-field $L_0$ error `< 1%` (FP16) across Screen/World blend weights; black-field literal `0.0` (`0` NaN/Inf); thin-partition Cornell contact/edge MAE improves by `>= 15%` over `ProbeWorld`; off-screen red-box stability `< 5%`; light-step reaches `90%` of new steady state in `<= 8` frames.
- **Compatibility:** Windows Debug/Release & Android `arm64-v8a` build cleanly; shader manifest stays within `uniqueCompute <= 4`, `uniqueVertex+Fragment <= 211`, `uniqueVertex <= 54`, `android == 56`; `163/163` image-regression goldens unchanged (`0` pixel diffs).

## Proposed Design

- **Shaders (`shaders/diffuse_gi/`):**
  - Extend `roma_common.slang` with `ScreenProbeAnchorGpu` (`48 B`) and `ScreenProbeParams` (`192 B`) + `packOctNormal16` / `unpackOctNormal16`.
  - Add `screen_probe_update.comp.slang` (`diffuse_gi/screen_probe_update`, bindings `0..2` G-buffer samplers, `3..10` RO/RW SSBOs).
  - Extend `world_probe_compose.frag.slang` with `#if WORLD_PROBE_HYBRID` spatial reconstruction & confidence fusion (`deferred/hybrid_probe_compose`, `deferred/hybrid_probe_compose_ao`).
- **Renderer (`src/renderer/`):**
  - Extend `diffuse_gi.{h,cpp}` (`DiffuseGiMode::ProbeHybrid`, `ScreenProbeAnchorGpu`, `ScreenProbeParamsGpu`, optional Screen Probe resources inside `ProbeWorldGiResources` allocated only when `enableScreenProbe == true`), `renderer.cpp` (`screen_probe_update` RenderGraph pass + bindings `12..13` on `world_probe_compose`), `deferred_frame.cpp`, and `scene_render_pipeline.cpp` (tracking `prevViewProj` and camera-cut invalidation).
- **Runtime (`src/runtime/`):**
  - Accept `--diffuse-gi probe-hybrid` in `cli.cpp` + unit test in `tests/runtime/cli_tests.cpp`.

## Architectural Impact

Adds `DiffuseGiMode::ProbeHybrid`, `48 B` double-buffered Screen Probe SSBOs, the `screen_probe_update` compute pass, and `bindings 12..13` Hybrid Deferred composition. Recorded in [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md).

## Alternatives Considered

See [ADR 0300](../adr/0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md) (dedicated HDR Screen resolve target vs. inline fragment reconstruction; adaptive 2nd anchor per tile deferred).

## Testing & Verification Plan

- **CPU tests:** `atlantis_shader_system_tests` (`uniqueCompute <= 4`, `uniqueVertex+Fragment <= 211`, `android == 56`), `atlantis_renderer_tests` (`module_boundary_tests` + `diffuse_gi_tests` verifying `sizeof(ScreenProbeAnchorGpu) == 48` and `1080p` Hybrid budget `< 26 MiB`), `atlantis_runtime_tests "[cli]"`.
- **Fatal-VVL GPU tests (`tests/vulkan_backend/screen_probe_hybrid_gpu_tests.cpp`):**
  1. Constant-field $L_0$ (`< 1%` FP16) & black-field (`0.0`, `0` NaN/Inf) across Hybrid Screen+World blend weights.
  2. Thin-partition Cornell Box (`makeCanonicalCornellScene(0.09375)`, `2h` @ `128³`) quantitative comparison of `ProbeWorld` vs. `ProbeHybrid` against Spec 0257's analytical single-bounce reference: verifies `>= 15%` linear MAE improvement in partition/contact regions without inflating global brightness.
  3. Off-screen red bleed & view stability (`CamFront` vs. `CamOffscreenRed`, `< 5%` change), camera-cut Screen-history reset (World history preserved), temporal light-step (`1× → 0×` and `0× → 1×` reaching `>= 90%` within `<= 8` frames), `8`-ray vs. `16`-ray parity, mode switching (`Legacy ↔ ProbeWorld ↔ ProbeHybrid`), resize, and `26 MiB` budget refusal under Fatal VVL.
- **Regression gates:** Windows Debug & Release builds, Android `arm64-v8a` build, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, `tests/image_regression -L gpu` (`163/163`, `0` pixel diffs), and `build-prof` Bistro Legacy sanity check.

## Risks & Open Questions

- **Q1 (Thin-partition contact MAE test fixture):** Reuse Spec 0257's parameterized `makeCanonicalCornellScene(thinPartitionThickness)` in `screen_probe_hybrid_gpu_tests.cpp` to measure `ProbeHybrid` vs. `ProbeWorld` edge/contact MAE reduction (`>= 15%`) against Spec 0257's analytical reference? (Recommended: yes.)
- **Q2 (Default Screen Probe ray count):** Default `8` staggered outward-hemisphere rays/anchor (`inclusionProbability = 0.5`) with runtime parameter `16` (`inclusionProbability = 1.0`) for reference comparison? (Recommended: yes.)

## Out of Scope / Future Work

- Wave 4: Bistro static mesh voxelization (`96³` local volume), 16 B/occupied-voxel surface cache, derivative-free compute CSM relighting, and V01–V05 4-way ablation & GPU timing benchmark.
