# Spec 0247 — Static Mesh Hardware GPU Instancing

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0247](../plans/0247-static-mesh-hardware-gpu-instancing.md)
- **Approval:** slmao, 2026-12-20, joint Spec + Plan + ADR approval authorizing implementation through verification and PR
- **Related ADR(s):** [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md) (Accepted)

## Summary

Add **static-mesh hardware GPU instancing** across Atlantis's RHI, Vulkan Backend, Shader System, Renderer, and Runtime using a core Vulkan 1.0 **per-instance vertex input stream** (`binding = 1`, `VK_VERTEX_INPUT_RATE_INSTANCE`, 64-byte column-major `objectToWorld` matrix across vertex locations `4..7`). Building directly on [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md)'s deterministic contiguous draw sorting, `Renderer::drawFrame()` automatically coalesces contiguous runs of `>= 2` eligible identical static-mesh draws into a single `vkCmdDrawIndexed` instanced draw call across the Forward main pass, Deferred `OpaqueRecords` pass, legacy single-map directional shadow pass, and 4-cascade CSM directional shadow pass (`Opaque` and `Mask` casters), while keeping single-instance draws, `Blend` surfaces, planar receivers, and skinned meshes on the existing single-draw push-constant path.

## Motivation / Problem Statement

Today, every visible static mesh entity submits its own `pushConstant` and `vkCmdDrawIndexed(..., instanceCount = 1, ...)` call in both the main pass and every active shadow pass (`1 + 4 = 5` calls per entity when 4-cascade CSM is active). Live Vulkan scaling measurements on a real standalone C# gameplay project (`Tidefront`, Windows 11, Ryzen 7 9700X + Radeon RX 7900 XT, `PresentMode::Immediate`, `VVL_HITS=0`, `GC0=0`) quantify the exact bottleneck:

| Scene Scale | Submitted Items | Main + Shadow Draws | CPU Record+Submit | GPU Frame Mean | Total Frame P50 |
|---|---:|---:|---:|---:|---:|
| `1K` units (`art-textured`) | `1,636` | `3,107` | `1.12 ms` | `1.21 ms` | `1.90 ms` |
| `3K` units (`art-textured`) | `3,647` | `6,343` | `1.88 ms` | `2.65 ms` | `3.59 ms` |
| `10K` units (`baseline`) | `10,647` | `14,620` | `4.72 ms` | `2.57 ms` | `7.75 ms` |
| `10K` units (`art-textured`) | `10,647` | `14,672` | `4.31 ms` | `7.89 ms` | `12.47 ms` |

At `10K` repeated static entities (built from fewer than 15 distinct `(material, mesh)` pairs), CPU command-buffer recording and per-draw push constants consume **4.3–4.7 ms/frame** (and force up to `40,000` CPU `viewProj * objectToWorld` shadow matrix multiplies per frame when 4-cascade CSM is active), while Vulkan draw dispatch overhead adds a `~2.57 ms` GPU floor even on simple geometry. Hardware GPU instancing eliminates `>99%` of draw calls and push constants on repeated static meshes without altering scene formats, C# gameplay APIs, or Phase 1 architectural boundaries.

## Goals

- Extend `Atlantis RHI` and `Atlantis Vulkan Backend` with core Vulkan 1.0 per-instance vertex-input layout (`binding = 1`, `VK_VERTEX_INPUT_RATE_INSTANCE`), slot-1 instance buffer binding with bind elision, and `CommandList::drawIndexedInstanced()`.
- Add a symmetric vertex-only variant mode (`--fragment-reflection` / `atlantis_declare_vertex_variant`) to `atlantis_shader_compiler` and `shaders/CMakeLists.txt` so 7 small instanced vertex shaders cross-check directly against canonical production fragment reflections with **zero** duplicated fragment `.spv` files and **zero** edits to existing `.slang` sources.
- Coalesce contiguous runs of `>= 2` eligible identical static-mesh items in `Renderer::drawFrame()` across Forward main draws, Deferred `OpaqueRecords` draws, legacy single-map directional shadow draws, and 4-cascade CSM `Opaque` + `Mask` shadow draws.
- Lazily allocate and cache instanced pipelines and a growable host-visible instance vertex buffer inside `SceneRenderPipeline` / `SceneRenderView`, paying **0 bytes** of VRAM and **0** extra pipelines on scenes with no repeated meshes.
- Distinguish actual GPU draw calls (`mainPassDrawCalls`, `shadowPassDrawCalls`) from visible renderable/instance counts (`primaryDrawn`, `shadowCasterDrawn`) in `FrameDrawStats` and `AtlantisRenderStats` (`Spec 0243`), preserving `benchmark_report`'s `renderables_drawn` and `triangles` semantics.
- Maintain bit-for-bit / exact visual parity with non-instanced rendering, clean Fatal Vulkan Validation Layers (`VVL_HITS=0`), and a passing Release performance contract gate (`--gate --json`).

## Non-Goals

- GPU-driven indirect drawing (`vkCmdDrawIndexedIndirect` / `vkCmdDrawIndexedIndirectCount`), compute frustum/occlusion culling, or bindless descriptor indexing (deferred to future phases per [AGENTS.md](../../AGENTS.md)).
- GPU skeletal skinning or skinned-mesh instancing (animated skinned meshes continue using per-instance deformed `Mesh` buffers per [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md)).
- Instancing of `MaterialAlphaMode::Blend` transparent surfaces (which require back-to-front per-item depth order), planar reflection producers/receivers, local point-shadow atlas casters, `ao_camera_depth`, or isolated capture command lists (`isolatedBindingsOnly`).
- Per-instance material property overrides (color tints, UV offsets, custom per-instance payload attributes beyond `objectToWorld`).
- Any changes to cooked asset formats (`.amesh`, `.amat`, `.ascene`), scene source grammar, `DescriptorContract`, C ABI struct layouts (`atlantis_runtime_capi` stays `1.10.0`), or C# SDK APIs.
- Linux-specific code, build configuration, or CI jobs (excluded in Phase 1).

## Requirements

### Functional

- **R1 — Backend-Agnostic RHI Per-Instance Vertex Stream & Instanced Draw Surface:**
  - `rhi::VertexInputLayout` gains trailing default-empty fields `std::uint32_t instanceStrideBytes = 0` and `std::vector<VertexAttribute> instanceAttributes{}` participating in `operator==`. When `instanceAttributes` is empty, pipeline creation behaves identically to today (single `binding = 0`, `VK_VERTEX_INPUT_RATE_VERTEX`). When non-empty, `VulkanDevice::createPipeline()` validates `instanceStrideBytes > 0` and unique attribute locations across both bindings (failing cleanly with `PipelineCreateError::PipelineCreationFailed` otherwise) and binds `binding = 1` with `VK_VERTEX_INPUT_RATE_INSTANCE`.
  - `rhi::CommandList` gains two non-pure virtual methods (preserving compilation of existing test fakes):
    - `virtual void bindInstanceBuffer(Buffer& buffer)` — requires `BufferPurpose::Vertex`; `VulkanCommandList` binds slot `1` (`offset = 0`) with per-pass bind elision (`activeInstanceBuffer_`, reset on pass boundaries) and records profiling counter `instance_buffer_binds` (leaving slot-0 `vertex_buffer_binds` uninflated).
    - `virtual void drawIndexedInstanced(std::uint32_t indexCount, std::uint32_t instanceCount, std::uint32_t firstIndex, std::int32_t vertexOffset, std::uint32_t firstInstance)` — default forwards to `drawIndexed(indexCount, firstIndex, vertexOffset)` when `instanceCount == 1 && firstInstance == 0` and asserts otherwise. `VulkanCommandList` asserts `instanceCount > 0`, flushes descriptors, records `vkCmdDrawIndexed(cmd, indexCount, instanceCount, firstIndex, vertexOffset, firstInstance)`, and adds `1` to `draw_calls` and `uint64_t(indexCount / 3) * instanceCount` to `triangles`.
- **R2 — Vertex-Only Shader Compilation & 7 Canonical Instanced Vertex Shaders:**
  - `atlantis_shader_compiler` supports `--fragment-reflection=<path>` (the symmetric mirror of `--vertex-reflection`) to compile and `spirv-val`-check only the vertex stage, validate its explicit vertex descriptor/push-constant/unique-location contract, cross-check its outputs against the canonical fragment reflection via `validateCrossStageInterface()`, and atomically publish only `<name>.vert.spv` and `<name>.vert.refl.json`.
  - `shaders/CMakeLists.txt` adds `atlantis_declare_vertex_variant` and registers exactly **7** instanced entries (`GROUPS core runtime android`) from `shaders/instanced/instanced_geometry.slang` and `shaders/instanced/instanced_shadow.slang`, reading 4 column-major `float4` instance matrix columns at `[[vk::location(4..7)]]` (`float4x4 objectToWorld = transpose(float4x4(col0, col1, col2, col3))`):
    1. `instanced/minimal_mesh` (`pos@0, color@1` + `col0..3@4..7`, UBO@0 vertex, 0 vert push bytes)
    2. `instanced/unlit_textured` (`pos@0, uv@1` + `col0..3@4..7`, UBO@0 vertex, 0 vert push bytes)
    3. `instanced/lit_pbr` (`pos@0, uv@1, normal@2` + `col0..3@4..7`, UBO@0 vertex, 0 vert push bytes, canonical byte-identical `cofactorNormal`)
    4. `instanced/lit_pbr_normal_map` (`pos@0, uv@1, normal@2, tangent@3` + `col0..3@4..7`, UBO@0 vertex, 0 vert push bytes, canonical byte-identical `cofactorNormal`)
    5. `instanced/shadow_cast` (`pos@0` + `col0..3@4..7`, UBO@0 vertex, 0 vert push bytes)
    6. `instanced/shadow_cast_clip` (`pos@0` + `col0..3@4..7`, no UBO, 64 vert push bytes = `viewProjection`)
    7. `instanced/shadow_cast_mask` (`pos@0, uv@1` + `col0..3@4..7`, no UBO, 1 sampler@0, 80 vert/frag push bytes = `viewProjection + alphaCutoff + baseColorAlpha + pad`)
  - No existing `.slang` file is modified, and `tests/renderer/cofactor_normal_tests.cpp` additionally guards `shaders/instanced/instanced_geometry.slang`'s `cofactorNormal` copy against drift.
- **R3 — Deterministic Contiguous Run Coalescing in `Renderer::drawFrame()`:**
  - `FrameRenderParams` gains optional borrowed `const InstancingInput* instancing = nullptr` containing `rhi::Buffer* instanceBuffer`, `std::uint32_t maxInstances`, `std::span<rhi::Pipeline* const> mainPipelinesByDrawItem`, `rhi::Pipeline* shadowCastPipeline`, `rhi::Pipeline* cascadeOpaquePipeline`, and `std::span<rhi::Pipeline* const> cascadeMaskPipelinesByDrawItem`.
  - When `instancing == nullptr`, `drawFrame()` executes the exact existing single-draw push-constant path with zero behavioral change.
  - When `instancing != nullptr`, `drawFrame()` never alters draw order; it scans already-sorted contiguous runs (`kMinInstancedBatchSize = 2`):
    - **Forward main pass:** coalesces consecutive non-blended, non-planar-receiver items sharing `(instancedPipeline, material, mesh, localShadowPipeline, aoReceiver.pipeline, aoReceiver.binding)` when `instancedPipeline != nullptr`.
    - **Deferred `OpaqueRecords` pass:** coalesces consecutive non-blended items sharing `(instancedPipeline, material, mesh, aoExcluded)` (preserving `materialClass` parity) when `instancedPipeline != nullptr`.
    - **Legacy single-map directional shadow pass:** coalesces consecutive casters in `shadowOrder` sharing `mesh` when `shadowCastPipeline != nullptr`.
    - **4-cascade CSM directional shadow pass:** per cascade, coalesces consecutive opaque casters sharing `mesh` (pushing `cascadeViewProjections[c]` once per batch — eliminating per-caster CPU `viewProj * objectToWorld` multiplies) and consecutive `Mask` casters sharing `(instancedMaskPipeline, mesh, alphaCutoff, baseColorFactor[3])`.
  - Any single-item run (`count == 1`), ineligible item, or item beyond `maxInstances` cleanly falls back to the existing single-draw push-constant path with zero error or truncation.
- **R4 — Lazy Pipeline Caching & Growable Instance Buffer in `SceneRenderPipeline` / `SceneRenderView`:**
  - `SceneRenderPipeline` lazily loads the 7 `instanced/*` vertex SPIR-V blobs from `shaders_.findArtifact(...)` on first demand (gracefully staying on the single-draw path when artifacts are absent) and caches format-independent instanced pipelines per `(Material*, InstancedPassVariant)` and per `MaskShadowCasterKey` on `SceneRenderView` (and shared shadow caster pipelines on `SceneRenderPipeline`), retired cleanly on `SceneRenderView::retire()` and material invalidation/scene reload.
  - `SceneRenderView` owns a lazily allocated, power-of-two growable `BufferPurpose::Vertex` `instanceBuffer` (initial size `64 KiB` = `1,024` matrix slots; `0 B` allocated when no eligible batch of `>= 2` exists in the frame). Reallocation happens strictly during `prepareLiveView()` / before command recording after the previous frame's fence has drained.
  - Steady-state frames perform zero per-frame heap allocations for instancing metadata vectors (`instancedMainPipelinesByDrawItem`, `instancedMaskShadowPipelinesByDrawItem` reuse capacity).
- **R5 — Accurate Draw-Call vs. Visible-Instance Telemetry:**
  - `FrameDrawStats` adds `std::uint32_t mainPassDrawCalls = 0` and `std::uint32_t shadowPassDrawCalls = 0` alongside existing `primaryDrawn`, `primaryCulled`, `shadowCasterDrawn`, and `shadowCasterCulled` (which continue reporting visible renderable/instance counts).
  - `RuntimeApplication::runFrame()` reports `ATL_PROFILE_VALUE("renderables_drawn", sceneEnd.stats.primaryDrawn)` unchanged, and updates `lastRenderStats_.mainPassDraws = sceneEnd.stats.mainPassDrawCalls` and `lastRenderStats_.shadowPassDraws = sceneEnd.stats.shadowPassDrawCalls` so C ABI `AtlantisRenderStats` (`Spec 0243`) reflects real GPU draw calls while `submittedDrawItems` reports total renderables.
- **R6 — Visual Parity, Validation Cleanliness & Performance Contract Compliance:**
  - Instanced rendering produces visually identical output to non-instanced rendering across non-uniform scales, rotations, translations, normal maps, `Opaque` + `Mask` materials, Forward + Deferred paths, and single-map + 4-cascade CSM shadows.
  - All existing image regression goldens remain passing without golden regeneration, Vulkan Validation Layers run clean (`VVL_HITS=0`), and `atlantis_runtime --gate --json` passes on Bistro.

### Non-functional

- **Performance:** On scenes with `10,000` repeated static entities (`Tidefront 10K`), total main + shadow draw calls drop by `>95%` (`14,672 → < 200`), reducing `cpu_record_submit_ms` substantially while keeping single-instance scenes at zero regression (`<= 0` extra draws, `<= 0` extra binds).
- **Memory:** `64 B` per active batched instance slot in host-visible `VK_BUFFER_USAGE_VERTEX_BUFFER_BIT` memory (`~640 KiB` for `10K` main-pass instances; `~3.2 MiB` worst case with 4 cascades); `0 B` allocated when no `>= 2` batch exists; `+7` tiny `.vert.spv` artifacts (`< 50 KiB` total disk footprint).
- **Portability (within the Vulkan-only Phase 1 constraint):** Core Vulkan 1.0 vertex input bindings (`2 <= 16`) and attributes (`<= 8 <= 16`) on both Windows and Android; no Vulkan extensions, no descriptor indexing, no storage buffers, and no Linux additions.
- **Module Boundaries:** `Atlantis Renderer` remains strictly `Core + RHI + RenderGraph` only (verified by `tests/renderer/module_boundary_tests.cpp`); `Atlantis RHI` exposes zero Vulkan types.

## Proposed Design

### 1. Per-Instance Vertex Stream Layout

Every instanced static-mesh pipeline attaches a fixed 64-byte per-instance stream at vertex binding `1`:

| Location | Format | Offset (Bytes) | Semantics |
|---:|---|---:|---|
| `4` | `VertexAttributeFormat::Float4` | `0` | Column 0 of column-major `objectToWorld` (`m[0..3]`) |
| `5` | `VertexAttributeFormat::Float4` | `16` | Column 1 of column-major `objectToWorld` (`m[4..7]`) |
| `6` | `VertexAttributeFormat::Float4` | `32` | Column 2 of column-major `objectToWorld` (`m[8..11]`) |
| `7` | `VertexAttributeFormat::Float4` | `48` | Column 3 of column-major `objectToWorld` (`m[12..15]`) |

Because `DrawItem::objectToWorld` is already stored as 16 column-major floats, CPU upload is a raw 64-byte `std::memcpy`, and the Slang vertex shaders reconstruct the exact matrix with:

```hlsl
float4x4 objectToWorld = transpose(float4x4(
    input.instanceCol0, input.instanceCol1, input.instanceCol2, input.instanceCol3));
```

All existing per-vertex layouts occupy locations `0..3` at most (`position@0`, `uv/color@1`, `normal@2`, `tangent@3`), leaving `4..7` completely collision-free. Existing fragment shaders continue reading material factors from push constants (`PushConstants`) and textures from `set = 0` without a single byte of modification.

### 2. RenderGraph & Frame Data Flow

```mermaid
flowchart LR
  A["SceneRenderPipeline::prepareLiveView()"] --> B["Detect repeated (Material, Mesh) >= 2"]
  B --> C["Lazily cache instanced Pipelines & grow view.instanceBuffer"]
  C --> D["Renderer::drawFrame(params + InstancingInput)"]
  D --> E["shadow pass: coalesce shadowOrder / CSM cascades -> write matrices -> drawIndexedInstanced"]
  D --> F["draw / OpaqueRecords pass: coalesce drawOrder runs -> write matrices -> drawIndexedInstanced"]
  E --> G["FrameDrawStats: primaryDrawn, mainPassDrawCalls, shadowCasterDrawn, shadowPassDrawCalls"]
  F --> G
```

Because `VulkanDevice` enforces single-frame-in-flight retirement via `acquireNextTarget()` / `submit()` fence waits, `view.instanceBuffer` is written once per frame before `vkQueueSubmit()` into monotonically advancing, non-overlapping `[firstInstance, firstInstance + batchCount)` slices across passes (`HOST_COHERENT` persistent mapping).

### 3. Shader Variant Governance Compliance

Adding `--fragment-reflection` to `atlantis_shader_compiler` mirrors Spec 0197 / ADR 0238's `--vertex-reflection` fragment-only path: each of the 7 instanced vertex shaders compiles once, validates its descriptor/push-constant contract and unique vertex locations (`0..3` + `4..7`), verifies cross-stage varying agreement against its canonical production fragment reflection, and registers in `shader_manifest.json` without duplicating a single fragment `.spv`.

## Architectural Impact

**Yes** — this spec extends the public RHI contract (`VertexInputLayout`, `CommandList`), adds a vertex-only shader-compilation mode in `atlantis_shader_compiler`, and introduces hardware-instanced batching and per-view instance-buffer ownership in `Renderer` / `SceneRenderPipeline`. These decisions are recorded in [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md).

## Alternatives Considered

1. **Storage Buffer (SSBO) `StructuredBuffer<float4x4>` via `SV_InstanceID`:** Rejected for Phase 1 because Atlantis currently has no `BufferPurpose::Storage`, no `DescriptorType::StorageBuffer`, and no `CommandList::bindStorageBuffer`. Adding an SSBO binding would force descriptor-set layout, `DescriptorContract`, descriptor-pool ratio, and `VulkanCommandList` memo changes across every shader in the engine, whereas a per-instance vertex stream uses core Vulkan 1.0 `VK_VERTEX_INPUT_RATE_INSTANCE` with zero descriptor changes.
2. **Inline `#ifdef ATLANTIS_INSTANCED` edits inside all 11+ existing `.slang` files:** Rejected because it touches every production shader source, risks colliding with `tests/renderer/cofactor_normal_tests.cpp`'s literal text assertions on `pushConstants.objectToWorld`, and compiles redundant copies of identical vertex logic (`pbr_direct_lit`, `pbr_ibl`, `pbr_clearcoat_ibl`, `pbr_sheen_ibl`, `deferred/records_*` all share the exact same vertex stage). Seven canonical vertex-only variants cover the entire static-mesh matrix cleanly.
3. **Instancing single-item batches (`batchSize >= 1`):** Rejected because single-instance draws gain zero draw-call reduction while paying an unnecessary host-memory matrix copy and an extra `vkCmdBindVertexBuffers` slot-1 bind; requiring `batchSize >= 2` guarantees zero overhead on unique-mesh scenes and preserves existing single-draw behavior byte-for-byte.

## Testing & Verification Plan

1. **Unit tests (CPU, no GPU):**
   - `tests/rhi/types_tests.cpp`: `VertexInputLayout` default emptiness and `operator==` covering `instanceStrideBytes` and `instanceAttributes`.
   - `tests/renderer/draw_order_tests.cpp`: `Renderer::drawFrame()` contiguous run coalescing, `batchSize == 1` non-instanced fallback, `maxInstances` capacity overflow fallback, `Blend` exclusion, Deferred `aoExcluded` batch breaking, CSM `Mask` `alphaCutoff`/`baseColorAlpha` batch breaking, and exact `mainPassDrawCalls`/`shadowPassDrawCalls` vs `primaryDrawn`/`shadowCasterDrawn` assertions via a recording fake `CommandList`.
   - `tests/renderer/cofactor_normal_tests.cpp`: byte-identical `cofactorNormal` drift guard on `shaders/instanced/instanced_geometry.slang`.
   - `tests/shader_system/shader_manifest_tests.cpp`: verify all 7 `instanced/*` entries exist in `shader_manifest.json` with valid `.vert.spv` / `.frag.spv` paths and zero duplicate fragment outputs.
   - `tests/renderer/module_boundary_tests.cpp`: verify `Atlantis Renderer` retains its `Core + RHI + RenderGraph` include boundary.
2. **Vulkan GPU integration tests (Fatal VVL clean, `VVL_HITS=0`):**
   - `tests/vulkan_backend/instancing_gpu_tests.cpp`:
     - Pipeline creation rejects invalid `instanceAttributes` (zero `instanceStrideBytes`, duplicate attribute location across bindings 0 and 1).
     - Offscreen render of repeated meshes with non-uniform scale, rotation, translation, and normal maps comparing `instancing == nullptr` vs `instancing != nullptr` pixel-for-pixel (Forward PBR, Deferred `OpaqueRecords`, single-map shadow, and 4-cascade CSM `Opaque` + `Mask`), verifying `draw_calls` reduction and exact `triangles` preservation.
     - `SceneRenderPipeline` lazy pipeline creation, growable `instanceBuffer` doubling, `0 B` allocation when no batch `>= 2` exists, and clean `retire()` teardown under Fatal VVL.
3. **Image regression & Runtime verification:**
   - Full `tests/image_regression` suite (all existing goldens pass with zero golden updates).
   - Release profiling performance contract gate (`atlantis_runtime --gate --applies` and `atlantis_runtime --gate --json` with `ATLANTIS_PROFILING=ON`, `ATLANTIS_PROFILING_TRACY=OFF`).
   - Standalone `D:\Tidefront` `10K` live Vulkan before/after telemetry check (`main_pass_draws`, `shadow_pass_draws`, `cpu_record_submit_ms`, `gpu_frame_ms`, `VVL_HITS=0`).

## Risks & Open Questions

- **CSM matrix multiplication order:** Single-draw CSM computes `mul((viewProj * objectToWorld), pos)` on CPU+GPU whereas instanced CSM (`instanced/shadow_cast_clip` and `instanced/shadow_cast_mask`) computes `mul(viewProj, mul(objectToWorld, pos))` on GPU (matching legacy single-map `shadow_cast.slang`). Floating-point rounding can differ by at most 1 ULP in clip-space depth; existing CSM image regression goldens and the dedicated instanced-vs-non-instanced GPU parity test will confirm visual invariance.
- **Dynamic material churn / scene reload:** `SceneRenderView` caches instanced pipelines keyed by `const Material*`; `RuntimeApplication` must retire or clear view instanced caches whenever `Material` objects are destroyed/reloaded (matching existing `localShadowReceivers` and `ambientOcclusion.pipelines` lifetime rules).

## Out of Scope / Future Work

- Per-instance material/color parameter buffer (SSBO or additional instance stream attributes) once gameplay requires per-instance tinting without splitting materials.
- GPU-driven indirect drawing (`vkCmdDrawIndexedIndirectCount`) and compute frustum/Hi-Z culling in a future engine phase.
- Hardware GPU skeletal skinning / animated crowd instancing.
