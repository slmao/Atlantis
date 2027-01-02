# Spec 0390: Renderer Pipeline-Aware Instanced & Shadow Batch Sorting

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0390](../plans/0390-renderer-pipeline-aware-instanced-and-shadow-batch-sorting.md)
- **Related ADR(s):** [ADR 0415](../adr/0415-pipeline-aware-instanced-and-shadow-draw-order.md) (Accepted; extends [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md) & [ADR 0298](../adr/0298-additive-alpha-mode-and-transparent-hardware-instancing.md))

## Summary

Eliminate interleaved non-instanced vs. instanced/skinned graphics pipeline switches in Forward Main, Deferred Opaque, Single Directional Shadow, and 4-Cascade Directional Shadow (CSM) passes by sorting draw items using their actual effective bound pipeline (`pipelineRank`), and replace per-frame `std::unordered_map` hash-node allocations in the sort hot paths with flat first-seen rank tables (`+0 B` VRAM, zero shader / Vulkan backend / C ABI / C# changes, bit-identical rendered pixels).

## Non-Goals

- Changing `kMinInstancedBatchSize` (`2`), adding platform-specific `#ifdef __ANDROID__` divergence, or altering `Blend` back-to-front depth sorting.
- Modifying `shaders/`, `src/vulkan_backend/`, C ABI, or managed C# code.

## Requirements

- **R1 — Effective-Pipeline Main Pass Sorting (`ADR 0415 D1`):**
  - Pass `instancing`, `skinning`, and `windActive` into `drawOrderFor()`.
  - Pre-count visible eligible instanced batch sizes using the exact same eligibility and run-break keys as the draw loops (`(instPipeline, material, mesh, windProfile, localShadowPipeline, aoBinding)`), keeping `count < kMinInstancedBatchSize` fallback items assigned to their non-instanced base pipeline.
  - Assign `DrawSortInput::pipelineRank` from the actual bound pipeline (`skinning->mainPipelinesByDrawItem[i]`, eligible `instancing->mainPipelinesByDrawItem[i]`, or `effectivePrimaryPipeline(...)`) for non-`Blend` (`Opaque`, `Mask`, `Additive`) draws, preserving exact `Blend` back-to-front ordering and deterministic ASLR-independent first-seen tie breaking.
- **R2 — Pipeline-Aware Shadow & CSM Cascade Sorting (`ADR 0415 D2`):**
  - Add default-initialized `std::uint32_t pipelineRank = 0;` to `ShadowCasterSortInput` (`src/renderer/include/atlantis/renderer/draw_order.h`), keeping legacy callers 100% source- and behavior-compatible.
  - Update `computeShadowCasterOrder()` to stably sort visible casters by `(pipelineRank, meshRank)`.
  - Update `buildDirectionalCascadeBatches()` and `shadowCasterOrderFor()` to count visible shadow-run sizes per cascade/pass and group non-instanced (`0`), instanced (`1`), and skinned (`2`) opaque casters contiguously, and sort CSM `maskOrder` deterministically by first-seen effective mask pipeline rank (removing raw pointer `<` ordering).
- **R3 — Zero Hash-Node Churn & Visual Invariance:**
  - Replace per-frame `std::unordered_map` rank/count lookups in `drawOrderFor`, `buildDirectionalCascadeBatches`, and `shadowCasterOrderFor` with contiguous flat first-seen rank/count tables (`+0 B` VRAM, zero per-entry heap nodes).
  - Rendered pixel output remains visually equivalent (`SSIM = 1.0`, `MAE = 0` on `HarborRush`).
- **R4 — Verification:**
  - Add GPU-free unit tests in `tests/renderer/draw_order_tests.cpp` covering `computeShadowCasterOrder` `(pipelineRank, meshRank)` grouping, interleaved single + `>=2` instanced opaque draws reducing main-pass `bindPipeline` switches (`6 → 2`) and 4-cascade CSM switches (`24 → 8`), `count == 1` non-null instanced fallback staying with standard pipeline, and `Blend`/`Additive` ordering invariants.
  - Pass desktop `atlantis_renderer_tests`, `VVL = 0`, mandatory Windows `atlantis_runtime --gate` performance gate, and physical Xiaomi 14 (`Adreno 750`) before-vs-after `5×3` paired `HR-Play`/`HR-1K` + 2-min soak + `VVL = 0` + `SSIM = 1.0` verification.

## Architectural Impact

**Yes** — see [ADR 0415](../adr/0415-pipeline-aware-instanced-and-shadow-draw-order.md) (Accepted).
