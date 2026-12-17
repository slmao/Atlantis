# Plan 0206: Unified Project Build, Test, and Standalone Windows Package CLI (`atlantis_project`)

- **Spec:** [Spec 0206](../specs/0206-project-build-test-publish-cli.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0206 R1–R6: add `Atlantis::ProjectCli` and Windows executable `atlantis_project.exe` (`src/tools/project_cli/`) delivering `create`, `build`, `run`, `test`, and `publish` commands, update `templates/blank_csharp/src/Launcher/Program.cs` for zero-SDK published-package boot, stage `bin/atlantis_project.exe` into `atlantis_windows_sdk_dist`, and complete the M1 capstone relocated end-to-end verification (creating, editing C#, testing, publishing, deleting the SDK/project, and running the standalone packaged player).

## Milestones / Task Breakdown

1. **M1 — `Atlantis::ProjectCli` Library, Argument Parser, and Template Scaffolder (R1, R2):**
   - Add `src/tools/project_cli/` (`atlantis_project_cli_lib` linking `Atlantis::ProjectModel` only; no Runtime/Connection/Remote/Vulkan dependency):
     - `include/atlantis/tools/project_cli/project_cli.h` — pure public API (`ParsedCommand`, `parseProjectCliArgs`, `isValidProjectName`, `runProjectCli`).
     - `src/process_util.h` / `src/process_win32.cpp` — private child-process runner (environment override for `ATLANTIS_SDK_ROOT`, inherited console mode for `run`, captured stdout+stderr mode for `test`).
     - `src/project_cli.cpp` — SDK discovery (`--sdk` > `ATLANTIS_SDK_ROOT` > sibling `<exe_dir>/../sdk_manifest.json`), `create` scaffolding with `BlankProject` -> `<name>` substitution and `engineVersion` stamping.
   - Hook `add_subdirectory(src/tools/project_cli)` into root `CMakeLists.txt` (`if(NOT ANDROID)`).
2. **M2 — Offline `build`, `run`, `test`, and `publish` Workflows (R3, R4, R5, R6):**
   - Implement CMake-free catalog cooking (`parseAssetCatalogSource` -> `atlantis_asset_cooker.exe` per entry -> `--kind=assemble-catalog`) and `dotnet build` orchestration for `build`.
   - Implement `run` (optional `--skip-build` + forwarded `--max-frames` / `--remote-port` / `--session-file` / `--no-validation`, propagating child exit code).
   - Implement `test` (`doctor` -> `cook` -> `build` -> `smoke` asserting exit `0` + zero `[ERROR]`/`Validation Error`/`VUID-`, with human and `--json` output).
   - Implement `publish` (clean `<out>/`, cook into `<out>/cooked/`, `dotnet publish --no-self-contained` or `--self-contained`, copy `atlantis_runtime_capi.dll`, `shaders/`, `assets/`, `atlantis.project.json`, emit `package_manifest.json` v1).
   - Add thin executable `src/tools/project_cli/main.cpp` (`atlantis_project.exe`).
3. **M3 — Packaged-Player Boot & SDK Staging Integration (R6):**
   - Update `templates/blank_csharp/src/Launcher/Program.cs` (`LoadManifestDefaults`) to prefer `<dir>/cooked/asset_catalog.txt` over `<dir>/.atlantis/cooked/asset_catalog.txt` so published players boot with `ATLANTIS_SDK_ROOT` unset.
   - Update `cmake/AtlantisDistribution.cmake` and `cmake/stage_windows_sdk.cmake` to build and stage `bin/atlantis_project.exe` and record `"projectCli": "bin/atlantis_project.exe"` in `sdk_manifest.json`.
4. **M4 — Unit Tests, Boundary Checks, Relocated M1 Capstone Proof, and Docs:**
   - Add `tests/tools/project_cli/{CMakeLists.txt,project_cli_tests.cpp}` (`ctest -R project_cli`) covering arg parsing, project-name validation, `create` scaffolding, refusal of non-empty target dir, `gltf_import` cook refusal, and module-boundary include scanning.
   - Run full relocated M1 capstone proof in `%TEMP%` (`create` -> edit C# -> `test --json` -> `run` -> `publish` -> delete SDK & source project + unset `ATLANTIS_SDK_ROOT` -> run packaged `<Name>.exe` with Vulkan Validation Layers clean).
   - Verify existing `project_model`, `cli_boundary`, `csharp: rules` tests and `atlantis_runtime --gate --applies` (running Release `--gate` if matched).
   - Update `docs/architecture/module_boundaries.md` and `docs/specs/README.md`.

## Files / Modules Touched (expected)

- `CMakeLists.txt` (modified — `add_subdirectory(src/tools/project_cli)` and `add_subdirectory(tests/tools/project_cli)` inside `if(NOT ANDROID)`)
- `src/tools/project_cli/CMakeLists.txt` (new)
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` (new)
- `src/tools/project_cli/src/process_util.h` & `src/tools/project_cli/src/process_win32.cpp` (new)
- `src/tools/project_cli/src/project_cli.cpp` (new)
- `src/tools/project_cli/main.cpp` (new — Windows executable `atlantis_project`)
- `templates/blank_csharp/src/Launcher/Program.cs` (modified — check `cooked/asset_catalog.txt` for published packages)
- `cmake/AtlantisDistribution.cmake` & `cmake/stage_windows_sdk.cmake` (modified — stage `bin/atlantis_project.exe`)
- `tests/tools/project_cli/CMakeLists.txt` & `tests/tools/project_cli/project_cli_tests.cpp` (new)
- `docs/architecture/module_boundaries.md` & `docs/specs/README.md` (post-implementation sync)

No changes to `src/runtime/`, `src/cli/`, `src/rhi/`, `src/vulkan_backend/`, `src/renderer/`, `src/render_graph/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor/`, `src/editor_app/`, `Atlantis.Gameplay`, or `Atlantis.Engine`.

## Sequencing & Dependencies

1. M1 lands first so the parser, validator, process utility, and scaffolder compile and unit-test cleanly.
2. M2 adds `build`, `run`, `test`, and `publish` over M1.
3. M3 wires `Program.cs` packaged boot and stages `atlantis_project.exe` in `atlantis_windows_sdk_dist`.
4. M4 executes unit, boundary, relocated M1 capstone, and applicable gate checks.

## Verification Checklist

- [ ] Unit & boundary tests (R1–R3): `ctest -R project_cli` passes arg-parsing, project-name validation, template scaffolding, cook-plan refusal, and module-boundary include-scan tests.
- [ ] Existing boundary & C# tests: `ctest -R "project_model|csharp: rules"` and `atlantis_cli_tests` (incl. `cli_boundary_tests`) remain 100% green.
- [ ] M1 capstone relocated E2E proof (R2–R6): Using only a relocated copy of `dist/atlantis-sdk-win-x64` in `%TEMP%`, run `atlantis_project create` -> edit pure C# `GameModule.cs` -> `atlantis_project test --json` (exit `0`, `"ok":true`, Vulkan Validation Layers clean) -> `atlantis_project run --max-frames 5 --skip-build` (exit `0`) -> `atlantis_project publish` (exit `0`).
- [ ] Second-machine standalone package proof (R6): Delete both the relocated SDK and source project directories, unset `ATLANTIS_SDK_ROOT`, and launch the published `<Name>.exe --max-frames 8` directly — passes with exit `0`, runs the edited C# logic, and produces **0 Vulkan Validation Layer warnings/errors**.
- [ ] Performance gate: Check `atlantis_runtime --gate --applies`; run Release `--gate --json` if matched and confirm `verdict: pass`.

## Rollback Plan

Revert the implementation PR commit; `src/tools/project_cli/` and `tests/tools/project_cli/` are purely additive, `atlantis.exe` and `src/runtime/` are untouched, and `Program.cs`'s `cooked/asset_catalog.txt` check is backward compatible.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; all listed build, unit, boundary, relocated M1 capstone, Vulkan Validation Layers, and applicable gate checks must pass before opening the implementation PR.
