# Plan 0211: glTF Skeletal Skinning & Scene Animation Pipeline (M3-1)

- **Spec:** [Spec 0211](../specs/0211-m3-gltf-skeletal-skinning-and-animation.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0211 R1–R4 (M3-1): `.askin`/`.aanim` binary codecs & deterministic skinning evaluator in `Atlantis::AssetSystem`, glTF 2.0 skin/animation export in `atlantis_gltf_importer`, per-instance host-coherent skinning & rigid-node animation in `Atlantis::RuntimeHost`, and additive `atlantis_runtime_capi` v1.2 + `Atlantis.Engine` `IAnimationView`.

## Milestones

1. **M1 — `.askin`/`.aanim` Codecs & Deterministic Evaluator (`Atlantis::AssetSystem`, R1):**
   - Add `animation_artifact.h/.cpp` (v1 little-endian `.askin` & `.aanim` encode/decode + strict validation).
   - Add `animation_eval.h/.cpp` (clip sampling for `Step`/`Linear`/`CubicSpline`, pose cross-fade, joint palette hierarchy, zero-alloc 60-byte linear-blend skinning).
   - Register sources in `src/asset_system/CMakeLists.txt` (Core-only boundary preserved).
2. **M2 — glTF 2.0 Skin & Animation Import (`atlantis_gltf_importer`, R2):**
   - Add `animation_import.h/.cpp` extracting `JOINTS_0`/`WEIGHTS_0`, `skins`, and `animations` from `cgltf_data`.
   - Update `import_command.h/.cpp` & `CMakeLists.txt` to carry skin weights through handedness splits and emit companion `<base>.askin` / `<base>.aanim` (plus `<name>.aanim` for scene-node clips) without altering non-animated glTF outputs.
3. **M3 — Runtime Animation Host & C ABI v1.2 (`Atlantis::RuntimeHost`, `atlantis_runtime_capi`, R3–R4):**
   - Add `animation_host.h/.cpp` in `src/runtime/` managing loaded skin/clip sets, per-entity `EntityAnimator` state, lazy per-instance `renderer::Mesh` vertex updates, and rigid scene-node transform updates.
   - Hook `RuntimeApplication` (`runtime_application.h/.cpp`, `frame_capture.cpp`, `CMakeLists.txt`) to load sibling `.askin`/`.aanim` and resolve per-entity skinned `Mesh*`.
   - Extend `atlantis_runtime_capi.h` (v1.2.0) & `runtime_capi.cpp` with clip query, play/stop/cross-fade, step, and state functions.
4. **M4 — `Atlantis.Engine` `IAnimationView`, Tests, VVL, Performance Gate & Docs (R4):**
   - Add `AnimationTypes.cs` and wire `IGameContext.Animations`, `Native/RuntimeCapiNative.cs`, `GameHost.cs`, and `HeadlessAnimationView` (`InputReplay.cs`).
   - Add unit & live Vulkan tests in `tests/asset_system/`, `tests/tools/gltf_importer/`, `tests/runtime/capi/`, and `tests/csharp/Atlantis.Engine.Tests/`, verifying skinned pixel deformation + rigid-node motion + relocated SDK `import-gltf` -> `test --json` (`VVL_HITS=0`).
   - Run clean Release `atlantis_runtime --gate --json` (`verdict: pass`) and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/asset_system/CMakeLists.txt` (modified)
- `src/asset_system/include/atlantis/asset_system/animation_artifact.h`, `src/asset_system/src/animation_artifact.cpp` (new)
- `src/asset_system/include/atlantis/asset_system/animation_eval.h`, `src/asset_system/src/animation_eval.cpp` (new)
- `src/tools/gltf_importer/CMakeLists.txt` (modified)
- `src/tools/gltf_importer/animation_import.h`, `src/tools/gltf_importer/animation_import.cpp` (new)
- `src/tools/gltf_importer/import_command.h`, `src/tools/gltf_importer/import_command.cpp` (modified)
- `src/runtime/CMakeLists.txt` (modified)
- `src/runtime/include/atlantis/runtime/animation_host.h`, `src/runtime/src/animation_host.cpp` (new)
- `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp` (modified)
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` (modified)
- `src/csharp/Atlantis.Engine/AnimationTypes.cs` (new)
- `src/csharp/Atlantis.Engine/Interfaces.cs`, `src/csharp/Atlantis.Engine/Native/RuntimeCapiNative.cs`, `src/csharp/Atlantis.Engine/GameHost.cs`, `src/csharp/Atlantis.Engine/InputReplay.cs` (modified)
- `tests/asset_system/CMakeLists.txt`, `tests/asset_system/animation_artifact_tests.cpp` (new/modified)
- `tests/tools/gltf_importer/gltf_importer_tests.cpp` (modified)
- `tests/runtime/capi/runtime_capi_tests.cpp` (modified)
- `tests/csharp/Atlantis.Engine.Tests/Program.cs` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor_app/`, `src/tools/asset_cooker/`, or `shaders/`.

## Verification Checklist

- [ ] `ctest -R "asset_system|gltf_importer"` passes 100% (`.askin`/`.aanim` codecs, skinning/clip math, handedness-split weights, include-scan boundaries).
- [ ] `ctest -R "runtime_capi"` & `ctest -L csharp` pass 100% (`csharp: rules`, C11 ABI v1.2 conformance, headless & live Vulkan skinned-mesh pixel deformation + rigid-node animation, `VVL_HITS=0`).
- [ ] Relocated SDK E2E (`atlantis_project create` -> `import-gltf` rigged/animated glTF -> `test --json`) passes cleanly (`VVL_HITS=0`).
- [ ] Performance gate: `atlantis_runtime --gate --applies` checked; clean Release `atlantis_runtime --gate --json` reaches `verdict: pass`.

## Rollback & Definition of Done

Revert the implementation PR commit; `.askin`/`.aanim` artifacts, `AnimationHost`, and C ABI v1.2 exports are strictly additive with zero changes to existing shaders or static-mesh pipelines. See [definition-of-done.md](../process/definition-of-done.md).
