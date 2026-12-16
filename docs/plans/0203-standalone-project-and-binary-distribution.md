# Plan 0203: Standalone Project Manifest, Precompiled Windows SDK Distribution, and Prerequisite Checks

- **Spec:** [Spec 0203](../specs/0203-standalone-project-and-binary-distribution.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0203 R1–R5: canonical engine SemVer versioning, `atlantis_project_model` manifest parser/validator, `atlantis_doctor.exe` prerequisite checker, relocatable `atlantis_runtime.exe` shader/fallback-asset resolution, Windows SDK distribution staging (`atlantis_windows_sdk_dist`), and the `templates/blank_csharp/` starter project template.

## Milestones / Task Breakdown

1. **M1 — Engine Versioning & `atlantis_project_model` Library (R1, R2, R3):**
   - Set `project(Atlantis VERSION 0.1.0 LANGUAGES CXX C)` in root `CMakeLists.txt`.
   - Add `src/tools/project_model/` (`atlantis_project_model` static library linking `Atlantis::Core`, `Atlantis::AssetSystem`, `Atlantis::ShaderSystem` only):
     - `semver.h/.cpp` — strict `MAJOR.MINOR.PATCH` parsing and compatibility predicate.
     - `project_manifest.h/.cpp` — `atlantis.project.json` v1 parsing, safe-relative-path validation, `entrySceneGuid` parsing, and `catalogSource` cross-check.
     - `sdk_manifest.h/.cpp` — `sdk_manifest.json` v1 parsing and filesystem/shader-manifest integrity validation.
   - Add `tests/tools/project_model_tests.cpp` covering schema validation, path traversal rejection, SemVer matrix, missing files, and module-boundary include checks.
2. **M2 — `atlantis_doctor.exe` Prerequisite & Compatibility Checker (R3):**
   - Add Windows executable `atlantis_doctor` (`src/tools/project_model/doctor_main.cpp`) checking SDK integrity, dynamic `vulkan-1.dll` / physical-device probe, `.NET 10` SDK probe, and optional `--project` compatibility, with human and `--json` output and exit codes `0`/`1`/`2`.
   - Add subprocess smoke tests in `tests/tools/project_model_tests.cpp` verifying `--json` output, invalid-project exit `1`, and usage-error exit `2`.
3. **M3 — Relocatable `atlantis_runtime.exe` Path Resolution (R4):**
   - Extend executable-private `src/runtime/cli.h`/`.cpp` with `--shader-manifest <path>`, `--default-environment <aenv>`, and `--default-environment-meta <meta>`.
   - Update `src/runtime/main.cpp` to resolve sibling `<exe_dir>/../sdk_manifest.json` layout when explicit flags are absent, falling back cleanly to `ATLANTIS_RUNTIME_*` build-tree macros for existing in-tree dev runs.
   - Add CLI parsing unit tests in `tests/runtime/cli_tests.cpp`.
4. **M4 — Windows SDK Staging Target & `templates/blank_csharp/` (R1, R5):**
   - Add `templates/blank_csharp/` (`atlantis.project.json`, `AGENTS.md`, `assets/asset_catalog.txt`, `assets/meshes/room_cube.mesh.txt`, `assets/scenes/main.scene.txt`, `src/Launcher/`, `src/GameLogic/`).
   - Add `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, and `sdk/dotnet/Atlantis.Sdk.props.in` defining Windows-only custom target `atlantis_windows_sdk_dist` emitting `<build>/dist/atlantis-sdk-win-x64/` + `sdk_manifest.json`.
   - Run full relocated end-to-end verification in a temp directory outside the repo and build tree.

## Files / Modules Touched (expected)

- `CMakeLists.txt` (add `VERSION 0.1.0`, `add_subdirectory(src/tools/project_model)`, include `cmake/AtlantisDistribution.cmake`)
- `cmake/AtlantisDistribution.cmake` (new)
- `cmake/stage_windows_sdk.cmake` (new)
- `cmake/templates/Atlantis.Sdk.props.in` (new)
- `src/tools/project_model/CMakeLists.txt` (new)
- `src/tools/project_model/include/atlantis/tools/project_model/semver.h` (new)
- `src/tools/project_model/include/atlantis/tools/project_model/project_manifest.h` (new)
- `src/tools/project_model/include/atlantis/tools/project_model/sdk_manifest.h` (new)
- `src/tools/project_model/src/semver.cpp` (new)
- `src/tools/project_model/src/project_manifest.cpp` (new)
- `src/tools/project_model/src/sdk_manifest.cpp` (new)
- `src/tools/project_model/src/json_util.h` / `json_util.cpp` (new — small private JSON reader)
- `src/tools/project_model/doctor_main.cpp` (new — Windows-only `atlantis_doctor`)
- `src/runtime/cli.h` / `src/runtime/cli.cpp` / `src/runtime/main.cpp` (executable-private `--shader-manifest` + sibling SDK layout discovery)
- `templates/blank_csharp/**` (new — starter project template following ADR 0243 three-assembly split)
- `tests/tools/project_model_tests.cpp` & `tests/tools/CMakeLists.txt` (new/modified)
- `tests/runtime/cli_tests.cpp` (modified — add `--shader-manifest` tests)
- `docs/architecture/module_boundaries.md` & `docs/specs/README.md` (post-implementation status sync)

No changes to `Atlantis::RuntimeHost`, `Atlantis::RHI`, `Atlantis::VulkanBackend`, `Atlantis::Renderer`, `Atlantis::RenderGraph`, `Atlantis::World`, `Atlantis::Connection`, `Atlantis::Remote`, `Atlantis::Cli`, `Atlantis.Gameplay`, or `Atlantis.Editor`.

## Sequencing & Dependencies

1. M1 (`atlantis_project_model`) lands first because both M2 (`atlantis_doctor`) and M4 (manifest verification) depend on it.
2. M2 and M3 are independent and can build/test sequentially before M4 stages all binaries together.
3. M4 runs the final relocated end-to-end proof copying the staged SDK and template outside the repo/build tree.

## Verification Checklist

- [ ] Unit tests (R1–R3): `ctest -R project_model` passes all manifest, path-traversal, SemVer compatibility, SDK-integrity, and boundary include-scan tests.
- [ ] Runtime CLI tests (R4): `ctest -R runtime_cli` passes `--shader-manifest` and fallback precedence checks; existing `atlantis_runtime_tests` remain 100% green.
- [ ] Relocated SDK doctor check (R3, R5): Running relocated `atlantis_doctor.exe --project <temp_project> --json` outside the repo exits `0` with `sdk`, `vulkan`, `dotnet`, and `project` all `pass`.
- [ ] Relocated scene cook & runtime smoke (R4, R5): Cooking `templates/blank_csharp/` via relocated `atlantis_asset_cooker.exe` and executing relocated `atlantis_runtime.exe --catalog ... --scene-guid ... --exec ...` runs cleanly with Vulkan Validation Layers clean (0 warnings/errors).
- [ ] Standalone C# template build (R5): `dotnet build` on relocated `templates/blank_csharp/` with `ATLANTIS_SDK_ROOT` set succeeds with 0 warnings, 0 errors, and zero C++ compiler invocation.
- [ ] Existing boundary tests: `cli_boundary_tests` and `authoring_boundary_tests` remain 100% green.
- [ ] Performance gate: Check `atlantis_runtime --gate --applies`; verify N/A or run if matched.

## Rollback Plan

Revert the implementation PR commit; because `atlantis_project_model`, `atlantis_doctor`, `AtlantisDistribution.cmake`, and `templates/blank_csharp/` are purely additive and `atlantis_runtime.exe` falls back to existing compile-time paths, rollback leaves zero residue.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; all applicable checks (build, unit tests, relocated Vulkan Validation Layers smoke, boundary checks) must pass before opening the implementation PR.
