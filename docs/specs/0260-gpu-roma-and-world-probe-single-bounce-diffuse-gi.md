# Spec 0260 — GPU ROMA and World Probe Single-Bounce Diffuse GI

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Approval:** Approved (slmao, 2026-12-21; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0260](../plans/0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md)
- **Related ADR(s):** [ADR 0297](../adr/0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Implement Wave 2 of Atlantis's real-time diffuse GI pipeline on Windows Deferred: GPU ROMA-2Z occupancy map rotation, analytical Cornell hit-surface radiance lookup, double-buffered World Probe single-bounce irradiance/visibility updates (`6×6` oct irradiance + `8×8` oct distance moments), and mutually-exclusive Deferred fragment composition via fragment RO SSBOs — validated quantitatively against [Spec 0257](../specs/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md)'s analytical ground truth under Fatal VVL and inside the existing `26 MiB` `kDeferredGiBudget`.

## Motivation / Problem Statement

Atlantis's current Deferred SSGI ([Spec 0253](0253-pbr-diffuse-ibl-fgd-and-deferred-ssgi-raymarch-denoise.md)) operates solely in screen space and drops indirect bounce lighting whenever colored surfaces leave the camera frustum. Wave 1 delivered core Vulkan 1.0 compute/SSBO/RenderGraph synchronization ([Spec 0256](0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md)) and an analytical Cornell Box reference ([Spec 0257](0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md)). Wave 2 delivers the first end-to-end GPU diffuse GI milestone: off-screen color bleed that stays stable when the red wall exits view and responds accurately to light intensity changes.

## Goals

- Add `DiffuseGiMode::Legacy | ProbeWorld` with `Legacy` default (`0 B` overhead) and strict mutual exclusion against Deferred SSGI.
- Implement GPU ROMA-2Z rotation (`roma_rotate.comp.slang`) with bit-exact column parity against Spec 0257's CPU `buildAxisPackedColumns()`.
- Implement World Probe single-bounce update (`world_probe_update.comp.slang`) using analytical Cornell surface lookup (`17` rects + `32×32` packed `RGBA16F` direct radiance maps, scaled by `lightIntensityScale`) and ping-pong `DeviceLocal` SSBOs tracked by RenderGraph.
- Implement Deferred fragment composition (`world_probe_compose.frag.slang`) reading World Probe SSBOs at `bindings 10..11` with 8-neighbor Chebyshev visibility weighting and energy-conserving diffuse IBL replacement.
- Verify GPU bit-exactness, constant/black invariants, off-screen red bleed (`CamOffscreenRed`), light-off/light-step response, 26 MiB budget enforcement, and zero regression on all existing tests and goldens.

## Non-Goals

- Screen Probe selection/tracing/hybrid blending (Wave 3).
- Static mesh voxelization, 16 B/voxel Bistro surface cache, or derivative-free compute CSM relighting (Wave 4).
- Multi-bounce (`β > 0`), dynamic geometry voxelization, Forward/Android/transparent/reflection GI, or changing existing goldens/baselines.

## Requirements

### Functional

- **R1 (Mode Switch & Mutual Exclusion).**
  - Add `DiffuseGiMode { Legacy, ProbeWorld }` to `ViewEffectsSettings` (default `Legacy`) and Runtime CLI (`--diffuse-gi legacy|probe-world`, accepted alongside `--render-path deferred`).
  - `Legacy` allocates `0 B` of ROMA/World resources and runs the exact unmodified pipeline.
  - `ProbeWorld` suppresses `ssgi_trace` and `ssgi_diffuse_composition`, allocates `ProbeWorldGiResources` lazily under `kDeferredGiBudget = 26 MiB`, and falls back cleanly to `Legacy` (with explicit diagnostic log) on Forward, missing compute capability, missing shaders, or `BudgetExceeded`.
  - Add `ComputeArtifactTable` to `RenderPipelineShaderSet`, populated by Runtime from `ShaderManifest::computeEntries` without adding any `ShaderSystem` dependency to `Renderer`.

- **R2 (GPU ROMA-2Z Rotation & Parity).**
  - `shaders/diffuse_gi/roma_rotate.comp.slang` (`[numthreads(8, 8, 1)]`) generates `uint32` ROMA-2Z bit columns from packed BOM + `RomaAxisGpu[16]` for `N ∈ {64, 96, 128}` and a caller-supplied 16-bit dirty-axis mask (supporting full 16-axis build or staggered `2/4`-axis updates).
  - Out-of-bounds BOM coordinates evaluate empty (never clamped).
  - GPU output columns must be **bit-for-bit identical** to CPU `buildAxisPackedColumns()` across all 16 axes on `64³` and `128³` Cornell BOMs.

- **R3 (Analytical Cornell Surface Lookup & World Probe Single-Bounce Update).**
  - `shaders/diffuse_gi/roma_trace.slang` + `surface_radiance_cornell.slang` implement word-masked ROMA bit-scan (`firstbitlow` / `firstbithigh`, safe against shift-32 and empty masks), local analytical plane re-intersection near the hit, ceiling emitter-patch masking, and `32×32` `RGBA16F` bilinear radiance lookup scaled by `lightIntensityScale`.
  - `shaders/diffuse_gi/world_probe_update.comp.slang` (`[numthreads(64, 1, 1)]`) traces 32 rays/probe into shared memory (`β = 0`), convolves `6×6` oct irradiance (`RGBA16F`, FP32 accumulation) and `8×8` oct normalized distance moments (`RG16F`, `Dmax = 2 × spacing`, configurable kernel exponent `p`, default `16`), and writes ping-pong `DeviceLocal` SSBO slots (`576 B/slot`, `1,331` slots = `1.462 MiB` double-buffered for Cornell `11³`) with time-based temporal blend `exp(-dt / tau)` and instant reset on cold start / lighting-version change.

- **R4 (Deferred Fragment Composition & Diagnostic Views).**
  - `shaders/diffuse_gi/world_probe_compose.frag.slang` (compiled as base and `+AO` variants reusing the existing fullscreen vertex shader) reads G-buffer (`bindings 1..7`) and `WorldProbeParams` + active `WorldProbeBuffer` at fragment RO SSBO `bindings 10..11`.
  - Evaluates 8-neighbor trilinear + normal-facing + Chebyshev visibility (`gamma = 2.0`, variance floor) lookup with manual octahedral border-wrapping bilinear sampling and composes via `Dnew = ww·Response(Eworld) + (1 - ww)·Dbase`, `HDRout = HDRbase + fogTransmittance·(Dnew - Dbase)`.
  - Supports diagnostic push-constant output mode (`0 = Final`, `1 = GiOnly`, `2 = WorldWeight`) for direct linear comparison against Spec 0257.

- **R5 (RenderGraph Integration, Lifecycle & Budget).**
  - Wire `DeferredProbeWorldGiInput` into `DeferredFrameInput` and `Renderer::drawFrame()` RenderGraph (`roma_rotate` → `world_probe_update` → `world_probe_compose`), tracking BOM/ROMA/World ping-pong `rhi::Buffer*` transitions and cross-frame `incomingState`/`finalState` cleanly.
  - Enforce `kDeferredGiBudget = 26 MiB` (`~21.68 MiB` at 1080p for Cornell `128³`) with clean retirement on mode switch, resize, and device teardown.

### Non-functional

- **Determinism & Stability:** Zero NaN/Inf/negative radiance; constant-field $L_0$ error `< 1%` (FP16); black-field output literal `0.0`.
- **Validation & Compatibility:** Fatal VVL clean across all GPU tests; Windows Debug/Release and Android `arm64-v8a` build cleanly; `android == 56` and `uniqueVertex <= 54` shader budgets unchanged; `163/163` image-regression goldens unchanged (`0` pixel diffs).

## Proposed Design

- **Shaders (`shaders/diffuse_gi/`):**
  - `roma_common.slang` — shared GPU structs (`RomaParams`, `RomaAxisGpu`, `WorldProbeSlot`, `WorldProbeParams`, `CornellRectGpu`), octahedral encode/decode + border-wrapping bilinear SSBO sampler, FP16 pack/unpack.
  - `roma_rotate.comp.slang` — ROMA-2Z bit-column builder (`diffuse_gi/roma_rotate`).
  - `roma_trace.slang` & `surface_radiance_cornell.slang` — unified ROMA ray traversal + analytical Cornell surface verification and `32×32` radiance lookup.
  - `world_probe_update.comp.slang` — 64-thread workgroup World Probe update (`diffuse_gi/world_probe_update`).
  - `world_probe_compose.frag.slang` — Deferred fragment composition (`deferred/world_probe_compose`, `deferred/world_probe_compose_ao`).
- **Renderer (`src/renderer/`):**
  - `include/atlantis/renderer/diffuse_gi.h`, `src/diffuse_gi.cpp` — `DiffuseGiMode`, `WorldProbeGridConfig`, `DeferredProbeWorldGiInput`, `ProbeWorldGiResources` (lazy allocation under `kDeferredGiBudget`, upload/update/ping-pong state, clean teardown).
  - Minimal additive hooks in `deferred_frame.h`, `scene_render_pipeline.{h,cpp}`, and `renderer.cpp` (`Renderer::drawFrame()` RenderGraph branch mutually exclusive with legacy `opaqueProbe->diffuseGi`).
- **Runtime (`src/runtime/`):**
  - Populate `RenderPipelineShaderSet::computeArtifacts` from `ShaderManifest::computeEntries` in `bootstrap_config.cpp`.
  - Wire `--diffuse-gi legacy|probe-world` through `cli.{h,cpp}`, `bootstrap_config.{h,cpp}`, and `runtime_application.cpp`.

## Architectural Impact

Introduces `DiffuseGiMode`, GPU ROMA/World Probe RenderGraph passes, fragment RO SSBO consumption in Deferred composition, and `RenderPipelineShaderSet::computeArtifacts`. Recorded in [ADR 0297](../adr/0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md).

## Alternatives Considered

See [ADR 0297](../adr/0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md) (Texture2DAtlas vs. SSBO World Probes; shared vs. separate GI resource structs).

## Testing & Verification Plan

- **CPU tests:** `atlantis_shader_system_tests` (manifest audit: `uniqueCompute <= 3`, `uniqueVertex+Fragment <= 209`, `android == 56`), `atlantis_renderer_tests` (`module_boundary_tests`, `DiffuseGiMode` state/budget/teardown unit tests), `atlantis_runtime_tests` (CLI `--diffuse-gi` parsing).
- **Fatal-VVL GPU tests (`tests/vulkan_backend/roma_world_probe_gpu_tests.cpp`):**
  1. Bit-exact GPU vs. CPU ROMA-2Z column parity across all 16 axes (`64³` and `128³` Cornell BOM).
  2. Constant-radiance $L_0$ (`< 1%` FP16) and black-field (`0.0`, `0` NaN/Inf) GPU invariants.
  3. Full Cornell Box Deferred `Renderer` + `WorldProbeGiResources` end-to-end test on `CamFront` and `CamOffscreenRed`:
     - Off-screen red-wall bleed on tall white box (`redWallPixels == 0`, strong red dominance);
     - `CamFront` vs. `CamOffscreenRed` world-space color stability on the same tall-box face (`< 5%` delta with frozen axes/history);
     - Light-off (`intensity = 0` → GI reaches `0`) and light-step (`1× → 2×` linear scaling);
     - Quantitative linear GI-only region comparison vs. Spec 0257's `1,024 spp` analytical reference;
     - Mode switch (`Legacy ↔ ProbeWorld`), resize, `kDeferredGiBudget` (`26 MiB`) enforcement, and clean teardown under Fatal VVL.
- **Regression gates:** Windows Debug & Release builds, Android `arm64-v8a` build, `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, `tests/image_regression -L gpu` (`163/163`, `0` pixel diffs), and `atlantis_runtime --gate --applies` / `--gate --json` (or benchmark check if driver profile mismatches).

## Risks & Open Questions

- **Q1 (Cornell GPU harness placement):** Driving the real `Renderer` + `WorldProbeGiResources` Deferred pipeline on Cornell Box geometry inside `tests/vulkan_backend/roma_world_probe_gpu_tests.cpp` (linking `atlantis_cornell_gi_oracle` directly) avoids adding rectangular area lights to `World` or `.scene.txt` while testing the real production shaders and RenderGraph passes end-to-end. Confirm this scope for Wave 2? (Recommended: yes.)
- **Q2 (Default kernel parameters):** Confirm default `p = 16` for `8×8` distance-moment convolution, `gamma = 2.0` for Chebyshev weighting, and `Dmax = 2 × spacing` (`1.0 m` on Cornell), all runtime-parameterized in `WorldProbeParams`? (Recommended: yes.)

## Out of Scope / Future Work

- Wave 3: Screen Probe 16×16 tile anchor selection, 8-ray ROMA trace, history validation, and `ProbeHybrid` fusion.
- Wave 4: Bistro static mesh voxelization, 16 B/voxel surface cache, derivative-free compute CSM relighting, and V01–V05 ablation benchmark.
