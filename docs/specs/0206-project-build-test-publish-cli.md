# Spec 0206: Unified Project Build, Test, and Standalone Windows Package CLI (`atlantis_project`)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-17
- **Related Plan(s):** [Plan 0206](../plans/0206-project-build-test-publish-cli.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) (Accepted), [ADR 0244](../adr/0244-standalone-project-manifest-and-sdk-distribution-contract.md) (Accepted), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md) (Accepted), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Implement M1 candidate Spec #3 (the M1 capstone) from [docs/project-blueprint.md](../project-blueprint.md): a unified Windows project-workflow tool (`atlantis_project.exe`) in Atlantis Tools exposing `create`, `build`, `run`, `test`, and `publish` commands with standardized exit codes (`0`/`1`/`2`), CMake-free offline asset cooking from `assets/asset_catalog.txt`, deterministic output directories, and self-contained Windows player packages that launch with no Atlantis SDK or `ATLANTIS_SDK_ROOT` present.

## Motivation / Problem Statement

1. **Manual Multi-Tool Friction:** After [Spec 0203](0203-standalone-project-and-binary-distribution.md) and [Spec 0205](0205-managed-csharp-runtime-host.md), creating and running a standalone C# game still requires manually copying `templates/blank_csharp/`, editing project identifiers, invoking `atlantis_asset_cooker.exe` per asset + `assemble-catalog`, setting `ATLANTIS_SDK_ROOT`, running `dotnet build`, and manually launching `<Name>.exe`. That violates M1's single-workflow usability and `<= 10 min` developer onboarding goal.
2. **No Standalone Windows Player Packaging:** Today's `templates/blank_csharp/` runs against an extracted SDK via `ATLANTIS_SDK_ROOT`, not from a portable packaged player folder containing `<Name>.exe`, `atlantis_runtime_capi.dll`, shaders, fallback assets, and cooked project assets.
3. **Preserving `atlantis.exe` Remote-Client Purity:** `atlantis.exe` (`src/cli/`) is strictly bounded by [ADR-0105](../adr/0105-runtime-connection-and-cli-client.md), [ADR-0106](../adr/0106-attachable-runtime-transport-and-control.md), and `tests/cli/cli_boundary_tests.cpp` as a pure `atlantis.remote/1` machine client linking only `Atlantis::Cli` and `Atlantis::RemoteClient`. Project creation, offline asset cooking, `.NET` builds, and player packaging belong in **Atlantis Tools** over `Atlantis::ProjectModel` rather than bloating the remote CLI client.

## Goals

- Deliver `atlantis_project` (`src/tools/project_cli/`, static library `Atlantis::ProjectCli` + Windows executable `atlantis_project.exe`) linking `Atlantis::ProjectModel` only (zero Runtime, Vulkan, Connection, Remote, Editor, Authoring, or `.NET` link dependency).
- Provide five deterministic commands with uniform exit codes (`0` success, `1` build/cook/test/runtime failure, `2` usage/manifest/SDK error):
  - `create <name> --out <dir> [--template blank_csharp] [--sdk <dir>]`
  - `build [--project <dir>] [--config Debug|Release] [--sdk <dir>]`
  - `run [--project <dir>] [--config Debug|Release] [--sdk <dir>] [--max-frames <n>] [--remote-port <p>] [--session-file <path>] [--no-validation] [--skip-build]`
  - `test [--project <dir>] [--config Debug|Release] [--sdk <dir>] [--frames <n>] [--no-validation] [--json]`
  - `publish [--project <dir>] [--out <dir>] [--config Release|Debug] [--sdk <dir>] [--self-contained]`
- Automatically cook all root assets declared in `assets/asset_catalog.txt` (`mesh`, `texture`, `material`, `environment`, `scene`) and assemble `.atlantis/cooked/asset_catalog.txt` using the SDK's `atlantis_asset_cooker.exe` with zero CMake invocation.
- Package a portable Windows x64 player directory (`dist/<Name>-win-x64/` by default) that launches cleanly on a second Windows machine with **no Atlantis SDK, no `ATLANTIS_SDK_ROOT`, no CMake, and no C++ compiler**.
- Stage `bin/atlantis_project.exe` in `atlantis_windows_sdk_dist` (`sdk_manifest.json` v1 `tools.projectCli`) and verify the complete M1 capstone acceptance loop end to end in relocated directories outside the repository.

## Non-Goals

- Does **not** modify `atlantis.exe` (`src/cli/`), `Atlantis::RuntimeHost`, `atlantis_runtime.exe`, `atlantis_runtime_capi`, `Atlantis.Engine`, `Atlantis.Gameplay`, `RHI`, `VulkanBackend`, `Renderer`, `RenderGraph`, `World`, `Connection`, `Remote`, `Authoring`, or `Atlantis.Editor`.
- Does **not** add project-aware glTF import/reimport (`gltf_import` catalog entries are refused with an explicit diagnostic pointing to M2B content tools).
- Does **not** add incremental dependency hashing or parallel asset cook scheduling (sequential deterministic cooking per `build` is sufficient for M1 project scale).
- Does **not** add Android/iOS/Linux packaging or installer/ZIP archive compression (`publish` emits a clean directory ready to zip or copy).
- Does **not** download NuGet packages during default offline `publish` (framework-dependent `--no-self-contained` is the offline default; `--self-contained` is explicit opt-in).

## Requirements

### Functional

- **R1 — Module Boundary & SDK Discovery (`src/tools/project_cli/`):**
  - `atlantis_project_cli_lib` (`Atlantis::ProjectCli`, host-only static library) links `Atlantis::ProjectModel` only (verified by a module-boundary source include scan forbidding Runtime, World, Connection, Remote, Platform, RHI, Renderer, Vulkan, Editor, Authoring, and OS headers in public headers).
  - `atlantis_project` (Windows executable `atlantis_project.exe`) links `Atlantis::ProjectCli` only.
  - SDK root resolution precedence: (1) explicit `--sdk <dir>`, (2) `ATLANTIS_SDK_ROOT` environment variable, (3) sibling `<exe_dir>/../sdk_manifest.json`.
  - Default `--project` directory is the current working directory (`.`).
  - Exit codes across all commands: `0` success, `1` child tool / cook / build / test / runtime failure, `2` CLI usage, invalid project name, incompatible/missing manifest, or invalid SDK error.
- **R2 — `create` Command (Template Scaffolding):**
  - `atlantis_project create <name> --out <dir> [--template blank_csharp] [--sdk <dir>]`
  - Validates `<name>` against `^[A-Za-z][A-Za-z0-9_]{0,63}$`; rejects invalid names or non-empty existing `<dir>` with exit `2`.
  - Validates the SDK via `loadSdkManifest()` + `validateSdkOnDisk()` and locates `<sdk>/templates/<template>` (safe single-segment template name).
  - Copies template files into `<dir>`, replaces `BlankProject` with `<name>` in `atlantis.project.json`, `.csproj`, and `.cs` files, stamps `engineVersion` to the active SDK's `engineVersion`, and verifies the scaffolded project with `loadProjectManifest()` + `validateProjectOnDisk()` before returning `0`.
- **R3 — `build` Command (Offline Asset Cook + Managed C# Build):**
  - `atlantis_project build [--project <dir>] [--config Debug|Release] [--sdk <dir>]`
  - Validates SDK and project manifest (`validateProjectOnDisk` + SemVer `isEngineVersionCompatible`).
  - Parses `assets/asset_catalog.txt` via `atlantis::asset_system::parseAssetCatalogSource()`.
  - Cleans and recreates `<project>/.atlantis/cooked/`, cooks every entry (`mesh`, `texture`, `material`, `environment`, `scene`; explicit error on `gltf_import`) via `<sdk>/bin/atlantis_asset_cooker.exe`, writes deterministic `declarations.txt` and `fragments.txt`, and runs `--kind=assemble-catalog` producing `<project>/.atlantis/cooked/asset_catalog.txt`.
  - Invokes `dotnet build <launcherCsproj> -c <Config> --nologo` with `ATLANTIS_SDK_ROOT=<sdkRoot>` set in the child process environment.
- **R4 — `run` Command (Build + Launch):**
  - `atlantis_project run [--project <dir>] [--config Debug|Release] [--sdk <dir>] [--max-frames <n>] [--remote-port <p>] [--session-file <path>] [--no-validation] [--skip-build]`
  - Executes `build` unless `--skip-build` is passed.
  - Launches `<project>/src/Launcher/bin/<Config>/net10.0/<Name>.exe` with working directory `<project>`, `ATLANTIS_SDK_ROOT=<sdkRoot>`, and explicit `--catalog`, `--scene-guid`, `--sdk-root`, plus forwarded optional flags (`--max-frames`, `--remote-port`, `--session-file`, `--no-validation`). Propagates the child process exit code verbatim.
- **R5 — `test` Command (Automated Project Verification):**
  - `atlantis_project test [--project <dir>] [--config Debug|Release] [--sdk <dir>] [--frames <n>] [--no-validation] [--json]`
  - Default `--frames` is `5` (must be `>= 1`).
  - Runs four sequential stages, failing fast with exit `1` on stage failure:
    1. `doctor`: runs `<sdk>/bin/atlantis_doctor.exe --project <project> --json`.
    2. `cook`: cooks all project assets into `.atlantis/cooked/asset_catalog.txt`.
    3. `build`: compiles the project's C# solution via `dotnet build`.
    4. `smoke`: launches the built game with `--max-frames <N>` (and Validation Layers enabled unless `--no-validation`), capturing stdout/stderr and asserting exit code `0` AND zero `[ERROR]` / `Validation Error` / `VUID-` lines.
  - With `--json`, prints one compact JSON object `{"ok":bool,"project":string,"stages":[{"name":string,"passed":bool,"detail":string},...]}` to stdout.
- **R6 — `publish` Command (Portable Windows Player Package) & Launcher Support:**
  - `atlantis_project publish [--project <dir>] [--out <dir>] [--config Release|Debug] [--sdk <dir>] [--self-contained]`
  - Default `--config` is `Release`; default `--out` is `<project>/dist/<Name>-win-x64`.
  - Validates SDK + project, cooks assets cleanly into `<out>/cooked/`, and invokes `dotnet publish <launcherCsproj> -c <Config> --no-self-contained -o <out> --nologo` (or `-r win-x64 --self-contained true` when `--self-contained` is passed) with `ATLANTIS_SDK_ROOT=<sdkRoot>`.
  - Stages into `<out>/`:
    - `atlantis_runtime_capi.dll` (from `<sdk>/bin/`);
    - `shaders/` (complete `shader_manifest.json` + all referenced `.spv`/`.refl.json` from `<sdk>/shaders/`);
    - `assets/` (`minimal_cube.amesh/.meta`, `default_environment.aenv/.meta` from `<sdk>/assets/`);
    - `atlantis.project.json` (copied from `<project>/`);
    - `package_manifest.json` (`schemaVersion: 1`, `name`, `engineVersion`, `platform: "win-x64"`, `configuration`, `selfContained`, `executable`, `entrySceneGuid`, `catalog: "cooked/asset_catalog.txt"`, `shaderManifest: "shaders/shader_manifest.json"`).
  - Updates `templates/blank_csharp/src/Launcher/Program.cs` (`LoadManifestDefaults`) to check `<dir>/cooked/asset_catalog.txt` before `<dir>/.atlantis/cooked/asset_catalog.txt` so double-clicking or running `<out>/<Name>.exe` with `ATLANTIS_SDK_ROOT` unset boots immediately.
  - Updates `cmake/AtlantisDistribution.cmake` and `cmake/stage_windows_sdk.cmake` to stage `bin/atlantis_project.exe` and record `"projectCli": "bin/atlantis_project.exe"` in `sdk_manifest.json`.

### Non-functional

- **Deterministic outputs:** `build` always writes `.atlantis/cooked/asset_catalog.txt`; `publish` cleans and recreates `<out>/` so stale artifacts never leak across packages.
- **Zero CMake / zero C++ toolchain required by end users:** Every command operates solely on the staged Windows SDK binaries and `.NET 10` SDK.
- **Concise single-line comments & strict Plan 0206 scope:** Follow [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Proposed Design

```mermaid
flowchart TD
    U["Developer / CI / AI Agent"] --> CLI["atlantis_project.exe (Atlantis Tools)"]
    CLI --> PM["Atlantis::ProjectModel (Manifest + SemVer + SDK Check)"]
    CLI -->|"create"| T["SDK templates/blank_csharp -> New Project"]
    CLI -->|"cook"| CK["SDK bin/atlantis_asset_cooker.exe -> .atlantis/cooked/"]
    CLI -->|"build / publish"| DN["dotnet build / publish (ATLANTIS_SDK_ROOT)"]
    CLI -->|"test"| DR["SDK bin/atlantis_doctor.exe + Smoke Launch"]
    CLI -->|"publish"| PKG["dist/<Name>-win-x64/ (Zero-SDK Portable Player)"]
```

### Package Directory Layout (`publish`)

```text
dist/<Name>-win-x64/
  <Name>.exe                  # Thin managed Launcher
  <Name>.dll / .deps.json / .runtimeconfig.json
  GameLogic.dll               # Pure managed gameplay assembly (zero P/Invoke)
  Atlantis.Engine.dll         # AOT-safe native bridge
  Atlantis.Gameplay.dll       # Shared value types
  atlantis_runtime_capi.dll   # Native Vulkan Runtime C ABI (auto-loaded locally)
  atlantis.project.json       # Startup scene GUID & project metadata
  package_manifest.json       # Package provenance & entrypoints
  shaders/                    # shader_manifest.json + SPIR-V & reflection
  assets/                     # minimal_cube + default_environment
  cooked/                     # asset_catalog.txt + cooked project assets
```

## Architectural Impact

**Yes — introduces a new Atlantis Tools CLI surface and standalone Windows package layout.** Recorded in [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md):
- Places `atlantis_project` under Atlantis Tools (`src/tools/project_cli/`) linking `Atlantis::ProjectModel` only, keeping `atlantis.exe` (`src/cli/`) strictly scoped as the `atlantis.remote/1` machine client ([ADR-0105](../adr/0105-runtime-connection-and-cli-client.md), [ADR-0106](../adr/0106-attachable-runtime-transport-and-control.md)).
- Defines the canonical standalone Windows player package directory contract (`package_manifest.json` v1 + co-located `atlantis_runtime_capi.dll`, `shaders/`, `assets/`, `cooked/`) requiring zero Atlantis SDK installation at runtime.

## Alternatives Considered

- **Add `create / run / test / publish` subcommands directly inside `atlantis.exe` (`src/cli/app/`):** Rejected because `tests/cli/cli_boundary_tests.cpp` enforces that `atlantis_cli_app` links only `Atlantis::Cli` + `Atlantis::RemoteClient`; pulling `ProjectModel`, `AssetSystem`, `ShaderSystem`, and subprocess build orchestration into `src/cli/` would erode that clean remote-client boundary.
- **Implement `atlantis_project` in PowerShell / Python scripts instead of C++:** Rejected because a compiled C++ executable reuses `Atlantis::ProjectModel` (`parseProjectManifest`, `parseSdkManifest`, `isEngineVersionCompatible`, `parseAssetCatalogSource`) directly with one source of truth, compiles under `/W4 /WX`, and has zero Python runtime dependency on Windows.
- **Default `publish` to `--self-contained true`:** Rejected because `Microsoft.NETCore.App.Runtime.win-x64` is not bundled in the local `.NET 10` SDK packs folder and would require online NuGet downloads; defaulting to `--no-self-contained` works 100% offline while `--self-contained` remains available as an explicit opt-in flag.

## Testing & Verification Plan

1. **Unit & Boundary Tests (`tests/tools/project_cli/project_cli_tests.cpp`, `ctest -R project_cli`):**
   - Argument parsing & usage error matrix (exit `2` on invalid command/flags/project name).
   - Project-name validator (`MyGame_1` accepted; `1Bad`, `../x`, empty, spaces rejected).
   - Template scaffolding unit test (`create` into temp dir -> verifies `BlankProject` substitution, `engineVersion` stamp, `validateProjectOnDisk()` passes, refuses non-empty target dir).
   - Cook-plan builder test (parses `asset_catalog.txt` entries and rejects `gltf_import` with clear error).
   - Module-boundary include scan verifying `src/tools/project_cli/` includes only `atlantis/tools/project_model/`, `atlantis/tools/project_cli/`, `atlantis/asset_system/`, `atlantis/result.h`, and standard headers (no Runtime, World, Connection, Remote, Platform, RHI, Renderer, Vulkan, or OS headers in public headers).
2. **Existing Boundary & Unit Tests:** `ctest -R "project_model|cli_boundary|csharp: rules"` and `atlantis_cli_tests` remain 100% green.
3. **Full M1 Capstone Relocated End-to-End Proof (completely outside repo & build tree):**
   - Copy `dist/atlantis-sdk-win-x64` to `%TEMP%\atlantis_m1_sdk`.
   - Run `%TEMP%\atlantis_m1_sdk\bin\atlantis_project.exe create CubeCapstone --out %TEMP%\atlantis_m1_proj` (exit `0`).
   - Edit `CubeCapstone`'s `src/GameLogic/GameModule.cs` (pure C#, zero C++ recompile!).
   - Run `atlantis_project.exe test --project %TEMP%\atlantis_m1_proj --json` -> exit `0`, `"ok":true` (`doctor`, `cook`, `build`, `smoke` all `passed: true`, Vulkan Validation Layers clean).
   - Run `atlantis_project.exe run --project %TEMP%\atlantis_m1_proj --max-frames 5 --skip-build` -> exit `0`.
   - Run `atlantis_project.exe publish --project %TEMP%\atlantis_m1_proj --out %TEMP%\atlantis_m1_ship` -> exit `0`.
   - **Simulate Second Windows Machine:** Delete BOTH `%TEMP%\atlantis_m1_sdk` AND `%TEMP%\atlantis_m1_proj`, unset `ATLANTIS_SDK_ROOT`, and run `%TEMP%\atlantis_m1_ship\CubeCapstone.exe --max-frames 8` directly -> boots in real Vulkan window, executes 8 fixed ticks of the edited C# `GameLogic`, exits `0` with **Vulkan Validation Layers clean (0 warnings/errors)**!
4. **Performance Gate Applicability:** Run `atlantis_runtime --gate --applies` on `git diff --name-only origin/main...HEAD`; verify N/A or run Release gate if `cmake/` changes trigger applicability.

## Risks & Open Questions

- **Texture Color-Space Argument During Generic Asset Cook:** `atlantis_asset_cooker --kind=texture` accepts optional `--color-space=srgb|unorm` (defaulting per cooker rules; PNG textures default to sRGB unless configured). For M1, `atlantis_project` passes `--kind=texture --source=... --asset-root=... --output-dir=... --catalog-source=...`; per-asset metadata/import overrides arrive in M2B.
- **Process Output Capture on Windows:** `atlantis_project test` captures child stdout/stderr via Win32 anonymous pipes inside a private Windows process helper (`src/tools/project_cli/src/process_win32.cpp`) so no OS headers appear in any public header.

## Out of Scope / Future Work

- **M2A (Next Milestone):** Physics/collision, character controller, triggers, input action mapping, and deterministic input recording/replay for `Ruins Adventure`.
- **M2B:** Project-aware Avalonia Editor workflow, glTF import/reimport inside standalone projects, and build-time static `gameplay_schema.json`.
