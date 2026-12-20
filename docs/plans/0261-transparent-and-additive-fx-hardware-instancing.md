# Plan 0261 — Transparent & Additive FX Hardware GPU Instancing

- **Spec:** [Spec 0261](../specs/0261-transparent-and-additive-fx-hardware-instancing.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** slmao, 2026-12-21, joint approval of Spec 0261, Plan 0261, and ADR 0298 authorizing implementation through verification and PR

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0261](../specs/0261-transparent-and-additive-fx-hardware-instancing.md) and [ADR 0298](../adr/0298-additive-alpha-mode-and-transparent-hardware-instancing.md) end-to-end: add `ColorBlendMode::Additive` and `MaterialAlphaMode::Additive`, introduce 3-phase deterministic draw ordering (`Opaque/Mask → Blend → Additive`), and enable zero-new-shader static-mesh hardware instancing for both `Blend` and `Additive` across Forward and Deferred transparent passes (`drawBlends()`).

## Milestones / Task Breakdown

1. **M1 — RHI & Vulkan Backend `ColorBlendMode::Additive` (`Spec 0261 R1`, `ADR 0298 D1`):**
   - Add `ColorBlendMode::Additive` to `src/rhi/include/atlantis/rhi/types.h`.
   - Add the explicit `case ColorBlendMode::Additive:` in `VulkanDevice::createPipeline()` (`src/vulkan_backend/src/vulkan_device.cpp`): `srcColor = SRC_ALPHA`, `dstColor = ONE`, `colorOp = ADD`, `srcAlpha = ZERO`, `dstAlpha = ONE`, `alphaOp = ADD`.

2. **M2 — Asset System & Runtime `MaterialAlphaMode::Additive` (`Spec 0261 R2`, `ADR 0298 D1`):**
   - Add `MaterialAlphaMode::Additive` to `src/asset_system/include/atlantis/asset_system/material_types.h`.
   - Support `"additive"` / `MaterialAlphaMode::Additive` in `src/asset_system/src/asset_system_schema.cpp`, `material_source.cpp`, `material_metadata.cpp`, and binary field value `3` (offset `108`, 124-byte `schema_version = 9` unchanged; reject `>= 4` as `UnknownAlphaMode`) in `material_artifact.cpp` + doc comment in `material_artifact.h`.
   - Add `MaterialAlphaMode::Additive` and `isTransparentAlphaMode(MaterialAlphaMode)` to `src/renderer/include/atlantis/renderer/material.h`.
   - Add `case MaterialAlphaMode::Additive:` to `alphaModeRealizationFor()` in `src/runtime/src/material_realization.cpp` (`ColorBlendMode::Additive`, `depthWriteEnabled = false`, `CullMode::None`, `premultiplyDiffuseAlpha = false`, `renderer::MaterialAlphaMode::Additive`).
   - Update transparent-pass predicates across `src/renderer/src/{deferred_frame.cpp,renderer.cpp,scene_render_pipeline.cpp,view_effects.cpp}` and `src/runtime/src/{deferred_opaque_probe.cpp,frame_capture.cpp,material_realization.cpp}` to use `isTransparentAlphaMode(...)` (while keeping planar reflection receivers `Blend`-only and `view_effects.cpp`'s local-shadow receiver pipeline creation aware of `Additive` blend + `CullMode::None` + no `constantId = 1`).
   - Update unit tests in `tests/asset_system/{asset_system_schema_tests,material_artifact_tests,material_metadata_tests,material_source_tests}.cpp` and `tests/runtime/material_realization_tests.cpp`.

3. **M3 — 3-Phase Deterministic Draw Order (`Spec 0261 R3`, `ADR 0298 D2`):**
   - Add `bool additive = false;` to `DrawSortInput` (`src/renderer/include/atlantis/renderer/draw_order.h`).
   - Update `computeDrawOrder()` (`src/renderer/src/draw_order.cpp`) to emit: (1) non-transparent state-sorted, (2) `Blend` back-to-front by squared camera distance, (3) `Additive` stably state-sorted by `(pipelineRank, materialRank, meshRank)`.
   - Update `drawOrderFor()` (`src/renderer/src/renderer.cpp`) to populate `additive = true` + `(pipelineRank, materialRank, meshRank)` for `Additive` items and `blended = true` + `worldSortPoint` for `Blend` items.
   - Extend CPU unit tests in `tests/renderer/draw_order_tests.cpp`.

4. **M4 — Transparent Hardware Instancing in `SceneRenderPipeline` & `Renderer::drawFrame()` (`Spec 0261 R4–R5`, `ADR 0298 D3–D4`):**
   - Update `SceneRenderPipeline::buildInstancedMaterialPipeline()` (`src/renderer/src/view_effects.cpp`) to build `Forward` and `ForwardLocalShadow` instanced pipelines for `Blend` (`PremultipliedAlpha` / `AlphaBlend` for `lit_textured`, `CullMode::Back` for PBR, `depthWriteEnabled = false`, `constantId = 1 -> 1U` for PBR) and `Additive` (`ColorBlendMode::Additive`, `CullMode::None`, `depthWriteEnabled = false`, no `constantId = 1`), reusing existing `instanced/*` vertex SPIR-Vs (`0` new shaders) and rejecting Deferred/AO variants cleanly.
   - Update `SceneRenderPipeline::prepareInstancing()` (`src/renderer/src/view_effects.cpp`) so static non-planar transparent items select `ForwardLocalShadow` / `Forward` regardless of `deferredActive`, while retaining O(N) zero-overhead lazy allocation (`0 B` / `0` pipelines when no repeated `(material, mesh, variant)` exists) and keeping shadow casters excluding all transparent items.
   - Update `Renderer::drawFrame()` (`src/renderer/src/renderer.cpp`) so both Forward `record()` and `drawBlends()` (`DeferredBlend`, `taa_blended_composite`, `dof_blended_composite`, `ssgi_diffuse_composition`) coalesce contiguous runs of `>= 2` eligible transparent items into `drawInstancedBatch()`, cleanly falling back to `drawOne()` for singleton runs (`run.size() < 2`), planar receivers, skinned transparent items, or capacity exhaustion.
   - Extend recording-fake unit tests in `tests/renderer/draw_order_tests.cpp` and pipeline tests in `tests/renderer/scene_render_pipeline_tests.cpp`.

5. **M5 — GPU Verification, Image Regression, Bistro Perf Gate & Tidefront Proof (`Spec 0261 R6`):**
   - Extend `tests/vulkan_backend/instancing_gpu_tests.cpp` with `Additive` blend-state/commutativity verification, Forward & Deferred (`DeferredBlend`) instanced `Blend` + `Additive` pixel-parity tests (`maxChannelDiff <= 1`), draw-call reduction assertions, zero-overhead unique-transparent check, and Fatal VVL cleanliness.
   - Run relevant CTest suites (`asset_system`, `rhi`, `renderer`, `vulkan_backend`, `runtime`, `image_regression`), confirm `tests/renderer/module_boundary_tests.cpp` passes, and run the Bistro Release profiling performance gate (`--gate --applies` and `--gate --json`).
   - Restage `build/dist/atlantis-sdk-win-x64` and validate `Tidefront 10K` with `alpha_mode: additive` on its 6 glowing FX materials (`mainPassDraws` collapse `55–77 → ~20–25`, `GC=(0,0,0)`, `VVL_HITS=0`).

## Files / Modules Touched (expected)

- **Atlantis RHI:**
  - `src/rhi/include/atlantis/rhi/types.h`
- **Atlantis Vulkan Backend:**
  - `src/vulkan_backend/src/vulkan_device.cpp`
- **Atlantis Asset System:**
  - `src/asset_system/include/atlantis/asset_system/material_types.h`
  - `src/asset_system/include/atlantis/asset_system/material_artifact.h`
  - `src/asset_system/src/asset_system_schema.cpp`
  - `src/asset_system/src/material_source.cpp`
  - `src/asset_system/src/material_metadata.cpp`
  - `src/asset_system/src/material_artifact.cpp`
- **Atlantis Renderer:**
  - `src/renderer/include/atlantis/renderer/material.h`
  - `src/renderer/include/atlantis/renderer/draw_order.h`
  - `src/renderer/src/draw_order.cpp`
  - `src/renderer/src/renderer.cpp`
  - `src/renderer/src/deferred_frame.cpp`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/src/view_effects.cpp`
- **Atlantis Runtime:**
  - `src/runtime/src/material_realization.cpp`
  - `src/runtime/src/deferred_opaque_probe.cpp`
  - `src/runtime/src/frame_capture.cpp`
- **Tests:**
  - `tests/asset_system/asset_system_schema_tests.cpp`
  - `tests/asset_system/material_source_tests.cpp`
  - `tests/asset_system/material_metadata_tests.cpp`
  - `tests/asset_system/material_artifact_tests.cpp`
  - `tests/runtime/material_realization_tests.cpp`
  - `tests/renderer/draw_order_tests.cpp`
  - `tests/renderer/scene_render_pipeline_tests.cpp`
  - `tests/vulkan_backend/instancing_gpu_tests.cpp`
- **Docs (upon approval / PR):**
  - `docs/specs/0261-transparent-and-additive-fx-hardware-instancing.md`
  - `docs/plans/0261-transparent-and-additive-fx-hardware-instancing.md`
  - `docs/adr/0298-additive-alpha-mode-and-transparent-hardware-instancing.md`
  - `docs/specs/README.md`

## Sequencing & Dependencies

`M1` (`ColorBlendMode::Additive`) unlocks `M2` (`MaterialAlphaMode::Additive` + realization + transparent classification), which together with `M3` (3-phase `computeDrawOrder()`) unlocks `M4` (transparent instancing in `SceneRenderPipeline` and `Renderer::drawFrame()`), followed by `M5` (GPU tests, image regression, Bistro Release gate, SDK restage, and `Tidefront 10K` validation).

## Verification Checklist

- [x] Unit tests (`Spec 0261 R1–R5`): `atlantis_asset_system_tests` (`665/665`, `125,314` assertions), `atlantis_rhi_tests` (`30/30`, `183` assertions), `atlantis_renderer_tests` (`72/72`, `4,744` assertions; includes `draw_order_tests`, `scene_render_pipeline_tests`, `module_boundary_tests`), and `atlantis_runtime_tests` (`476/476`, `84,740` assertions; includes `material_realization_tests`) all pass.
- [x] Headless GPU integration tests (`Spec 0261 R1, R4, R5, R6`): `atlantis_vulkan_backend_gpu_tests "[instancing],[skinning]"` passes `8/8` test cases (`1,055` assertions) under Fatal VVL (`ATLANTIS_VULKAN_VALIDATION_FATAL=1`), verifying `Additive` blend commutativity & `CullMode::None`, Forward + `DeferredBlend` instanced `Blend`/`Additive` pixel parity (`maxDiff <= 1`), draw-call collapse (`12 -> 6` main draws, `2 -> 1` shadow draws), and zero-overhead unique-transparent check (`0 B`, `0` pipelines).
- [x] Image regression tests (`Spec 0261 R6`): `atlantis_image_regression_gpu_tests` passes `163/163` test cases (`219,514` assertions) under Fatal VVL without golden regeneration.
- [x] Vulkan Validation Layers clean (`Spec 0261 R6`): `VVL_HITS=0` across all headless GPU tests, image regression tests, and live `Tidefront 1K/10K` runs.
- [x] Release performance gate & downstream proof (`Spec 0261 R6`): `--gate --applies` confirms `applies: true`; `--gate --json` reports `incomparable` solely due to host AMD driver bump (`2.0.424` vs committed RX 7900 XT baseline `2.0.416`, baseline untouched); direct Release Profiling Bistro 1080p benchmarks report Forward `draw_calls = 921`, `cpu_active_ms = 1.78 ms`, `gpu_busy_ms = 8.28 ms` and Deferred `draw_calls = 923`, `cpu_active_ms = 1.69 ms`, `gpu_busy_ms = 7.37 ms`; restaged SDK `Tidefront 10K` with 108 VFX slots (`6` additive + `1` blend) collapses `mainPassDraws` from `55–77` (peak `90`) down to **`20` (peak `21`)** (`shadowDraws = 4`), improving `10K ArtilleryBlitz Focus` from `11.49 ms / 6.96 ms GPU` to **`10.90 ms / 6.54 ms GPU`** with `GC=(0,0,0)` and `VVL_HITS=0`.

## Rollback Plan

Revert the PR commit(s) as a single unit. Because `schema_version = 9` and the 124-byte `.amat` binary layout are unchanged, existing cooked `Opaque`/`Mask`/`Blend` assets and goldens require no migration; any downstream `.material.txt` using `alpha_mode: additive` would revert to `alpha_mode: blend`.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Deltas specific to this plan: None.
