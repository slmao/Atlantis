# ADR 0264: Incremental Dev Build Caching and Structured `atlantis.iteration_report/1` Diagnostics

- **Status:** Proposed
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0223](../specs/0223-m4-fast-iteration-and-script-diagnostics.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

In M4-5 ([Spec 0223](../specs/0223-m4-fast-iteration-and-script-diagnostics.md)), small-project edit-build-play iteration needs `< 3 s` warm turnaround and actionable `file:line` script/runtime error reporting across CLI and Editor. Currently `atlantis_project` deletes and re-cooks `.atlantis/cooked/` on every `build`/`run`/`test`, always runs NuGet restore during `dotnet build`, always spawns `Atlantis.ComponentsCli`, and drops compiler/runtime stack traces inside `test` stage summaries.

## Decision

1. **Deterministic Input-Stamp Dev Caching (`project_cli`) with Fresh Publish Isolation:** Cache dev asset cooking (`.atlantis_cook_stamp` over `atlantis.project.json`, `asset_catalog.txt`, all declared sources + glTF companions, cooker/importer binaries, and SDK version) and dev component staging (`.atlantis_components_stamp` over cooked catalog, `GameLogic.dll`, `Atlantis.ComponentsCli.dll`, and `gameplay/scenes/*.components.json`) inside `.atlantis/cooked/`, with `--force-cook` opt-out. `publish` and `import-gltf` always cook fresh into isolated directories so packaged builds never inherit stale dev state.
2. **Automatic `dotnet build --no-restore` with `NETSDK1004` Fallback:** Pass `--no-restore` when `obj/project.assets.json` exists and is newer than project/SDK build inputs, transparently falling back to full restore if MSBuild reports `NETSDK1004`, avoiding background daemons while shaving ~1 s off incremental C# builds.
3. **Versioned `atlantis.iteration_report/1` Shared Across CLI, Editor & Automation:** Emit structured per-stage timing (`cookMs`, `buildMs`, `componentsMs`, `launchMs`, `totalMs`), cache-hit booleans, and parsed compiler/runtime `diagnostics[]` (`file`, `line`, `column`, `code`, `message`) from `atlantis_project build --json` and optional `--iteration-timing-json` (plus additive fields in `test --json`), consumed directly by `Atlantis.Editor`'s `ProjectIssuesPanel`.

## Consequences

- **Positive:** Eliminates redundant asset recooking, NuGet restore, and `ComponentsCli` startup on warm edits (targeting `< 3 s` for C# edits and `< 1 s` for data-only edits); surfaces exact `file:line:col` errors across CLI, CI, Agents, and Editor; zero engine, runtime, C ABI, or NuGet changes.
- **Trade-offs:** Relies on file size + mtime stamps in dev `.atlantis/cooked/` (mitigated by `--force-cook`, automatic output existence verification, and fresh-only `publish`).

## Alternatives Considered

- **In-process C# hot-reload (`AssemblyLoadContext`):** Rejected — complex state-migration semantics and conflicts with ADR 0251 isolated child Playtest safety.
- **Persistent background cook/MSBuild daemon:** Rejected — unnecessary lifecycle complexity when stamp caching + `--no-restore` meet the `< 3 s` budget cleanly.
- **Editor-only regex scraping of raw CLI text:** Rejected — leaves `atlantis_project test` / CI / Agents blind to compiler and runtime `file:line` diagnostics.
