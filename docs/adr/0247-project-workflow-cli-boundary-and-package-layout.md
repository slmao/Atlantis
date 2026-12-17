# ADR 0247: Project Workflow CLI Boundary (`atlantis_project`) and Portable Windows Player Package Layout

- **Status:** Proposed
- **Date:** 2026-12-17
- **Deciders:** slmao (Human Review pending)
- **Acceptance:** pending reviewing PR
- **Related Spec:** [Spec 0206](../specs/0206-project-build-test-publish-cli.md)

Record one directional architecture decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Completing Milestone M1 of [docs/project-blueprint.md](../project-blueprint.md)
requires a unified project lifecycle CLI (`create`, `build`, `run`, `test`,
`publish`) that builds standalone C# projects against the precompiled Windows
SDK ([Spec 0203](../specs/0203-standalone-project-and-binary-distribution.md))
and packages playable games powered by `atlantis_runtime_capi` and
`Atlantis.Engine` ([Spec 0205](../specs/0205-managed-csharp-runtime-host.md))
so they run on another Windows machine with zero Atlantis SDK installed.

Two architectural decisions must be recorded before implementation:

1. **Where the project-workflow CLI lives relative to `atlantis.exe` (`src/cli/`):**
   [ADR-0105](0105-runtime-connection-and-cli-client.md) and
   [ADR-0106](0106-attachable-runtime-transport-and-control.md) define
   `atlantis.exe` strictly as a machine client of a running Runtime over
   `atlantis.remote/1` (`tests/cli/cli_boundary_tests.cpp` locks its exact link
   list to `Atlantis::Cli` and `Atlantis::RemoteClient` only).
2. **What constitutes a canonical standalone Windows player package (`publish`):**
   End-user players must run a packaged game with no `ATLANTIS_SDK_ROOT`
   environment variable, no Atlantis SDK extraction, no CMake, and no C++
   compiler, while keeping default packaging 100% offline-compatible with
   Atlantis's zero-NuGet policy.

## Decision

### D1 — Dedicated Atlantis Tools Executable `atlantis_project` (`src/tools/project_cli/`)

- Deliver project-workflow orchestration as a dedicated Windows executable
  `atlantis_project.exe` backed by static library `Atlantis::ProjectCli` under
  `src/tools/project_cli/` in **Atlantis Tools**, linking
  `Atlantis::ProjectModel` only (zero Runtime, World, Connection, Remote,
  Platform, RHI, Renderer, Vulkan, Editor, Authoring, or `.NET` dependency).
- Keep `atlantis.exe` (`src/cli/`) completely unchanged as the pure
  `atlantis.remote/1` remote-control client.
- Stage `atlantis_project.exe` in `<sdk>/bin/atlantis_project.exe` alongside
  `atlantis_doctor.exe`, `atlantis_asset_cooker.exe`, and `atlantis.exe`, and
  record `"projectCli": "bin/atlantis_project.exe"` in `sdk_manifest.json` v1.

### D2 — Standardized Commands, Offline Asset Cooking, and Uniform Exit Codes

- `atlantis_project` exposes five commands: `create`, `build`, `run`, `test`,
  and `publish`, with uniform exit codes (`0` success, `1` build/cook/test/game
  failure, `2` usage/manifest/SDK error) and deterministic SDK resolution
  (`--sdk` > `ATLANTIS_SDK_ROOT` > sibling `<exe_dir>/../sdk_manifest.json`).
- Offline asset cooking parses `assets/asset_catalog.txt` via
  `atlantis::asset_system::parseAssetCatalogSource()` and invokes the SDK's
  `atlantis_asset_cooker.exe` directly into `<project>/.atlantis/cooked/` (or
  `<out>/cooked/` for `publish`), with zero CMake invocation.

### D3 — Portable Windows Player Package Layout (`package_manifest.json` v1)

- `atlantis_project publish` emits a deterministic, self-contained directory
  (default `<project>/dist/<Name>-win-x64/`) containing:
  - `<Name>.exe`, `<Name>.dll`, `GameLogic.dll`, `Atlantis.Engine.dll`,
    `Atlantis.Gameplay.dll`, runtime/deps metadata, and portable `.pdb` files;
  - co-located `atlantis_runtime_capi.dll` (resolved automatically from
    `AppContext.BaseDirectory` by `Atlantis.Engine`);
  - co-located `shaders/` (`shader_manifest.json` + SPIR-V/reflection) and
    `assets/` (`minimal_cube` + `default_environment`, discovered automatically
    next to `atlantis_runtime_capi.dll`);
  - co-located `cooked/` (`asset_catalog.txt` + cooked project assets) and
    `atlantis.project.json`;
  - `package_manifest.json` (`schemaVersion: 1`) recording package provenance,
    engine version, configuration, `selfContained` flag, executable name,
    `entrySceneGuid`, `catalog`, and `shaderManifest`.
- Default `publish` invokes `dotnet publish --no-self-contained` so builds stay
  100% offline with zero NuGet downloads; `--self-contained` is provided as an
  explicit opt-in flag (`-r win-x64 --self-contained true`) for bundling the
  `.NET 10` runtime when a local runtime pack or NuGet source is available.

## Consequences

### Positive

- **Zero erosion of `atlantis.exe` boundaries:** `src/cli/` and
  `cli_boundary_tests.cpp` remain untouched, and `src/runtime/` needs zero
  changes.
- **Single source of truth:** `atlantis_project` shares `Atlantis::ProjectModel`
  and `AssetCatalogSource` directly with `atlantis_doctor` and
  `atlantis_asset_cooker` with zero duplicated schema parsers.
- **True second-machine portability:** Packaged games boot with `ATLANTIS_SDK_ROOT`
  unset and with zero Atlantis SDK or C++ toolchain on disk.
- **CI & Phase 02 AI-agent readiness:** `atlantis_project test --json` provides
  one machine-readable verification entrypoint (`doctor` + `cook` + `build` +
  Vulkan Validation Layers `smoke`).

### Negative / Trade-offs

- **Two CLI binaries in `<sdk>/bin/`:** `atlantis.exe` drives live remote
  sessions over `atlantis.remote/1`, while `atlantis_project.exe` drives offline
  project scaffolding, builds, tests, and packaging. Clear naming and `--help`
  text distinguish their roles.
- **Default framework-dependent publish:** Default offline packages require the
  `.NET 10` desktop/core runtime on the target Windows machine unless built with
  `--self-contained`.

## Alternatives Considered

- **Merge project commands into `atlantis.exe` (`src/cli/app/`):** Rejected to
  preserve [ADR-0105](0105-runtime-connection-and-cli-client.md) /
  [ADR-0106](0106-attachable-runtime-transport-and-control.md) link isolation.
- **Ship project CLI as PowerShell/Python scripts:** Rejected to avoid
  duplicating manifest/SemVer/catalog parsers outside `Atlantis::ProjectModel`
  and to avoid requiring Python on Windows developer machines.
- **Default `publish` to `--self-contained true`:** Rejected because the `.NET 10`
  SDK does not pre-install `Microsoft.NETCore.App.Runtime.win-x64` locally,
  which would break offline zero-NuGet builds and tests.
