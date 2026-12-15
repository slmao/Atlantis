# Plan 0198 — CPU Frustum Culling, Deterministic State-Sorted Draw Submission, and Command-List Bind Elision

- **Spec:** [Spec 0198](../specs/0198-frustum-culling-draw-sorting-and-bind-elision.md)
- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-15)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0198](../specs/0198-frustum-culling-draw-sorting-and-bind-elision.md) R1–R5 and [ADR 0239](../adr/0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md) D1–D4 across four ordered milestones: unify Vulkan `[0, 1]` frustum-OBB testing and deterministic first-seen state sorting in `Atlantis Renderer`; wire primary and directional-shadow frustum culling and real draw/cull stats through `Renderer`, `SceneRenderPipeline`, `RuntimeApplication`, and `frame_capture.cpp`; implement pass-scoped bind elision and draw-time descriptor-set coalescing in `VulkanCommandList`; and verify correctness, Fatal-VVL cleanliness, zero golden re-capture, and Release Bistro performance gate improvements.

## Joint Review Decisions (J1–J5)

- **J1 — Unified Conservative Frustum Culling Inside `Renderer::drawFrame()` (R1, ADR 0239 D1):** Add `overlapsViewFrustum()` in `Atlantis Renderer` (unifying `planar_reflection.cpp` and `renderer.cpp`), add optional `primaryFrustumClip` and `shadowFrustumClip` on `FrameRenderParams` and `FrameDrawStats` on `FrameEndStates`, cull primary draws via filtered `drawOrder` (preserving parallel-array index alignment and TAA-jitter padding), cull directional shadow casters independently against `shadowFrustumClip`, and drive `renderables_drawn` / `renderables_culled` from `FrameEndStates::stats`.
- **J2 — Deterministic First-Seen Ordinal Sorting (R2, ADR 0239 D2):** Sort visible non-blended primary draws stably by `(alphaBucket [Opaque=0, Mask=1], pipelineRank, materialRank, meshRank, originalIndex)` and visible directional shadow casters by `(meshRank, originalIndex)` using caller-order first-seen ordinals (zero raw-pointer ordering); preserve exact farthest-first back-to-front `Blend` ordering (ADR-0090 D2) and legacy defaulted `computeDrawOrder()` behavior.
- **J3 — Pass-Scoped Bind Elision & Draw-Time Descriptor Coalescing in `VulkanCommandList` (R3, ADR 0239 D3):** Elide redundant `vkCmdBindPipeline`, `vkCmdBindVertexBuffers`, and `vkCmdBindIndexBuffer` within each dynamic-rendering pass; defer non-isolated `vkCmdBindDescriptorSets` to `flushDrawDescriptors()` inside both `drawIndexed(...)` overloads; reset pass state at `beginRendering*()` / `endRendering()` and invalidate active descriptor tracking on pipeline switches; keep `isolated()` capture and descriptor-write memos intact.
- **J4 — Backend Test Contract Update (R3, ADR 0239 D3):** Update `tests/vulkan_backend/gpu_timing_gpu_tests.cpp` (`descriptor_set_binds`: `3.0 → 1.0` for 3 identical draws on the same pipeline/uniform buffer) and add targeted bind-elision GPU tests and runtime frustum-culling GPU tests.
- **J5 — Zero Golden Re-Capture & Performance Gate Pass (R4, R5, ADR 0239 D4):** Keep `Atlantis Renderer` (`Core + RHI + RenderGraph`) and `Atlantis RHI` interfaces clean, require zero golden re-capture across all image regression tests under Fatal VVL, and verify passing Release Bistro `--gate --json` (`verdict: "pass"`, `exit_code: 0`) without modifying `tests/performance/baselines/` in this PR.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.**
   - Review Spec 0198, ADR 0239, and Plan 0198 together and resolve J1–J5 in one decision. Implementation starts from `main` after ADR 0239 is `Accepted` and the design PR is merged.

2. **M1 — Unified Frustum Culling Helper & Deterministic State Sorting in `Atlantis Renderer` (R1, R2; ADR 0239 D1, D2).**
   - Add `src/renderer/include/atlantis/renderer/frustum_culling.h` and `src/renderer/src/frustum_culling.cpp` implementing `overlapsViewFrustum(clip, world, bounds)` and `overlapsViewFrustum(clip, item)` (conservative on missing/inverted bounds or non-finite inputs, `-0.0001f` guard epsilon).
   - Route `overlapsPlanarFrustum()` (`src/renderer/src/planar_reflection.cpp`) and `canIntersectFace()` (`src/renderer/src/renderer.cpp`) through `overlapsViewFrustum()` to eliminate duplicate frustum math.
   - Extend `DrawSortInput` (`src/renderer/include/atlantis/renderer/draw_order.h`) with defaulted `alphaMasked`, `pipelineRank`, `materialRank`, `meshRank`, and add a stable shadow-caster ordering helper (or `computeShadowCasterOrder()`) in `src/renderer/src/draw_order.cpp`.
   - Register new source/test files in `src/renderer/CMakeLists.txt` and `tests/renderer/CMakeLists.txt`.
   - Add CPU unit tests in `tests/renderer/frustum_culling_tests.cpp` and expand `tests/renderer/draw_order_tests.cpp`.

3. **M2 — Wire Frustum Culling, State Sorting, and Draw/Cull Stats Across `Renderer`, `SceneRenderPipeline`, and `Runtime` (R1, R2, R4; ADR 0239 D1, D2).**
   - Add `FrameDrawStats` to `FrameEndStates` and optional defaulted `primaryFrustumClip` / `shadowFrustumClip` to `FrameRenderParams` (`src/renderer/include/atlantis/renderer/renderer.h`).
   - Update `Renderer::drawFrame()` (`src/renderer/src/renderer.cpp`) to:
     - Cull primary `drawItems` against `params.primaryFrustumClip` (when present) and compute first-seen `(pipelineRank, materialRank, meshRank)` using each visible non-blended item's effective pipeline for the active Forward / Deferred / AO / DiffuseGI / LocalShadow / Planar path, producing filtered, deterministically sorted `drawOrder` while preserving original indices.
     - Cull non-blended `shadowCasterDrawItems` against `params.shadowFrustumClip` (when present) and stably sort visible casters by first-seen `meshRank`.
     - Populate `FrameEndStates::stats` (`primaryDrawn`, `primaryCulled`, `shadowCasterDrawn`, `shadowCasterCulled`).
   - Update `PreparedLiveView` and `LiveViewRecordBindings` (`src/renderer/include/atlantis/renderer/scene_render_pipeline.h`, `src/renderer/src/scene_render_pipeline.cpp`) so `prepareLiveView()` computes `primaryFrustumClip` (applying `temporalFrustumClip()` when TAA is active) and `recordLiveView()` forwards `primaryFrustumClip` and `bindings.shadowFrustumClip` to `Renderer::drawFrame()`.
   - Update `RuntimeApplication::runFrame()` (`src/runtime/src/runtime_application.cpp`) to pass `shadowFrustumClip` (`cameraViewProjection(lightSpaceView, lightSpaceProjection)` when `hasDirectionalLight` is true) and record `ATL_PROFILE_VALUE("renderables_drawn", sceneEnd.stats.primaryDrawn)` and `ATL_PROFILE_VALUE("renderables_culled", sceneEnd.stats.primaryCulled)`.
   - Update headless capture paths in `src/runtime/src/frame_capture.cpp` to supply `primaryFrustumClip` and `shadowFrustumClip` matching live views.
   - Add runtime GPU tests in `tests/runtime/runtime_smoke_gpu_tests.cpp` verifying `renderables_culled > 0`, `renderables_drawn + renderables_culled == renderables_total`, and off-screen shadow caster shadow preservation.

4. **M3 — Pass-Scoped Bind Elision & Draw-Time Descriptor-Set Coalescing in `VulkanCommandList` (R3, R4; ADR 0239 D3).**
   - Add pass-scoped bind tracking fields and `resetPassBindState()` / `flushDrawDescriptors()` helpers to `VulkanCommandList` (`src/vulkan_backend/src/vulkan_command_list.h`, `src/vulkan_backend/src/vulkan_command_list.cpp`).
   - Invoke `resetPassBindState()` in every `beginRendering*()` overload and `endRendering()`.
   - Elide redundant `vkCmdBindPipeline`, `vkCmdBindVertexBuffers`, and `vkCmdBindIndexBuffer`, invalidating tracked descriptor state on pipeline switches.
   - Defer non-isolated `vkCmdBindDescriptorSets` from `bindUniformBuffer()`, `bindTexture(...)`, and `bindDepthTexture(...)` to `flushDrawDescriptors()` inside both `drawIndexed(...)` overloads, preserving `uniformBufferMemo_`, `textureDescriptorMemos_`, and `isolated()` (`bindIsolatedDrawSet()`).
   - Update `tests/vulkan_backend/gpu_timing_gpu_tests.cpp` (`descriptor_set_binds == 1.0`) and add dedicated bind-elision GPU tests in `tests/vulkan_backend/gpu_timing_gpu_tests.cpp` (or a sibling test file in `tests/vulkan_backend/`).

5. **M4 — Full Verification, Regression Matrix, and Release Bistro Performance Gate (R4, R5).**
   - Build and run unit tests (`renderer`, `vulkan_backend`, `runtime`, boundary tests).
   - Run all Fatal-VVL GPU and image regression suites (`atlantis_renderer_tests`, `atlantis_vulkan_backend_tests`, `atlantis_runtime_tests`, `atlantis_image_regression_*`, `atlantis_editor_tests`) confirming **zero golden re-capture** and zero VVL errors/warnings.
   - Build Release profiling preset and run official Bistro `atlantis_runtime --gate --json`, verifying `verdict: "pass"`, `exit_code: 0`, and recording exact before/after metrics in the implementation PR.

## Files / Modules Touched (expected)

- **Atlantis Renderer:**
  - `src/renderer/include/atlantis/renderer/frustum_culling.h` (new)
  - `src/renderer/src/frustum_culling.cpp` (new)
  - `src/renderer/include/atlantis/renderer/draw_order.h`
  - `src/renderer/src/draw_order.cpp`
  - `src/renderer/include/atlantis/renderer/renderer.h`
  - `src/renderer/src/renderer.cpp`
  - `src/renderer/src/planar_reflection.cpp`
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/CMakeLists.txt`
- **Atlantis Vulkan Backend:**
  - `src/vulkan_backend/src/vulkan_command_list.h`
  - `src/vulkan_backend/src/vulkan_command_list.cpp`
- **Atlantis Runtime:**
  - `src/runtime/src/runtime_application.cpp`
  - `src/runtime/src/frame_capture.cpp`
- **Tests:**
  - `tests/renderer/frustum_culling_tests.cpp` (new)
  - `tests/renderer/draw_order_tests.cpp`
  - `tests/renderer/CMakeLists.txt`
  - `tests/vulkan_backend/gpu_timing_gpu_tests.cpp`
  - `tests/runtime/runtime_smoke_gpu_tests.cpp`

## Sequencing & Dependencies

1. **M0** (Joint Review & merge) gates all code changes.
2. **M1** lands before **M2** because `Renderer::drawFrame()` depends on `overlapsViewFrustum()` and the extended `DrawSortInput` / shadow-caster sorting APIs.
3. **M3** (`VulkanCommandList` bind elision) is independent of M1/M2 at the API level, but combines with M2's state-sorted draw order to deliver the full reduction in `pipeline_binds`, `vertex_buffer_binds`, `index_buffer_binds`, and `descriptor_set_binds`.
4. **M4** runs after M1–M3 are integrated to verify full Fatal-VVL, golden-image, boundary, and Bistro gate convergence.

## Verification Checklist

- [ ] **Unit tests (R1, R2):** `tests/renderer/frustum_culling_tests.cpp` and `tests/renderer/draw_order_tests.cpp` pass (perspective/ortho frustum edge cases, missing/invalid bounds, TAA padded frustum, Opaque-before-Mask, first-seen ordinal determinism, Blend back-to-front preservation, shadow-caster mesh sorting).
- [ ] **Vulkan Backend GPU tests (R3, R4):** `tests/vulkan_backend/gpu_timing_gpu_tests.cpp` passes under Fatal VVL, confirming elided `pipeline_binds`, `vertex_buffer_binds`, `index_buffer_binds`, coalesced `descriptor_set_binds`, pipeline-switch re-binding, pass-boundary reset, and non-consecutive set revisit safety.
- [ ] **Runtime & Headless Integration GPU tests (R1, R4):** `tests/runtime/runtime_smoke_gpu_tests.cpp` passes under Fatal VVL, including accurate `renderables_drawn` / `renderables_culled` counts and off-screen directional shadow-caster preservation.
- [ ] **Image regression tests (R4):** All committed image regression suites pass under Fatal VVL with **zero golden re-capture**.
- [ ] **Boundary & Editor tests (R4):** All existing module-boundary tests (`renderer`, `vulkan_backend`, `runtime`, `editor`, `cli`) and `Atlantis Editor App` tests pass unchanged.
- [ ] **Performance gate (R5):** Official Release Bistro `atlantis_runtime --gate --json` passes (`verdict: "pass"`, `exit_code: 0`) with measured reductions in `draw_calls`, `pipeline_binds`, `descriptor_set_binds`, `vertex_buffer_binds`, `index_buffer_binds`, `cpu_active_ms`, and `gpu_busy_ms` reported in the PR.

## Rollback Plan

Revert the single implementation PR (or individual commits for M3 bind elision vs. M1/M2 culling & sorting). Because `FrameRenderParams::primaryFrustumClip` and `shadowFrustumClip` default to `std::nullopt`, `FrameEndStates::stats` is additive, `Atlantis RHI` is unchanged, and no goldens or baselines are altered, rollback is a clean git revert with zero migration or asset regeneration.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Deltas specific to this plan: None.
