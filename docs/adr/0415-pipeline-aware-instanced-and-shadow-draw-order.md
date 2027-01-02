# ADR 0415: Pipeline-Aware Instanced & Shadow Draw Order

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** slmao
- **Related Spec:** [Spec 0390](../specs/0390-renderer-pipeline-aware-instanced-and-shadow-batch-sorting.md)
- **Extends:** [ADR 0239](0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md), [ADR 0298](0298-additive-alpha-mode-and-transparent-hardware-instancing.md)

## Context

Physical Android A1 profiling on Xiaomi 14 (`Snapdragon 8 Gen 3 / Adreno 750`, Spec 0388) exposed that offline `O2` static mesh deduplication (`count = 2` pairs) caused `drawOrderFor()` and `buildDirectionalCascadeBatches()` to interleave non-instanced single draws with instanced batches because sort keys used only the non-instanced base pipeline (main pass) or `meshRank` alone (shadows). On tile-based GPUs where pipeline switches also invalidate pass-scoped descriptor set tracking (`VulkanCommandList::bindPipeline`), this caused up to 29 pipeline binds/frame instead of the 10-bind minimum, adding ~0.30 ms CPU record and ~0.50 ms GPU overhead on `HarborRush` `HR-1K`.

## Decision

- **D1 — Effective-Pipeline `pipelineRank` in `drawOrderFor()`:** Compute `DrawSortInput::pipelineRank` for non-`Blend` draws from the actual pipeline that will be bound (`skinning`, eligible `count >= kMinInstancedBatchSize` `instancing`, or standard `effectivePrimaryPipeline`), keeping `kMinInstancedBatchSize = 2`, `Blend` back-to-front depth order, and deterministic ASLR-independent first-seen tie breaking unchanged across all platforms.
- **D2 — Additive `ShadowCasterSortInput::pipelineRank` & Deterministic Shadow Batching:** Extend `ShadowCasterSortInput` with default-initialized `std::uint32_t pipelineRank = 0;` and sort stably by `(pipelineRank, meshRank)` so single shadow maps and all 4 CSM cascades group non-instanced (`0`), instanced (`1`), and skinned (`2`) opaque casters contiguously, and sort CSM mask casters by deterministic first-seen effective pipeline rank rather than raw pointer order. Use flat first-seen lookup tables in place of per-frame `std::unordered_map` hash nodes.

## Consequences

- **Positive:** Cuts Forward main-pass and 4-cascade CSM shadow pipeline switches to the theoretical per-pass minimum on desktop and mobile GPUs alike, removes per-frame sort hash-node allocations, eliminates raw pointer ordering in CSM mask shadows, and preserves bit-identical visual output (`+0 B` VRAM, zero shader/backend/ABI changes).
- **Trade-offs:** Adds one linear O(N) visible-batch pre-count pass only when instancing is active in the frame.

## Alternatives Considered

- *Raising `kMinInstancedBatchSize` on Android (`#ifdef __ANDROID__`):* rejected because it introduces platform-specific batching divergence while leaving interleaved pipeline switches unresolved whenever `count >= threshold`.
- *Sorting only inside `VulkanCommandList` or reordering draw items post-sort:* rejected because `Renderer` already owns deterministic state sorting (`ADR 0239`) and fixing the sort key directly keeps all passes (Forward, Deferred, Shadows) unified and RHI-agnostic.
