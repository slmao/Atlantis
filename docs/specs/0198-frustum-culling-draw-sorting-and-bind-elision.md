# Spec 0198 — CPU Frustum Culling, Deterministic State-Sorted Draw Submission, and Command-List Bind Elision

- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-15)
- **Created:** 2026-12-15
- **Related Plan(s):** [Plan 0198](../plans/0198-frustum-culling-draw-sorting-and-bind-elision.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md) (`Proposed`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Eliminate redundant CPU submission overhead and off-screen GPU geometry work across Atlantis's Phase 1 rendering pipeline through three cohesive, backend-clean optimizations that preserve bit-identical rendering and every existing module boundary:

1. **Conservative View-Frustum Culling in `Atlantis Renderer`:** Unify the existing 6-plane Vulkan `[0, 1]` homogeneous clip-space OBB test into one shared `Atlantis Renderer` helper and apply independent conservative frustum culling to both the primary view (`primaryFrustumClip`, TAA-jitter-padded when active) and the directional shadow pass (`shadowFrustumClip`), reporting accurate `renderables_drawn` and `renderables_culled` counters.
2. **Deterministic, ASLR-Independent State-Sorted Draw Submission:** Sort visible non-blended primary draws stably by `(alphaBucket [Opaque=0, Mask=1], pipelineRank, materialRank, meshRank, originalIndex)` using caller-order first-seen ordinals (never raw pointer addresses), and sort visible directional shadow casters stably by `(meshRank, originalIndex)`, while preserving farthest-first back-to-front ordering for `MaterialAlphaMode::Blend` items ([ADR-0090](../adr/0090-transparency-blend-state-draw-order-and-depth-write.md)).
3. **Pass-Scoped Command-List Redundant-Bind Elision (`VulkanCommandList`):** Track active pass-scoped `VkPipeline`, vertex buffer, index buffer/type, and descriptor-set bindings inside `VulkanCommandList` (reset cleanly at `beginRendering*()` / `endRendering()`), eliding redundant `vkCmdBindPipeline`, `vkCmdBindVertexBuffers`, and `vkCmdBindIndexBuffer` calls and coalescing per-slot `vkCmdBindDescriptorSets` calls into at most one bind per `drawIndexed()` when the active set, layout, or descriptor contents actually changed.

## Motivation / Problem Statement

Measured on `origin/main` (`621c2889`) against the official 1080p Bistro benchmark (`atlantis_runtime --gate --json`), Atlantis currently submits every renderable in the scene unconditionally in arbitrary extraction order and re-issues redundant Vulkan bind commands on every draw:

| Counter (Bistro 1080p baseline, `621c2889`) | Current Value | Root Cause |
| --- | ---: | --- |
| `renderables_total` | `2,909` | Scene renderables extracted from `World` |
| `renderables_drawn` / `renderables_culled` | `2,909` / `0` | Hardcoded `ATL_PROFILE_VALUE("renderables_culled", 0)` in `runtime_application.cpp`; no primary or directional-shadow frustum culling |
| `draw_calls` | `5,489` | All `2,909` main-pass items + `2,580` opaque/mask directional shadow casters submitted regardless of frustum overlap |
| `pipeline_binds` | `2,923` | Unsorted opaque draws + unconditional `vkCmdBindPipeline` on every `DrawItem` |
| `vertex_buffer_binds` / `index_buffer_binds` | `5,489` / `5,489` | Unsorted mesh order + unconditional `vkCmdBindVertexBuffers` / `vkCmdBindIndexBuffer` per draw |
| `descriptor_set_binds` | `13,743` | `VulkanCommandList` emits `vkCmdBindDescriptorSets` inside every `bindUniformBuffer()` and every `bindTexture()` call (~4.7× redundant binds per draw!) |
| `cpu_active_ms` / `gpu_busy_ms` | `~2.13 ms` / `~12.53 ms` | Unnecessary CPU command recording, driver state validation, and GPU vertex/shadow rasterization of off-screen geometry |

Meanwhile, Atlantis already owns every building block needed for clean Phase 1 culling and sorting:
- `Mesh::localBounds()` (`std::optional<MeshLocalBounds>`) is populated for every cooked mesh.
- An exact 6-plane Vulkan `[0, 1]` clip-space OBB test already exists in duplicate (`overlapsPlanarFrustum()` in `src/renderer/src/planar_reflection.cpp` and `canIntersectFace()` in `src/renderer/src/renderer.cpp`).
- `temporalFrustumClip()` already exists in `src/renderer/include/atlantis/renderer/temporal_reprojection.h` for TAA-safe frustum padding.
- `Renderer::drawFrame()` already receives `FrameRenderParams` ([Spec 0196](0196-renderer-scene-pipeline-orchestration.md)) and routes primary draws through `drawOrder` (`std::vector<std::uint32_t>`), keeping parallel per-item arrays (`AmbientOcclusionInput::receivers`, `ScreenSpaceDiffuseGiInput::materialPipelines`, `DeferredFrameInput::aoReceivers`) index-aligned.

## Goals

- Significantly reduce Bistro `draw_calls`, `pipeline_binds`, `vertex_buffer_binds`, `index_buffer_binds`, `descriptor_set_binds`, `cpu_active_ms`, and `gpu_busy_ms` purely within Phase 1 CPU + Vulkan 1.0 constraints.
- Eliminate the duplicated clip-space OBB frustum math between `planar_reflection.cpp` and `renderer.cpp` by establishing one shared, well-tested helper in `Atlantis Renderer`.
- Guarantee 100% deterministic, ASLR-independent draw ordering across runs, platforms, and allocator layouts.
- Preserve bit-identical output on all committed image regression goldens (zero golden re-capture) and clean Fatal Vulkan Validation Layer execution across every GPU test suite.
- Maintain strict module boundaries (`Atlantis Renderer` = `Core + RHI + RenderGraph` only; `Atlantis Vulkan Backend` bind elision strictly internal to `VulkanCommandList`).

## Non-Goals

- **GPU-driven rendering** (compute frustum/occlusion culling, `vkCmdDrawIndexedIndirectCount`, meshlets) — explicitly deferred to future phases per [AGENTS.md](../../AGENTS.md#phase-1-constraints-do-not-silently-expand-these).
- **Bindless / Descriptor Indexing** (`VK_EXT_descriptor_indexing`, Vulkan 1.2) or changing `VulkanPipeline`'s descriptor set ownership model.
- **Multi-threaded command buffer recording** or secondary `VkCommandBuffer` job systems.
- **CPU occlusion culling, software Hi-Z, or BVH/spatial acceleration trees in `World`** — a linear OBB scan over ~3,000 items takes tens of microseconds and requires zero scene-graph mutation or new `World` state; hierarchical culling can layer underneath the same `Renderer` contract later if scene sizes grow by an order of magnitude.
- **Mesh/instance batching or GPU instancing** (`instanceCount > 1` with per-instance SSBO/vertex attributes).
- **Updating `tests/performance/baselines/` in the same PR** — `gate_policy.json` already classifies counter reductions as `"improved"` and passes; tightening the stored baseline is a separate owner decision under `gate_policy.json` reason category 2.

## Requirements

### Functional

- **R1 — Conservative View-Frustum Culling (`Atlantis Renderer` & Callers):**
  - Provide a single shared Vulkan `[0, 1]` homogeneous clip-space OBB overlap helper `overlapsViewFrustum(clip, world, bounds)` in `Atlantis Renderer` and route `planar_reflection.cpp`, `drawLocalShadow()`, primary-view culling, and directional shadow-caster culling through it.
  - Conservatively keep (never cull) any `DrawItem` whose `mesh->localBounds()` is `std::nullopt`, whose bounds are inverted (`minimum[i] > maximum[i]`), or whose `clip` / `objectToWorld` matrix contains any non-finite value. Retain the `-0.0001f` homogeneous support guard epsilon used by the existing planar/local-shadow tests.
  - Add optional, defaulted `primaryFrustumClip` and `shadowFrustumClip` (`std::optional<std::array<float, 16>>`) to `FrameRenderParams` (keeping legacy positional `drawFrame()` callers unculled when omitted).
  - Perform primary-view frustum culling inside `Renderer::drawFrame()` when computing the filtered `drawOrder` index list — never by compacting `params.drawItems` externally — so parallel arrays indexed by original `drawItems` index (`AmbientOcclusionInput::receivers`, `ScreenSpaceDiffuseGiInput::materialPipelines`, `DeferredFrameInput::aoReceivers`) remain 100% aligned across Forward, Deferred, AO, TAA, DoF, SSGI, Planar, Headless Capture, and Editor paths.
  - Populate `primaryFrustumClip` in `SceneRenderPipeline::prepareLiveView()` from `unjitteredCamera` (padded via `temporalFrustumClip()` when TAA is active so jittered sub-pixel edge triangles never pop) and pass `shadowFrustumClip` (`lightSpaceProjection * lightSpaceView`) via `LiveViewRecordBindings` when a directional light is active. Populate both identically in `frame_capture.cpp` headless captures.
  - Cull directional shadow casters **only** against `shadowFrustumClip`, never against `primaryFrustumClip`, so off-screen geometry still casts shadows into the viewport. Secondary passes (`drawLocalShadow`, `preparePlanarReflection`, `ao.depthCasters`) retain their own dedicated view frustums.
  - Expose `FrameDrawStats{primaryDrawn, primaryCulled, shadowCasterDrawn, shadowCasterCulled}` as a defaulted trailing field on `FrameEndStates`, and record real primary-view `renderables_drawn` and `renderables_culled` values in `RuntimeApplication::runFrame()`.

- **R2 — Deterministic, ASLR-Independent State-Sorted Draw Submission:**
  - Extend `DrawSortInput` (`draw_order.h`) with defaulted `alphaMasked` (`false`) and first-seen ordinal fields `pipelineRank`, `materialRank`, `meshRank` (`0`), preserving exact caller order for any legacy `computeDrawOrder()` caller that leaves them defaulted.
  - Inside `Renderer::drawFrame()`, resolve each visible non-blended item's effective `const rhi::Pipeline*` (matching `drawOne()` / `recordOpaqueMaterial()` for the active Forward, Deferred, AO, DiffuseGI, LocalShadow, or Planar path), assign caller-order first-seen ordinals `(pipelineRank, materialRank, meshRank)` without ever comparing raw pointer addresses, and stably sort visible non-blended draws by `(alphaBucket [Opaque=0, Mask=1], pipelineRank, materialRank, meshRank, originalIndex)`.
  - Preserve strict farthest-first back-to-front ordering for visible `MaterialAlphaMode::Blend` items strictly after all non-blended items ([ADR-0090](../adr/0090-transparency-blend-state-draw-order-and-depth-write.md) Decision 2) and preserve the contiguous `"Opaque"` / `"Transparent"` GPU profiling region boundary ([ADR-0115](../adr/0115-rhi-instrumentation-boundary.md) D4).
  - Stably sort visible non-blended directional shadow casters by `(meshRank, originalIndex)` using caller-order first-seen mesh ordinals.

- **R3 — Pass-Scoped Command-List Redundant-Bind Elision (`VulkanCommandList`):**
  - Track pass-scoped active GPU state inside `VulkanCommandList`: `activeVkPipeline_`, `activeVertexBuffer_`, `activeIndexBuffer_`, `activeIndexType_`, `hasActiveIndexBuffer_`, `activeDescriptorSet_`, `activeDescriptorPipelineLayout_`, `descriptorBindRequested_`, and `descriptorWritesDirty_`.
  - Reset all pass-scoped bind tracking cleanly in every `beginRendering*()` overload and in `endRendering()` so every dynamic-rendering pass starts with zero cross-pass state assumptions.
  - Elide `vkCmdBindPipeline` when `vkPipeline == activeVkPipeline_` (after running existing `threeColorRendering_` and `isolated()` validation). Whenever `vkCmdBindPipeline` *does* emit a pipeline change, invalidate `activeDescriptorSet_`, `activeDescriptorPipelineLayout_`, `descriptorBindRequested_`, and `descriptorWritesDirty_` to respect Vulkan Spec §14.2.2 pipeline-layout compatibility rules.
  - Elide `vkCmdBindVertexBuffers` when `vkBuffer == activeVertexBuffer_` and `vkCmdBindIndexBuffer` when `hasActiveIndexBuffer_ && vkBuffer == activeIndexBuffer_ && vkIndexType == activeIndexType_`.
  - In non-isolated mode, remove eager `vkCmdBindDescriptorSets` calls from `bindUniformBuffer()`, `bindTexture(...)`, and `bindDepthTexture(...)`; instead mark `descriptorBindRequested_ = true` (and `descriptorWritesDirty_ = true` whenever `vkUpdateDescriptorSets` actually runs) and flush at most one `vkCmdBindDescriptorSets` inside both `drawIndexed(...)` overloads via `flushDrawDescriptors()` only when `descriptorBindRequested_` is true and (`activeDescriptorSet_ != boundDescriptorSet_` or `activeDescriptorPipelineLayout_ != boundPipelineLayout_` or `descriptorWritesDirty_`).
  - Retain `uniformBufferMemo_` and `textureDescriptorMemos_` unchanged (guaranteeing no `vkUpdateDescriptorSets` on an already-bound descriptor set in the same recording, preserving `VUID-vkCmdBindDescriptorSets-commandBuffer-recording` safety) and keep the `isolated()` diagnostic path (`bindIsolatedDrawSet()`) unchanged.
  - Keep profiling counters (`pipeline_binds`, `vertex_buffer_binds`, `index_buffer_binds`, `descriptor_set_binds`) measuring actual emitted `vkCmdBind*` calls; update existing tests that asserted the old un-elided count (`tests/vulkan_backend/gpu_timing_gpu_tests.cpp`).

- **R4 — Boundary Integrity, Zero Visual Regression, and Fatal-VVL Cleanliness:**
  - `Atlantis Renderer` continues linking `Core + RHI + RenderGraph` only (no new dependencies, no Vulkan/Platform/World headers).
  - `Atlantis RHI` public `CommandList` interface remains unchanged.
  - Every committed image regression test passes with **zero golden-image re-capture**.
  - Every GPU and editor test suite runs clean with Fatal Vulkan Validation Layers enabled.

- **R5 — Performance Gate Compliance:**
  - Official Release Bistro performance gate (`atlantis_runtime --gate --json`) passes with `verdict: "pass"` and `exit_code: 0`, demonstrating measurable reductions in `draw_calls`, `pipeline_binds`, `descriptor_set_binds`, `vertex_buffer_binds`, `index_buffer_binds`, `cpu_active_ms`, and `gpu_busy_ms`, and accurate non-zero `renderables_culled`.

### Non-functional

- **Performance:** Frustum culling and first-seen ordinal ranking run in $O(N \log N)$ over visible items with minimal heap churn (pre-reserved vectors/maps); no per-item GPU allocations or descriptor writes are added.
- **Memory:** Transient per-frame vectors inside `Renderer::drawFrame()` and fixed scalar fields (~80 bytes) inside `VulkanCommandList`; zero persistent GPU memory increase.
- **Portability (within the Vulkan-only Phase 1 constraint):** Pure C++20 math in `Atlantis Renderer` and core Vulkan 1.0 command-list state tracking in `Atlantis Vulkan Backend`; identical behavior on Windows and Android.
- **Determinism:** Zero raw-pointer-value ordering; identical scenes and cameras produce identical draw orders and identical `VkCommandBuffer` bind sequences across processes and ASLR layouts.

## Proposed Design

### 1. Unified Conservative Frustum Culling (`frustum_culling.h/.cpp`)

`src/renderer/include/atlantis/renderer/frustum_culling.h` exposes:

- `bool overlapsViewFrustum(const std::array<float, 16>& clip, const std::array<float, 16>& world, const MeshLocalBounds& bounds) noexcept`
- `bool overlapsViewFrustum(const std::array<float, 16>& clip, const DrawItem& item) noexcept` (returns `true` if `!item.mesh || !item.mesh->localBounds()`)

The test multiplies `m = clip * world` and checks the 6 Vulkan `[0, 1]` homogeneous clip-space half-spaces (`x+w >= 0`, `-x+w >= 0`, `y+w >= 0`, `-y+w >= 0`, `z >= 0`, `-z+w >= 0`) by transforming each plane into local mesh space via `m^T` and evaluating its positive-corner support against `[bounds.minimum, bounds.maximum]` with guard epsilon `-0.0001f`. Because the test operates directly in homogeneous clip space without dividing by `w`, it handles both perspective projections (including boxes straddling the near plane) and orthographic directional shadow projections (which have `depthClampEnable = VK_FALSE`) uniformly and accurately for arbitrary affine `objectToWorld` matrices (non-uniform scale, negative scale/reflection, rotation, translation). Non-finite matrix/bound inputs or inverted bounds return `true` (conservatively visible).

### 2. Primary & Shadow Culling + First-Seen State Sorting (`draw_order.h/.cpp`, `renderer.cpp`)

Inside `Renderer::drawFrame()`:

- **Primary view:** Iterate `params.drawItems` in caller order. When `params.primaryFrustumClip` is present, test `overlapsViewFrustum(*params.primaryFrustumClip, item)`. Count `primaryDrawn` and `primaryCulled`. For each visible non-blended item, resolve its exact effective `const rhi::Pipeline*` for the active render mode (Forward, Deferred, AO, DiffuseGI, LocalShadow, Planar) and assign first-seen caller-order ordinals (`pipelineRank`, `materialRank`, `meshRank`). Pass visible entries to `computeDrawOrder()` which stably sorts non-blended entries by `(alphaMasked, pipelineRank, materialRank, meshRank, originalIndex)` and blended entries farthest-first by squared distance to `cameraWorldPosition` (tie-breaking by `originalIndex`). Return the original `params.drawItems` indices in `drawOrder`, leaving every parallel per-item array (`ao->receivers`, `diffuseGi->materialPipelines`, `deferred->aoReceivers`) valid without remapping.
- **Directional shadow pass:** Iterate `params.shadowCasterDrawItems`, skipping `MaterialAlphaMode::Blend` (Spec 0042 R8). When `params.shadowFrustumClip` is present, test `overlapsViewFrustum(*params.shadowFrustumClip, item)`. Count `shadowCasterDrawn` and `shadowCasterCulled`. Assign first-seen `meshRank` ordinals and stably sort visible caster indices by `(meshRank, originalIndex)`.

### 3. Pass-Scoped Bind Elision & Deferred Descriptor-Set Flush (`VulkanCommandList`)

Inside `VulkanCommandList`:

- Add `resetPassBindState()` invoked by every `beginRendering*()` overload and `endRendering()`.
- `bindPipeline()`: after attachment-count and `isolated()` validation, if `!isolated() && vkPipeline == activeVkPipeline_`, return immediately without calling `vkCmdBindPipeline` or incrementing `pipeline_binds`. Otherwise emit `vkCmdBindPipeline`, update `activeVkPipeline_`, and clear `activeDescriptorSet_`, `activeDescriptorPipelineLayout_`, `descriptorBindRequested_`, and `descriptorWritesDirty_`.
- `bindVertexBuffer()` / `bindIndexBuffer()`: skip the Vulkan command and counter increment when the handle (and `VkIndexType` for index buffers) matches the pass-scoped active binding.
- `bindUniformBuffer()` / `bindTexture(...)` / `bindDepthTexture(...)`: in non-isolated mode, keep the existing `uniformBufferMemo_` / `textureDescriptorMemos_` checks and `vkUpdateDescriptorSets` logic; set `descriptorBindRequested_ = true` (and `descriptorWritesDirty_ = true` whenever a write actually happened), and do **not** call `vkCmdBindDescriptorSets` eagerly.
- `flushDrawDescriptors()` (called at the top of both `drawIndexed(...)` overloads):
  - In `isolated()` mode: delegate to existing `bindIsolatedDrawSet()`.
  - In non-isolated mode: if `descriptorBindRequested_` and (`activeDescriptorSet_ != boundDescriptorSet_` || `activeDescriptorPipelineLayout_ != boundPipelineLayout_` || `descriptorWritesDirty_`), emit a single `vkCmdBindDescriptorSets`, increment `descriptor_set_binds`, record `activeDescriptorSet_` / `activeDescriptorPipelineLayout_`, and clear `descriptorWritesDirty_`.

## Architectural Impact

Yes — this spec extends the `Atlantis Renderer` submission contract (`FrameRenderParams`, `FrameEndStates`, `DrawSortInput`, `frustum_culling.h`) and supersedes Plan 0007 Section 10's unconditional per-draw bind policy in `Atlantis Vulkan Backend` (`VulkanCommandList`). These decisions are recorded in [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md) (`Proposed`).

## Alternatives Considered

See [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md#alternatives-considered) for full rationale covering:
- Culling in `RuntimeApplication` before `prepareLiveView()` vs. inside `Renderer::drawFrame()` (rejected external compaction because it breaks parallel array alignment and duplicates culling across live/capture/deferred paths).
- Sorting by raw pointer `uintptr_t` vs. first-seen ordinals (rejected raw pointers due to ASLR non-determinism).
- Adding a new RHI-level explicit "flush descriptors" method vs. automatic pass-scoped tracking in `VulkanCommandList` (rejected RHI churn; bind elision is a pure backend optimization).
- Skipping straight to GPU-driven compute culling + `DrawIndexedIndirectCount` (rejected as a Phase 1 constraint violation).

## Testing & Verification Plan

- **CPU unit tests (`tests/renderer/`):**
  - `frustum_culling_tests.cpp`: perspective and orthographic frustums; inside, outside all 6 planes, straddling near plane, non-uniform scale, negative scale/reflection, rotation, missing `localBounds()`, non-finite matrices, inverted bounds, and `temporalFrustumClip()` edge-padding safety.
  - `draw_order_tests.cpp`: preserve all existing cases; add `Opaque`-before-`Mask` ordering, first-seen `(pipelineRank, materialRank, meshRank)` grouping, stability within ties, ASLR-independent permutation invariance, `Blend` back-to-front preservation, and shadow-caster mesh grouping.
- **Vulkan Backend GPU tests (`tests/vulkan_backend/`):**
  - Update `gpu_timing_gpu_tests.cpp` (`descriptor_set_binds == 1.0` for 3 repeated draws on the same pipeline/uniform buffer).
  - Add dedicated bind-elision GPU tests verifying: redundant pipeline/VB/IB/descriptor-set elision; multi-texture single-bind coalescing; pipeline-switch descriptor re-bind (including `P1 → P2 (0 bindings) → P1`); pass-boundary reset across two passes in one `CommandList`; and non-consecutive descriptor-set revisit under Fatal VVL.
- **Runtime & Headless Integration GPU tests (`tests/runtime/`):**
  - Verify `runtime_smoke_gpu_tests.cpp` (existing `integrated_showcase_demo` keeps `renderables_drawn == 6`, `renderables_culled == 0`), plus a new runtime culling test verifying `renderables_culled > 0`, `renderables_drawn + renderables_culled == renderables_total`, and that an off-screen directional shadow caster still casts a visible shadow onto an in-view receiver.
- **Image Regression & Fatal VVL Suites:**
  - Run all existing image regression, deferred, AO, TAA, DoF, SSGI, planar, and editor GPU suites with Fatal VVL enabled — **zero golden re-capture**.
- **Performance Gate:**
  - Run official Release Bistro `--gate --json` on `origin/main` vs. candidate and verify `verdict: "pass"`, `exit_code: 0`, with before/after counter and timing deltas documented in the implementation PR.

## Risks & Open Questions

- **Coplanar Opaque vs. Mask Z-fighting:** Sorting `Opaque` before `Mask` changes draw order between an opaque mesh and an alpha-masked mesh only if two triangles have bit-identical depth at the same pixel. Every committed image regression golden will be verified; if any synthetic golden relies on coplanar overlap, it will be surfaced explicitly before merge rather than silently regoldening.
- **Zero-binding pipelines:** Passes that bind a pipeline with `sampledTextureBindingCount == 0` and never call `bindUniformBuffer()` (e.g., `drawLocalShadow`) must not emit spurious `vkCmdBindDescriptorSets` calls. Guarding `flushDrawDescriptors()` with `descriptorBindRequested_` (reset on pipeline switch and pass boundary) handles this cleanly.
- **No open design questions remain** beyond joint human approval of Spec 0198, ADR 0239, and Plan 0198 (J1–J5).

## Out of Scope / Future Work

- Hierarchical CPU BVH / frustum-cluster culling in `World` or `Renderer` if future scenes exceed ~20k–50k renderables.
- Shared pipeline/descriptor layouts and Bindless / Descriptor Indexing (`VK_EXT_descriptor_indexing`) to further cut `pipeline_binds` and `descriptor_set_binds` across distinct materials.
- GPU-driven compute culling and `vkCmdDrawIndexedIndirectCount` (future phase).
- Tightening `tests/performance/baselines/` to lock in the post-0198 Bistro counter and timing reductions (separate baseline-refresh PR per `gate_policy.json`).
