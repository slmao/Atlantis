# Spec 0223: Fast Incremental Iteration, Structured Script/Runtime Diagnostics & Timing Report (M4-5)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0223](../plans/0223-m4-fast-iteration-and-script-diagnostics.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md), [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0264](../adr/0264-incremental-project-cache-and-structured-iteration-diagnostics.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M4-5** (fast incremental edit-build-play iteration targeting `< 3 s` on small projects and actionable `file:line` compiler/runtime diagnostics across CLI and Editor) strictly inside `src/tools/project_cli/` and `src/editor_app/` with **zero changes to engine/runtime/renderer/C ABI/`src/csharp/`/shaders/NuGet lock files**:
1. **Incremental Cook, `--no-restore` C# Build & Component-Stage Caching (`R1`):** Eliminate full `.atlantis/cooked/` wipe-and-recook on every `atlantis_project build|run|test` via deterministic input stamp caching (`.atlantis_cook_stamp`), use `dotnet build --no-restore` when `project.assets.json` is fresh (with automatic fallback on `NETSDK1004`), and skip redundant `Atlantis.ComponentsCli` invocations via `.atlantis_components_stamp` when catalog, `GameLogic.dll`, tool DLL, and sidecars are unchanged (`--force-cook` bypasses caches; `publish` and `import-gltf` always cook fresh).
2. **Structured Script/Runtime Diagnostics & `atlantis.iteration_report/1` (`R2`):** Add `--json` to `atlantis_project build`, additive `--iteration-timing-json <path>` to `build|run|test`, and structured `scriptDiagnostics[]` parsing (MSBuild `file(line,col): error|warning CSxxxx` + `GameHost` unhandled `Exception` + first user `in <file>:line <N>` stack frame) surfaced directly in `build --json` and `test --json` (never hiding failures behind generic exit codes).
3. **Editor Script & Playtest Diagnostics Panel (`R3`):** Surface structured build/Playtest compiler errors, runtime exceptions (`file:line:col`), and last iteration timing/cache summary inside `Atlantis.Editor`'s `ProjectIssuesPanel` with Copy `file:line` and Open File actions, automatically revealing `Project Issues` on script build failure or Playtest crash.
4. **Fault-Injection & Measured Iteration Latency Verification (`R4`):** Verify deliberate `CS####` compile error and runtime exception localization, recovery, and 5-run warm P50/P95 iteration latencies (both single-line `.cs` edit and data-only sidecar edit) on a `RuinsAdventure` copy with hardware/environment recorded.

## Problem & Goals

- Today `atlantis_project build|run|test` deletes `.atlantis/cooked/` and re-cooks every asset from scratch on every run (`project_cli.cpp:209`), invokes full `dotnet build` with NuGet restore even when `.csproj` files are untouched, and always spawns `Atlantis.ComponentsCli`.
- Worse, `atlantis_project test` discards captured `dotnet build` compiler errors and `GameHost` runtime stack traces behind `"dotnet build failed (exit 1)"` / `"game exited with code 2"`, and `Atlantis.Editor` only shows one truncated line on build/Playtest error.
- **Goals:** Make data-only and single-file C# edits launch Playtest comfortably under 3 seconds on small projects while giving developers exact `file:line:col` diagnostics in CLI JSON and the Editor UI.

## Non-Goals

- No in-process hot-reload of C# assemblies inside Edit Runtime, no integrated C# debugger/DAP server, and no custom MSBuild server daemon (stay on standard `dotnet build` + isolated child Playtest per ADR 0251).
- Zero changes to C++ engine/runtime libraries (`src/core/`..`src/runtime/`, `src/editor/`), `src/csharp/`, `shaders/`, `templates/`, `examples/`, `.github/`, `tests/performance/baselines/`, or NuGet lock files.

## Requirements

- **R1 — Incremental Cook, `--no-restore` Build & Component-Stage Cache (`project_cli`):**
  - `cookProjectAssets` computes a deterministic canonical stamp (`.atlantis_cook_stamp`) covering `atlantis.project.json`, `asset_catalog.txt`, every declared source asset (and glTF companion URIs), `atlantis_asset_cooker`/`atlantis_gltf_importer` binaries (size + mtime), and `sdk_manifest.json` version. When the stamp matches and `cooked/asset_catalog.txt` plus declared cooked outputs exist (and `--force-cook` is not set), cooking is skipped cleanly (`cookCached = true`).
  - `buildManagedProject` passes `--no-restore` when `obj/project.assets.json` exists for both Launcher and GameLogic projects and is newer than all `.csproj`, `.props`, `atlantis.project.json`, and SDK props/assemblies; if `--no-restore` fails with `NETSDK1004`, it transparently retries full restore once.
  - Component staging skips spawning `Atlantis.ComponentsCli` when `cooked/scene_components_manifest.json` exists and `.atlantis_components_stamp` matches (`asset_catalog.txt`, `GameLogic.dll`, `Atlantis.ComponentsCli.dll`, and every `gameplay/scenes/*.components.json` path/size/mtime; `componentsCached = true`).
  - `publish` and `import-gltf` ALWAYS cook fresh (never relying on dev `.atlantis/cooked/` cache).

- **R2 — `atlantis.iteration_report/1` & Structured Script/Runtime Diagnostics (`project_cli`):**
  - `atlantis_project build` accepts `--json`, `--force-cook`, and `--iteration-timing-json <path>`; `run` and `test` accept `--force-cook` and `--iteration-timing-json <path>`.
  - `atlantis.iteration_report/1` JSON records `schema`, `command`, `ok`, `project`, `config`, per-stage `cookMs`, `buildMs`, `componentsMs`, `launchMs`, `totalMs`, cache flags (`cookCached`, `buildCached`, `noRestoreUsed`, `componentsCached`), and `diagnostics[]` (`kind`: `compiler`|`runtime`|`component`|`tool`, `severity`, `code`, `message`, `file`, `line`, `column`, `raw`).
  - `parseScriptDiagnostics(rawOutput)` extracts MSBuild C# errors/warnings (`<file>(<line>,<col>): error|warning <CODE>: <msg>`) and `Atlantis.Engine` unhandled runtime exceptions paired with the first `in <file>:line <N>` stack frame.
  - `atlantis_project test` surfaces the first extracted compiler/runtime diagnostic inside `stages[].detail` and emits additive `diagnostics[]` + `timing` in `--json` mode (backward-compatible with existing `ok`/`project`/`stages` consumers).

- **R3 — Editor Script Diagnostics & Iteration Timing UI (`Atlantis.Editor.Model` + `Atlantis.Editor`):**
  - `ProjectPlaytestModel` parses `atlantis.iteration_report/1` (`ProjectIterationReport`) and structured `ScriptDiagnostic` records from compiler & Playtest output (preserving existing `ExtractScriptDiagnostics(string?)` signature).
  - `ProjectWorkflowRunner.RunBuildAsync` runs `atlantis_project build --json` to capture structured timing & script diagnostics; `StartIsolatedPlaytest` optionally passes `--iteration-timing-json` to report Playtest preparation timing.
  - `ProjectIssuesPanel` displays structured **Script & Playtest Diagnostics** alongside asset reference diagnostics, shows last build/Playtest iteration timing summary, provides **Copy `file:line`** and **Open File** (shell-open project-scoped existing source file safely), and auto-opens on script build failure or Playtest runtime exception.
  - All `MainWindow*.cs` and `Panes/*.cs` remain strictly `<= 1,500` lines and `Atlantis.Editor.Model` remains zero-Avalonia.

- **R4 — Fault-Injection & Measured Iteration Latency Verification:**
  - C++ unit tests (`tests/tools/project_cli/project_cli_tests.cpp`) verify incremental cook stamp hit/invalidation, `--no-restore` eligibility, MSBuild & runtime exception parsing, and `atlantis.iteration_report/1` JSON formatting.
  - Managed tests (`ProjectWorkflowTests.cs`) verify `ScriptDiagnostic` and `ProjectIterationReport` parsing and `EditorArchitectureGuardChecks`.
  - Relocated Release SDK verification on a `RuinsAdventure` copy proves: (a) deliberate `CS1002` error is Pinpointed with exact `file:line:col`, (b) deliberate runtime `InvalidOperationException` is pinpointed with exact `file:line`, and (c) 5 warm `.cs`-edit iterations + 5 warm sidecar-edit iterations report machine specs, P50/P95/max latencies, and cache hits (`VVL_HITS=0`).

## Design

```mermaid
flowchart LR
    CLI["atlantis_project build|run|test"] --> CK{"Cook Stamp Match?"}
    CK -->|Yes| BLD{"C# Up-to-Date?"}
    CK -->|No| COOK["atlantis_asset_cooker + Stamp"] --> BLD
    BLD -->|Yes| CMP{"Components Stamp Match?"}
    BLD -->|No| DOT["dotnet build [--no-restore]"] --> CMP
    CMP -->|Yes| RPT["atlantis.iteration_report/1 + Diagnostics"]
    CMP -->|No| CCLI["Atlantis.ComponentsCli + Stamp"] --> RPT
    RPT --> ED["Atlantis.Editor ProjectIssuesPanel (file:line + Timing)"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0264](../adr/0264-incremental-project-cache-and-structured-iteration-diagnostics.md) (file-stamp incremental dev cook/component caching with fresh `publish` safety, `--no-restore` fast C# build with `NETSDK1004` fallback, and versioned `atlantis.iteration_report/1` shared between `atlantis_project` and `Atlantis.Editor`).

## Alternatives Considered

- **In-process C# hot-reload inside Edit Runtime:** Rejected for M4 — introduces AssemblyLoadContext state-migration hazards and conflicts with ADR 0251's isolated child Playtest safety model.
- **Persistent background MSBuild/cook daemon:** Rejected — adds lifecycle/orphan-process complexity when `.atlantis_cook_stamp` + `--no-restore` + `.atlantis_components_stamp` already meet the `< 3 s` small-project target cleanly.
- **Unstructured raw log scraping only in Editor:** Rejected — `atlantis_project test` currently drops captured compiler/runtime logs; emitting structured `atlantis.iteration_report/1` from `project_cli` benefits CLI users, CI, Agents, and the Editor equally.

## Verification Plan

1. **C++ `project_cli` Tests (`ctest -R project_cli`):** Verify arg parsing (`--force-cook`, `--iteration-timing-json`, `build --json`), cook/component stamp hit & invalidation, `--no-restore` eligibility, MSBuild/runtime diagnostic extraction, and `atlantis.iteration_report/1` JSON output.
2. **Editor Model & Guard Tests (`ctest -L editor_app`):** Verify `ScriptDiagnostic` & `ProjectIterationReport` parsing, `editor_app: package policy`, `EditorArchitectureGuardChecks`, and existing Editor tests (`100%` pass).
3. **Relocated Release SDK Fault-Injection & P50/P95 Iteration Benchmark:** Run `RuinsAdventure` copy fault-injection (`CS1002` compile error + runtime exception `file:line` localization & recovery) plus 5 warm `.cs`-edit & 5 warm sidecar-edit iterations recording exact hardware + P50/P95/max wall times (`VVL_HITS=0`); confirm `atlantis_runtime --gate --applies` reports `applies:false`.
