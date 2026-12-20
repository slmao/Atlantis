# ADR 0288: Per-Instance Vertex Stream and Static Mesh Hardware Instancing

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao (2026-12-20) under joint Spec 0247 + Plan 0247 + ADR 0288 review
- **Related Spec:** [Spec 0247](../specs/0247-static-mesh-hardware-gpu-instancing.md)
- **Extends:** [ADR 0237](0237-renderer-scene-pipeline-and-view-orchestration-boundary.md), [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md), [ADR 0239](0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md), [ADR 0271](0271-cascaded-directional-shadow-atlas-and-alpha-tested-casters.md), [ADR 0284](0284-configurable-present-mode-frame-gpu-timing-and-capi-v1-10-diagnostics.md)

## Context

Under [ADR 0239](0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md), `Renderer::drawFrame()` stably groups visible non-blended draws by `(alphaMasked, pipelineRank, materialRank, meshRank)` and directional shadow casters by `meshRank`, placing identical repeated static meshes contiguously in `drawOrder`, `shadowOrder`, and CSM `cascadeBatches`. However, `rhi::CommandList` only exposes single-instance `drawIndexed(...)` (`instanceCount = 1`) and `VulkanDevice::createPipeline()` only configures one per-vertex input binding (`binding = 0`, `VK_VERTEX_INPUT_RATE_VERTEX`). Consequently, scenes with thousands of repeated static meshes (e.g., `10K` units in `Tidefront`: `14,672` draw calls/frame) spend `4.3–4.7 ms/frame` recording redundant per-draw push constants and draw calls on CPU, plus a `~2.57 ms` GPU draw-dispatch floor and up to `40,000` CPU `viewProj * objectToWorld` shadow matrix multiplies under 4-cascade CSM.

Meanwhile, Atlantis Phase 1 enforces strict constraints: Vulkan-only core 1.0 portability across Windows and Android, Render Graph as the sole submission path, `Atlantis Renderer` limited to `Core + RHI + RenderGraph`, strict shader-variant governance ([ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md)), zero-tolerance counter gating on Bistro (`vertex_buffer_binds`, `descriptor_writes`, `triangles`), and no GPU-driven indirect culling or bindless descriptor infrastructure in Phase 1.

## Decision

1. **D1 — Per-instance vertex input stream (`binding = 1`, `VK_VERTEX_INPUT_RATE_INSTANCE`) over SSBO:**
   - Deliver per-instance `objectToWorld` transforms as a 64-byte vertex stream at `binding = 1` with `VK_VERTEX_INPUT_RATE_INSTANCE`, encoded as 4 `Float4` column vectors at vertex locations `4, 5, 6, 7` (offsets `0, 16, 32, 48`), reconstructed in Slang as `transpose(float4x4(col0, col1, col2, col3))`.
   - Reuse existing `rhi::BufferPurpose::Vertex` (already allocated `VK_BUFFER_USAGE_VERTEX_BUFFER_BIT` with persistent `HOST_VISIBLE | HOST_COHERENT` mapping).
   - Keep every shader's `set = 0` descriptor contract, `DescriptorContract` validation, Vulkan descriptor pool ratios, and material fragment push-constant structs 100% unchanged.

2. **D2 — Minimal, backward-compatible RHI & Vulkan Backend surface:**
   - Extend `rhi::VertexInputLayout` with default-empty `instanceStrideBytes` and `instanceAttributes` (compared by `operator==`). When non-empty, `VulkanDevice::createPipeline()` validates `instanceStrideBytes > 0` and unique locations across bindings `0` and `1` (returning `PipelineCreationFailed` on violation) and binds `binding = 1` at `VK_VERTEX_INPUT_RATE_INSTANCE`.
   - Add non-pure `CommandList::bindInstanceBuffer(Buffer&)` (slot `1` with per-pass bind elision and separate profiling counter `instance_buffer_binds`, leaving slot-0 `vertex_buffer_binds` strictly apples-to-apples with existing baselines) and non-pure `CommandList::drawIndexedInstanced(indexCount, instanceCount, firstIndex, vertexOffset, firstInstance)` (recording `draw_calls += 1` and `triangles += uint64_t(indexCount / 3) * instanceCount`).

3. **D3 — Vertex-only variant compilation (`--fragment-reflection`) and 7 canonical instanced vertex shaders:**
   - Extend `atlantis_shader_compiler` with `--fragment-reflection=<path>` and `shaders/CMakeLists.txt` with `atlantis_declare_vertex_variant` (the symmetric mirror of [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md)'s `atlantis_declare_fragment_variant`), compiling only `.vert.spv` + `.vert.refl.json` while cross-checking vertex outputs against the canonical production `.frag.refl.json`.
   - Add `shaders/instanced/instanced_geometry.slang` and `shaders/instanced/instanced_shadow.slang` producing exactly **7** manifest entries (`instanced/minimal_mesh`, `instanced/unlit_textured`, `instanced/lit_pbr`, `instanced/lit_pbr_normal_map`, `instanced/shadow_cast`, `instanced/shadow_cast_clip`, `instanced/shadow_cast_mask`) with **0** edits to existing `.slang` files and **0** duplicated fragment `.spv` artifacts.
   - `instanced/shadow_cast_clip` and `instanced/shadow_cast_mask` take `viewProjection` once per batch in push constants and multiply `objectToWorld` on GPU, eliminating per-instance CPU `viewProj * objectToWorld` multiplies for batched CSM casters.

4. **D4 — Deterministic contiguous run coalescing (`batchSize >= 2`) and draw-call stats in `Renderer`:**
   - Add optional borrowed `const InstancingInput* instancing = nullptr` to `FrameRenderParams`. `Renderer::drawFrame()` preserves exact draw order and coalesces only already-contiguous runs of `>= 2` eligible items in Forward main draws, Deferred `OpaqueRecords` draws (also matching `aoExcluded`), single-map shadow draws, and 4-cascade CSM `Opaque` + `Mask` shadow draws (matching `alphaCutoff` and `baseColorFactor[3]` for `Mask`). Single-item runs, `Blend` surfaces, planar receivers, and items exceeding `maxInstances` fall back transparently to the existing single-draw push-constant path.
   - Add `mainPassDrawCalls` and `shadowPassDrawCalls` to `FrameDrawStats` so `primaryDrawn` / `shadowCasterDrawn` keep reporting visible renderables/instances (`renderables_drawn`) while `RuntimeApplication` reports real GPU draw calls to `AtlantisRenderStats` ([ADR 0284](0284-configurable-present-mode-frame-gpu-timing-and-capi-v1-10-diagnostics.md)).

5. **D5 — Lazy pipeline caching and growable `instanceBuffer` ownership on `SceneRenderPipeline` / `SceneRenderView`:**
   - `SceneRenderView` owns the lazily allocated, power-of-two growable `instanceBuffer` (initial `64 KiB`, `0 B` when no batch `>= 2` exists in the frame), instanced material pipeline cache keyed by `(const Material*, InstancedPassVariant)`, and reusable per-frame pipeline pointer vectors (retired on `SceneRenderView::retire()` and material invalidation). `SceneRenderPipeline` lazily loads the 7 `instanced/*` vertex SPIR-V artifacts and owns shared instanced shadow caster pipelines.
   - Reallocation and host writes occur strictly after `acquireNextTarget()` drains `VulkanDevice`'s single retained submission fence, avoiding any CPU/GPU hazard without adding frame-ring complexity.

## Consequences

### Positive

- Collapses repeated static-mesh draws by `>95%` across main Forward/Deferred and single-map/4-cascade CSM shadow passes (e.g., `14,672 → < 200` draws at `10K` units) while keeping zero-overhead parity on unique-mesh scenes (`0 B` allocated, `0` extra pipelines, `0` extra binds).
- Zero changes to descriptor layouts, `DescriptorContract`, fragment shaders, asset/scene schemas, C ABI struct layouts (`1.10.0`), or C# SDK APIs.
- Core Vulkan 1.0 portable across Windows and Android (`2` bindings, `<= 8` attributes, well below Vulkan 1.0's guaranteed `16` limit) and strictly respects `Atlantis Renderer`'s `Core + RHI + RenderGraph` boundary.
- Eliminates per-caster CPU `viewProj * objectToWorld` multiplies on batched 4-cascade CSM shadow casters.

### Negative / Trade-offs

- Adds `+7` small `.vert.spv` artifacts to the shader package (`186 → 193`, `< 50 KiB`) and lazily creates one extra `VkPipeline` per actively instanced `(Material*, InstancedPassVariant)` pair.
- Per-instance data is limited to `objectToWorld` (64 B); per-instance color/material overrides will require a future spec extending the instance stream or introducing storage buffers.
- Batched CSM casters evaluate `mul(viewProj, mul(objectToWorld, pos))` on GPU rather than `mul((viewProj * objectToWorld), pos)`, which may differ by `<= 1` ULP in depth precision from single-draw CSM (acceptable and verified by GPU parity + image regression tests).

## Alternatives Considered

- **Storage Buffer (`VK_DESCRIPTOR_TYPE_STORAGE_BUFFER`) + `SV_InstanceID`:** Rejected because it requires widening `BufferPurpose`, `DescriptorType`, `CommandList`, `DescriptorContract`, `VulkanDevice` descriptor pools, and every shader's descriptor set layout across the codebase for no Phase 1 benefit over core Vulkan 1.0 vertex instancing.
- **In-place `#ifdef ATLANTIS_INSTANCED` in existing `.slang` files:** Rejected because it duplicates identical vertex logic across 11+ shaders, touches every production shader source, and risks drifting against `cofactor_normal_tests.cpp` literal checks.
- **Unconditional instancing at `batchSize >= 1`:** Rejected because isolated draws gain no draw-call savings while incurring extra matrix writes, pipeline compilation, and slot-1 buffer binds.
