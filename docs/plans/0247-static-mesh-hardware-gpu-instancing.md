# Plan 0247 — Static Mesh Hardware GPU Instancing

- **Spec:** [Spec 0247](../specs/0247-static-mesh-hardware-gpu-instancing.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** slmao, 2026-12-20, joint approval of Spec 0247, Plan 0247, and ADR 0288 authorizing implementation through verification and PR

## Objective

Implement [Spec 0247](../specs/0247-static-mesh-hardware-gpu-instancing.md) and [ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md) end-to-end: add core Vulkan 1.0 per-instance vertex-stream support in RHI/Vulkan Backend, vertex-only shader variant compilation for 7 canonical instanced vertex shaders, deterministic contiguous batch coalescing in `Renderer::drawFrame()`, lazy pipeline/buffer orchestration in `SceneRenderPipeline`, and accurate draw-call telemetry in `RuntimeApplication`.

## Milestones / Task Breakdown

1. **M1 — RHI & Vulkan Backend Per-Instance Stream + Instanced Draw (`Spec 0247 R1`, `ADR 0288 D1–D2`):**
   - Extend `rhi::VertexInputLayout` with `instanceStrideBytes` and `instanceAttributes` (plus `operator==` in `src/rhi/src/types.cpp`).
   - Add non-pure `CommandList::bindInstanceBuffer(Buffer&)` and `CommandList::drawIndexedInstanced(indexCount, instanceCount, firstIndex, vertexOffset, firstInstance)`.
   - Update `VulkanDevice::createPipeline()` to validate and emit `binding = 1` (`VK_VERTEX_INPUT_RATE_INSTANCE`) when `instanceAttributes` is non-empty, leaving single-binding pipelines unchanged.
   - Implement `VulkanCommandList::bindInstanceBuffer()` (slot-1 bind elision + `instance_buffer_binds` counter, reset in `resetPassBindState()`) and `VulkanCommandList::drawIndexedInstanced()` (`vkCmdDrawIndexed`, `draw_calls += 1`, `triangles += uint64_t(indexCount / 3) * instanceCount`).
   - Add CPU unit coverage in `tests/rhi/types_tests.cpp`.

2. **M2 — Vertex-Only Shader Compiler Mode & 7 Canonical Instanced Vertex Shaders (`Spec 0247 R2`, `ADR 0288 D3`):**
   - Add `--fragment-reflection=<path>` vertex-only mode to `atlantis_shader_compiler` (`compile_and_validate.{h,cpp}`, `main.cpp`) mirroring `--vertex-reflection`, publishing only `.vert.spv` + `.vert.refl.json` after validating vertex descriptors, push constants, unique locations, and cross-stage varying parity against the canonical fragment reflection.
   - Add `atlantis_add_slang_vertex_variant` (`src/shader_system/CMakeLists.txt`) and `atlantis_declare_vertex_variant` (`shaders/CMakeLists.txt`).
   - Author `shaders/instanced/instanced_geometry.slang` and `shaders/instanced/instanced_shadow.slang` and register all 7 `instanced/*` entries (`GROUPS core runtime android`) in `shaders/CMakeLists.txt`.
   - Extend `tests/renderer/cofactor_normal_tests.cpp` and `tests/shader_system/shader_manifest_tests.cpp`.

3. **M3 — `Renderer::drawFrame()` Contiguous Batch Coalescing & Draw-Call Stats (`Spec 0247 R3, R5`, `ADR 0288 D4`):**
   - Add `InstancingInput` and `FrameDrawStats::{mainPassDrawCalls, shadowPassDrawCalls}` to `renderer.h` and optional `const InstancingInput* instancing = nullptr` to `FrameRenderParams`.
   - Implement deterministic contiguous run coalescing (`batchSize >= 2`, monotonic `firstInstance` cursor, clean fallback to single-draw push-constant path on `count == 1`, ineligible items, or `maxInstances` exhaustion) in Forward main draws, Deferred `OpaqueRecords` draws (`renderer.cpp` / `deferred_frame.cpp`), single-map shadow pass, and 4-cascade CSM `Opaque` + `Mask` shadow passes.
   - Add CPU recording-fake unit tests in `tests/renderer/draw_order_tests.cpp`.

4. **M4 — `SceneRenderPipeline` Lazy Instanced Pipelines & Growable Instance Buffer (`Spec 0247 R4`, `ADR 0288 D5`):**
   - Add `InstancedPipelineKey` cache, lazy growable `BufferPurpose::Vertex` `instanceBuffer` (`0 B` when unused, power-of-two growth from `64 KiB`), and reusable per-frame pipeline pointer vectors on `SceneRenderView` (retired in `SceneRenderView::retire()`).
   - Add lazy instanced vertex SPIR-V loading, shared instanced shadow caster pipelines, and on-demand instanced material/CSM-mask pipeline construction in `SceneRenderPipeline` (`scene_render_pipeline.cpp`, `view_effects.cpp`), wired into `prepareLiveView()` and `recordLiveView()`.
   - Add unit checks in `tests/renderer/scene_render_pipeline_tests.cpp` and confirm `tests/renderer/module_boundary_tests.cpp` passes.

5. **M5 — `RuntimeApplication` Telemetry Wiring & Cache Invalidation (`Spec 0247 R5`):**
   - Update `RuntimeApplication::runFrame()` to populate `lastRenderStats_.mainPassDraws = sceneEnd.stats.mainPassDrawCalls` and `lastRenderStats_.shadowPassDraws = sceneEnd.stats.shadowPassDrawCalls` while keeping `ATL_PROFILE_VALUE("renderables_drawn", sceneEnd.stats.primaryDrawn)` unchanged.
   - Ensure scene reload / material invalidation clears `liveView_`'s instanced material pipeline caches alongside existing material caches.

6. **M6 — GPU Verification, Image Regression, Performance Gate & Tidefront 10K Proof (`Spec 0247 R6`):**
   - Add `tests/vulkan_backend/instancing_gpu_tests.cpp` covering invalid layout rejection, Forward/Deferred/Shadow/CSM visual parity vs non-instanced rendering, `draw_calls`/`triangles` counters, lazy growth/teardown, and Fatal VVL cleanliness.
   - Run full relevant CTest suites (`rhi`, `shader_system`, `renderer`, `vulkan_backend`, `runtime`, `image_regression`).
   - Run Release profiling performance gate (`--gate --applies` and `--gate --json`) and verify `D:\Tidefront` `10K` before/after draw calls and frame times with `VVL_HITS=0`.

## Files / Modules Touched (expected)

- **Atlantis RHI:**
  - `src/rhi/include/atlantis/rhi/types.h`
  - `src/rhi/src/types.cpp`
  - `src/rhi/include/atlantis/rhi/command_list.h`
- **Atlantis Vulkan Backend:**
  - `src/vulkan_backend/src/vulkan_device.cpp`
  - `src/vulkan_backend/src/vulkan_command_list.h`
  - `src/vulkan_backend/src/vulkan_command_list.cpp`
- **Atlantis Shader System / Shader Compiler / Shaders:**
  - `src/tools/shader_compiler/main.cpp`
  - `src/tools/shader_compiler/compile_and_validate.h`
  - `src/tools/shader_compiler/compile_and_validate.cpp`
  - `src/shader_system/CMakeLists.txt`
  - `shaders/CMakeLists.txt`
  - `shaders/instanced/instanced_geometry.slang` (new)
  - `shaders/instanced/instanced_shadow.slang` (new)
- **Atlantis Renderer:**
  - `src/renderer/include/atlantis/renderer/renderer.h`
  - `src/renderer/src/renderer.cpp`
  - `src/renderer/src/deferred_frame_detail.h`
  - `src/renderer/src/deferred_frame.cpp`
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/src/view_effects.cpp`
- **Atlantis Runtime:**
  - `src/runtime/src/runtime_application.cpp`
- **Tests:**
  - `tests/rhi/types_tests.cpp`
  - `tests/shader_system/shader_manifest_tests.cpp`
  - `tests/renderer/cofactor_normal_tests.cpp`
  - `tests/renderer/draw_order_tests.cpp`
  - `tests/renderer/scene_render_pipeline_tests.cpp`
  - `tests/vulkan_backend/CMakeLists.txt`
  - `tests/vulkan_backend/instancing_gpu_tests.cpp` (new)

## Sequencing & Dependencies

`M1` (RHI + Vulkan Backend) and `M2` (shader compiler + 7 instanced vertex shaders) have no mutual dependency and unlock `M3` (`Renderer::drawFrame()`), which unlocks `M4` (`SceneRenderPipeline`) and `M5` (`RuntimeApplication`), followed by `M6` (GPU tests, image regression, Release profiling gate, and `Tidefront 10K` validation).

## Verification Checklist

- [ ] Unit tests (`Spec 0247 R1–R5`): `tests/rhi/types_tests.cpp`, `tests/shader_system/shader_manifest_tests.cpp`, `tests/renderer/cofactor_normal_tests.cpp`, `tests/renderer/draw_order_tests.cpp`, `tests/renderer/scene_render_pipeline_tests.cpp`, and `tests/renderer/module_boundary_tests.cpp` all pass.
- [ ] Headless GPU integration tests (`Spec 0247 R1, R3, R4, R6`): `tests/vulkan_backend/instancing_gpu_tests.cpp` passes invalid-layout checks, Forward/Deferred/single-map-shadow/CSM-opaque/CSM-mask pixel parity against non-instanced renders, counter checks, and `SceneRenderPipeline` lazy-allocation/retire checks.
- [ ] Image regression tests (`Spec 0247 R6`): existing `tests/image_regression` suite passes with zero golden updates.
- [ ] Vulkan Validation Layers clean (`Spec 0247 R6`): zero validation warnings/errors (`VVL_HITS=0`) across GPU tests, image regression, and live `Tidefront` verification.
- [ ] Performance contract gate (`Spec 0247 R6`): `atlantis_runtime --gate --applies` checked and `atlantis_runtime --gate --json` executed on Release profiling build (`ATLANTIS_PROFILING=ON`, `ATLANTIS_PROFILING_TRACY=OFF`), reporting `pass`.
- [ ] Live scale proof (`Spec 0247` Motivation / Non-functional Performance): `D:\Tidefront` `10K` benchmark confirms `>95%` main+shadow draw-call reduction and lower `cpu_record_submit_ms` with `VVL_HITS=0`.

## Rollback Plan

Reverting the implementation PR cleanly restores the single-draw push-constant path with zero migration or asset-format fallout: no cooked asset schema, scene grammar, C ABI layout, C# SDK API, or committed golden image is modified.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Deltas specific to this plan: None.
