# ADR 0291: GPU Vertex-Shader Skeletal Skinning, Read-Only Joint Palette SSBO, and Dual-Tier Crowd Pose Caching

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** Accepted (slmao, 2026-12-20, joint Spec 0251 + Plan 0251 + ADR 0291 approval)
- **Related Spec:** [Spec 0251](../specs/0251-gpu-skeletal-skinning-and-instanced-crowd-animation.md)
- **Supersedes (in part):** [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md) Decision 2 (Decisions 1 and 3 remain in effect)
- **Extends:** [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

[ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md) introduced companion `.askin`/`.aanim` artifacts (D1), per-entity host-coherent 60-byte CPU vertex skinning (D2), and C ABI v1.2 `IAnimationView` (D3), explicitly noting that dense animated crowds would later warrant GPU skinning. [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md) subsequently landed core Vulkan 1.0 hardware instancing (`binding = 1`, vertex-only `--fragment-reflection` shader compilation, contiguous batch coalescing). However, ADR 0252 D2 allocates a unique `renderer::Mesh` per animated entity, which prevents instancing coalescing, consumes `O(entities × vertices × 60 B)` VRAM (`~360 MB` at 10K soldiers), and saturates the CPU with `O(entities × vertices)` skinning math.

## Decision

1. **Core Vulkan 1.0 Vertex-Shader Linear-Blend Skinning (Supersedes ADR 0252 D2):**
   - Keep `.amesh` v4/v5 (60 B at `binding = 0`) and `.askin` v1 / `.aanim` v1 byte-identical.
   - Upload **one** immutable per-mesh `BufferPurpose::Vertex` skin stream (`24 B/vertex`: `uint16x4` joints at `location 9` + `float4` weights at `location 10`) bound at `binding = 2` (`VK_VERTEX_INPUT_RATE_VERTEX`, via `VertexInputLayout::secondaryVertexStrideBytes`/`secondaryVertexAttributes` and `CommandList::bindSecondaryVertexBuffer`).
   - Drive every skinned draw — single hero (`instanceCount == 1`) and crowd (`instanceCount >= 2`) alike — through an `80 B` per-instance stream at `binding = 1` (`float4 instanceCol0..3` at `locations 4..7` + `uint instanceJointBase` at `location 8`).
   - Store joint skinning transforms as 48-byte `SkinMatrix3x4` rows in a read-only `BufferPurpose::Storage` buffer (`VK_BUFFER_USAGE_STORAGE_BUFFER_BIT`), avoiding any compute-pipeline or writable-SSBO RHI complexity.

2. **Fixed Sparse Descriptor Slot `set = 0, binding = 9` for Vertex-Stage Storage Buffer:**
   - Because `kMaxSampledTextureBindings == 8` occupies `bindings 1..8` (with Camera UBO at `binding 0`), `set = 0, binding = 9` is universally free across all Forward, Deferred, IBL, Local-Shadow, and Shadow shaders.
   - Adding optional `PipelineCreateParams::hasVertexStorageBuffer` (appending `VK_DESCRIPTOR_TYPE_STORAGE_BUFFER`, `VK_SHADER_STAGE_VERTEX_BIT` at `set = 0, binding = 9`) preserves Atlantis's single-descriptor-set-per-pipeline ownership, redundant-write memoization, and `isolatedBindingsOnly` capture architecture with zero fragment-shader modifications.

3. **Seven Vertex-Only Skinned Shaders Reusing Unmodified Fragment Shaders:**
   - Extend Spec 0247's `--fragment-reflection` vertex-only shader compiler mode with `--vertex-storage-buffer`, emitting **7** canonical `.vert.spv` artifacts (`skinned/{minimal_mesh, unlit_textured, lit_pbr, lit_pbr_normal_map, shadow_cast, shadow_cast_clip, shadow_cast_mask}`, registered in `GROUPS core runtime android`) and **zero** duplicated `.frag.spv` artifacts.

4. **Dual-Tier Joint Palette in `AnimationHost` (Continuous Dynamic + Automatic 60 Hz Crowd Pose Cache):**
   - Retain a single growable host-coherent `BufferPurpose::Storage` joint palette (`0 B` on static scenes).
   - For meshes with `<= 16` playing entities or any entity mid-cross-fade (`hasPrevClip == true`), compute exact continuous `sampleSkinClip`/`blendSkinPoses`/`computeSkinMatrices` into the dynamic region each frame.
   - Once a skinned mesh exceeds `16` playing entities, lazily bake its clips at `60 Hz` once into the static prefix of the palette (`~280 KB` for 13 joints × 7.5 s) so steady-state crowd entities resolve `skinJointPaletteOffset` in `O(1)` with zero per-frame matrix math and zero per-frame GPU upload.

5. **Strictly Additive C ABI v1.11 Batched Playback (`atlantis_rt_play_animation_batch`) & `IAnimationView.PlayBatch`:**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `11u`, adding `AtlantisAnimationPlayBatchItem` (including `start_time_seconds` phase offset and `restart_if_same_clip` guard) and `atlantis_rt_play_animation_batch`, wrapped in zero-allocation `IAnimationView.PlayBatch(ReadOnlySpan<AnimationPlayCommand>)` across `LiveAnimationView` and `HeadlessAnimationView`.

## Consequences

- **Positive:**
  - Single heroes and 10,000-unit animated crowds share one hardware-instanced GPU path across Forward, Deferred `OpaqueRecords`, single-map shadows, and 4-cascade CSM `Opaque`/`Mask` shadows (`10 / 2` draw calls at 10K soldiers; `~280 KB` palette instead of `~360 MB` deformed vertex buffers; zero per-entity destroy `waitIdle()`).
  - Zero runtime or memory overhead on static scenes (`Bistro`, Editor scenes); zero changes to `.amesh`/`.askin`/`.aanim`/`asset_catalog.txt` or fragment shaders.
  - Core Vulkan 1.0 portable across Windows and Android `arm64-v8a` with no optional extensions or compute queues.
- **Trade-offs / Deferred:**
  - Adds `7` vertex-only `.vert.spv` artifacts (`uniqueVertexSpirv` rises from `46` to `53`, `android` manifest group rises from `49` to `56`, and total unique SPIR-Vs rise from `199` to `206` on `origin/main` `f3b94a73` with `0` duplicated fragment SPIR-Vs).
  - Crowd entities on the 60 Hz static clip cache snap to 16.67 ms pose frames when not cross-fading (visually indistinguishable at 60 Hz; close-up heroes on meshes with `<= 16` entities and all active cross-fades remain continuously interpolated).
  - Planar mirror reflections and viewport selection outlines do not bind skinned vertex shaders in this spec and fall back cleanly to the immutable bind pose when `skinning == nullptr`.

## Alternatives Considered

- **GPU Compute Skinning into Per-Entity Deformed 60B Vertex Buffers:** Rejected — requires adding RHI compute pipelines, RenderGraph compute/storage barriers, and still allocates `O(entities)` deformed vertex buffers (`~360 MB` at 10K) that break Spec 0247 hardware GPU instancing (`10,061` draw calls instead of `10`).
- **Baked Vertex Animation Textures (VAT):** Rejected — introduces a new offline asset format, consumes far more VRAM for multi-clip/high-poly meshes, depends on vertex-stage texture sampling limits on mobile GPUs, and cannot cleanly express arbitrary runtime cross-fades or dynamic hero poses.
- **Second Descriptor Set (`set = 1, binding = 0`) for Joint Palette:** Rejected — requires widening `VulkanPipeline`, `VulkanCommandList` bind/elision state, `isolatedBindingsOnly` capture cloning, and `shader_system` single-set assumptions everywhere, whereas sparse `set = 0, binding = 9` reuses every existing descriptor mechanism with minimal surface area.
