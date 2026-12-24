# Plan 0303: Animation V1.1 Batch 2 — End-to-End `SourceGuid + ClipId` Identity & Runtime Resolution

- **Spec:** [Spec 0303](../specs/0303-animation-v11-clipid-runtime-resolution.md)
- **ADR:** [ADR 0338](../adr/0338-end-to-end-clipid-identity-external-clip-loading-and-capi-v1-21.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-24 (approved Spec 0303 + ADR 0338 + Plan 0303 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Propagate persistent `SourceGuid + ClipId` identity from `.animlib.json` and `atlantis.anim_compiled/1` through managed pose evaluation (`two-walks`), `Atlantis.Engine` load-time compact index resolution, and native `AnimationHost` (including external appended `.aanim` clips and additive C ABI `v1.21`).

## Tasks & Sequencing

1. **M1 — Disambiguated Managed Pose Evaluator & Compiled Clip Identity (`Atlantis.Animation.Authoring`):**
   - Upgrade `AnimationPoseEvaluator.cs` & `AnimationProjectIndex.cs` to index clips by `(SourceGuid, ClipId)` / `ClipId` / non-overwriting `ClipName`, pair co-located / `artifactPath`-linked libraries per `.aanim`, and reject ambiguous name-only lookups (`two-walks` fix).
   - Add optional additive `ArtifactPath` & `ContentHash` to `AnimationLibraryDocument.cs`, `SourceGuid` & `ClipBindings` to `AnimationControllerAssets.cs`, and emit them + rigid-vs-skinned / 0-channel / multi-driver part conflict diagnostics in `AnimationControllerCompiler.cs`.
2. **M2 — `Atlantis.Engine` Load-Time Compact-Index `(SourceGuid, ClipId)` Resolution (`Atlantis.Engine`):**
   - Extend `AnimationTypes.cs` (`AnimationClipInfo`, `AnimationStateDef`, `AnimationBlend1DChild`), `AnimationGraphLoader.cs`, and `AnimationStateMachine.cs` (`AnimatorHost` resolve `(SourceGuid, ClipId)` -> unique `ClipId` -> unique `ClipName` into compact `uint` arrays, preserving 0 B/tick & legacy Builder overloads).
3. **M3 — Native Library `artifactPath`, `AnimationHost` Deterministic/External Clip Loading & Additive C ABI `v1.21` (C++ + `GameHost.cs`):**
   - Add optional `artifactPath` & `contentHash` to `skeleton_library.h/.cpp` and populate `artifactPath` in `src/tools/gltf_importer/import_command.cpp`.
   - Upgrade `animation_host.h/.cpp`: deterministic `.animlib.json` selection, per-clip `(sourceGuid, clipId)` storage, automatic loading + skeleton remapping of external `artifactPath` `.aanim` clips (e.g. appended `Celebrate`), and `findClipIndexByIdentity` / `getClipIdentity`.
   - Bump C ABI to `1.21.0` (`atlantis_runtime_capi.h`, `runtime_capi.cpp`, `GameHost.cs` / `NativeRuntimeBridge.cs`) adding `atlantis_rt_animation_get_clip_identity`.
4. **M4 — Tests & Verification:**
   - Add C# tests in `tests/csharp/Atlantis.Animation.Tests/Program.cs` (`two-walks` end-to-end across swapped directories/orders, ambiguous name refusal, rigid-vs-skinned & 0-channel & multi-driver part diagnostics, reordered Hand/Foot socket parity).
   - Add C++ tests in `tests/asset_system/` (`skeleton_library`), `tests/runtime/animation_host_tests.cpp` (deterministic library matching + external appended `Celebrate` clip playback by `ClipId`), and `tests/runtime_capi/` (C ABI `1.21.0` `atlantis_rt_animation_get_clip_identity`).
   - Build C++ Release targets (`-- /m:1 /nr:false`) + C# Release out-of-tree (`--artifacts-path build/csharp_extra`) and run all C++/C#/Editor/policy tests cleanly.

## Files Touched

- `src/csharp/Atlantis.Animation.Authoring/AnimationPoseEvaluator.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationProjectIndex.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationLibraryDocument.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationControllerAssets.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationControllerCompiler.cs`
- `src/csharp/Atlantis.Engine/AnimationTypes.cs`
- `src/csharp/Atlantis.Engine/AnimationGraphLoader.cs`
- `src/csharp/Atlantis.Engine/AnimationStateMachine.cs`
- `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`
- `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs`
- `src/asset_system/include/atlantis/asset_system/skeleton_library.h`
- `src/asset_system/src/skeleton_library.cpp`
- `src/tools/gltf_importer/import_command.cpp`
- `src/runtime/include/atlantis/runtime/animation_host.h`
- `src/runtime/src/animation_host.cpp`
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`
- `src/runtime/capi/src/runtime_capi.cpp`
- `tests/csharp/Atlantis.Animation.Tests/Program.cs`
- `tests/asset_system/skeleton_library_tests.cpp`
- `tests/runtime/animation_host_tests.cpp`
- `tests/runtime/capi/capi_header_c11_test.c`
- `tests/runtime/capi/runtime_capi_tests.cpp`
- `tests/tools/project_model/project_model_tests.cpp`
- `docs/specs/0303-animation-v11-clipid-runtime-resolution.md`, `docs/adr/0338-end-to-end-clipid-identity-external-clip-loading-and-capi-v1-21.md`, `docs/plans/0303-animation-v11-clipid-runtime-resolution.md`, `docs/specs/README.md`

## Verification Checklist

- [x] C++ Release build (`atlantis_asset_system_tests`, `atlantis_runtime_tests`, `atlantis_runtime_capi_tests`, `atlantis_gltf_importer`, `atlantis_gltf_importer_tests`, `atlantis_runtime_capi`, `atlantis_project_model_tests`) succeeded via `-- /m:1 /nr:false` with 0 errors.
- [x] C++ tests passed (`atlantis_asset_system_tests "[animation]"` 163/12, `atlantis_runtime_tests "[animation]"` 7254/12, `atlantis_gltf_importer_tests "[animation]"` 82/5, `atlantis_project_model_tests` 206/9, `ctest -R "^runtime_capi: "` 8/8 with Vulkan Validation Layers clean).
- [x] C# Release out-of-tree build (`Atlantis.Animation.Tests`, `Atlantis.Animation.Cli`, `Atlantis.Engine.Tests`, `Atlantis.Editor.Tests` via `--artifacts-path build/csharp_extra -m:1 -nr:false -warnaserror`) succeeded with 0 warnings, 0 errors, and 0 stray `bin`/`obj`.
- [x] `Atlantis.Animation.Tests all --cli-dll ...`, `Atlantis.Engine.Tests` (`animation-headless`, `anim-sm-async-assets`), `Atlantis.Editor.Tests --repo` (1855/1855), `csharp: rules`, `editor_app: package policy` + negative check (3/3), and `git diff --check` passed cleanly.

## Rollback & Definition of Done

Revert the PR commit(s); `.askin`/`.aanim` v1 formats, shaders, existing C ABI `v1.11–v1.20` structs, and NuGet packages are untouched. See [definition-of-done.md](../process/definition-of-done.md).
