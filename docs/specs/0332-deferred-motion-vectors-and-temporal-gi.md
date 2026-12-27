# Spec: Deferred Motion Vectors & Temporal GI Integration (Wave 13)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0332](../plans/0332-deferred-motion-vectors-and-temporal-gi.md)
- **Approval:** Approved by human reviewer (2026-12-27, joint Spec 0332 + Plan 0332 + ADR 0366 review)
- **Related ADR(s):** [ADR 0366](../adr/0366-selective-rg16f-motion-vectors-and-dual-frame-skin-palette.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md). State each requirement once; link ADR rationale and map verification to requirements.

## Summary

Adds a full-resolution `RG16F` screen-space velocity buffer (`7.91 MiB` @ 1080p, `0 B` when all temporal features are disabled) produced by a selective post-depth `DynamicMotionVectors` pass covering moving opaque/alpha-tested rigid bodies and GPU-skinned meshes, and wires it into Atlantis's four Deferred temporal consumers: **TAA**, **Deferred Temporal GTAO**, **Hybrid Specular GI**, and **Persistent Surfel GI**. Static geometry incurs zero motion draw calls (`0.00 ms` pass cost on static scenes) and retains exact analytic camera reprojection.

## Motivation / Problem Statement

Today, all four Deferred temporal passes reproject history exclusively from camera matrices (`previousClipFromCurrentView` / `prevViewProj`):
1. **TAA (`taa_resolve.slang`):** Moving rigid bodies and skinned characters ghost heavily; under a stationary camera (`motion == 0`), newly uncovered background behind a moving object also bypasses `differentDepth && motion > 0.8`.
2. **Hybrid Specular GI (`specular_gi_trace.comp.slang`):** Moving glossy/metallic reflectors reproject against stationary `worldPos`, smearing reflections across background/history, and `fetchSsrDonor()` reprojects moving on-screen SSR donors via camera-only matrices.
3. **Deferred Temporal GTAO (`deferred_ambient_occlusion.slang`):** Contact AO trails behind moving rigid bodies and animated characters.
4. **Persistent Surfel GI (`surfel_maintain` / `surfel_spawn`):** Spec 0326 tracks rigid bodies via OBB attachment, but **skinned/deforming meshes** (`bodySlot == 0`) have no per-pixel velocity or per-pixel depth disocclusion signal — ghost surfels survive inside partially covered `16×16` tiles until a limb leaves the whole tile, and newly exposed limbs fill slowly.

## Goals

- Add `rhi::HdrFormat::Rg16Float`, `rhi::DepthCompareOp::LessOrEqual`, and raise `rhi::kMaxComputeBindings` (`16 -> 20`) within pure Vulkan 1.0 Core.
- Retain previous-frame joint matrices inside `AnimationHost`'s single `jointPaletteBuffer` via dual-half dynamic ping-pong (`+0` new vertex storage bindings) and expose `DrawItem::prevSkinJointPaletteOffset`.
- Render exact unjittered screen-space UV velocity (`currUv - prevUv`) for moving opaque/Mask rigid bodies and GPU-skinned meshes into an `Rg16Float` target (`DepthAttachmentReadOnly`, `LessOrEqual`) with a finite static sentinel `(-4.0, -4.0)` and zero pass execution when no dynamic draws moved.
- Upgrade TAA, Deferred GTAO, Hybrid Specular GI (moving reflectors + moving SSR donors), and Surfel GI (per-pixel empty-air eviction + skinned-mesh fast-fill & relighting) to consume the velocity buffer cleanly.
- Keep `0` changes to G-buffer MRT layout (`3×RGBA16F`), `PbrPushConstants`, Forward path, C ABI, C# SDK, Editor, and Android shader group (`65/0`), and preserve `100%` bit-identical output on static scenes and all `168/168` existing goldens.

## Non-Goals

- 4th G-buffer MRT or modifying static opaque G-buffer write shaders (`deferred/records_0..7`, `terrain_splat`, `passthrough/*`).
- Motion vectors on transparent `Blend`/`Additive` meshes, VFX particles, water surfaces, or Forward-only TAA.
- Per-bone world-space Surfel skinning (skinned meshes use per-pixel velocity + depth eviction and 2-phase fast-fill).
- C ABI, `atlantis.remote/1`, C# SDK, Editor UI, or Android runtime changes.

## Requirements

### Functional

- **R1 (Minimal RHI & Vulkan Backend Extensions):**
  - Extend `rhi::HdrFormat` with `Rg16Float` (`VK_FORMAT_R16G16_SFLOAT`, Vulkan 1.0 Core mandatory color-attachment + linear-sampled format, checked via existing `vkGetPhysicalDeviceFormatProperties`).
  - Add `enum class DepthCompareOp : std::uint8_t { Less, LessOrEqual }` and defaulted `DepthCompareOp depthCompareOp = DepthCompareOp::Less` on `rhi::PipelineCreateParams`.
  - Raise `rhi::kMaxComputeBindings` from `16U` to `20U` (hardware limits remain checked dynamically against `computeCapabilities_`).
- **R2 (Dual-Frame Skinned Joint Palette & Entity Motion Tracking):**
  - `AnimationHost` reserves two equal ping-pong halves for dynamic skinning matrices inside its existing single `jointPaletteBuffer_` (`static` crowd cache region unchanged; zero new RHI vertex storage bindings). On animation advance (`paletteDirty_`), snapshots each active entity/rig-part's previous offset before writing the new half; when animation pauses (`!paletteDirty_`), synchronizes `prevJointPaletteOffset = jointPaletteOffset` on the next frame so paused meshes emit zero velocity; on buffer growth/compaction or first frame, clamps `prev = curr`.
  - `EntitySkinBinding` and `DrawItem` add defaulted `std::uint32_t prevSkinJointPaletteOffset = 0`. `RuntimeApplication` populates `DrawItem::dynamicBodyId` for **all** opaque/Mask renderables (rigid and skinned) so both share transform history; `SurfelDynamicBodyTracker` continues filtering strictly to `item.skinBuffer == nullptr` (preserving Spec 0326).
  - `Mesh` records `vertexStrideBytes()` and optional `uvOffsetBytes()` from `createMesh()` so motion pipelines match every mesh vertex stride (`20/24/32/48/60 B`).
  - `SceneRenderView` owns a `MotionVectorTracker` mapping `dynamicBodyId -> prevObjectToWorld` (reset on `sceneGeneration` change, pruned after 1 unseen frame). A draw is emitted to `DynamicMotionVectors` iff opaque/Mask AND (`|currM - prevM| > 1e-5` OR (`skinBuffer != nullptr && prevSkinJointPaletteOffset != skinJointPaletteOffset`)). Displacements `> 8.0 m` set `kMotionFlagTeleportReset` (writing `(2.0, 2.0)` to force 1-frame history rejection).
- **R3 (Selective `DynamicMotionVectors` Pass & Shaders):**
  - Live Deferred views allocate one `HdrFormat::Rg16Float` `motionVectors` target (`7.91 MiB` @ 1080p) inside `buildDeferredTargets` only when at least one temporal consumer is active (`TAA || Deferred GTAO || SpecularGi || ProbeSurfel`; `0 B` in isolated captures or non-temporal Deferred).
  - Four manifest entries built from `shaders/deferred_opaque_probe/motion_vectors.slang` (`+2` VS, `+2` FS = `+4` graphics SPIR-Vs total): `deferred/motion_vectors_rigid`, `deferred/motion_vectors_rigid_mask`, `deferred/motion_vectors_skinned`, `deferred/motion_vectors_skinned_mask`.
  - `MotionCameraUniform` (`256 B`, binding 0): `currView`, `currProjection` (jittered, matching `OpaqueRecords`), `currUnjitteredViewProj`, `prevUnjitteredViewProj`. `MotionDrawPushConstants` (`128 B`): `currObjRow0..2` (48 B), `prevObjRow0..2` (48 B), `currJointBase`, `prevJointBase`, `alphaCutoff`, `baseColorAlpha`, `flags`, `pad[3]`.
  - Executes right after `OpaqueRecords` with `DepthAttachmentReadOnly`, `depthTestEnabled = true`, `depthWriteEnabled = false`, `DepthCompareOp::LessOrEqual`, tiny vertex depth pull (`-2e-5 * clip.w`) to prevent 1-ULP self-rejection, and clear color `(-4.0, -4.0, 0, 0)`. Fragment writes `clamp(currUv - prevUv, -2.0, 2.0)` (or `(2.0, 2.0)` on teleport).
  - **Static fast path:** When `motionDraws.empty()` (zero moved rigid/skinned items), the `DynamicMotionVectors` pass is **omitted completely** from RenderGraph (`0` clears, `0` draws, `0` barriers) and consumers receive `motionValid = 0`.
- **R4 (TAA & Deferred GTAO Consumer Integration):**
  - `taa_resolve.slang` binds `motionVectors` at `b3` (`4` samplers total; `TemporalResolveConstants::padding[0]` carries `motionValid`, `112 B` unchanged; Forward TAA binds an unused valid target with `motionValid = 0`). When `motionValid != 0`: performs `3×3` closest-depth velocity dilation; dynamic pixels (`mv.x > -2.5`) reproject via `historyUv = uv - mv` with Z-motion-tolerant depth check (`abs(historyDepth - encodedDepth) > 0.35`); static pixels keep exact analytic `previousClipFromCurrentView` plus a foreground-departed disocclusion guard (`historyDepth < encodedDepth - 0.08` against 5-tap `+` closest depth) so newly uncovered background rejects stale foreground color in 1 frame even under a stationary camera.
  - `deferred_ambient_occlusion.slang` (`ATLANTIS_AO_RESOLVE`) binds `motionVectors` at `b3` (`4` samplers; `DeferredAmbientOcclusionConstants::padding[0]` carries `motionValid`, `128 B` unchanged). Dynamic pixels reproject via `uv - mv` with residual object-motion feedback attenuation and Z-motion-tolerant depth similarity (`relZDiff / 0.16`).
- **R5 (Specular GI & Surfel GI Consumer Integration):**
  - `specular_gi_trace.comp.slang` binds `motionVectors` at `b16` (`17 <= kMaxComputeBindings(20)`; `SpecularGiParams` `kSpecFlagHasMotionVectors = 1u << 6u`, `256 B` unchanged):
    - Moving reflectors (`mv.x > -2.5`) reproject history at `surfPrevUv = uv - mv` instead of stationary `prevViewProj * worldPos` (preserving virtual-hit reprojection for static mirrors).
    - `fetchSsrDonor()` reprojects moving SSR donor pixels (`hitMv.x > -2.5`) into `prevColorHistory` via `hitUv - hitMv`.
  - `surfel_maintain.comp.slang` (`b7 sceneDepth`, `b8 motionVectors`, `9` bindings; `SurfelParams` `kSurfelFrameFlagHasMotionVectors = 1u << 5u`) and `surfel_spawn.comp.slang` (`b11 motionVectors`, `12` bindings):
    - For unattached (`bodySlot == 0`) front-facing visible surfels when `hasMotionVectors`: performs per-pixel `3×3` `minZ` empty-air eviction (clearing ghost surfels inside partially covered `16×16` tiles on frame 1), recycles surfels sitting on strongly deforming surfaces (`objMvPx > 3.5 px` at matching depth), and marks moderately deforming surfaces (`1.0 < objMvPx <= 3.5 px`) `Dirty | NearDynamic`.
    - `surfel_spawn` enables 2-phase hole fast-fill and `kSurfelFlagNearDynamic` tagging on moving skinned/deforming pixels (`mv.x > -2.5`, `objMvPx > 0.5 px`).

### Non-functional

- **Performance:** Static scenes (`motionDraws.empty()`): `0.00 ms` delta (Bistro 1080p `ProbeSurfel + SpecHybrid` `gpu_span` non-regression `<= +0.05 ms`). Active dynamic scene (`1..32` moving rigid/skinned meshes @ 1080p): `DynamicMotionVectors <= 0.15 ms`.
- **Memory:** `+7.91 MiB` (`1920×1080 Rg16Float`) inside existing `kDeferredSettledBudget` (`72 MiB`: `55.37 -> 63.28 MiB`) and `kDeferredPeakBudget` (`144 MiB`); no budget constant increases. `+0 B` in Forward, isolated captures, or non-temporal Deferred.
- **Portability:** Pure Vulkan 1.0 Core SPIR-V (`OpCapability Shader` only); `+2` vertex SPIR-Vs (`<= 64`), `+4` graphics SPIR-Vs (`<= 258`), `+0` compute SPIR-Vs (`<= 18`), Android shader group unchanged (`65/0`).

## Proposed Design

```
OpaqueRecords (3xRGBA16F + D32F)
  └─► [if !motionDraws.empty()] DynamicMotionVectors (RG16F, DepthAttachmentReadOnly, LessOrEqual, clear (-4,-4))
        ├─► ao_resolve (b3)             : dynamic uv-mv reprojection
        ├─► surfel_maintain (b7,b8)     : per-pixel 3x3 depth eviction + skinned motion invalidate
        ├─► surfel_spawn (b11)          : skinned 2-phase fast-fill + NearDynamic tag
        ├─► specular_gi_trace (b16)     : moving reflector prevUv + moving SSR donor prevUv
        └─► taa_resolve (b3)            : 3x3 closest-depth velocity dilation + static disocclusion guard
```

See [ADR 0366](../adr/0366-selective-rg16f-motion-vectors-and-dual-frame-skin-palette.md) for rationale and alternatives.

## Architectural Impact

- **Yes — Additive RHI Format/CompareOp/ComputeBinding Cap, Dual-Half Skin Palette, and Selective Motion Pass:** Recorded in [ADR 0366](../adr/0366-selective-rg16f-motion-vectors-and-dual-frame-skin-palette.md). No module boundary, C ABI, `atlantis.remote/1`, C# SDK, Editor, or Android runtime changes.

## Alternatives Considered

See [ADR 0366](../adr/0366-selective-rg16f-motion-vectors-and-dual-frame-skin-palette.md) (4th G-buffer MRT, `RGBA16F` motion + depth delta, full-scene velocity pass, and separate second vertex-storage joint buffer).

## Testing & Verification Plan

- **Unit tests:** `tests/rhi/types_tests.cpp` (`HdrFormat::Rg16Float`, `DepthCompareOp`, `kMaxComputeBindings == 20`); `tests/renderer/diffuse_gi_tests.cpp` (`MotionVectorTracker` rigid/skinned/teleport/pause/scene-reset + `kDeferredSettledBudget` / `kDeferredPeakBudget` @ 1080p); `tests/runtime/animation_host_tests.cpp` (dual-half `prevJointPaletteOffset` advance, pause sync, rig parts, crowd cache, reallocation safety).
- **Shader & SPIR-V Audit:** `tests/shader_system` (`<= 64` VS, `<= 258` graphics, `<= 18` CS, Android `65/0`) + `spirv-val --target-env vulkan1.0` pure `OpCapability Shader` on all new/modified SPIR-Vs.
- **GPU & Fatal-VVL Regressions (`tests/vulkan_backend`):**
  1. `Rg16Float` creation + `LessOrEqual` read-only depth motion pass readback test (exact analytic `currUv - prevUv` on translating/rotating rigid box & skinned mesh, static background retains `(-4, -4)`).
  2. TAA moving rigid box & skinned mesh ghost-free convergence (stationary camera: newly uncovered static background matches ground truth within 1 frame, moving box edge sharp vs camera-only baseline).
  3. Specular GI moving glossy reflector & moving SSR donor reflection test (zero smear/lag vs static-worldPos baseline).
  4. Surfel GI deforming skinned-mesh test (limb moving within a `16×16` tile evicts ghost surfels in 1 frame and fast-fills new pose).
  5. Debug Fatal-VVL (`ATLANTIS_VVL_FATAL=1`) clean across all new & existing GPU tests (`0` errors).
- **Full Regression & Perf Gates:** Release `rhi`, `shader_system`, `renderer`, `runtime`, `runtime/capi`, `vulkan_backend -L gpu`, `image_regression -L gpu` (`168/168` zero regressions), Android `arm64-v8a` build clean, Bistro 1080p `build-prof` non-regression, and visual capture on Cornell Box / Wave 12B moving-box + moving-sphere scene.

## Risks & Open Questions

- **Risk:** 1-ULP depth difference between `OpaqueRecords` and `DynamicMotionVectors` could cause pinhole misses under `LessOrEqual`. **Mitigation:** Match `currView`/`currProjection` exactly and apply a `-2e-5 * clip.w` vertex depth pull, verified by pixel-coverage assertion on rotating/skinned meshes.
- **Risk:** `kDeferredPeakBudget` (`144 MiB`) headroom when TAA + Filtered AO + DoF + MotionVectors are all enabled simultaneously at 1080p. **Mitigation:** Verify exact committed bytes in `tests/renderer` at 1080p (`63.28 + 23.73 + 31.64 + 15.82 = 134.47 MiB <= 144 MiB`); `motionVectors` falls back cleanly (`motionValid = 0`) if budget is exhausted.

## Out of Scope / Future Work

- Motion vectors for transparent glass/water/VFX or Forward-only TAA.
- Hardware-instanced batching for hundreds of simultaneously moving rigid bodies in `DynamicMotionVectors` (if a future crowd/physics scene exceeds 100+ moving rigid bodies per frame).
- Per-pixel velocity-driven TAA sharpening / motion blur post-process.
