# ADR 0239: Renderer-Owned Frustum Culling, First-Seen Ordinal Draw Sorting, and Pass-Scoped Vulkan Command-List Bind Elision

- **Status:** Proposed
- **Date:** 2026-12-15
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0198](../specs/0198-frustum-culling-draw-sorting-and-bind-elision.md) (`Draft`)
- **Related ADR(s):**
  - Extends [ADR-0022](0022-minimal-renderer-public-api-and-resource-ownership.md) and [ADR 0237](0237-renderer-scene-pipeline-and-view-orchestration-boundary.md) (`Renderer::drawFrame()` remains stateless and strictly `Core + RHI + RenderGraph` only; adds optional view/shadow frustum clip inputs and draw/cull stats)
  - Extends [ADR-0090](0090-transparency-blend-state-draw-order-and-depth-write.md) Decision 2 (refines non-blended draw ordering from raw caller order to deterministic state-sorted `Opaque`-then-`Mask` order while keeping `Blend` strictly back-to-front after all non-blended draws)
  - Preserves [ADR-0115](0115-rhi-instrumentation-boundary.md) D4 (keeps contiguous `"Opaque"` and `"Transparent"` GPU regions and `renderables_drawn` / `renderables_culled` counter semantics)
  - Supersedes Plan 0007 Section 10's unconditional per-draw `vkCmdBind*` recording simplification in `VulkanCommandList`

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

- On `origin/main` (`621c2889`), the 1080p Bistro benchmark submits all `2,909` main-pass renderables and `2,580` directional shadow casters every frame (`5,489` draw calls, `renderables_culled = 0`), issues `2,923` `vkCmdBindPipeline`, `5,489` `vkCmdBindVertexBuffers`, `5,489` `vkCmdBindIndexBuffer`, and `13,743` `vkCmdBindDescriptorSets` calls (~4.7× redundant descriptor set binds per draw), spending `~2.13 ms` `cpu_active_ms` and `~12.53 ms` `gpu_busy_ms`.
- Three architectural constraints shape how culling, sorting, and bind elision must be placed:
  1. **Parallel-array index alignment:** `AmbientOcclusionInput::receivers`, `ScreenSpaceDiffuseGiInput::materialPipelines`, and `DeferredFrameInput::aoReceivers` are parallel spans indexed by original element index in `FrameRenderParams::drawItems`. Compacting `drawItems` before `drawFrame()` would break every secondary pass unless every pass remapped indices independently.
  2. **Deterministic rendering without ASLR drift:** Sorting draws by raw `Pipeline*` / `Material*` / `Mesh*` memory addresses would vary across heap allocations and process launches, undermining reproducible frame captures and debugging.
  3. **Vulkan 1.0 recording validity:** `VulkanCommandList` uses non-`UPDATE_AFTER_BIND` descriptor sets (`VUID-vkCmdBindDescriptorSets-commandBuffer-recording`) and must respect Vulkan Spec §14.2.2 pipeline-layout compatibility when switching pipelines. Meanwhile, Phase 1 constraints ([AGENTS.md](../../AGENTS.md#phase-1-constraints-do-not-silently-expand-these)) forbid prematurely scaffolding GPU-driven indirect rendering or Bindless / Descriptor Indexing.

## Decision

1. **D1 — Index-Preserving Frustum Culling Ownership Inside `Renderer::drawFrame()`.**
   - Unify the 6-plane Vulkan `[0, 1]` homogeneous clip-space OBB test (currently duplicated in `planar_reflection.cpp` and `renderer.cpp`) into one shared `Atlantis Renderer` helper (`overlapsViewFrustum`) that conservatively keeps items with missing/invalid bounds or non-finite transforms.
   - Add optional, defaulted `primaryFrustumClip` and `shadowFrustumClip` to `FrameRenderParams`, and return `FrameDrawStats{primaryDrawn, primaryCulled, shadowCasterDrawn, shadowCasterCulled}` as a defaulted trailing field on `FrameEndStates`.
   - Perform primary-view culling inside `Renderer::drawFrame()` when producing the `drawOrder` index list (leaving `params.drawItems` and all parallel effect spans index-aligned), using `temporalFrustumClip()` when TAA jitter is active.
   - Perform directional shadow-caster culling strictly against `shadowFrustumClip`, independent of `primaryFrustumClip`, so off-screen objects still cast shadows into the primary view.
   - Keep `renderables_drawn` and `renderables_culled` profiling counters driven by `FrameEndStates::stats` in `RuntimeApplication::runFrame()`.

2. **D2 — Deterministic First-Seen Ordinal State Sorting for Non-Blended Draws.**
   - Refine [ADR-0090](0090-transparency-blend-state-draw-order-and-depth-write.md) Decision 2: visible non-blended primary draws are stably sorted by `(alphaBucket [Opaque=0, Mask=1], pipelineRank, materialRank, meshRank, originalIndex)`, where each rank is the caller-order first-seen ordinal (`0, 1, 2, ...`) of the item's effective `rhi::Pipeline*`, `Material*`, and `Mesh*` — never a raw pointer address.
   - Visible non-blended directional shadow casters are stably sorted by `(meshRank, originalIndex)` using first-seen mesh ordinals.
   - Visible `MaterialAlphaMode::Blend` draws remain strictly after all non-blended draws in farthest-first back-to-front order (unchanged from ADR-0090 Decision 2), preserving contiguous `"Opaque"` and `"Transparent"` GPU regions (ADR-0115 D4).
   - Defaulted `DrawSortInput` fields preserve exact caller order for legacy `computeDrawOrder()` callers.

3. **D3 — Pass-Scoped Bind Elision and Draw-Time Descriptor-Set Coalescing in `VulkanCommandList`.**
   - Supersede Plan 0007 Section 10's "re-bind every draw item unconditionally" simplification inside `VulkanCommandList` without altering `Atlantis RHI`'s public `CommandList` interface.
   - Track pass-scoped active `VkPipeline`, vertex `VkBuffer`, index `(VkBuffer, VkIndexType)`, `VkDescriptorSet`, `VkPipelineLayout`, `descriptorBindRequested_`, and `descriptorWritesDirty_`, resetting all tracked pass bind state at every `beginRendering*()` and `endRendering()`.
   - Elide redundant `vkCmdBindPipeline`, `vkCmdBindVertexBuffers`, and `vkCmdBindIndexBuffer` commands when the active pass binding already matches. Whenever `vkCmdBindPipeline` switches to a different `VkPipeline`, clear the tracked active descriptor set/layout and pending descriptor flags to uphold Vulkan Spec §14.2.2 pipeline-layout compatibility.
   - In non-isolated mode, defer `vkCmdBindDescriptorSets` from `bindUniformBuffer()`, `bindTexture(...)`, and `bindDepthTexture(...)` into a single `flushDrawDescriptors()` check in both `drawIndexed(...)` overloads, emitting `vkCmdBindDescriptorSets` at most once per draw and only when `descriptorBindRequested_` is true and the active set/layout changed or a descriptor write occurred since the last bind. Keep `uniformBufferMemo_`, `textureDescriptorMemos_`, and `isolated()` (`bindIsolatedDrawSet()`) semantics intact.
   - Profiling counters (`pipeline_binds`, `vertex_buffer_binds`, `index_buffer_binds`, `descriptor_set_binds`) continue counting emitted Vulkan bind calls; existing backend counter tests (`tests/vulkan_backend/gpu_timing_gpu_tests.cpp`) are updated to verify elided counts.

4. **D4 — Explicit Phase 1 Scope Boundary.**
   - Defer GPU-driven compute culling (`vkCmdDrawIndexedIndirectCount`), Bindless / Descriptor Indexing, spatial BVH trees in `World`, and multi-threaded secondary command buffers to future specs. This ADR optimizes the existing Phase 1 CPU-submitted Vulkan 1.0 path without leaking future-phase abstractions into `RHI`, `RenderGraph`, `Renderer`, or `World`.

## Consequences

### Positive

- Large, immediate reductions in Bistro `draw_calls`, `pipeline_binds`, `vertex_buffer_binds`, `index_buffer_binds`, `descriptor_set_binds` (eliminating ~4.7× redundant per-slot binds even on unsorted passes), `cpu_active_ms`, and `gpu_busy_ms`.
- One single source of truth for Vulkan `[0, 1]` frustum-OBB math across primary, directional-shadow, local-shadow, and planar-reflection views.
- 100% deterministic draw order independent of ASLR heap addresses.
- Zero changes to `Atlantis RHI`, `Atlantis World`, `Atlantis RenderGraph`, module link closures, or image regression goldens.

### Negative / Trade-offs

- Adds one linear $O(N)$ frustum-test + ordinal-ranking pass and $O(V \log V)$ `std::stable_sort` over visible items in `Renderer::drawFrame()`, negligible (~tens of microseconds at ~3k items) compared to saved Vulkan command recording and GPU rasterization.
- `Opaque` draws now execute before `Mask` draws even if a scene listed a `Mask` entity earlier; valid scenes with non-coplanar geometry remain bit-identical while gaining Early-Z rejection.
- `VulkanCommandList` carries ~80 bytes of pass-scoped bind-tracking state and relies on `beginRendering*()` / `endRendering()` to bound pass state cleanly; all draw passes in Atlantis execute inside `render_graph::execute()`'s `beginRendering`..`endRendering` scope.

## Alternatives Considered

1. **Cull and compact `drawItems` in `RuntimeApplication` before `prepareLiveView()`:** Rejected. Compacting `drawItems` early breaks shared shadow/planar/local-shadow caster inputs (which must include off-screen primary items), forces every caller (`RuntimeApplication`, `frame_capture.cpp`, tests) to duplicate TAA-aware frustum math, and complicates `aoReceivers` / `diffuseGi` index ownership.
2. **Sort opaque draws by raw pointer (`reinterpret_cast<uintptr_t>(pipeline)`) or hash:** Rejected. Raw pointer values depend on ASLR and allocator reuse, producing non-deterministic draw orders across runs. First-seen caller-order ordinals achieve identical grouping with 100% determinism and zero memory-address dependence.
3. **Move bind elision into `Renderer` instead of `VulkanCommandList`:** Rejected. `VulkanCommandList` already owns per-recording descriptor memos (`uniformBufferMemo_`, `textureDescriptorMemos_`) and serves every pass in the engine (`draw`, `shadow`, `point_shadow`, `planar_reflection`, `ao_camera_depth`, `OpaqueRecords`, `ui_overlay`, `viewport_overlay`) automatically. Placing elision in `VulkanCommandList` also coalesces the 4–7 per-slot `vkCmdBindDescriptorSets` calls inside a single `drawOne()`, which `Renderer` cannot avoid while calling `bindUniformBuffer()` and `bindTexture()` separately.
4. **Jump directly to GPU-driven compute culling or Bindless descriptors:** Rejected. Violates Phase 1 constraints in [AGENTS.md](../../AGENTS.md#phase-1-constraints-do-not-silently-expand-these) and the Vulkan 1.0 floor ([ADR-0028](0028-shader-system-source-language-and-compiler.md)).
