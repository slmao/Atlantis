# ADR 0357: GPU Compute Flipbook Parity Flag (`meta1.y` Bit 4) & Swept Screen-Space Depth Collision Contract

- **Status:** Accepted
- **Date:** 2026-12-27
- **Author:** AI Agent (directed by slmao)
- **Related Spec:** [Spec 0323](../specs/0323-vfx-gpu-compute-flipbook-textures-and-depth-collision.md)
- **Related Plan:** [Plan 0323](../plans/0323-vfx-gpu-compute-flipbook-textures-and-depth-collision.md)
- **Extends:** [ADR 0331](0331-vfx-custom-mesh-local-lights-gpu-compute-and-depth-collision.md), [ADR 0332](0332-vfx-indirect-compaction-hot-reload-and-v1-release-acceptance.md), [ADR 0337](0337-vfx-gpu-pool-freelist-migration-early-fallback-and-60hz-contract.md), [ADR 0350](0350-vfx-runtime-texture-slot-rebinding-and-package-staging.md), [ADR 0352](0352-vfx-preview-texture-sidecar-and-incremental-cache-stamp.md)

## Context

`VfxGpuEmitterParams` (`560 B`, ADR 0331) already carries `flipbookCols`, `flipbookRows`, `flipbookFps`, `collisionRadius`, `depthCollisionThickness`, `collisionBounce`, and `collisionFriction`, while `VfxHost` already allocates per-texture `gpuBlendPipelines_` / `gpuAdditivePipelines_` and `vfx_gpu_particle.slang` already samples `atlasUv0`/`atlasUv1` with `blendFactor`. However, two GPU Compute simulation gaps remained in `vfx_gpu_sim.comp.slang` and `vfx_host.cpp`:

1. `em.flipbookBlend` was never transmitted in `VfxGpuEmitterParams::meta1.y`, and `vfx_gpu_sim.comp.slang` froze lifetime-mapped Flipbook atlases (`flipbookFps <= 0`) on frame `0` while unconditionally blending FPS-driven atlases.
2. Endpoint-only screen-space depth collision (`worldP` only) suffered from high-speed tunneling, false collisions behind foreground occluders, grazing-angle view-ray push-out amplification (`pen` vs perpendicular surface height), and perpetual micro-bounce jitter on resting floors.

## Decisions

### D1 — Reuse Reserved `VfxGpuEmitterParams::meta1.y` Bit 4 (`16U`) for `flipbookBlend` (Frozen `560 B` Layout)
- Assign bit 4 (`1U << 4`) of `VfxGpuEmitterParams::meta1.y` (`flags`) to `em.flipbookBlend`, keeping `VfxGpuEmitterParams` frozen at `560 B` with zero Renderer/RHI/Vulkan Backend/RenderGraph changes.
- Extract `packVfxGpuEmitterParams()` in `src/runtime/include/atlantis/runtime/vfx_host.h` so GPU-free unit tests verify all packed flags and collision/Flipbook fields directly.
- Match `vfx_evaluator.cpp:1346–1364` and `VfxCpuSimulator.EvaluateFlipbookFrame` exactly across all three Flipbook branches (`flipbookFps > 0`, `flipbookFps <= 0 && flipbookBlend`, `flipbookFps <= 0 && !flipbookBlend`) inside `vfx_gpu_sim.comp.slang`.

### D2 — Foreground-Occluder Guard, Adaptive `1..4`-Step Swept Depth Sampling, Perpendicular Plane Push-Out & `0.15 m/s` Rest Settling
- Before stepping `sceneDepth`, project `prevWorldP`; if `prevWorldP` already lies deeper than `prevSurfLinZ + thickness` (`prevPen > thickness`), skip depth collision for that tick so particles behind foreground occluders are not falsely bounced or killed.
- Otherwise sweep `subSteps = clamp(ceil(stepDist / max(0.5 * thickness, max(colRadius, 0.05))), 1, 4)` probes along `prevWorldP -> worldP`, stopping at the first valid depth contact (`pen > -colRadius && pen <= thickness`). Normal-speed particles execute `subSteps == 1` with minimal overhead.
- On `Bounce`, compute perpendicular surface-plane height `signedHeight = dot(probeWorldP - surfWorld, surfN)` and clamp push-out to `clamp(colRadius + 0.004 - signedHeight, 0.0, thickness + colRadius)` instead of pushing by grazing-amplified view-ray `pen`, apply CPU-parity `0.15 m/s` rest-settle damping (`outVn < 0.15 -> 0.0`) on both depth `Bounce` and analytic plane `Bounce`, use velocity-opposing camera-facing fallback normals on depth silhouettes, and advance the remaining sub-step fraction `(1.0 - t) * stepDt` along the post-bounce velocity.

## Consequences

- **Positive:**
  - Exact Flipbook visual parity across CPU Runtime, VFX Studio 3D Viewport, and GPU Compute Vulkan paths for both lifetime-mapped and FPS-driven atlases with crisp (`flipbookBlend = false`) and cross-faded (`flipbookBlend = true`) modes.
  - Reliable GPU Compute depth-buffer `Bounce` and `Kill` on fast particles and shallow camera angles without foreground-occluder artifacts or resting floor jitter.
  - Zero RHI, Vulkan Backend, RenderGraph, Renderer C++, C ABI, `.avfx` v5, `Atlantis.Engine`, `Atlantis.Mcp`, or NuGet changes; `VfxGpuEmitterParams` remains `560 B`.
- **Trade-offs / Mitigations:**
  - GPU depth collision remains screen-space (particles outside the camera frustum or hidden behind an occluder skip depth collision by design); analytic plane collision remains available alongside depth collision when off-screen floor support is needed.
  - Swept sub-stepping adds up to 3 extra `sceneDepth.Load` samples only for high-speed particles with `depthColMode != Off` (`subSteps` hard-capped at `4`).

## Alternatives Considered

1. **Expand `VfxGpuEmitterParams` beyond `560 B` to add explicit Flipbook/collision flags:** Rejected — breaks frozen `560 B` SSBO layout and touches `src/renderer/include/atlantis/renderer/vfx_particles.h` unnecessarily when `meta1.y` has 28 unused reserved bits.
2. **Add a separate RenderGraph GPU soft-particle pass alongside depth collision:** Rejected — requires RenderGraph/pipeline-variant expansion and is orthogonal to Flipbook parity and depth collision physics.
3. **Add a hierarchical depth pyramid (Hi-Z) ray march for GPU VFX:** Rejected — unnecessary VRAM and compute-pass complexity for Phase 1 when `1..4`-step swept sampling against existing `sceneDepth` eliminates tunneling within a single compute pass (`0 B` extra VRAM).
