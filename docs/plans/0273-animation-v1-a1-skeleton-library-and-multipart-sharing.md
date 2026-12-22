# Plan 0273 — Animation V1 A1: Skeleton Signatures, Persistent Clip Library, Animation-Only Append & Multi-Part Sharing

- **Spec:** [Spec 0273](../specs/0273-animation-v1-a1-skeleton-library-and-multipart-sharing.md)
- **ADR:** [ADR 0310](../adr/0310-skeleton-signatures-animation-library-and-two-stage-multipart-sharing.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Joint Human Review:** Approved (user directive, 2026-12-22, Animation V1 Plan A1)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Animation V1 Milestone A1 across `Atlantis::AssetSystem`, `atlantis_gltf_importer`, `Atlantis::RuntimeHost`, and `Atlantis.Animation.Authoring`: canonical bone-path skeleton signatures & remaps, persistent `ClipId` library manifests with reorder-safe reimport & animation-only append, importer rig normalization/diagnostics, two-stage multi-part pose/palette sharing, and shared C# query/diff/legacy services.

## Milestones / Task Breakdown

1. **M1 — `Atlantis::AssetSystem` Skeleton Signatures, Remaps & Library Manifest (`R1`, `R2`):**
   - Add `skeleton_library.{h,cpp}` (registered in `src/asset_system/CMakeLists.txt`, Core-only per ADR-0043): canonical bone paths, `SkeletonDescriptor`, deterministic 64-bit hex `computeSkeletonSignature`, `computeSkeletonRemap` (with bone-path & bind-pose diagnostics), `areSkinsPaletteCompatible`, `AnimationLibraryManifest` (`atlantis.anim_library/1`) JSON codec, `reconcileAnimationLibraryReimport`, and `remapAnimationClipToSkeleton`.
2. **M2 — `gltf_importer` Normalization, Diagnostics, Manifest & Append Mode (`R2`, `R3`):**
   - Update `animation_import.{h,cpp}` to normalize static non-joint helper ancestors, detect same-mesh-different-skin & non-identity roots, and build `SkeletonDescriptor` + constraints diagnostics.
   - Update `import_command.{h,cpp}` and `main.cpp` to emit `<name>.animlib.json`, report limits/diagnostics in `import_report.txt`, support `--existing-library=<path>` reorder-safe reimport, and support `--append-to-library=<path>` (`importAnimationOnlyGltf`) for meshless animation-only glTFs.
3. **M3 — `Atlantis::RuntimeHost` Two-Stage Multi-Part Sharing & `ClipId` Playback (`R4`):**
   - Extend `animation_host.{h,cpp}` with `bindCharacterRig`, `addCharacterRigPart`, `unbindCharacterRig`, `registerClipIds`, `playAnimationByClipId`, two-stage local/global pose + GPU palette sharing, and `evaluatedPoseCount()` / `sharedPalettePartCount()` telemetry.
   - Extend `runtime_application.cpp` / `scene_load.h` to auto-bind compatible multi-part skinned descendants under non-Renderable root nodes from `ValidatedSceneData`.
4. **M4 — `Atlantis.Animation.Authoring` Library, Legacy Adapter & Shared Queries (`R5`):**
   - Add `AnimationLibraryDocument.cs` (exact signature/JSON parity with C++, `BuildReadOnlyLegacyView`) and `AnimationLibraryService.cs` (`QueryCompatibleClips`, `QueryCharacterDependencies`, `ComputeReimportDiff`, `ApplyReimportMapping`).
   - Add additive `ClipId` on `AnimStateDoc` and `SkeletonSignature` on `AnimationControllerDocument` in `AnimationDocument.cs` / `AnimationOperations.cs` / `AnimationAuthoringSession.cs`.
5. **M5 — Verification & Gates (`R1`–`R5`):**
   - Add C++ tests in `tests/asset_system/skeleton_library_tests.cpp`, `tests/tools/gltf_importer/gltf_animation_library_tests.cpp`, `tests/runtime/animation_host_tests.cpp`, and `tests/runtime/animation_capture_correctness_gpu_tests.cpp`.
   - Add C# tests `anim-a1-library` in `tests/csharp/Atlantis.Animation.Tests/` (wired in `tests/csharp/CMakeLists.txt`).
   - Run full C++ unit/importer/GPU (`VVL=0`), C# full suite, `csharp: rules`, and performance gate applicability check.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `src/asset_system/{include/atlantis/asset_system/skeleton_library.h,src/skeleton_library.cpp,CMakeLists.txt}` | Skeleton signatures, remap tables, palette compatibility, `atlantis.anim_library/1` codec, reimport reconciliation, clip remapping | R1, R2 |
| `src/tools/gltf_importer/{animation_import.h,animation_import.cpp,import_command.h,import_command.cpp,main.cpp}` | Helper-node normalization, rig diagnostics, `<name>.animlib.json`, `--existing-library`, `--append-to-library` | R2, R3 |
| `src/runtime/{include/atlantis/runtime/animation_host.h,include/atlantis/runtime/scene_load.h,src/animation_host.cpp,src/scene_load.cpp,src/runtime_application.cpp}` | Character rig binding, two-stage pose/palette sharing, `ClipId` lookup, scene-load multi-part auto-binding | R4 |
| `src/csharp/Atlantis.Animation.Authoring/{AnimationLibraryDocument.cs,AnimationLibraryService.cs,AnimationDocument.cs,AnimationAuthoringSession.cs}` | C# `atlantis.anim_library/1`, legacy read-only view, compatible clip & dependency queries, reimport diff/repair | R5 |
| `tests/{asset_system,tools/gltf_importer,runtime,csharp}/*` | Full A1 unit, importer, GPU (`VVL=0`), and C# authoring/parity tests | R1–R5 |
| `docs/{specs,plans,adr}/0273*`, `0310*`, `docs/specs/README.md` | Concise SDD records | Governance |

## Sequencing & Dependencies

`M1 (AssetSystem)` → `M2 (gltf_importer)` + `M3 (RuntimeHost)` → `M4 (C# Authoring)` → `M5 (Tests & Gates)`. Unblocks `A2` (Clip Preview & Event Tracks) and `A3` (Controller Graph Editor & Co-Authoring).

## Verification Checklist

- [x] `R1`: Bone-path skeleton signatures, joint remapping, mismatch diagnostics, and `areSkinsPaletteCompatible` pass in `atlantis_asset_system_tests` (`667/667` test cases, `23,490` assertions, incl. `module_boundary_tests` & golden parity `skel_f89754c5f158a6c7` / `clip_a0367517fc58f343`).
- [x] `R2`: Persistent `ClipId` survives clip reordering on `--existing-library`, animation-only meshless glTF appends cleanly with reordered joints on `--append-to-library`, and reimport diff flags missing/ambiguous clips (`atlantis_gltf_importer_tests ~[bistro]`: `53/53` test cases, `1,184` assertions).
- [x] `R3`: Helper-node parent normalization, non-identity root, same-mesh-different-skin, and limit diagnostics verified in `import_report.txt` and `<name>.animlib.json` (`atlantis_gltf_importer_tests`).
- [x] `R4`: Non-Renderable root drives identical + remapped skinned parts with single pose eval & shared GPU palette slice, dynamic part add/remove without clock restart, independent instances, and `ClipId` playback (`atlantis_runtime_tests`: `66/66`, `1,292` assertions; `ctest Runtime GPU Animation`: `11/11`, `VVL=0`).
- [x] `R5`: C# `AnimationLibraryDocument` signature parity with C++ (`skel_f89754c5f158a6c7` / `clip_a0367517fc58f343`), legacy read-only adapter, compatible-clip/dependency queries, publish-blocking check, and reimport diff/remap pass (`csharp: anim-a1-library`, `csharp: rules`).
- [x] Regression: All existing `atlantis_asset_system_tests` (`667/667`), `atlantis_gltf_importer_tests` (`53/53`), `atlantis_runtime_tests` (`66/66`), `atlantis_component_layout_c11_test`, `atlantis_vulkan_backend_gpu_tests [skinning]` (`3/3`, `VVL=0`), `ctest -L csharp -LE gpu` (`60/60`), and `ctest -L csharp -L gpu` (`19/19`, `VVL=0`) pass. Note: `--gate --applies` matched `src/runtime/*` (`applies:true`); this build has `ATLANTIS_PROFILING=OFF` and lacks untracked `content/bistro`, so the perf gate is disclosed as unrun in the PR rather than claimed passed.

## Rollback Plan

Revert the PR commit(s): `.askin` v1 / `.aanim` v1 binary formats, C ABI v1.12, shaders, and single-entity animation APIs are untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
