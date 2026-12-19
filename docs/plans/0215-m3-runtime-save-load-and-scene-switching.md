# Plan 0215: Runtime Save/Load, Scene Switching & Clean Restart (M3-3)

- **Spec:** [Spec 0215](../specs/0215-m3-runtime-save-load-and-scene-switching.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0215 R1–R4 (M3-3): transactional catalog scene switching & clean restart in `Atlantis::RuntimeHost`, pure-managed AOT-safe `atlantis.save/1` atomic save/load with SHA-256 + `.bak` recovery, additive `atlantis_runtime_capi` v1.4, managed `ISceneManager`/`ISaveStore`/`OnSceneLoaded` at safe frame boundaries, and `--save-dir` CLI support.

## Milestones

1. **M1 — `RuntimeHost` Catalog Scene Switch & Clean Restart (R1):**
   - Extract shared `performSceneSwap()` from `performPendingSceneReload()` in `src/runtime/src/runtime_application.cpp` (preserving Spec 0065 / ADR-0144 authoring reload semantics byte-for-byte).
   - Add `SceneSwitchError`, `hasCatalogScene(AssetGuid)`, and `switchToCatalogScene(AssetGuid)` in `runtime_application.h/.cpp` (reusing GPU assets, updating `sceneGuid_`, incrementing `sceneGeneration_`, clearing `hudHost_`, reloading `animationHost_`, leaving `audioHost_` intact, and leaving the active scene intact on failure).
2. **M2 — Additive `atlantis_runtime_capi` v1.4 (R3):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `4u` in `atlantis_runtime_capi.h` and implement `atlantis_rt_get_scene_state`, `atlantis_rt_has_scene`, and `atlantis_rt_load_scene` in `runtime_capi.cpp`.
3. **M3 — Managed `SaveTypes`, `SceneTypes`, `GameHost` Lifecycle & `--save-dir` (R2, R4):**
   - Add `SaveTypes.cs` (`SaveData` `atlantis.save/1` + SHA-256, `ISaveStore`, `FileSaveStore` atomic `.tmp` + `.bak`, `MemorySaveStore`) and `SceneTypes.cs` (`SceneTransitionKind`, `SceneTransitionInfo`, `ISceneManager`, `HeadlessSceneManager`).
   - Wire `IGameContext.Scenes`, `IGameContext.Saves`, `IGameModule.OnSceneLoaded`, `FixedStepLoop.ResetAccumulator`, `GameHostOptions.SaveDirectory`, safe frame-boundary transitions in `GameHost.cs` and `InputReplay.cs`, and quarantined `Native/` v1.4 bindings (`ExpectedAbiMinor = 4u`).
   - Add `--save-dir <path>` option to `templates/blank_csharp/src/Launcher/Program.cs` and `src/tools/project_cli/`.
4. **M4 — Tests, VVL, Relocated SDK E2E, Performance Check & Docs:**
   - Add `tests/runtime/scene_switch_tests.cpp` and update `tests/runtime/CMakeLists.txt`.
   - Extend `tests/runtime/capi/` (C11 v1.4 + live Vulkan multi-scene switch & clean restart) and `tests/csharp/Atlantis.Engine.Tests/` (`save-scene-headless` + `live-save-scene` with `VVL_HITS=0`).
   - Run `atlantis_project_cli_tests`, relocated SDK multi-scene + `--save-dir` E2E (`VVL_HITS=0`), performance gate/benchmark check, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp` (modified)
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` (modified)
- `src/csharp/Atlantis.Engine/SaveTypes.cs`, `src/csharp/Atlantis.Engine/SceneTypes.cs` (new)
- `src/csharp/Atlantis.Engine/Interfaces.cs`, `src/csharp/Atlantis.Engine/GameTypes.cs`, `src/csharp/Atlantis.Engine/FixedStepLoop.cs`, `src/csharp/Atlantis.Engine/GameHost.cs`, `src/csharp/Atlantis.Engine/InputReplay.cs` (modified)
- `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`, `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`, `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs` (modified)
- `templates/blank_csharp/src/Launcher/Program.cs` (modified)
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h`, `src/tools/project_cli/src/project_cli.cpp` (modified)
- `tests/runtime/CMakeLists.txt`, `tests/runtime/scene_switch_tests.cpp` (new/modified)
- `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp` (modified)
- `tests/csharp/CMakeLists.txt`, `tests/csharp/Atlantis.Engine.Tests/Program.cs` (modified)
- `tests/tools/project_cli/project_cli_tests.cpp` (modified — `--save-dir` CLI parsing coverage)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor_app/`, `src/tools/asset_cooker/`, `src/tools/gltf_importer/`, or `shaders/`.

## Verification Checklist

- [ ] `atlantis_runtime_tests` and `atlantis_project_cli_tests` pass 100%.
- [ ] `ctest -R "^runtime_capi:"` & `ctest -L csharp` pass 100% (`csharp: rules`, C11 v1.4 conformance, `save-scene-headless` save/corruption/backup/switch/restart, `live-save-scene` live Vulkan multi-scene switch + clean restart + cross-session save/reload, `VVL_HITS=0`).
- [ ] Relocated SDK E2E (multi-scene switch + `--save-dir` save/reload + zero-SDK `publish`) passes cleanly (`VVL_HITS=0`).
- [ ] Performance gate: `atlantis_runtime --gate --applies` checked; Release Bistro benchmark/gate check recorded confirming zero static-scene regression.

## Rollback & Definition of Done

Revert the implementation PR commit; `switchToCatalogScene`, `atlantis.save/1`, and C ABI v1.4 are strictly additive with zero shader, renderer, or static-scene changes. See [definition-of-done.md](../process/definition-of-done.md).
