# Spec 0323: GPU Compute VFX Real Texture/Flipbook Parity & Swept Screen-Space Depth Collision Hardening

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-27
- **Related Plan(s):** [Plan 0323](../plans/0323-vfx-gpu-compute-flipbook-textures-and-depth-collision.md)
- **Related Spec(s):** [Spec 0295](0295-vfx-v1-f5-custom-mesh-local-lights-gpu-compute-and-curve-editor.md), [Spec 0296](0296-vfx-v1-f6-indirect-hotreload-golden-and-release-acceptance.md), [Spec 0302](0302-vfx-v1r2-runtime-gpu-lifecycle.md), [Spec 0316](0316-vfx-texture-atlas-and-material-texture-pipeline.md), [Spec 0318](0318-vfx-texture-preview-and-incremental-stamp.md)
- **Related ADR(s):** [ADR 0357](../adr/0357-vfx-gpu-compute-flipbook-parity-and-swept-depth-collision.md) (Accepted; extends ADR 0331, ADR 0332, ADR 0337, ADR 0350, ADR 0352)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem Statement

After Spec 0316 (`PR #732`) and Spec 0318 (`PR #734`), project `.png`/`.atex` textures, Flipbook atlases, and live preview `.avfx.textures` sidecars work end-to-end on CPU VFX emitters (`VfxEvaluator`), and `VfxHost` already allocates per-texture `gpuBlendPipelines_` / `gpuAdditivePipelines_` for `VfxSimulationTier::GpuCompute` emitters. However, auditing `shaders/vfx_gpu/vfx_gpu_sim.comp.slang`, `src/runtime/src/vfx_host.cpp`, and `tests/image_regression/vfx_regression_gpu_tests.cpp` reveals concrete defects and unverified gaps on the real GPU Compute path:

1. **GPU Compute Flipbook breaks lifetime-mapped atlases and ignores `flipbookBlend`:**
   - In `shaders/vfx_gpu/vfx_gpu_sim.comp.slang` (`lines 389–399`), when `flipbookFps <= 0.0` (lifetime-mapped Flipbook — the default mode for spritesheet atlases such as 4×2 bursts), `frameF` evaluates unconditionally to `0.0`, freezing every GPU Compute particle on frame `0` for its entire lifetime.
   - `VfxHost::prepareForFrame()` (`src/runtime/src/vfx_host.cpp:2268–2273`) never packs `em.flipbookBlend` into `VfxGpuEmitterParams::meta1.y` (`flags`), and `vfx_gpu_sim.comp.slang` unconditionally sets `fBlend = frac(frameF)` whenever `totalFrames > 1`, blurring crisp non-blended / nearest-filtered sprite sheets and wrapping `f1` back to frame `0` instead of clamping at `totalFrames - 1` on lifetime-mapped atlases.
2. **GPU Compute screen-space depth-buffer collision suffers from tunneling, foreground-occluder false bounces, grazing-angle pop, and micro-bounce floor jitter:**
   - `vfx_gpu_sim.comp.slang` (`lines 318–356`) only tests the post-integration endpoint `worldP`. Fast GPU particles (`|vel| * dt` exceeding slab `thickness` or amplified by shallow camera grazing angles) jump directly past `pen <= thickness` and tunnel straight through opaque scene geometry.
   - Particles already behind a foreground occluder (`prevPen > thickness`) are not guarded against reacting to the foreground depth surface.
   - Surface push-out uses view-ray `pen` (`partLinZ - surfLinZ`) directly along `surfN` plus a `0.015 m` bias, which amplifies push-out by `1 / sin(theta)` at shallow camera angles and launches particles off floors.
   - Neither GPU depth-buffer `Bounce` nor GPU analytic plane `Bounce` applies CPU `vfx_evaluator.cpp`'s `0.15 m/s` rest-settle damping threshold, causing settled sparks/embers to micro-bounce indefinitely.
3. **No live Vulkan GPU regression test covers textured GPU Compute Flipbook sampling or real-geometry depth-buffer collision:**
   - Existing GPU tests in `tests/image_regression/vfx_regression_gpu_tests.cpp` only render untextured procedural `SparkStreak` GPU particles against a distant `-5 m` backdrop quad, leaving real RGBA8 Flipbook textures, `Nearest` vs `Linear` sampler binding, multi-texture GPU batching, and opaque-geometry depth `Bounce`/`Kill`/occluder behavior unverified on real Vulkan hardware.

## Goals

1. **G1 — Exact CPU/Studio/GPU Flipbook Parity (`vfx_host.{h,cpp}` + `vfx_gpu_sim.comp.slang`):** Pack `em.flipbookBlend` into reserved `VfxGpuEmitterParams::meta1.y` bit 4 (`16U`) without changing the frozen `560 B` struct layout, extract a GPU-free unit-testable `packVfxGpuEmitterParams()` helper in `atlantis::runtime`, and update `vfx_gpu_sim.comp.slang` to match `vfx_evaluator.cpp:1343–1368` and C# `VfxCpuSimulator.EvaluateFlipbookFrame` across all three Flipbook modes (`flipbookFps > 0`, `flipbookFps <= 0 && flipbookBlend`, `flipbookFps <= 0 && !flipbookBlend`).
2. **G2 — Hardened Swept Screen-Space Depth Collision & Rest Settling (`vfx_gpu_sim.comp.slang`):** Upgrade GPU Compute depth collision with (a) pre-step foreground-occluder rejection (`prevPen > thickness`), (b) adaptive `1..4`-step swept sub-stepping along `prevWorldP -> worldP` (1 fetch for normal-speed particles, up to 4 for fast steps to prevent tunneling), (c) true perpendicular surface-plane push-out (`dot(probeWorldP - surfWorld, surfN)`) clamped to `[0, thickness + colRadius]` eliminating grazing-angle pop, (d) velocity-opposing silhouette normal fallback, and (e) `0.15 m/s` rest-settle normal-velocity damping on both depth `Bounce` and analytic plane `Bounce`.
3. **G3 — Live Vulkan GPU Regression & `--vfx-preview` End-to-End Proof (`VVL=0`):** Add Catch2 GPU-free parameter-packing tests (`tests/runtime/vfx_host_tests.cpp`) and dedicated live Vulkan Forward + Deferred GPU regression tests (`tests/image_regression/vfx_regression_gpu_tests.cpp`) verifying real RGBA8 4×2 Flipbook GPU Compute emitters (`flipbookFps == 0` & `> 0`, `flipbookBlend` off/on, multi-texture `Nearest`/`Linear` batching, live texture hot-reload) and opaque-geometry depth-buffer `Bounce`, `Kill`, swept anti-tunneling, rest settling, and foreground-occluder rejection under Fatal Vulkan Validation Layers (`VVL = 0`), plus live `atlantis_runtime --vfx-preview` capture verification with `.avfx.textures`.

## Non-Goals

- **Zero RHI, Vulkan Backend, RenderGraph, Renderer C++, C ABI (`atlantis_runtime_capi`), `.avfx` v5 binary format, `Atlantis.Engine`, `Atlantis.Mcp`, or NuGet changes.**
- **No GPU Compute soft-particle depth fade (`softFadeMeters`):** `vfx_gpu_particles` binds the main depth buffer as `DepthAttachmentReadOnly` (hardware depth test) rather than a sampled depth texture; adding a separate GPU soft-particle pass would require RenderGraph/shader-variant changes and is out of scope.
- **No Studio 3D viewport gizmo / curve editor UI changes in this spec** (planned separately as the follow-up pure-managed Studio spec).
- **No new shader variants or pipeline descriptors:** `vfx_gpu_sim.comp.slang` keeps its exact 6 bindings and 16 B push constants; `vfx_gpu_particle.slang` already supports `spriteTexture.Sample(atlasUv0/atlasUv1)` + `blendFactor` and remains untouched.

## Requirements

### R1 — Bit-Exact `VfxGpuEmitterParams` Packing & Unit-Testable Helper (`src/runtime/`)
1. Keep `renderer::VfxGpuEmitterParams` frozen at `560 B` (`static_assert` unchanged).
2. Define bit 4 (`1U << 4`, `16U`) of `ep.meta1.y` (`flags`) as `flipbookBlend` (`1` when `em.flipbookBlend == true`, `0` otherwise), preserving bits `0..3` (`worldSpace`, `doReset`, `stretched`, `depthValid`) unchanged.
3. Extract a pure-CPU, zero-Vulkan function `packVfxGpuEmitterParams(const VfxSnapshotGpuEmitter& dispatch, std::uint32_t slotCapacity, bool doReset, rhi::Extent2D renderExtent, bool depthSampleable) noexcept` declared in `src/runtime/include/atlantis/runtime/vfx_host.h` and called by `VfxHost::prepareForFrame()` in `src/runtime/src/vfx_host.cpp`.
4. Add Catch2 GPU-free tests in `tests/runtime/vfx_host_tests.cpp` verifying `flags` bits `0..4`, `shapeColBits` (`emitShape`, `collisionMode`, `depthCollisionMode`), `collisionAndFlip` (`collisionRadius`, `depthCollisionThickness`, `flipbookCols`, `flipbookRows`), and `depthExtentAndFlipFps` (`extent`, `flipbookFps`, `softFadeMeters`).

### R2 — CPU/Studio-Exact GPU Compute Flipbook Evaluation (`shaders/vfx_gpu/vfx_gpu_sim.comp.slang`)
1. Decode `bool flipbookBlend = (flags & 16u) != 0u;`, `uint uCols = max(uint(ep.collisionAndFlip.z + 0.5), 1u);`, `uint uRows = max(uint(ep.collisionAndFlip.w + 0.5), 1u);`, `uint totalFrames = uCols * uRows;`.
2. When `totalFrames > 1u`, evaluate `(f0, f1, fBlend)` with exact 3-branch parity against `vfx_evaluator.cpp:1346–1364` and `VfxCpuSimulator.EvaluateFlipbookFrame`:
   - `flipbookFps > 0.0`: `exact = max(age, 0.0) * flipbookFps`; `floored = floor(exact)`; `f0 = uint(floored) % totalFrames`; `f1 = (f0 + 1u) % totalFrames`; `fBlend = flipbookBlend ? saturate(exact - floored) : 0.0`.
   - `flipbookFps <= 0.0 && flipbookBlend`: `exact = uLife * float(totalFrames - 1u)`; `floored = floor(exact)`; `f0 = min(totalFrames - 1u, uint(floored))`; `f1 = min(totalFrames - 1u, f0 + 1u)`; `fBlend = (f0 < f1) ? saturate(exact - floored) : 0.0`.
   - `flipbookFps <= 0.0 && !flipbookBlend`: `f0 = min(totalFrames - 1u, uint(uLife * float(totalFrames)))`; `f1 = f0`; `fBlend = 0.0`.
3. Compute `uvScale = float2(1.0 / float(uCols), 1.0 / float(uRows))`, `uv0` from `f0`, and `uv1` from `f1`, writing `inst.uvRect` and `inst.nextUvAndParams.xyz`.

### R3 — Swept Screen-Space Depth Collision, Occluder Guard & Rest Settling (`shaders/vfx_gpu/vfx_gpu_sim.comp.slang`)
1. Record `float3 prevPos = pos;` prior to velocity/position integration.
2. Analytic plane collision (`planeColMode == 1u` Bounce): apply CPU parity rest-settle damping (`float outVy = -vel.y * bounce; vel.y = (outVy < 0.15) ? 0.0 : outVy;`).
3. Screen-space depth collision (`depthValid && depthColMode != 0u`, `depthExt.x >= 4 && depthExt.y >= 4`):
   - **Foreground-occluder guard:** Project `prevWorldP`; if inside frustum and `reconstructWorldPosFromDepth` succeeds with `prevPen = prevPartLinZ - prevSurfLinZ > thickness`, mark `startedOccluded = true` and skip depth collision for this step so particles behind foreground occluders do not falsely bounce or die.
   - **Adaptive swept sub-stepping (`1..4` steps):** When `!startedOccluded`, compute `stepDist = length(worldP - prevWorldP)`, `sweepStride = max(0.5 * thickness, max(colRadius, 0.05))`, and `subSteps = clamp(uint(ceil(stepDist / sweepStride)), 1u, 4u)`. Iterate `s = 1..subSteps` along `probeWorldP = lerp(prevWorldP, worldP, float(s) / float(subSteps))` and stop at the first sample with valid depth where `pen = partLinZ - surfLinZ` satisfies `pen > -colRadius && pen <= thickness`.
   - **`Kill` (`depthColMode == 2u`):** Mark `st.posAge.w = -1.0`, write `particleStates[globalSlot]`, and return immediately.
   - **`Bounce` (`depthColMode == 1u`):** Reconstruct 4-tap depth normal with velocity-opposing camera-facing fallback (`antiVel = -normalize(vel)` when `dot(antiVel, toCam) > 0.05`, else `toCam`). When `vn = dot(vel, surfN) < 0.0`:
     - Compute `vt = vel - surfN * vn`, `outVn = -vn * bounce`, clamp `if (outVn < 0.15) outVn = 0.0`, and set `vel = vt * (1.0 - friction) + surfN * outVn`.
     - Compute true perpendicular surface height `signedHeight = dot(probeWorldP - surfWorld, surfN)` and clamped push-out `pushDist = clamp(colRadius + 0.004 - signedHeight, 0.0, thickness + colRadius)`.
     - Advance remaining step fraction along post-bounce velocity: `resolvedWorldP = probeWorldP + surfN * pushDist + vel * ((1.0 - t) * stepDt)`, store back to `pos`, increment `st.misc.x`, and break out of the sub-step loop.

### R4 — Live Vulkan GPU Regression Verification (`tests/image_regression/vfx_regression_gpu_tests.cpp`)
1. Add a live Vulkan GPU test (`VVL = 0`, Forward & Deferred) exercising textured GPU Compute Flipbook emitters:
   - Lifetime-mapped 4×2 RGBA8 color-coded atlas (`flipbookFps == 0`, `flipbookBlend == false` and `true`) verifying distinct cell colors across early/mid/late particle age and non-wraparound at late life.
   - FPS-driven Flipbook (`flipbookFps > 0`) verifying `flipbookBlend == false` produces crisp unblended cells while `flipbookBlend == true` produces intermediate blended color at fractional frame phase.
   - Simultaneous multi-texture GPU Compute batching (`Nearest` + `Linear` textures) and atomic texture-slot hot-reload via `reloadProgram`.
2. Add a live Vulkan GPU test (`VVL = 0`, Forward & Deferred) exercising GPU Compute depth collision against real opaque 3D geometry:
   - Fast falling GPU particles hitting an opaque floor quad (`DepthCollisionMode::Bounce`, swept anti-tunneling) stay above the floor rather than tunneling below it.
   - Fast falling GPU particles hitting the same opaque floor (`DepthCollisionMode::Kill`) are killed on contact with near-zero pixels below the floor.
   - Low-bounce GPU particles settle cleanly on the floor across multi-frame playback without launching upward.
   - GPU particles passing behind a closer opaque foreground occluder (`prevPen > thickness`) are NOT falsely killed by the occluder.
3. Preserve all existing `vfx_regression_gpu_tests` assertions (CPU VFX, GPU indirect replay consistency `maxChannelDiff <= 2`, pool growth migration, isolated hot-reload, CPU fallback) green under Fatal VVL (`VVL = 0`).

## Architectural Impact

**Yes (narrow shader/runtime contract extension)** — assigns reserved `VfxGpuEmitterParams::meta1.y` bit 4 (`16U`) to `flipbookBlend` (keeping `VfxGpuEmitterParams` frozen at `560 B`) and defines the GPU Compute swept screen-space depth-collision + foreground-occluder guard + `0.15 m/s` rest-settle contract in `vfx_gpu_sim.comp.slang`. Recorded in [ADR 0357](../adr/0357-vfx-gpu-compute-flipbook-parity-and-swept-depth-collision.md). Zero RHI, Vulkan Backend, RenderGraph, Renderer C++, C ABI, `.avfx` v5, `Atlantis.Engine`, `Atlantis.Mcp`, or NuGet changes.

## Risks & Mitigations

- **Extra depth-texture fetches in `vfx_gpu_sim.comp.slang`:** *Mitigation:* Normal-speed particles (`stepDist <= sweepStride`) execute `subSteps == 1` (only 1 extra pre-step occluder check when `depthColMode != 0u`, 0 depth fetches when `depthColMode == 0u`); high-speed particles are strictly capped at `<= 4` sub-steps.
- **Potential perturbation of existing `vfx_regression_gpu_tests` GPU ember replay:** *Mitigation:* Existing GPU ember regression fires in open space (`backdrop` at `z = -5 m`, `flipbookCols = rows = 1`), so neither Flipbook branching nor floor depth collision alters its replay determinism; run the full `atlantis_image_regression_gpu_tests "[vfx_regression]"` suite to verify `maxChannelDiff <= 2` and Forward/Deferred parity.
- **Offline CMake shader rebuild requirement:** *Mitigation:* `vfx_gpu_sim_shaders` compiles `vfx_gpu_sim.comp.slang` via `slangc` during the build and updates `shader_manifest.json` automatically; build and run both `atlantis_image_regression_gpu_tests` and `atlantis_runtime --vfx-preview` from the fresh worktree build directory.
