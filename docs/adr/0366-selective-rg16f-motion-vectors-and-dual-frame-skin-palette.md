# ADR 0366: Selective RG16F Motion Vectors Pass and Dual-Half Skinning Palette

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (2026-12-27, joint Spec 0332 + Plan 0332 + ADR 0366 review)
- **Related Spec:** [Spec 0332](../specs/0332-deferred-motion-vectors-and-temporal-gi.md)

Record one decision and its rationale. Follow the [ADR lifecycle](README.md).

## Context

Atlantis's Deferred pipeline runs four temporal consumers — TAA, Deferred Temporal GTAO, Hybrid Specular GI, and Persistent Surfel GI — all currently driven solely by camera matrices (`previousClipFromCurrentView` / `prevViewProj`). Moving rigid bodies and GPU-skinned characters therefore cause TAA ghost trails (including on newly uncovered static background under a stationary camera), smeared specular reflections on moving metallic surfaces and moving SSR donors, trailing GTAO contact shadows, and stale ghost surfels on deforming skinned limbs.

Key constraints shaping the solution:
- `PbrPushConstants` is already at the universal `128 B` Vulkan 1.0 floor (`objectToWorld` + PBR + wind); adding a `prevObjectToWorld` matrix to G-buffer draws would break push-constant layout across 25+ G-buffer shaders.
- `OpaqueRecords` writes `3 × RGBA16F` G-buffer targets (`47.46 MiB` @ 1080p); a 4th `RGBA16F` MRT would add `+15.82 MiB` and touch every static G-buffer shader (`deferred/records_0..7`, `terrain_splat`, `passthrough/*`, `instanced_geometry`, `skinned_geometry`), even though >95% of geometry in scenes like Bistro is static.
- `kDeferredSettledBudget` (`72 MiB`) and `kDeferredPeakBudget` (`144 MiB`) have ~`16–25 MiB` headroom at 1080p after Spec 0330 (`TransientHdrPool`), accommodating a `7.91 MiB` (`RG16F`) target without raising VRAM budgets, whereas `15.82 MiB` (`RGBA16F`) would crowd out DoF + Filtered AO.
- `AnimationHost` binds a single read-only vertex SSBO (`binding 9`, `hasVertexStorageBuffer = true`) for `SkinMatrix3x4` palettes; adding a second vertex storage buffer would widen RHI/Vulkan pipeline layouts.
- `specular_gi_trace.comp.slang` currently uses `16/16` compute bindings (`kMaxComputeBindings = 16U`).

## Decision

1. **Selective Post-Depth `RG16F` `DynamicMotionVectors` Pass:**
   - Extend `rhi::HdrFormat` with `Rg16Float` (`VK_FORMAT_R16G16_SFLOAT`, mandatory Vulkan 1.0 Core format, `7.91 MiB` @ 1080p) and `rhi::PipelineCreateParams` with defaulted `DepthCompareOp::LessOrEqual`.
   - Keep `OpaqueRecords` (`3 × RGBA16F`) and all static G-buffer shaders completely unmodified.
   - Run a dedicated `DynamicMotionVectors` pass after `OpaqueRecords` (`DepthAttachmentReadOnly`, `LessOrEqual`, `-2e-5 * clip.w` vertex depth pull) that clears to finite sentinel `(-4.0, -4.0)` and draws **only** moving opaque/Mask rigid bodies and active GPU-skinned meshes (4 manifest entries, `+2` VS / `+2` FS), writing unjittered `clamp(currUv - prevUv, -2.0, 2.0)`.
   - Skip the pass completely (`0` clears/draws/barriers, `motionValid = 0`) when no dynamic/skinned object moved on the current frame.
   - Static pixels retain sentinel `(-4.0, -4.0)`, so all four temporal consumers evaluate exact analytic camera reprojection (`100%` bit-identical static scenes, zero golden regressions).
2. **Dual-Half Ping-Pong inside Single `AnimationHost` Joint Palette:**
   - Keep the single vertex storage buffer (`binding 9`). Reserve two equal dynamic halves after the immutable baked crowd region in `jointPaletteBuffer_`, ping-ponging on animation updates and exposing `DrawItem::prevSkinJointPaletteOffset` alongside `skinJointPaletteOffset`. Crowd-cached entities reference last frame's static offset in the same buffer (`+0 B`).
3. **Raise `rhi::kMaxComputeBindings` (`16U -> 20U`) & Wire All 4 Temporal Consumers:**
   - Raise the internal compute binding array cap from `16U` to `20U` (still dynamically validated against hardware `computeCapabilities_`, and already within `VulkanCommandList`'s transient compute descriptor pool sizing of `10` samplers / `12` SSBOs per set).
   - Wire `motionVectors` into `taa_resolve` (`b3`, with 3×3 closest-depth velocity dilation and 5-tap `+` foreground-departed disocclusion guard), `deferred/ao_resolve` (`b3`), `specular_gi_trace` (`b16`, moving reflector + moving SSR donor reprojection), and `surfel_maintain` (`b7` depth + `b8` motion) / `surfel_spawn` (`b11` motion) for skinned/deforming mesh stability.

## Consequences

### Positive

- **Zero static-scene GPU cost and 100% golden parity:** Static scenes execute 0 extra passes/draws and compute identical analytic camera reprojection.
- **Half the VRAM & bandwidth of an `RGBA16F` MRT:** `7.91 MiB` (`RG16F`) fits inside existing `kDeferredSettledBudget` (`72 MiB`) and `kDeferredPeakBudget` (`144 MiB`) with zero budget increases.
- **Minimal shader & API blast radius:** `+4` graphics SPIR-Vs (`+2` VS, `+2` FS), `+0` compute SPIR-Vs, `0` changes to G-buffer write shaders, `PbrPushConstants`, Forward path, C ABI, C# SDK, Editor, or Android (`65/0`).
- **Unified velocity contract:** Single source of truth fixes TAA, GTAO, Specular GI, and skinned Surfel GI simultaneously.

### Negative / Trade-offs

- Moving dynamic/skinned meshes are vertex-transformed twice per frame (once in `OpaqueRecords`, once in `DynamicMotionVectors`, with early-Z rejecting occluded fragments). Acceptable because moving opaque meshes are a small fraction of scene draw calls; hardware instancing can be added later if needed.
- `RG16F` carries 2D screen-space UV velocity without explicit per-pixel `prevZ`; dynamic Z-travel uses a wider depth disocclusion margin in TAA/GTAO combined with perceptual YCoCg 3×3 AABB clipping.
- `DynamicMotionVectors` cannot alias with `OpaqueRecords` G-buffers in `TransientHdrPool` because its lifetime spans from `OpaqueRecords` through `taa_resolve`.

## Alternatives Considered

1. **4th G-Buffer MRT in `OpaqueRecords` (`FourHdr` / mixed `3×RGBA16F + RG16F`):** Rejected — requires widening `PbrPushConstants` beyond `128 B` (or converting all opaque draws to per-draw SSBOs), modifying 25+ G-buffer shaders, and paying full-scene velocity bandwidth on 100% static geometry.
2. **`RGBA16F` Velocity + Depth Delta (`15.82 MiB` @ 1080p):** Rejected — doubles VRAM and bandwidth for every reader and risks exceeding `kDeferredPeakBudget` (`144 MiB`) when TAA + Filtered AO + DoF are active together.
3. **Second Vertex Storage Buffer for Previous Skin Palette:** Rejected — adds a new RHI/Vulkan pipeline layout binding (`binding 10` vertex SSBO) and descriptor plumbing when dual-half ping-pong inside the existing `jointPaletteBuffer_` achieves identical GPU access at zero RHI cost.
4. **Full-Scene Compute Camera-Velocity Fill + Dynamic Overdraw:** Rejected — wastes `~0.15 ms` every frame writing camera velocities for static pixels when consumers already evaluate exact analytic `previousClipFromCurrentView` on sentinel pixels at zero bandwidth cost.
