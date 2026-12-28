# Spec 0351: P1-C — Shared `Atlantis.Rules.Core`, Second Vertical Slice (`SignalOutpost`) & Authoring Diagnostics

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-29
- **Related Plan(s):** [Plan 0351](../plans/0351-p1c-rules-core-second-slice-and-diagnostics.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-29), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0385](../adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md) (Accepted), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted), [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) (Accepted), [ADR 0381](../adr/0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md) (Accepted), [ADR 0383](../adr/0383-editor-experiment-review-studio-headless-model-and-zero-package-boundary.md) (Accepted)

## Summary

Complete **P1** via **P1-C** ([ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D5): extract runtime-safe, pure-managed **`Atlantis.Rules.Core`** (`src/csharp/Atlantis.Rules.Core/`, zero NuGet, AOT-safe) once **two real games** share protection/schedule semantics; add a second distinct vertical slice **`examples/csharp/SignalOutpost/`** (`GameLogic → Atlantis.Engine + Atlantis.Rules.Core`); remove remaining `Tidefront`-specific path/window hardcoding from `ExperimentWorkspace` and `WebExporter`; and add M5-identified **pre-flight pulse/breather diagnostics** plus **actionable stale-base rebase diffs** across `ExperimentWorkspace`, CLI (`diagnose`), MCP (`experiment.diagnose`, 9 → 10 closed tools), and `Atlantis.Editor`'s Experiment Review Studio — with zero C++, shader, `Atlantis.Engine`, `NuGet.config`, or `official_30_rounds.json` edits.

## Motivation / Problem Statement

1. **Single-game hardcoding prevents cross-game reuse:** `ExperimentWorkspace.Init` currently hardcodes `Tidefront` file paths (`assets/scenes/tidefront_level.scene.txt`, `gameplay/waves/baseline.waves.json`, etc.) and `WebExporter.BuildDiffOverlay` hardcodes `wave_3` `[2400, 3600)`. Extracting shared contracts into `Atlantis.Rules.Core` and validating against a second distinct slice (`SignalOutpost`) proves genuine engine-level generality under ADR 0362 D5.
2. **M5 benchmark diagnostics gaps:** In the formal `N = 3` live benchmark (`m5_n3_neon_xhigh_official`), Arm A achieved `94.4%` (`85/90`) and `0/90` regressions, but lost occasional rounds to: (a) lack of pre-flight pulse/breather/carryover metrics before invoking full simulation, and (b) bare `EX_STALE_BASE_VERSION` errors after intervening human edits forcing extra inspection turns to learn what changed since `baseVersion`.

## Goals

- Extract `Atlantis.Rules.Core` (`net10.0`, zero NuGet, zero `unsafe`/P/Invoke, depending only on `Atlantis.Gameplay`) holding game-agnostic protection/schedule schemas (`atlantis.rules.protection/1`, `atlantis.rules.schedule/1` + backward-compatible `tidefront.*` aliases), strict UTF-8 codecs, deterministic pulse/breather/peak diagnostics, and rebase-diff value models.
- Stage `Atlantis.Rules.Core.dll` beside `Atlantis.Ui.Core.dll` in Windows & Linux SDK distributions (`Atlantis.Sdk.props.in`) so standalone games reference `Atlantis.Rules.Core` directly with zero `*.Authoring` coupling.
- Generalize `ExperimentWorkspace.Init` and `WebExporter.BuildDiffOverlay` to discover project layout and editable schedule windows from project metadata + protection documents while remaining 100% backward-compatible with `Tidefront`.
- Deliver `examples/csharp/SignalOutpost/` (distinct hierarchy, GUIDs, locked/writable entities, and `phase_1`/`phase_2` signal schedule) verified end-to-end across `ExperimentWorkspace`, `WebExporter`, `WebIntentImporter`, `ExperimentReviewWorkspaceModel`, and `Atlantis.Mcp`.
- Add read-only `DiagnoseWorkspace(sinceVersion?, candidateId?)`, CLI `diagnose`, MCP `experiment.diagnose` (closed 10-tool surface), enriched `EX_STALE_BASE_VERSION` rebase hints, and Editor inspector diagnostic display.

## Non-Goals

- Zero edits to C++ `src/`, `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `atlantis_runtime_capi`, `atlantis.remote/1`, `ValidatedSceneData`, `NuGet.config`, `allowed_packages.txt`, `Directory.Packages.props`, or `benchmarks/p0c_tidefront/tasks/official_30_rounds.json`.
- No TypeScript rule compiler / JS AST sandbox (remains gated behind separate post-P1 A/B ablation per ADR 0362 D5).
- No multi-user online distributed Undo or live runtime hot-patching (offline immutable snapshot model unchanged).

## Requirements

### Functional

- **R1 — Runtime-Safe `Atlantis.Rules.Core` (`src/csharp/Atlantis.Rules.Core/`):**
  - Pure `.NET 10`, zero NuGet, zero `unsafe`/P/Invoke, AOT-safe; references `Atlantis.Gameplay` only.
  - Provides:
    - `RuleProtectionDocument` (`atlantis.rules.protection/1`, accepting legacy `tidefront.protection/1`), `RuleScheduleDocument` (`atlantis.rules.schedule/1`, accepting legacy `tidefront.waves/1`), strict UTF-8 duplicate-key/unknown-field/non-integer codecs, and canonical serializers preserving each document's declared schema identifier.
    - `RuleScheduleAnalyzer.Analyze(RuleScheduleDocument, RuleEditableWindow)`: deterministically computes active occupancy across `[startTick, endTick)` using each item's `[atTick, atTick + maxDwellTicks)` interval (including pre-window carryover!), returning `RuleScheduleAnalysis` (`PulseCount`, `Pulses[]` with `StartTick`/`EndTick`/`ItemCount`, `PeakConcurrentActive`, `PeakTick`, `MinInteriorBreatherTicks`, `InteriorBreathers[]`, `MaxItemsPerTick`, `WindowItemCount`).
    - `RuleRebaseSummary` (`FromVersion`, `ToVersion`, `InterveningEntries[]`, `ChangedEntities[]`, `MovedScheduleItems[]`) for actionable rebase context.
  - Packaged in `cmake/templates/Atlantis.Sdk.props.in`, `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, and `cmake/stage_linux_sdk.cmake` alongside `Atlantis.Ui.Core.dll` (allowed in game projects; `*.Authoring`/`*.Cli` remain forbidden in `check_csharp_rules.cmake` and `ExperimentWorkspace.ForbiddenPublishedBinaries`).

- **R2 — Multi-Game Workspace Discovery & Window-Driven Diff Overlay:**
  - `ExperimentWorkspace.Init` reads `atlantis.project.json` (`name`, `entryScene`) and discovers protection (`gameplay/protection/*.protection.json`), schedule/wave (`gameplay/waves/*.waves.json` or `gameplay/schedules/*.schedule.json`), components (`gameplay/scenes/*.components.json`), and optional replay (`replays/*.atlantis-replay.jsonl`), preserving exact `Tidefront` behavior.
  - `WavePatchValidator` delegates schedule/protection parsing and canonical serialization to `Atlantis.Rules.Core`, preserving all existing `Tidefront` public types and `EX_*` codes unchanged.
  - `WebExporter.BuildDiffOverlay` uses `prot.EditableWindow` (`WaveId`, `StartTick`, `EndTick`) rather than hardcoded `wave_3` / `[2400, 3600)` and includes `RuleScheduleAnalysis` before/after summary metrics when a schedule exists.

- **R3 — Actionable Diagnostics & Stale-Base Rebase Hints:**
  - `ExperimentWorkspace.DiagnoseWorkspace(int? sinceVersion = null, string? candidateId = null)` returns `WorkspaceDiagnosticsReport` (`ActiveVersion`, `TargetKind`, `CandidateId`, `ScheduleAnalysis`, `RebaseDiff?`).
  - Stale-base refusals (`EX_STALE_BASE_VERSION`) include a concise inline rebase summary (`intervening vX..vY actors + touched targets`) when `baseVersion < activeVersion`.
  - Additive CLI verb: `Atlantis.Experiment.Cli diagnose --workspace <dir> [--since <v>] [--candidate <cid>] [--json]`.
  - Additive MCP tool: `experiment.diagnose` (read-only; extends `Atlantis.Mcp --experiment-workspace` closed tool list 9 → 10; zero new NuGet packages).
  - `Atlantis.Editor.Model` (`ExperimentReviewWorkspaceModel`) and `ExperimentReviewInspectorPanel` display live pulse/peak/breather diagnostics and stale-candidate rebase summaries.

- **R4 — Second Vertical Slice (`examples/csharp/SignalOutpost/`):**
  - Minimal public-SDK sample (`atlantis.project.json`, `assets/asset_catalog.txt`, `assets/meshes/pillar.mesh.txt`, `assets/scenes/outpost_level.scene.txt`, `gameplay/scenes/35100000-0000-4000-8000-000000000001.components.json`, `gameplay/protection/baseline.protection.json` [`atlantis.rules.protection/1`], `gameplay/schedules/baseline.schedule.json` [`atlantis.rules.schedule/1`], and `src/GameLogic/` referencing `Atlantis.Rules.Core` directly with zero `*.Authoring` references).
  - Distinct hierarchy: locked `relay_tower_root` → `beacon_core`, `shield_gen_0`, `shield_gen_1` (4 locked nodes); writable `sensor_pod_alpha`, `sensor_pod_beta` (2 writable nodes); protected `phase_1` `[0, 1200)` and editable `phase_2` `[1200, 2400)`.

- **R5 — Tier 1 `csharp: rules-core` Suite (`RC-01`–`RC-08`) & Zero Regressions:**
  - `tests/csharp/Atlantis.Rules.Tests/` registered as CTest `csharp: rules-core` (`LABELS csharp`, GPU-free, Node-free, `< 3s`, auto-run by Linux CI Tier 1).

### Non-functional

- **Performance:** `RuleScheduleAnalyzer.Analyze` runs in `< 1 ms`; `DiagnoseWorkspace` runs in `< 15 ms`; `csharp: rules-core` runs in `< 3 s`.
- **Compatibility:** Byte-identical serialization for existing `Tidefront` `baseline.waves.json` / `baseline.protection.json` and 100% pass across `TidefrontOracle`, `EX-01`–`EX-06`, `WE-01`–`WE-08`, `ER-01`–`ER-07`, and `self_test.py --fast-ci`.

## Architectural Impact

**Yes** — recorded in [ADR 0385](../adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md) (`Proposed`). Introduces one pure-managed, runtime-safe library (`Atlantis.Rules.Core`, staged in SDK distributions like `Atlantis.Ui.Core`), two generic versioned data schemas (`atlantis.rules.protection/1`, `atlantis.rules.schedule/1`), a second sample (`examples/csharp/SignalOutpost/`), and additive read-only diagnostics (`diagnose` CLI + `experiment.diagnose` MCP, 9 → 10 tools). Zero C++, shader, `Atlantis.Engine`, `atlantis.remote/1`, or NuGet changes.

## Alternatives Considered

- **Keep `Rules` types inside `Atlantis.Experiment.Authoring`:** Rejected — authoring libraries are forbidden from game projects (`check_csharp_rules.cmake`), so games would still duplicate schedule/protection parsers.
- **Put `Rules` inside `Atlantis.Engine`:** Rejected — violates `ADR 0362 D5` (`GameLogic → Engine + Rules.Core`) and bloats the core engine runtime assembly with optional schedule/protection schemas.

## Testing & Verification Plan

1. `tests/csharp/check_csharp_rules.cmake` + `cmake/check_editor_app_packages.cmake` (both `src/editor_app` and `src/mcp`) pass 100%.
2. `ctest -R "csharp: rules-core"` (`RC-01`–`RC-08`, `< 3s`):
   - `RC-01`: `Atlantis.Rules.Core` parses & canonically round-trips both `Tidefront` (`tidefront.*`) and `SignalOutpost` (`atlantis.rules.*`) schemas byte-deterministically; rejects duplicate keys/unknown fields.
   - `RC-02`: `RuleScheduleAnalyzer` accurately computes pulses, pre-window carryover peak, peak tick, and interior breather gaps on both `Tidefront` (`wave_3`) and `SignalOutpost` (`phase_2`).
   - `RC-03`: `ExperimentWorkspace.Init` auto-discovers `SignalOutpost` cleanly; enforces locked `beacon_core`, ancestor `relay_tower_root`, protected `phase_1`, and allows `phase_2` + writable `sensor_pod_alpha` combined patches.
   - `RC-04`: `DiagnoseWorkspace` returns accurate schedule analysis and `RebaseDiff` (exact intervening human edit entity + schedule moves) after a concurrent `ApplyHumanEdit`; `EX_STALE_BASE_VERSION` message surfaces concise rebase summary.
   - `RC-05`: `WebExporter` + `WebIntentImporter` round-trip `SignalOutpost` (deterministic glTF 2.0, `object_map.json`, window-driven `diff_overlay.json` on `phase_2`, valid intent propose & stale/locked refusals).
   - `RC-06`: `SignalOutpost` `GameLogic` runs deterministic headless simulation consuming `Atlantis.Rules.Core` directly with zero `*.Authoring` references.
   - `RC-07`: CLI `diagnose` and MCP `experiment.diagnose` (exact 10-tool closed surface) return matching JSON diagnostics on both `Tidefront` and `SignalOutpost`.
   - `RC-08`: `ExperimentReviewWorkspaceModel` opens `SignalOutpost`, renders 2D protection overlay (`4` locked, `2` writable), and surfaces live pulse/breather & stale rebase diagnostics.
3. Full regressions pass 100%: `Atlantis.Experiment.Tests`, `Atlantis.WebExport.Tests`, `TidefrontOracle headless`, `Atlantis.Mcp.Tests --experiment-mcp` (10 tools) + M3, `Atlantis.Editor.Tests --repo` (incl. `EditorArchitectureGuardChecks`), `self_test.py --fast-ci` (`< 15s`), `atlantis_runtime --gate --applies` (`applies: false`), and docs hygiene.

## Risks & Open Questions

- **Pre-built SDK compatibility:** `Atlantis.Sdk.props.in` references `Atlantis.Rules.Core.dll` conditionally (`Exists(...)`) so older extracted SDK trees continue compiling `Tidefront` cleanly while newly staged SDKs expose `Atlantis.Rules.Core.dll` automatically.

## Out of Scope / Future Work

- Post-P1 lightweight TypeScript rule builder A/B ablation (only if justified by measured cost-per-verified-task reduction per ADR 0362 D5).
- Linux desktop Avalonia Editor (Stage 2 Linux desktop Spec).
