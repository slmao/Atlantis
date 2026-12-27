# Plan: Deferred Motion Vectors & Temporal GI Integration (Wave 13)

- **Spec:** [Spec 0332](../specs/0332-deferred-motion-vectors-and-temporal-gi.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved by human reviewer (2026-12-27, joint Spec 0332 + Plan 0332 + ADR 0366 review authorizing implementation through verification and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md). Link Spec requirements and [ADR 0366](../adr/0366-selective-rg16f-motion-vectors-and-dual-frame-skin-palette.md) instead of restating them.

## Objective

Implement the selective `RG16F` `DynamicMotionVectors` pass, dual-half GPU skinning palette history, and temporal consumer integrations (TAA, Deferred GTAO, Hybrid Specular GI, and Surfel GI) per [Spec 0332](../specs/0332-deferred-motion-vectors-and-temporal-gi.md) and [ADR 0366](../adr/0366-selective-rg16f-motion-vectors-and-dual-frame-skin-palette.md).

## Milestones / Task Breakdown

1. **M1 — RHI & Vulkan Backend Primitives (Spec R1):**
   - Add `rhi::HdrFormat::Rg16Float`, `rhi::DepthCompareOp` (`Less`, `LessOrEqual`), defaulted `PipelineCreateParams::depthCompareOp`, and raise `rhi::kMaxComputeBindings` (`16U -> 20U`).
   - Map `Rg16Float -> VK_FORMAT_R16G16_SFLOAT` and `depthCompareOp` in `VulkanDevice`; update `tests/rhi/types_tests.cpp`.
2. **M2 — Dual-Half Skin Palette & Motion Tracker (Spec R2):**
   - Extend `AnimationHost` with dual-half dynamic ping-pong inside `jointPaletteBuffer_`, pause-frame sync, and `EntitySkinBinding::prevJointPaletteOffset`; expose `DrawItem::prevSkinJointPaletteOffset` and populate `DrawItem::dynamicBodyId` for skinned renderables in `RuntimeApplication` (keeping `SurfelDynamicBodyTracker` filtered to `item.skinBuffer == nullptr`).
   - Store `vertexStrideBytes()` / `uvOffsetBytes()` on `Mesh` from `createMesh()`.
   - Add `MotionVectorTracker` and `DeferredMotionResources` (`MotionCameraUniform`, lazy `MotionPipelineCache`, `Rg16Float` `motionVectors` target) in `Atlantis Renderer`.
3. **M3 — `DynamicMotionVectors` Shaders & RenderGraph Pass (Spec R3):**
   - Author `shaders/deferred_opaque_probe/motion_vectors.slang` and register the 4 manifest entries (`rigid`, `rigid_mask`, `skinned`, `skinned_mask`) in `shaders/CMakeLists.txt`; update `tests/shader_system/shader_manifest_tests.cpp` (`<= 64` VS, `<= 258` graphics, `<= 18` CS, Android `65/0`).
   - Record `DynamicMotionVectors` right after `OpaqueRecords` in `Renderer::drawFrame()` (`DepthAttachmentReadOnly`, `LessOrEqual`, sentinel clear `(-4, -4)`), skipping completely when `motionDraws.empty()`.
4. **M4 — Temporal Consumer Shaders & Plumbing (Spec R4, R5):**
   - Update `taa_resolve.slang`, `deferred_ambient_occlusion.slang`, `specular_gi_trace.comp.slang`, `surfel_maintain.comp.slang`, and `surfel_spawn.comp.slang`, plus their pipeline bindings & RenderGraph read declarations in `view_effects.cpp`, `diffuse_gi.cpp`, `scene_render_pipeline.cpp`, and `renderer.cpp`.
   - Ensure Forward TAA and static-scene `motionValid == 0` paths bind valid fallback textures with zero behavior change.
5. **M5 — Unit, GPU, Fatal-VVL, Android & Perf Verification:**
   - Add unit & GPU regression tests (`rhi`, `renderer`, `runtime`, `vulkan_backend` — motion vector accuracy, TAA disocclusion/moving-box, Specular GI moving reflector/SSR donor, Surfel GI deforming skinned mesh).
   - Run full Release suites, `168/168` golden regressions, Debug Fatal-VVL, Android `arm64-v8a` build, SPIR-V 1.0 audit, and Bistro 1080p `build-prof` benchmark.

## Files / Modules Touched (expected)

- **Docs:**
  - `docs/specs/0332-deferred-motion-vectors-and-temporal-gi.md`
  - `docs/adr/0366-selective-rg16f-motion-vectors-and-dual-frame-skin-palette.md`
  - `docs/plans/0332-deferred-motion-vectors-and-temporal-gi.md`
- **RHI & Vulkan Backend:**
  - `src/rhi/include/atlantis/rhi/types.h`
  - `src/vulkan_backend/src/vulkan_device.cpp`
- **Shaders & Manifest:**
  - `shaders/deferred_opaque_probe/motion_vectors.slang` (new)
  - `shaders/temporal_antialiasing/taa_resolve.slang`
  - `shaders/ambient_occlusion/deferred_ambient_occlusion.slang`
  - `shaders/diffuse_gi/specular_gi_common.slang`
  - `shaders/diffuse_gi/specular_gi_trace.comp.slang`
  - `shaders/diffuse_gi/surfel_common.slang`
  - `shaders/diffuse_gi/surfel_maintain.comp.slang`
  - `shaders/diffuse_gi/surfel_spawn.comp.slang`
  - `shaders/CMakeLists.txt`
- **Renderer:**
  - `src/renderer/include/atlantis/renderer/draw_item.h`
  - `src/renderer/include/atlantis/renderer/mesh.h`
  - `src/renderer/src/mesh.cpp`
  - `src/renderer/include/atlantis/renderer/deferred_frame.h`
  - `src/renderer/include/atlantis/renderer/diffuse_gi.h`
  - `src/renderer/include/atlantis/renderer/renderer.h`
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/deferred_frame.cpp`
  - `src/renderer/src/diffuse_gi.cpp`
  - `src/renderer/src/view_effects.cpp`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/src/renderer.cpp`
- **Runtime:**
  - `src/runtime/include/atlantis/runtime/animation_host.h`
  - `src/runtime/src/animation_host.cpp`
  - `src/runtime/src/runtime_application.cpp`
- **Tests:**
  - `tests/rhi/types_tests.cpp`
  - `tests/shader_system/shader_manifest_tests.cpp`
  - `tests/renderer/diffuse_gi_tests.cpp`
  - `tests/runtime/animation_host_tests.cpp` (or existing animation test file)
  - `tests/vulkan_backend/surfel_gi_gpu_tests.cpp` (or new `motion_vectors_gpu_tests.cpp` + `tests/vulkan_backend/CMakeLists.txt`)

## Sequencing & Dependencies

M1 (RHI/Vulkan) → M2 (AnimationHost + Mesh + MotionTracker) → M3 (Motion pass + shaders) → M4 (4 temporal consumers) → M5 (Full verification & perf gates). M1 must land before M3/M4 because `Rg16Float`, `DepthCompareOp::LessOrEqual`, and `kMaxComputeBindings == 20` are compile/runtime prerequisites.

## Verification Checklist

- [ ] Unit tests: `tests/rhi`, `tests/renderer` (`MotionVectorTracker` + 1080p budget check), `tests/runtime` (`AnimationHost` dual-half prev-joint offsets).
- [ ] Shader manifest & SPIR-V 1.0 purity: `tests/shader_system` (`<= 64` VS, `<= 258` graphics, `<= 18` CS, Android `65/0`) + `spirv-val --target-env vulkan1.0` pure `OpCapability Shader`.
- [ ] Headless GPU integration tests (`tests/vulkan_backend -L gpu`): `Rg16Float` + `LessOrEqual` exact velocity readback (rigid + skinned), TAA moving-body ghosting & stationary-camera disocclusion, Specular GI moving reflector + SSR donor, Surfel GI skinned-mesh per-pixel eviction & fast-fill.
- [ ] Image regression tests: `tests/image_regression -L gpu` `168/168` pass (`0` golden regressions).
- [ ] Vulkan Validation Layers clean: Windows Debug `ATLANTIS_VVL_FATAL=1` + `ATLANTIS_TEST_ENABLE_VVL=1` (`0` errors).
- [ ] Cross-platform & Perf: Android `arm64-v8a` Clang `-Werror` clean build; Bistro 1080p `build-prof` `ProbeSurfel + SpecHybrid` `gpu_span` delta `<= +0.05 ms` (`0` motion draws on static Bistro).

## Rollback Plan

Revert the PR commit(s) cleanly on `main`. Because G-buffer MRTs, `PbrPushConstants`, Forward path, C ABI, C# SDK, Editor, and Android shader manifests are untouched, reverting restores prior behavior with zero schema or asset impact.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: none beyond the Verification Checklist above (exempt from live Windows interactive UI testing because no Editor/UI code changes).
