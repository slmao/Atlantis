# Plan 0228 — Deferred AO Alpha-Cutout (`Mask`) Inclusion and Main-Depth Reuse

- **Spec:** [Spec 0228](../specs/0228-deferred-ao-alpha-cutout-inclusion-and-main-depth-reuse.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Approved in PR #628 (`b84409f4`)

## Objective

Implement Spec 0228 R1–R3: allow `MaterialAlphaMode::Mask` (`PbrDirectLit` + `Ibl`) materials to receive Deferred screen-space AO and reuse `deferred_depth` (`DeferredAoDepth::Main`) instead of forcing the redundant `ao_camera_depth` prepass, then run full CTest/image-regression/perf-gate verification and Bistro P5.28 5-view live verification.

## Milestones / Task Breakdown

1. **R1/R2 — Deferred AO Classification (`Atlantis Renderer`)**:
   - In `src/renderer/src/deferred_frame.cpp`, update `receivesAmbientOcclusion()` to accept `MaterialAlphaMode::Opaque` and `MaterialAlphaMode::Mask` (`alphaMode != MaterialAlphaMode::Blend`), retaining all existing `Ibl`, `PbrDirectLit`, packed-MR/material-AO, and local-shadow guards.
   - In `SceneRenderPipeline::classifyDeferredAo()`, remove `material.alphaMode() != MaterialAlphaMode::Opaque` from the `filteredDepth` trigger so visible `PbrDirectLit` `Mask` items keep `DeferredAoDepth::Main` (empty `depthCasters`, reusing `deferred_depth`), while visible non-`PbrDirectLit` passthrough items retain `DeferredAoDepth::Filtered`.
   - Make `SceneRenderPipeline::classifyDeferredAo` `static` in `scene_render_pipeline.h` (source-compatible with existing member calls) so pure unit tests can exercise it directly.
2. **R1/R2/R3 — Unit & GPU Tests**:
   - Add unit tests in `tests/renderer/scene_render_pipeline_tests.cpp` covering `Opaque`, `Mask`, `Blend`, and passthrough combinations in `classifyDeferredAo()`.
   - Add `[spec0228]` Deferred GPU test in `tests/runtime/runtime_smoke_gpu_tests.cpp` verifying `DeferredAoDepth::Main` selection (no `ao_camera_depth`), `Mask` AO self-occlusion and alpha-tested occlusion onto an adjacent wall (discarded texels do not occlude), and Fatal VVL cleanliness.
3. **Full Verification, Bistro P5.28 Live Capture & Gates**:
   - Run full non-GPU + GPU CTest suites and `161/161` image regressions (zero golden refresh; `shader_manifest.json` unchanged at `149`).
   - Run Bistro P5.28 5-view live verification (`01`–`05`, unchanged P5.27 scenes), verify `ao_camera_depth` is gone in `meta.json` on `01`–`03`, extract live `ao_resolve` buffers vs Unity, and inspect 5-view + AO comparison plates.
   - Run `--gate --applies`, formal perf gate (`--gate --scene integrated_showcase_demo --json`), and record Android build note.

## Files / Modules Touched (expected)

- **Renderer:** `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`, `src/renderer/src/deferred_frame.cpp`
- **Tests:** `tests/renderer/scene_render_pipeline_tests.cpp`, `tests/runtime/runtime_smoke_gpu_tests.cpp`

## Sequencing & Dependencies

1 → 2 → 3. Zero shader, schema, asset-format, World, or SDK dependencies.

## Verification Checklist

- [x] Unit tests (R1, R2): `classifyDeferredAo()` marks `Opaque` and `Mask` `PbrDirectLit` + `Ibl` draws as receivers, selects `DeferredAoDepth::Main` for `Opaque` + `Mask`, excludes `Blend`, and retains `DeferredAoDepth::Filtered` for visible passthrough draws.
- [x] GPU tests (R1, R2, R3): Existing `[spec0212]`, `[spec0214]`, `[spec0224]` pass unchanged; new `[spec0228]` verifies `DeferredAoDepth::Main` (no `ao_camera_depth`), alpha-tested `Mask` occlusion and receiving, and Fatal VVL clean.
- [x] Image regression: `161/161` existing goldens pass unchanged (**zero golden refresh**); `shader_manifest.json` stays `149`.
- [x] Full non-GPU & GPU CTest suites pass under Fatal VVL.
- [x] Bistro P5.28 live 5-view verification: `ao_camera_depth` absent in `01`–`03` `meta.json`, Exterior AO corr rises (`~0.83–0.86`), `V02` improves `≈ 1.5–2.0 RGB8`, 5V MAE `< 11.1`, Interior `04`/`05` unchanged, `0` bad HDR.
- [x] Gates: `--gate --applies`, `--gate --scene integrated_showcase_demo --json` (honest verdict/exit report), Android build note.

## Rollback Plan

Revert the implementation PR (single-module change in `deferred_frame.cpp`); no persisted scene/artifact formats or goldens are affected.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md), with zero golden refresh expected.
