# ADR 0244: Standalone Project Manifest and Windows SDK Distribution Contract

- **Status:** Proposed
- **Date:** 2026-12-17
- **Deciders:** slmao (Human Review pending)
- **Acceptance:** pending reviewing PR
- **Related Spec:** [Spec 0203](../specs/0203-standalone-project-and-binary-distribution.md)

Record one architectural decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Atlantis's updated blueprint ([Spec 0202](../specs/0202-long-term-game-engine-blueprint-and-agent-governance.md) /
[ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md))
requires independent developers to create, edit, and run standalone C# projects
against a precompiled Windows SDK without compiling engine C++ source. Today,
however:

1. `atlantis_runtime.exe` resolves its shaders, default environment, and default
   catalog solely from compile-time absolute CMake build-tree macros.
2. No canonical project manifest (`atlantis.project.json`) or SDK manifest
   (`sdk_manifest.json`) contract exists, leaving no single source of truth for
   engine version locking, asset roots, or entry scenes across CLI, Editor, and
   diagnostic tools.
3. Existing modules carry strict link boundaries: `Atlantis Asset System` links
   `Core` only ([ADR-0043](0043-asset-system-module-boundary.md)), `Atlantis CLI`
   links `Connection` only ([ADR-0105](0105-runtime-connection-and-cli-client.md)),
   and `Atlantis::RuntimeHost` reads no config files or CLI flags
   ([ADR-0047](0047-runtime-host-executable-library-structure-and-test-boundary.md)).

## Decision

1. **Manifest Schemas & SemVer Locking (`schemaVersion: 1`):**
   - Establish `sdk_manifest.json` at the root of every precompiled Windows SDK
     distribution and `atlantis.project.json` at the root of every standalone
     project.
   - All file/directory paths in both manifests MUST be portable relative
     forward-slash paths with no leading slash, drive prefix, or `..` traversal.
   - Engine compatibility follows strict SemVer matching: `sdk.major ==
     project.major` and `(sdk.minor, sdk.patch) >= (project.minor,
     project.patch)`. Unsupported `schemaVersion` or incompatible engine
     versions fail deterministically with structured diagnostics.
2. **Module Ownership (`Atlantis Tools`):**
   - Place the pure C++20 manifest parser/validator (`atlantis_project_model`,
     linking `Core`, `AssetSystem`, and `ShaderSystem` only) and the Windows
     prerequisite/compatibility checker (`atlantis_doctor.exe`) inside
     `Atlantis Tools` (`src/tools/project_model/`).
   - `atlantis_doctor` probes Vulkan dynamically via `LoadLibraryA("vulkan-1.dll")`
     so machines missing Vulkan drivers receive a structured diagnostic instead
     of an OS loader crash.
3. **Executable-Private Relocatability in `atlantis_runtime.exe`:**
   - Keep `Atlantis::RuntimeHost` unchanged (`BootstrapConfig` already accepts
     `shaderManifestPath` from Spec 0197).
   - In `atlantis_runtime.exe` (`cli.*` + `main.cpp` only), resolve shaders and
     fallback assets in strict precedence order:
     1. Explicit CLI flag (`--shader-manifest` / `--default-environment`);
     2. Sibling precompiled SDK layout (`<exe_dir>/../sdk_manifest.json` →
        `<sdk_root>/shaders/shader_manifest.json` and `<sdk_root>/assets/`);
     3. Compile-time `ATLANTIS_RUNTIME_*` build-tree macros (preserving 100% of
        existing in-tree development workflows and CTests).
4. **Relocatable Windows SDK Layout & Managed Template Props:**
   - Stage precompiled Windows distributions via CMake target
     `atlantis_windows_sdk_dist` into a self-contained directory containing
     `sdk_manifest.json`, `bin/`, optional `editor/`, `shaders/`, `assets/`,
     `sdk/dotnet/` (`Atlantis.Gameplay.dll` + `Atlantis.Sdk.props`), and
     `templates/blank_csharp/`.
   - Starter C# projects import `Atlantis.Sdk.props` via `ATLANTIS_SDK_ROOT`
     and follow ADR 0243's three-assembly split (`Launcher` + `GameLogic`) from
     day one so Spec 0204 plugs `Atlantis.Engine.dll` and
     `atlantis_runtime_capi.dll` into the same layout with zero template churn.

## Consequences

### Positive

- **Zero boundary erosion:** `Core`, `AssetSystem`, `RuntimeHost`, `Connection`,
  `Remote`, and `Cli` retain their exact dependency rules untouched.
- **Full relocatability without breaking dev builds:** Moving the staged SDK
  directory to a clean Windows PC works out of the box while existing CMake
  build-tree runs and CTests stay byte-identical.
- **Shared contract for Specs 0204–0205 and M2B:** Local C# hosting, project
  CLI orchestration, and future Editor project opening all build on one
  versioned manifest and SDK layout.

### Negative / Trade-offs

- **Managed consumers need a matching reader:** Future C# tools (`Atlantis.Editor`
  in M2B) will parse the same `atlantis.project.json` v1 schema in C#; keeping
  the schema minimal and testing against shared fixture files mitigates drift.
- **Windows-only staging in M1:** `atlantis_windows_sdk_dist` and
  `atlantis_doctor` target Windows x64 only, matching Phase 01 platform scope.

## Alternatives Considered

- **Embed manifest parsing into `Atlantis::AssetSystem` or `Atlantis::RuntimeHost`:**
  Rejected — violates ADR-0043 (`AssetSystem` is Core-only) and ADR-0047
  (`RuntimeHost` reads no config files or CLI arguments).
- **Use CMake `install()` + `CPack` directly without `sdk_manifest.json`:**
  Rejected — CMake install alone provides no machine-readable version lock,
  shader-manifest pointer, or managed assembly index for `atlantis_doctor`,
  Spec 0205's CLI, or the Editor.
- **Require `ATLANTIS_SDK_ROOT` even inside the repo build tree:**
  Rejected — would break existing developer workflows and 2,600+ CTests.
  Sibling `sdk_manifest.json` detection with compile-time fallback gives clean
  behavior in both modes.
