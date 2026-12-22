# Plan 0283 — Renderer Native `MeshLodGroup` (Automatic Screen-Coverage LOD, C ABI v1.17, and `ILodView`)

- **Spec:** [Spec 0283](../specs/0283-renderer-mesh-lod-group.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** slmao, 2026-12-22, joint approval of E3 + E2 authorizing implementation through verification and PR (renumbered `0282/0319/v1.16 -> 0283/0320/v1.17` on rebase after PR #695)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Renderer-native automatic screen-coverage `MeshLodGroup` selection (supporting both static and GPU-skinned meshes, hysteresis, `shadowLodBias`, and `cullScreenHeight`), Runtime `LodHost` with catalog mesh/skin loading and pinning, additive C ABI v1.17, and managed `IGameContext.Lod` (`ILodView`) defined in [Spec 0283](../specs/0283-renderer-mesh-lod-group.md) and [ADR 0320](../adr/0320-renderer-mesh-lod-group-and-capi-v1-17.md), with zero shader/RHI changes and zero overhead when unused.

## Milestones / Task Breakdown

1. **M1 — Pure Renderer `MeshLodGroup` & Screen-Coverage Math (`Spec 0283 R1`):**
   - Add `src/renderer/include/atlantis/renderer/mesh_lod.h` and `src/renderer/src/mesh_lod.cpp` implementing `MeshLodLevel`, `MeshLodGroup`, `LodCameraParams`, `LodSelectionResult`, `computeProjectedScreenHeight`, and `selectMeshLod` (with hysteresis, `lodBias`, `forcedLod`, `shadowLodBias`, `cullScreenHeight`, and `boundingRadiusOverride`).
2. **M2 — `DrawItem`, `FrameRenderParams` & `Renderer::drawFrame()` Resolution (`Spec 0283 R2`):**
   - Extend `DrawItem` (`draw_item.h`) with trailing `lodGroup` and `lodHysteresisSlot`; extend `FrameRenderParams` and `FrameDrawStats` (`renderer.h`) with `lodCamera`, `primaryLodCounts[4]`, and `primaryLodCulled`.
   - In `Renderer::drawFrame()` (`renderer.cpp`), add the fast-path guard (zero copy when no `lodGroup` is present) and pre-sort LOD resolution for primary draws and shadow-caster draws (preserving instancing, GPU skinning, and `mainPipelinesByDrawItem` / `cascadeMaskPipelinesByDrawItem` 1:1 indices).
   - Pass `lodCamera` through `SceneRenderPipeline` (`scene_render_pipeline.h/.cpp`).
3. **M3 — Runtime `LodHost`, Skinned LOD Support & Capture Parity (`Spec 0283 R3`):**
   - Extend `AnimationHost` (`animation_host.h/.cpp`) with `skinBufferForMesh(AssetId)`, `jointCountForMesh(AssetId)`, and `ensureMeshSkinLoaded(...)` so coarser LOD meshes of a skinned character load their own `24 B/vert` skin weights and share the entity's single `jointPaletteOffset` after verifying identical `jointCount`.
   - Add `src/runtime/include/atlantis/runtime/lod_host.h` and `src/runtime/src/lod_host.cpp` managing registered base-mesh LOD chains, per-entity hysteresis state, global `lodBias`/`forcedLod`, and live `LodStats`.
   - Wire `LodHost` into `RuntimeApplication` (`runtime_application.h/.cpp`) with synchronous on-demand catalog mesh loading + `lodMeshPins_` eviction protection, and wire identical LOD attachment into `frame_capture.cpp`.
4. **M4 — Additive C ABI v1.17 & Managed `Atlantis.Engine` `ILodView` (`Spec 0283 R4–R5`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `17u` (building atop Spec 0282's `16u`); add `AtlantisMeshLodGroupDesc`, `AtlantisLodStats`, and 4 `atlantis_rt_lod_*` exports in `atlantis_runtime_capi.h` and `runtime_capi.cpp`.
   - Add `src/csharp/Atlantis.Engine/LodTypes.cs`, default `IGameContext.Lod` in `Interfaces.cs`, P/Invoke bindings + structs in `Native/NativeTypes.cs` / `NativeMethods.cs` / `NativeRuntimeBridge.cs`, and `LiveLodView` in `GameHost.cs`.
5. **M5 — Unit Tests, Headless Vulkan GPU Tests, Regression & Performance Verification:**
   - Add `tests/renderer/mesh_lod_tests.cpp`, `tests/runtime/lod_host_tests.cpp`, and `tests/vulkan_backend/mesh_lod_gpu_tests.cpp`; extend `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/tools/project_model/project_model_tests.cpp`, and `tests/csharp/Atlantis.Engine.Tests/Program.cs`.
   - Verify `check_csharp_rules.cmake`, module boundaries, Fatal-VVL GPU tests (`VVL_HITS = 0`), existing `tests/image_regression/`, and Bistro Release `--gate` zero regression.

## Files / Modules Touched (expected)

- **Docs (Governance):**
  - `docs/specs/0283-renderer-mesh-lod-group.md`
  - `docs/plans/0283-renderer-mesh-lod-group.md`
  - `docs/adr/0320-renderer-mesh-lod-group-and-capi-v1-17.md`
  - `docs/specs/README.md`
- **Atlantis Renderer:**
  - `src/renderer/include/atlantis/renderer/mesh_lod.h` (new)
  - `src/renderer/src/mesh_lod.cpp` (new)
  - `src/renderer/include/atlantis/renderer/draw_item.h`
  - `src/renderer/include/atlantis/renderer/renderer.h`
  - `src/renderer/src/renderer.cpp`
  - `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`
  - `src/renderer/src/scene_render_pipeline.cpp`
  - `src/renderer/CMakeLists.txt`
- **Atlantis Runtime & C ABI:**
  - `src/runtime/include/atlantis/runtime/lod_host.h` (new)
  - `src/runtime/src/lod_host.cpp` (new)
  - `src/runtime/include/atlantis/runtime/animation_host.h`
  - `src/runtime/src/animation_host.cpp`
  - `src/runtime/include/atlantis/runtime/runtime_application.h`
  - `src/runtime/src/runtime_application.cpp`
  - `src/runtime/src/frame_capture.cpp`
  - `src/runtime/CMakeLists.txt`
  - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
  - `src/runtime/capi/src/runtime_capi.cpp`
- **Managed `Atlantis.Engine` (C#):**
  - `src/csharp/Atlantis.Engine/LodTypes.cs` (new)
  - `src/csharp/Atlantis.Engine/Interfaces.cs`
  - `src/csharp/Atlantis.Engine/GameHost.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`
  - `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- **Tests:**
  - `tests/renderer/mesh_lod_tests.cpp` (new)
  - `tests/renderer/CMakeLists.txt`
  - `tests/runtime/lod_host_tests.cpp` (new)
  - `tests/runtime/CMakeLists.txt`
  - `tests/vulkan_backend/mesh_lod_gpu_tests.cpp` (new)
  - `tests/vulkan_backend/CMakeLists.txt`
  - `tests/runtime/capi/capi_header_c11_test.c`
  - `tests/runtime/capi/runtime_capi_tests.cpp`
  - `tests/tools/project_model/project_model_tests.cpp`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`

## Sequencing & Dependencies

1. Rebased cleanly onto `main` **after** [Spec 0282 / Plan 0282](0282-animation-v1-a5-layers-slots-sockets.md) (`C ABI v1.16`, PR #695) so `ATLANTIS_CAPI_VERSION_MINOR = 17u` has zero merge conflicts.
2. M1 (`mesh_lod.h/.cpp`) is pure CPU math and lands first with full unit tests (`mesh_lod_tests.cpp`).
3. M2 (`Renderer::drawFrame` + `SceneRenderPipeline`) integrates M1 ahead of draw sorting and shadow-caster sorting.
4. M3 (`AnimationHost` + `LodHost` + `RuntimeApplication` + `frame_capture.cpp`) wires catalog loading, skin validation, and live/capture parity.
5. M4 adds C ABI v1.17 and managed `ILodView`.
6. M5 executes full CPU, C11, C#, Fatal-VVL Vulkan GPU, image regression, and Bistro Release gate verification.

## Verification Checklist

- [x] Unit tests (`mesh_lod_tests`, `lod_host_tests`, `renderer_module_boundary_tests`, `scene_render_pipeline_tests`, `capi_header_c11_test`, `runtime_capi_tests`, `project_model_tests`, `Atlantis.Engine.Tests`): all pass.
- [x] C# rules gate (`check_csharp_rules.cmake`): zero violations.
- [x] Headless Vulkan GPU tests (`mesh_lod_gpu_tests`): automatic screen-height LOD0/LOD1/LOD2 switching + per-LOD instancing coalescing (Forward & Deferred), GPU-skinned LOD0↔LOD1 pose continuity, `shadowLodBias`, `forcedLod`, `cullScreenHeight`, and zero-LOD bit-identity.
- [x] Vulkan Validation Layers clean (`ATLANTIS_VULKAN_VALIDATION_FATAL=1`, `VVL_HITS = 0`).
- [x] Existing `tests/image_regression/` goldens pass unchanged.
- [ ] Release Bistro performance gate (`--gate --applies`, `--gate --json`): `--gate --applies` selects frame path (`applies: true`); desktop host ambient CPU remained >10% (`~28%`), so `--gate --json` needs a clean quiet-host run prior to merge.

## Rollback Plan

Revert the PR commit on `main`. Because C ABI v1.17 is strictly additive, `DrawItem::lodGroup` / `FrameRenderParams::lodCamera` default to null/nullopt, `IGameContext.Lod` is a non-breaking default property, and no shaders, RHI interfaces, or asset formats change, reverting cleanly restores the v1.16 baseline.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
