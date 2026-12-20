# Spec 0251 — GPU Skeletal Skinning & Instanced Crowd Animation

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0251](../plans/0251-gpu-skeletal-skinning-and-instanced-crowd-animation.md)
- **Approval:** Approved (slmao, 2026-12-20, joint Spec+Plan+ADR approval)
- **Related ADR(s):** [ADR 0291](../adr/0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md) (`Accepted`, supersedes [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md) D2), [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md) (`Accepted`), [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md) (`Accepted` D1/D3)

## Motivation / Problem

[Spec 0211](0211-m3-gltf-skeletal-skinning-and-animation.md) ([ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md)) introduced companion `.askin`/`.aanim` binary artifacts, glTF 2.0 skin/animation import, `AnimationHost`, `atlantis_runtime_capi` v1.2, and `Atlantis.Engine` `IAnimationView` using **per-entity host-coherent 60-byte CPU vertex skinning**. While clean for Phase 01 hero counts, per-entity CPU vertex skinning has three fundamental scaling walls — explicitly anticipated in ADR 0252's Consequences — now hit by real crowd workloads (e.g., `Tidefront` 1K–10K animated soldiers sharing a rigged `Rifleman` skeleton):

1. **Breaks Hardware GPU Instancing ([Spec 0247](0247-static-mesh-hardware-gpu-instancing.md)):** Allocating a private `renderer::Mesh` per animated entity gives every soldier a distinct `Mesh*` pointer, defeating contiguous instanced coalescing and bouncing draw calls back from `10 / 2` to `10,061 / 4,611`.
2. **CPU & VRAM Explosion:** Skinning `10,000 × 600` vertices on CPU costs `6M` per-frame vertex transforms (`> 50 ms/frame` single-threaded) and `~360 MB` of per-entity deformed vertex buffers; destroying any skinned entity also triggers `device_->waitIdle()`.
3. **Missing Phase Offset & Batched Playback:** `atlantis_rt_play_animation` always resets `timeSeconds = 0` and takes one entity + UTF-8 clip name per call, forcing robotic synchronized crowds and `O(N)` C ABI crossings per tick.

## Goals & Non-Goals

### Goals
- Move skeletal linear-blend skinning onto **core Vulkan 1.0 vertex shaders** (Windows + Android `arm64-v8a`) with zero changes to `.amesh` v4/v5, `.askin` v1, `.aanim` v1, `asset_catalog.txt`, or any existing fragment shader.
- Support **both single skinned characters (`instanceCount == 1`) and hardware-instanced skinned crowds (`instanceCount >= 2`)** through one unified coalesced draw path across Forward, Deferred `OpaqueRecords`, single-map directional shadow, and 4-cascade CSM `Opaque` + `Mask` shadows.
- Preserve **0 bytes allocated and 0 runtime overhead** on scenes without active skinned meshes (e.g., `Bistro`, static scenes).
- Combine **exact continuous per-entity skinning & cross-fade** (heroes, small entity counts, active blends) with **automatic 60 Hz shared clip-pose caching** (steady-state crowds `> 16` entities/mesh) inside one growable GPU joint-palette storage buffer.
- Add strictly additive **`atlantis_runtime_capi` v1.11** batched animation playback with initial phase offset (`start_time_seconds`) and zero-allocation `IAnimationView.PlayBatch(...)` in `Atlantis.Engine`.
- Preserve 100% compatibility with existing Spec 0211 / Spec 0232 C ABI v1.2, `IAnimationView`, `AnimatorHost`, `Ruins Adventure`, and offscreen captures (`frame_capture.cpp`).

### Non-Goals
- No RHI compute pipelines, writable storage buffers (`RWStructuredBuffer`), or GPU-driven indirect culling (deferred to future phases per `AGENTS.md`).
- No morph targets (`weights`), IK solvers, animation retargeting, or dual-quaternion skinning.
- No changes to `.amesh`, `.askin`, `.aanim`, `asset_catalog.txt`, scene grammar, `atlantis.remote/1`, Editor, or MCP.
- No skinned planar-mirror or viewport-outline shader variants in this spec (when `skinning == nullptr`, `item.mesh` renders its immutable bind pose cleanly).

## Requirements

### R1 — RHI & Vulkan Backend: Read-Only Vertex Storage Buffer & Binding-2 Vertex Stream (`src/rhi/`, `src/vulkan_backend/`)
1. Add `BufferPurpose::Storage` (`VK_BUFFER_USAGE_STORAGE_BUFFER_BIT`, host-visible + host-coherent, mappable via `mappedData()`).
2. Extend `VertexAttributeFormat` with `Uint` (`VK_FORMAT_R32_UINT`, 4 B) and `Uint16x4` (`VK_FORMAT_R16G16B16A16_UINT`, 8 B) — both mandatory vertex-buffer formats in core Vulkan 1.0.
3. Extend `VertexInputLayout` with optional per-vertex stream `secondaryVertexStrideBytes` and `secondaryVertexAttributes` (bound at Vulkan `binding = 2`, `VK_VERTEX_INPUT_RATE_VERTEX`, omitted when empty) plus `operator==`. `VulkanDevice::createPipeline()` rejects non-empty `secondaryVertexAttributes` with `secondaryVertexStrideBytes == 0` and rejects duplicate attribute `location` values across bindings `0`, `1`, and `2`.
4. Add `bool hasVertexStorageBuffer = false` to `PipelineCreateParams` (default `false`). When `true`, `VulkanDevice::createPipeline()` appends one `VK_DESCRIPTOR_TYPE_STORAGE_BUFFER` binding at **`set = 0, binding = 9`** (`kVertexStorageBufferBinding = 9`, `VK_SHADER_STAGE_VERTEX_BIT`), leaving `binding 0` (Camera UBO) and `bindings 1..8` (fragment samplers) untouched. `createDescriptorPoolOfSize()` and isolated-capture pools include `VK_DESCRIPTOR_TYPE_STORAGE_BUFFER`.
5. Add non-pure `CommandList::bindSecondaryVertexBuffer(Buffer&)` (binds `BufferPurpose::Vertex` at slot `2`, elided per pass, profiled via `secondary_vertex_buffer_binds`) and `CommandList::bindStorageBuffer(Buffer&)` (validates `BufferPurpose::Storage` & `hasVertexStorageBuffer`, writes `dstBinding = 9` via redundant-write memoization + isolated-capture support).

### R2 — Shader System, Compiler & 7 Canonical Skinned Vertex Shaders (`src/shader_system/`, `src/tools/shader_compiler/`, `shaders/skinned/`)
1. Extend `shader_system::VertexAttributeType` with `Uint` and `Uint4`, `DescriptorType` with `StorageBuffer`, and update `slang_json_transform.cpp`, `reflection_loader.cpp`, and `rhi_integration/vertex_input_mapping.cpp` to parse and round-trip read-only `StructuredBuffer` and `uint`/`uint4` vertex attributes without silently coercing unknown shapes.
2. Extend `atlantis_shader_compiler` (`--fragment-reflection` vertex-only mode from Spec 0247) with `--vertex-storage-buffer`, verifying the vertex shader declares exactly one `StorageBuffer` at `(set = 0, binding = 9)` in addition to `(set = 0, binding = 0)` Camera UBO and cross-stage varying parity against the canonical fragment reflection, publishing only `.vert.spv` + `.vert.refl.json`.
3. Author `shaders/skinned/skinned_geometry.slang` and `shaders/skinned/skinned_shadow.slang` and register **7** canonical vertex-only entries (`GROUPS core runtime android`) in `shaders/CMakeLists.txt`:
   - `skinned/minimal_mesh`, `skinned/unlit_textured`, `skinned/lit_pbr`, `skinned/lit_pbr_normal_map`,
   - `skinned/shadow_cast`, `skinned/shadow_cast_clip`, `skinned/shadow_cast_mask`.
4. Vertex layout & math contract:
   - `binding 0` (`VK_VERTEX_INPUT_RATE_VERTEX`, 60 B): unchanged `.amesh` (`pos@0`, `uv/color@1`, `normal@2`, `tangent@3`).
   - `binding 1` (`VK_VERTEX_INPUT_RATE_INSTANCE`, 80 B): `float4 instanceCol0..3` (`locations 4..7`, offsets `0..48`), `uint instanceJointBase` (`location 8`, offset `64`, 12 B padding).
   - `binding 2` (`VK_VERTEX_INPUT_RATE_VERTEX`, 24 B): `uint4 skinJoints` (`location 9`, `Uint16x4`, offset `0`), `float4 skinWeights` (`location 10`, `Float4`, offset `8`).
   - `set = 0, binding = 9`: `StructuredBuffer<SkinMatrix3x4> skinJointMatrices;` where `SkinMatrix3x4` stores 3 `float4` rows (`48` bytes/joint).
   - 4-bone normalized linear-blend skinning matches `asset_system::evaluateLinearBlendSkinning` (`position`, zero-length-guarded `normal` and `tangent.xyz`, preserving `tangent.w`), followed by `objectToWorld` and canonical `cofactorNormal` (guarded by `tests/renderer/cofactor_normal_tests.cpp`).

### R3 — Renderer & `SceneRenderPipeline` Unified Skinned Coalescing (`src/renderer/`)
1. Add defaulted optional fields to `DrawItem`: `const rhi::Buffer* skinBuffer = nullptr;` and `std::uint32_t skinJointPaletteOffset = 0;`.
2. Add `SkinningInstanceRecord` (80 B) and `SkinningInput` on `FrameRenderParams` (`const SkinningInput* skinning = nullptr`).
3. In `Renderer::drawFrame()`, contiguous runs of skinned items (`item.skinBuffer != nullptr`, `batchSize >= 1`) sharing `(mesh, skinBuffer, material, skinnedPipeline)` coalesce into one `drawIndexedInstanced(indexCount, batchSize, 0, 0, firstSkinInstance)` after writing `SkinningInstanceRecord`s into `skinning->instanceBuffer` and binding `jointPaletteBuffer` (`bindStorageBuffer`) + `skinBuffer` (`bindSecondaryVertexBuffer`) + `instanceBuffer` (`bindInstanceBuffer`). Applies to Forward main, Deferred `OpaqueRecords`, single-map shadow, and 4-cascade CSM `Opaque` + `Mask` passes. Updates `FrameDrawStats::{mainPassDrawCalls, shadowPassDrawCalls}` identically; static items stay on the Spec 0247 / push-constant paths untouched.
4. `SceneRenderView` and `SceneRenderPipeline` lazily allocate `skinnedInstanceBuffer` (power-of-two growth from `1,024` records = `80 KiB`; `0 B` when no skinned draw exists), load `skinned/*` vertex SPIR-Vs on demand, cache skinned material & CSM-mask pipelines, accept `rhi::Buffer* skinJointPaletteBuffer = nullptr` on `LiveViewRecordBindings`, and cleanly retire all GPU resources in `SceneRenderView::retire()` / `SceneRenderPipeline::shutdown()`.

### R4 — `AnimationHost` Dual-Tier GPU Joint Palette & Capture Wiring (`src/runtime/`)
1. On loading `.askin` for a mesh, `AnimationHost` creates **one** immutable `BufferPurpose::Vertex` `skinBuffer` (`vertexCount × 24` B: `uint16_t joints[4]` + `float weights[4]`), eliminating per-entity `renderer::Mesh` allocations (`skinnedInstances_`) and per-entity destroy `waitIdle()`.
2. `AnimationHost` owns one lazily allocated, power-of-two growable `BufferPurpose::Storage` `jointPaletteBuffer` (`48` B/`SkinMatrix3x4`; `0 B` on static scenes):
   - **Small-count & active cross-fade tier (`<= 16` playing entities on a mesh OR `anim.hasPrevClip == true`):** evaluates exact continuous `sampleSkinClip` / `blendSkinPoses` / `computeSkinMatrices` into the frame's dynamic region (`O(jointCount)`).
   - **Crowd clip-cache tier (`> 16` playing entities on a mesh, steady single clip):** lazily pre-bakes all clips of that mesh at `60 Hz` once into the static prefix of the palette (`~280 KB` for a 13-joint, 7.5 s character) and resolves each entity's `skinJointPaletteOffset` in `O(1)` (`clipBase + frameIdx * jointCount`), incurring zero per-frame matrix math and zero per-frame GPU upload for steady poses.
3. Both live rendering (`RuntimeApplication::runFrame()`) and offscreen frame capture (`frame_capture.cpp`) populate `DrawItem::{skinBuffer, skinJointPaletteOffset}` using the shared immutable `Mesh` and pass `skinJointPaletteBuffer` so animated characters and shadows render identically in live frames and PNG captures.

### R5 — Additive C ABI v1.11 & `Atlantis.Engine` Batch/Phase Playback (`src/runtime/capi/`, `src/csharp/Atlantis.Engine/`)
1. Bump `ATLANTIS_CAPI_VERSION_MINOR` to `11u` (strictly additive; v1.0–v1.10 binary and source compatibility preserved).
2. Add pure-C11 blittable `AtlantisAnimationPlayBatchItem` (`AtlantisGuid entity`, `uint32_t clip_index`, `float start_time_seconds`, `float speed`, `float blend_duration_seconds`, `uint8_t loop`, `uint8_t restart_if_same_clip`, `uint8_t reserved[2]`) and `atlantis_rt_play_animation_batch(AtlantisRuntime* rt, const AtlantisAnimationPlayBatchItem* items, uint32_t count)`.
3. Expose `AnimationPlayCommand` and `IAnimationView.PlayBatch(ReadOnlySpan<AnimationPlayCommand> commands)` across `LiveAnimationView` (P/Invoke quarantined under `Native/`, `0 B` steady-state managed allocation) and `HeadlessAnimationView` (matching exact clip/phase/restart semantics for `ReplayRunner`).

### R6 — Verification & Performance Proof
- CPU unit tests covering RHI types/layout, shader reflection (`Uint`/`Uint4`/`StorageBuffer`), shader manifest budgets (`android` group & SPIR-V ceiling), `cofactorNormal` parity, `Renderer` skinned coalescing, `SceneRenderPipeline` lazy helpers, `AnimationHost` dual-tier palette math, C11 header & C ABI v1.11 validation, and managed `HeadlessAnimationView.PlayBatch`.
- Real-GPU Fatal-VVL integration tests (`tests/vulkan_backend/skinning_gpu_tests.cpp`) proving: invalid binding-2/SSBO pipeline rejection; **pixel parity (`maxChannelDiff <= 1`)** between GPU vertex skinning and CPU `evaluateLinearBlendSkinning` across Forward PBR + normal map, Deferred `OpaqueRecords`, single-map shadow, and 4-cascade CSM `Opaque` + `Mask` (including cross-fade, single hero `instanceCount == 1`, and instanced crowd `instanceCount == 64`); profiling counter checks (`draw_calls`, `triangles`, `secondary_vertex_buffer_binds`); and `0 B` lazy allocation on static scenes.
- Existing `tests/image_regression` (0 golden updates), `tests/runtime` (including Spec 0211 C ABI tests), and `tests/csharp` suites pass cleanly under Fatal VVL (`VVL_HITS=0`).
- Performance contract gate (`atlantis_runtime --gate --applies` and `--gate --json`) executed and reported on Release profiling build; `Bistro` static-mesh path unaffected.
- Live `D:\Tidefront` animated soldier validation (`1K` & `10K` rigged 7-clip `Rifleman` driven via `PlayBatch`) confirming real multi-clip skeletal animation in `10 / 2` draw calls with `VVL_HITS=0` and `gc0=0`.

## Proposed Design

```mermaid
flowchart TD
    ASKIN[".askin v1 + .aanim v1 (unchanged)"] --> AH["AnimationHost (Runtime)"]
    AH --> SB["1 Immutable Skin VB / Mesh (binding 2, 24 B/vert)"]
    AH --> JP["Growable Joint Palette SSBO (set 0, binding 9, 48 B/joint)<br/>Static 60 Hz Crowd Cache + Dynamic Continuous/Blend Tail"]
    CS["C# GameLogic (IAnimationView.Play / PlayBatch)"] -->|"C ABI v1.11 (0 B alloc)"| AH
    AH --> DI["DrawItem { shared Mesh*, skinBuffer*, skinJointPaletteOffset }"]
    DI --> SRP["SceneRenderPipeline (lazy 80 B/inst VB + 7 skinned/* .vert.spv)"]
    SRP --> REN["Renderer::drawFrame() — Coalesced Skinned Draws (batchSize >= 1)<br/>Forward | Deferred OpaqueRecords | Shadow | 4-Cascade CSM Opaque/Mask"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0291](../adr/0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md) (`Accepted`), which supersedes [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md) Decision 2 (host-coherent per-entity CPU vertex skinning -> core Vulkan 1.0 vertex-shader skinning with binding-2 skin stream, `set = 0, binding = 9` read-only joint-palette SSBO, and dual-tier hero/crowd palette caching) while preserving ADR 0252 Decisions 1 and 3 and extending [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md).

## Risks & Open Questions

1. **Slang `-reflection-json` shape for `StructuredBuffer<T>` and `uint`/`uint4`:** Confirmed structurally against `slang_json_transform.cpp`; exact field tokens (`baseShape == "structuredBuffer"`, `scalarType == "uint32"`) will be fixture-verified against the workspace's `slangc` in M2 before committing tests.
2. **Android `arm64-v8a` Vulkan 1.0 compliance:** All new primitives (`VK_FORMAT_R16G16B16A16_UINT`, `VK_FORMAT_R32_UINT`, 3 vertex bindings `<= 16`, 11 attributes `<= 16`, read-only vertex-stage `VK_DESCRIPTOR_TYPE_STORAGE_BUFFER` `<= 4`) are mandatory Vulkan 1.0 baseline guarantees requiring zero optional features or extensions.
3. **Host-coherent palette updates across frames:** `AnimationHost` writes dynamic poses before `runFrame()` submits the frame's command buffer and `RuntimeApplication` waits on the previous frame fence before updating frame buffers (matching existing `cameraBuffer_` and `instanceBuffer` synchronization); growing `jointPaletteBuffer` calls `device_->waitIdle()` only on power-of-two capacity growth.
