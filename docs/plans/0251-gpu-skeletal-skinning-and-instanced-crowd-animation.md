# Plan 0251 — GPU Skeletal Skinning & Instanced Crowd Animation

- **Spec:** [Spec 0251](../specs/0251-gpu-skeletal-skinning-and-instanced-crowd-animation.md)
- **ADR:** [ADR 0291](../adr/0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** slmao, 2026-12-20, joint approval of Spec 0251, Plan 0251, and ADR 0291 authorizing implementation through verification and PR

## Objective

Implement [Spec 0251](../specs/0251-gpu-skeletal-skinning-and-instanced-crowd-animation.md) and [ADR 0291](../adr/0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md) end-to-end: add core Vulkan 1.0 read-only vertex storage-buffer (`set = 0, binding = 9`) and binding-2 per-vertex stream support in RHI/Vulkan Backend, compile 7 canonical vertex-only `skinned/*` shaders, unify coalesced skinned drawing in `Renderer::drawFrame()` and `SceneRenderPipeline`, upgrade `AnimationHost` to a dual-tier GPU joint palette (continuous hero/blend + 60 Hz crowd cache) wired into live frames and captures, and ship additive C ABI v1.11 + `Atlantis.Engine` `PlayBatch`.

## Milestones / Task Breakdown

1. **M1 — RHI & Vulkan Backend Storage Buffer + Binding-2 Stream (`Spec 0251 R1`, `ADR 0291 D1–D2`):**
   - Add `BufferPurpose::Storage`, `VertexAttributeFormat::{Uint, Uint16x4}`, `VertexInputLayout::{secondaryVertexStrideBytes, secondaryVertexAttributes}`, `PipelineCreateParams::hasVertexStorageBuffer` (`kVertexStorageBufferBinding = 9`), and `CommandList::{bindSecondaryVertexBuffer, bindStorageBuffer}`.
   - Update `VulkanDevice` (`createBuffer`, `createDescriptorPoolOfSize`, `createPipeline` binding-2 + `set = 0, binding = 9` SSBO + validation, `createIsolatedCommandList` storage pool/sets) and `VulkanCommandList` (`bindSecondaryVertexBuffer`, `bindStorageBuffer`, `setIsolatedStorage`, pass bind reset, `secondary_vertex_buffer_binds` counter).
   - Add unit coverage in `tests/rhi/types_tests.cpp` and recording-fake overrides in `tests/render_graph/fake_command_list.h`.

2. **M2 — Shader System, Compiler & 7 Canonical Skinned Vertex Shaders (`Spec 0251 R2`, `ADR 0291 D3`):**
   - Extend `shader_system` (`VertexAttributeType::{Uint, Uint4}`, `DescriptorType::StorageBuffer`, `slang_json_transform.cpp`, `reflection_loader.cpp`, `rhi_integration/vertex_input_mapping.cpp`) with fixture-verified Slang JSON parsing tests.
   - Add `--vertex-storage-buffer` to `atlantis_shader_compiler` (`compile_and_validate.{h,cpp}`, `main.cpp`) and CMake macros (`src/shader_system/CMakeLists.txt`, `shaders/CMakeLists.txt`).
   - Author `shaders/skinned/skinned_geometry.slang` and `shaders/skinned/skinned_shadow.slang`, register all 7 `skinned/*` entries (`GROUPS core runtime android`), and update `tests/renderer/cofactor_normal_tests.cpp` and `tests/shader_system/shader_manifest_tests.cpp`.

3. **M3 — `Renderer::drawFrame()` & `SceneRenderPipeline` Coalesced Skinned Path (`Spec 0251 R3`, `ADR 0291 D1, D3`):**
   - Add `DrawItem::{skinBuffer, skinJointPaletteOffset}`, `SkinningInstanceRecord` (80 B), and `SkinningInput` to `draw_item.h` / `renderer.h`.
   - Implement contiguous `batchSize >= 1` skinned coalescing in `renderer.cpp` / `deferred_frame.cpp` across Forward, Deferred `OpaqueRecords`, single-map shadow, and 4-cascade CSM `Opaque` + `Mask` passes.
   - Add lazy `skinnedInstanceBuffer`, `skinned/*` SPIR-V/shadow/material pipeline caches, and `LiveViewRecordBindings::skinJointPaletteBuffer` in `scene_render_pipeline.{h,cpp}` and `view_effects.cpp` (`0 B` when unused, retired cleanly).
   - Add unit tests in `tests/renderer/draw_order_tests.cpp` and `tests/renderer/scene_render_pipeline_tests.cpp`; confirm `tests/renderer/module_boundary_tests.cpp` passes.

4. **M4 — `AnimationHost` Dual-Tier GPU Joint Palette & Runtime Capture Wiring (`Spec 0251 R4`, `ADR 0291 D4`):**
   - Upgrade `AnimationHost` (`animation_host.{h,cpp}`) to build 1 immutable `skinBuffer` per `.askin` mesh and manage one lazily allocated growable `BufferPurpose::Storage` `jointPaletteBuffer` (`48 B/joint`) combining exact continuous/cross-fade dynamic slices with an automatic 60 Hz static clip-pose cache for meshes with `> 16` playing entities; remove per-entity 60B `skinnedInstances_` buffers and destroy-time `waitIdle()`.
   - Wire `DrawItem::{skinBuffer, skinJointPaletteOffset}` and `skinJointPaletteBuffer` in `runtime_application.{h,cpp}` and `frame_capture.cpp` (preserving rigid scene-node animation and offscreen PNG captures).

5. **M5 — Additive C ABI v1.11 & `Atlantis.Engine` `PlayBatch` (`Spec 0251 R5`, `ADR 0291 D5`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `11u`; add `AtlantisAnimationPlayBatchItem` and `atlantis_rt_play_animation_batch` in `atlantis_runtime_capi.h` / `runtime_capi.cpp`.
   - Add `AnimationPlayCommand` and `IAnimationView.PlayBatch` across `AnimationTypes.cs` (`HeadlessAnimationView`), `GameHost.cs` (`LiveAnimationView`), `Native/NativeMethods.cs`, and `Native/NativeRuntimeBridge.cs`.
   - Extend `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp`, and `tests/csharp/` (`Atlantis.Engine.Tests`).

6. **M6 — Real-GPU Parity, Regression, Performance Gate & `Tidefront` 1K/10K Animated Proof (`Spec 0251 R6`):**
   - Add `tests/vulkan_backend/skinning_gpu_tests.cpp` testing invalid layout rejection, GPU-vs-CPU-`evaluateLinearBlendSkinning` pixel parity (`maxChannelDiff <= 1`) across Forward/Deferred/single-map-shadow/4-cascade-CSM (`Opaque` + `Mask`), single hero (`1`) & instanced crowd (`64`), cross-fade, profiling counters, and `0 B` static lazy allocation under Fatal VVL.
   - Run full relevant unit, C#, GPU, image-regression (`0` golden changes), and Release profiling `--gate --applies`/`--gate --json` checks.
   - Stage `atlantis_windows_sdk_dist` and verify live `D:\Tidefront` `1K` & `10K` rigged 7-clip `Rifleman` animated battles (`PlayBatch` + GPU skinning + `10 / 2` draw calls + `VVL_HITS=0` + `gc0=0` + visual capture).

## Files / Modules Touched (expected)

- **Docs:**
  - `docs/specs/0251-gpu-skeletal-skinning-and-instanced-crowd-animation.md`
  - `docs/plans/0251-gpu-skeletal-skinning-and-instanced-crowd-animation.md`
  - `docs/adr/0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md`
  - `docs/specs/README.md`
- **Atlantis RHI:**
  - `src/rhi/include/atlantis/rhi/types.h`
  - `src/rhi/src/types.cpp`
  - `src/rhi/include/atlantis/rhi/command_list.h`
- **Atlantis Vulkan Backend:**
  - `src/vulkan_backend/src/vulkan_device.cpp`
  - `src/vulkan_backend/src/vulkan_pipeline.h` (if `hasVertexStorageBuffer_` cached on pipeline)
  - `src/vulkan_backend/src/vulkan_command_list.h`
  - `src/vulkan_backend/src/vulkan_command_list.cpp`
- **Atlantis Shader System / Shader Compiler / Shaders:**
  - `src/shader_system/include/atlantis/shader_system/reflection_metadata.h`
  - `src/shader_system/src/slang_json_transform.cpp`
  - `src/shader_system/src/reflection_loader.cpp`
  - `src/shader_system/rhi_integration/src/vertex_input_mapping.cpp`
  - `src/shader_system/CMakeLists.txt`
  - `src/tools/shader_compiler/main.cpp`
  - `src/tools/shader_compiler/compile_and_validate.h`
  - `src/tools/shader_compiler/compile_and_validate.cpp`
  - `shaders/CMakeLists.txt`
  - `shaders/skinned/skinned_geometry.slang` (new)
  - `shaders/skinned/skinned_shadow.slang` (new)
- **Atlantis Renderer:**
  - `src/renderer/include/atlantis/renderer/draw_item.h`
  - `src/renderer/include/atlantis/renderer/renderer.h`
  - `src/renderer/src/renderer.cpp`
  - `src/renderer/src/deferred_frame_detail.h`
  - `src/renderer/src/deferred_frame.cpp`
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/src/view_effects.cpp`
- **Atlantis Runtime & C ABI:**
  - `src/runtime/include/atlantis/runtime/animation_host.h`
  - `src/runtime/src/animation_host.cpp`
  - `src/runtime/include/atlantis/runtime/runtime_application.h`
  - `src/runtime/src/runtime_application.cpp`
  - `src/runtime/src/frame_capture.cpp`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `src/runtime/capi/src/runtime_capi.cpp`
- **Atlantis C# Engine:**
  - `src/csharp/Atlantis.Engine/AnimationTypes.cs`
  - `src/csharp/Atlantis.Engine/GameHost.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- **Tests:**
  - `tests/rhi/types_tests.cpp`
  - `tests/render_graph/fake_command_list.h`
  - `tests/shader_system/shader_manifest_tests.cpp`
  - `tests/shader_system/slang_json_transform_tests.cpp` (or equivalent existing reflection test file)
  - `tests/renderer/cofactor_normal_tests.cpp`
  - `tests/renderer/draw_order_tests.cpp`
  - `tests/renderer/scene_render_pipeline_tests.cpp`
  - `tests/vulkan_backend/CMakeLists.txt`
  - `tests/vulkan_backend/skinning_gpu_tests.cpp` (new)
  - `tests/runtime/capi/capi_header_c11_test.c`
  - `tests/runtime/capi/runtime_capi_tests.cpp`
  - `tests/csharp/Atlantis.Engine.Tests/` (existing animation test file)

## Sequencing & Dependencies

`M1` (RHI + Vulkan Backend) and `M2` (Shader System + compiler + 7 `skinned/*` shaders) run independently and unlock `M3` (`Renderer` + `SceneRenderPipeline`), which unlocks `M4` (`AnimationHost` + `RuntimeApplication` + `frame_capture.cpp`), followed by `M5` (C ABI v1.11 + `Atlantis.Engine` `PlayBatch`) and `M6` (GPU parity tests, regression suites, profiling gate, and `Tidefront` 1K/10K live animated verification).

## Verification Checklist

- [ ] Unit tests (`Spec 0251 R1–R5`): `atlantis_rhi_tests`, `atlantis_shader_system_tests`, `atlantis_renderer_tests` (including `cofactor_normal_tests`, `draw_order_tests`, `scene_render_pipeline_tests`, `module_boundary_tests`), `atlantis_runtime_capi_tests` (including C11 header + v1.11 `PlayBatch`), and `ctest -L csharp` (including `HeadlessAnimationView.PlayBatch` and `Native/` quarantine) all pass.
- [ ] Real-GPU parity & counter tests (`Spec 0251 R1, R3, R4, R6`): `tests/vulkan_backend/skinning_gpu_tests.cpp` passes invalid layout rejection, GPU-vs-CPU `evaluateLinearBlendSkinning` pixel parity (`maxChannelDiff <= 1`) across Forward PBR+normal-map, Deferred `OpaqueRecords`, single-map shadow, and 4-cascade CSM `Opaque`+`Mask` (for `1` hero, `64` instanced crowd, and active cross-fade), profiling counter assertions, and `0 B` lazy allocation on static scenes under Fatal VVL.
- [ ] Regression & existing animation tests (`Spec 0251 R6`): `atlantis_vulkan_backend_gpu_tests`, `atlantis_image_regression_gpu_tests`, `atlantis_image_regression_content_gpu_tests` (`0` golden updates), and `atlantis_runtime_gpu_tests` (including Spec 0211 animation tests) pass cleanly.
- [ ] Vulkan Validation Layers clean (`Spec 0251 R6`): `VVL_HITS=0` across all GPU tests, image regression, and live `Tidefront` animated verification.
- [ ] Performance contract gate (`Spec 0251 R6`): `atlantis_runtime --gate --applies` and `--gate --json` executed on Release profiling build (`ATLANTIS_PROFILING=ON`, `ATLANTIS_PROFILING_TRACY=OFF`), confirming `Bistro` static-mesh path unaffected (`0 B` skinning allocations).
- [ ] Live scale proof (`Spec 0251` Motivation / `R6`): `D:\Tidefront` `1K` and `10K` animated soldier runs (`7`-clip rigged `Rifleman` driven via `PlayBatch`) confirm real skeletal motion + shadows in `10 / 2` draw calls with `VVL_HITS=0`, `gc0=0`, and visually inspected battle PNG captures.

## Rollback Plan

Reverting the implementation PR cleanly restores Spec 0211's CPU per-entity skinning path with zero asset or schema migration fallout: `.amesh`, `.askin`, `.aanim`, `asset_catalog.txt`, scene grammar, and committed goldens are untouched, and C ABI v1.11 is strictly additive over v1.10.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Deltas specific to this plan: None.
