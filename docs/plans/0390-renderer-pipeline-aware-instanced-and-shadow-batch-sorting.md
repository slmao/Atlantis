# Plan 0390: Renderer Pipeline-Aware Instanced & Shadow Batch Sorting

- **Spec:** [Spec 0390](../specs/0390-renderer-pipeline-aware-instanced-and-shadow-batch-sorting.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved (2027-01-02; Option A — 5×3 paired + 2-min soak Xiaomi 14 A/B verification in one PR; renumbered `0389 -> 0390` after PR #837)

## Milestones & Sequencing

`M1` → `M2` → `M3`:
1. **M1 (`Spec R1–R3`):** Write Spec 0390 / Plan 0390 / ADR 0415 + `docs/specs/README.md` row; add default-initialized `pipelineRank = 0` to `ShadowCasterSortInput` in `draw_order.h` and sort by `(pipelineRank, meshRank)` in `draw_order.cpp`; update `drawOrderFor`, `buildDirectionalCascadeBatches`, and `shadowCasterOrderFor` in `renderer.cpp` with effective-pipeline rank assignment (main, deferred opaque, single shadow, 4-cascade CSM opaque & mask) and flat first-seen rank tables.
2. **M2 (`Spec R4` unit & desktop tests):** Extend `tests/renderer/draw_order_tests.cpp` with pipeline-switch regression tests (Forward main `6 → 2`, 4-cascade CSM `24 → 8`, `count == 1` fallback, CSM mask deterministic rank, `Blend`/`Additive` invariants); build and run `atlantis_renderer_tests` + VVL=0 checks.
3. **M3 (`Spec R4` desktop perf gate + Xiaomi 14 A/B + PR):** Run mandatory Windows `atlantis_runtime --gate`; cross-compile Android `arm64-v8a` `libatlantis_runtime_capi.so` and run Xiaomi 14 (`b4c5620a`) `5×3` paired + 2-min soak A1 campaign (`VVL = 0`, `SSIM = 1.0`, `--recompute-dir`) comparing against the `d03ba23e` baseline; run governance checks and open PR.

## Files / Modules Touched

- **Docs:** `docs/specs/0390-renderer-pipeline-aware-instanced-and-shadow-batch-sorting.md`, `docs/plans/0390-renderer-pipeline-aware-instanced-and-shadow-batch-sorting.md`, `docs/adr/0415-pipeline-aware-instanced-and-shadow-draw-order.md`, `docs/specs/README.md`.
- **Renderer:** `src/renderer/include/atlantis/renderer/draw_order.h`, `src/renderer/src/draw_order.cpp`, `src/renderer/src/renderer.cpp`.
- **Tests:** `tests/renderer/draw_order_tests.cpp`.

## Verification Checklist

- [ ] `atlantis_renderer_tests` (incl. new pipeline-switch & CSM shadow sort cases) pass 100% with zero warnings.
- [ ] Mandatory Windows `atlantis_runtime --gate` passes (no desktop frame-path regression) with `VVL = 0`.
- [ ] Android `arm64-v8a` `libatlantis_runtime_capi.so` rebuilt cleanly and verified on physical Xiaomi 14 (`b4c5620a`): `VVL = 0`, 24/24 `SSIM = 1.0`, `HR-1K` `301..900` `1000/1000/1000`, `5×3` paired before-vs-after `cpuRec`/`gpu`/`P95`/`P99`, 2-min soak, and `--recompute-dir` `matchesSaved = true`.
- [ ] Governance clean: zero shader / `vulkan_backend` / C ABI / C# / `p3_config.json` diffs, `git diff --check`, Markdown links (`0` broken).

## Rollback & Definition of Done

Revert PR cleanly (self-contained in `src/renderer/` + `tests/renderer/`). Follows [definition-of-done.md](../process/definition-of-done.md).
