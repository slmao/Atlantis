# Spec 0203: Standalone Project Manifest, Precompiled Windows SDK Distribution, and Prerequisite Checks

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-17
- **Related Plan(s):** [Plan 0203](../plans/0203-standalone-project-and-binary-distribution.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0244](../adr/0244-standalone-project-manifest-and-sdk-distribution-contract.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Establish the first M1 building block of [docs/project-blueprint.md](../project-blueprint.md): a versioned standalone project manifest (`atlantis.project.json`), a relocatable precompiled Windows SDK distribution layout (`sdk_manifest.json` + CMake staging target), relocatable shader/asset discovery in `atlantis_runtime.exe`, a blank C# starter project template following [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)'s three-assembly split, and a deterministic prerequisite/compatibility checker (`atlantis_doctor.exe`). Together these let a developer unzip a precompiled Windows SDK outside the engine source tree, verify machine prerequisites, build a standalone C# project, and launch a cooked scene with zero C++ compilation.

## Motivation / Problem Statement

Today Atlantis can only be operated from inside a CMake build tree:
1. `src/runtime/main.cpp` initializes `BootstrapConfig::shaderManifestPath`, `assetArtifactPath`, `environmentArtifactPath`, and `assetCatalogPath` from compile-time absolute build-tree macros (`ATLANTIS_RUNTIME_*`). Copying `atlantis_runtime.exe` to another directory or PC fails to locate shaders and default fallback assets.
2. There is no canonical engine SemVer version or distribution manifest (`sdk_manifest.json`), no CMake target assembling a self-contained Windows SDK directory, and no standalone project manifest (`atlantis.project.json`) locking an engine version and startup scene.
3. Developers have no starter C# project template or prerequisite checker (`Vulkan`, `.NET 10` SDK, SDK integrity, project compatibility) to diagnose environment failures before running the Editor or a game.

## Goals

- Define canonical engine SemVer versioning (`CMakeLists.txt` `project(Atlantis VERSION ...)`), `sdk_manifest.json` (`schemaVersion: 1`), and `atlantis.project.json` (`schemaVersion: 1`) with strict portable relative-path and version-lock validation.
- Make `atlantis_runtime.exe` cleanly relocatable via explicit `--shader-manifest <path>` (plus optional `--environment <aenv>` / `--environment-meta <meta>`) and sibling SDK auto-discovery (`<exe_dir>/../sdk_manifest.json`), while keeping 100% backward compatibility with in-tree CMake dev builds and existing CTests.
- Provide a Windows-only CMake staging target (`atlantis_windows_sdk_dist`) assembling a self-contained `atlantis-sdk-win-x64/` directory containing precompiled binaries, portable `shaders/`, bundled fallback assets, `sdk/dotnet/` (`Atlantis.Gameplay.dll` + `Atlantis.Sdk.props`), and `templates/blank_csharp/` (pre-structured with ADR 0243's `Launcher` + `GameLogic` split and a project-level `AGENTS.md`).
- Provide a pure C++ validation library (`atlantis_project_model` under `src/tools/project_model/`) and Windows diagnostic executable (`atlantis_doctor.exe`) checking SDK integrity, Vulkan runtime/device availability, `.NET 10` SDK availability, and optional `--project` compatibility, with human-readable and `--json` output and deterministic exit codes.

## Non-Goals

- Does **not** implement local C# gameplay execution (`atlantis_runtime_capi.dll`, `Atlantis.Engine.dll`, `FixedTick`, or native physics/input/audio callbacks) — those belong to the next M1 Spec (`0204`).
- Does **not** implement the unified `create / run / test / publish` project orchestration CLI — that belongs to Spec `0205`.
- Does **not** modify `Atlantis::RuntimeHost`, `Atlantis::RHI`, `Atlantis::Renderer`, `Atlantis::World`, `Atlantis::Connection`, `Atlantis::Remote`, `Atlantis::Cli`, `atlantis_asset_cooker`, or `Atlantis.Editor` UI/business logic.
- Does **not** add Linux, macOS, iOS, or Web distribution targets (Windows x64 only in M1 per `AGENTS.md` and ADR 0243).

## Requirements

### Functional

- **R1 (Engine Version & `sdk_manifest.json` v1):**
  - Declare `project(Atlantis VERSION 0.1.0 LANGUAGES CXX C)` in root `CMakeLists.txt`.
  - Emit `sdk_manifest.json` (`schemaVersion: 1`) at the root of the staged Windows distribution with fields: `schemaVersion`, `engineVersion` (`"0.1.0"`), `gitCommit`, `platform` (`"win-x64"`), `configuration` (`"Debug"` | `"Release"`), `dotnetSdk` (matching `global.json`, e.g. `"10.0.111"`), `shaderManifest` (`"shaders/shader_manifest.json"`), `tools` (`runtime`, `cli`, `assetCooker`, `gltfImporter`, `doctor`, optional `editor`), `assets` (`minimalCube`, `minimalCubeMeta`, `defaultEnvironment`, `defaultEnvironmentMeta`), `managedAssemblies` (`Atlantis.Gameplay`), and `templates` (`blank_csharp`).
  - All paths inside `sdk_manifest.json` MUST be portable relative forward-slash paths with no leading slash, drive prefix, or `..` segment.
- **R2 (`atlantis.project.json` v1 Schema & Compatibility Rules):**
  - Define strict JSON schema (`schemaVersion: 1`): `schemaVersion`, `name` (non-empty identifier), `engineVersion` (SemVer `MAJOR.MINOR.PATCH`), `entryScene` (relative path to `.scene.txt`), `entrySceneGuid` (valid 128-bit UUID), `assetsRoot` (relative dir), `catalogSource` (relative path), `cookedDir` (relative dir), and `gameplay` object (`launcherProject`, `logicProject`, `logicAssembly`).
  - Enforce safe relative paths (no absolute paths, backslashes, drive letters, or `..` escapes).
  - Enforce version compatibility: `sdk.major == project.major` and `(sdk.minor, sdk.patch) >= (project.minor, project.patch)`; mismatches return structured `VersionIncompatible` diagnostics.
  - Reject unknown/unsupported `schemaVersion` or malformed JSON with structured error codes (never silent fallback or partial load).
- **R3 (Pure Project Model Library & `atlantis_doctor` Prerequisite Checker):**
  - Add `atlantis_project_model` (`src/tools/project_model/`, under Atlantis Tools) linking `Atlantis::Core`, `Atlantis::AssetSystem`, and `Atlantis::ShaderSystem` only (no Platform, RHI, Renderer, World, or Runtime dependency).
  - Add Windows executable `atlantis_doctor` (`bin/atlantis_doctor.exe`) accepting `[--sdk <dir>] [--project <dir|manifest>] [--json]`.
  - Check and report in deterministic order: (1) `sdk` (manifest valid, every declared binary/assembly/template present, `shaders/shader_manifest.json` loads and all referenced `.spv`/`.reflect.json` exist), (2) `vulkan` (`vulkan-1.dll` loads and `vkEnumerateInstanceVersion` / at least one Vulkan physical device is queryable, reporting API version and device name), (3) `dotnet` (`dotnet --version` executable and `>= 10.0.100`), and (4) `project` (only when `--project` is given: `atlantis.project.json` valid, `engineVersion` compatible with SDK, declared paths exist inside project root, and `entrySceneGuid` matches `catalogSource`).
  - Exit codes: `0` all required checks pass; `1` one or more prerequisite/compatibility checks failed; `2` CLI usage error.
- **R4 (Relocatable `atlantis_runtime.exe` Asset/Shader Discovery):**
  - Add executable-private `--shader-manifest <path>` (plus paired optional `--default-environment <aenv>` / `--default-environment-meta <meta>`) to `src/runtime/cli.h`/`.cpp` and `main.cpp`.
  - When `--shader-manifest` is omitted, `atlantis_runtime.exe` resolves its own executable directory: if `<exe_dir>/../sdk_manifest.json` exists, load `shaders/shader_manifest.json` and bundled fallback `assets/` relative to that SDK root; otherwise fall back to compile-time `ATLANTIS_RUNTIME_*` paths (preserving 100% of existing dev builds and CTests).
  - Never alter `Atlantis::RuntimeHost` (`BootstrapConfig` already accepts `shaderManifestPath` from Spec 0197).
- **R5 (Precompiled Windows SDK Staging Target & `blank_csharp` Template):**
  - Add Windows-only `cmake/AtlantisDistribution.cmake` defining custom target `atlantis_windows_sdk_dist` staging `<build>/dist/atlantis-sdk-win-x64/` with `sdk_manifest.json`, `bin/` (`atlantis_runtime.exe`, `atlantis.exe`, `atlantis_asset_cooker.exe`, `atlantis_gltf_importer.exe`, `atlantis_doctor.exe`), optional `editor/` (when `ATLANTIS_BUILD_EDITOR_APP=ON`), `shaders/` (copied from `shader_manifest.json`), `assets/` (minimal cube + default studio environment), `sdk/dotnet/` (`Atlantis.Gameplay.dll` + `Atlantis.Sdk.props`), and `templates/blank_csharp/`.
  - `templates/blank_csharp/` includes: valid `atlantis.project.json`, project-level `AGENTS.md`, `assets/asset_catalog.txt` + `assets/meshes/room_cube.mesh.txt` + `assets/scenes/main.scene.txt` (minimal lit room + camera), and C# solution/projects (`src/Launcher/Launcher.csproj` + `Program.cs`, `src/GameLogic/GameLogic.csproj` + `GameModule.cs`) importing `$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props` so `dotnet build` succeeds cleanly outside the engine repository.

### Non-functional

- **Performance:** `atlantis_doctor` completes in `< 2 s` on a normal Windows workstation; zero runtime frame-path changes in `RuntimeApplication::runFrame()`.
- **Determinism:** `sdk_manifest.json` and staged directory layouts are deterministic given identical build inputs; `atlantis_project_model` uses strict explicit `Result<T, E>` error handling.
- **Portability:** Pure `atlantis_project_model` parsing/validation stays OS-agnostic C++20; OS probes (`GetModuleFileNameW`, `LoadLibraryA("vulkan-1.dll")`, `dotnet` process query) stay confined to Windows-only `atlantis_doctor` and `src/runtime/main.cpp`.

## Proposed Design

1. **Version & Manifest Layer (`src/tools/project_model/`):**
   - `project_manifest.h/.cpp` — strict JSON parser/validator for `atlantis.project.json` v1 and SemVer comparator (`SemVer::parse`, `isEngineVersionCompatible`). Reuses a small private JSON reader matching `shader_manifest.cpp`'s zero-dependency pattern (no new third-party library).
   - `sdk_manifest.h/.cpp` — parser/validator for `sdk_manifest.json` v1 and filesystem completeness checker (verifying `shader_manifest.json` via `atlantis::shader_system::loadShaderManifest()`).
   - `doctor_main.cpp` — Windows CLI (`atlantis_doctor.exe`) running SDK, Vulkan (`vulkan-1.dll` via `LoadLibraryA` + `vkGetInstanceProcAddr` so `atlantis_doctor` does not crash with a missing-DLL dialog when Vulkan is absent!), `.NET`, and optional Project checks.
2. **Executable-Private Runtime Relocatability (`src/runtime/cli.*`, `src/runtime/main.cpp`):**
   - Resolve SDK root from `<exe_dir>/../sdk_manifest.json` when present; explicit `--shader-manifest` overrides both SDK auto-discovery and compile-time macros.
   - Keep `--benchmark`, `--gate`, and `--canary` behavior unchanged.
3. **Distribution Staging & Template (`cmake/AtlantisDistribution.cmake`, `templates/blank_csharp/`):**
   - `AtlantisDistribution.cmake` uses a CMake script invoked by `atlantis_windows_sdk_dist` to copy built binaries, `shader_manifest.json` + every referenced `.spv`/`.reflect.json`, fallback `.amesh`/`.aenv`, `Atlantis.Gameplay.dll`, `Atlantis.Sdk.props`, and `templates/blank_csharp/`, then emits `sdk_manifest.json`.
   - `Atlantis.Sdk.props` sets `<TargetFramework>net10.0</TargetFramework>`, `<Nullable>enable</Nullable>`, `<Deterministic>true</Deterministic>`, and `<Reference Include="Atlantis.Gameplay">` pointing to `$(MSBuildThisFileDirectory)Atlantis.Gameplay.dll` (ready for Spec 0204 to add `Atlantis.Engine.dll` in one line).

## Architectural Impact

**Yes — introduces a new standalone project/distribution data contract, a new `Atlantis Tools` library/executable (`atlantis_project_model`, `atlantis_doctor`), and executable-private relocatable path resolution in `atlantis_runtime.exe`.** Recorded in [ADR 0244](../adr/0244-standalone-project-manifest-and-sdk-distribution-contract.md).

## Alternatives Considered

- **Put manifest parsing inside `Atlantis Asset System` or `Atlantis CLI`:** Rejected. `Asset System` is Core-only (ADR-0043) and must not depend on `Shader System`; `Atlantis CLI` links `Atlantis::Connection` only (ADR-0105). Keeping `atlantis_project_model` inside `Atlantis Tools` preserves every existing boundary test untouched.
- **Require CMake/Visual Studio in standalone projects:** Rejected. Violates the blueprint's M1 acceptance criterion ("new developer runs and edits the template without compiling engine C++ source").
- **Link `vulkan-1.lib` statically in `atlantis_doctor`:** Rejected. On a clean PC missing Vulkan drivers, a static import crashes with a Windows loader popup before `main()` runs; dynamic `LoadLibraryA("vulkan-1.dll")` returns a clean diagnostic and exit code `1`.

## Testing & Verification Plan

1. **GPU-Independent Unit Tests (`tests/tools/project_model_tests.cpp`):**
   - Valid/invalid `atlantis.project.json` and `sdk_manifest.json` parsing, path-traversal rejection (`..`, absolute, backslash, drive prefix), SemVer compatibility matrix (major mismatch, older SDK, newer minor/patch, exact match), invalid GUID, and missing file diagnostics.
   - Extend `tests/runtime/cli_tests.cpp` for `--shader-manifest` parsing and precedence.
   - Include-scanning boundary check confirming `atlantis_project_model` includes no `rhi/`, `renderer/`, `vulkan_backend/`, `platform/`, `world/`, or `runtime/` headers.
2. **Relocated End-to-End Distribution Verification (Windows):**
   - Build `atlantis_windows_sdk_dist` (`Release` or `Debug`).
   - Copy `<build>/dist/atlantis-sdk-win-x64/` and `templates/blank_csharp/` into an isolated temp directory outside the repository and build tree.
   - Run `atlantis_doctor.exe --project <temp_project> --json` -> exit `0`, all 4 checks `pass`.
   - Cook `templates/blank_csharp/` scene via relocated `bin/atlantis_asset_cooker.exe` -> exit `0`.
   - Launch relocated `bin/atlantis_runtime.exe --catalog <cooked_catalog> --scene-guid <guid> --exec ...` -> clean frame execution with Vulkan Validation Layers clean.
   - Run `dotnet build` on relocated `templates/blank_csharp/` with `ATLANTIS_SDK_ROOT=<temp_sdk>` -> 0 warnings, 0 errors.
3. **Regression & Performance Gate:**
   - Existing `atlantis_runtime_tests`, `atlantis_cli_boundary_tests`, and `atlantis_asset_cooker` tests stay 100% green.
   - Confirm `atlantis_runtime --gate --applies` reports N/A or run if matched (no frame-path changes).

## Risks & Open Questions

- **Editor binary size in SDK staging:** When `ATLANTIS_BUILD_EDITOR_APP=ON`, staging copies `Atlantis.Editor.exe` and its Avalonia runtime assemblies; when `OFF`, `sdk_manifest.json` sets `tools.editor` to `null` and `atlantis_doctor` marks Editor as optional-absent rather than failing headless SDK distributions.
- **Shader manifest relocation:** Because Spec 0197 already mandates strict relative paths in `shader_manifest.json`, copying only the files referenced by the manifest keeps the staged `shaders/` directory minimal and guaranteed self-consistent.

## Out of Scope / Future Work

- **Spec 0204 (Local C# Gameplay Execution):** Adds `atlantis_runtime_capi.dll` + `Atlantis.Engine.dll` into `sdk/dotnet/` and wires `templates/blank_csharp/` `Launcher` + `GameLogic` to move a cube at fixed timestep.
- **Spec 0205 (Project Build, Test & Package CLI):** Automates `create`, `run`, `test`, and `publish` on top of `atlantis.project.json`, `sdk_manifest.json`, and `atlantis_asset_cooker.exe`.
- **M2B Editor Project Opening:** Opening `atlantis.project.json` directly in `Atlantis.Editor.exe`.
