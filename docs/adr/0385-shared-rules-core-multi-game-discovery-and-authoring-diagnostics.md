# ADR 0385: Shared `Atlantis.Rules.Core`, Multi-Game Workspace Discovery & Actionable Authoring Diagnostics

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-29) alongside Spec 0351 and Plan 0351
- **Related Spec:** [Spec 0351](../specs/0351-p1c-rules-core-second-slice-and-diagnostics.md)

## Context

[ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D5 deliberately deferred extracting a shared `Atlantis.Rules.Core` assembly until two real games share protection/schedule semantics (`GameLogic → Atlantis.Engine + Atlantis.Rules.Core`). After P0-C formal `P1_GO` (`m5_n3_neon_xhigh_official`), P1-A ([ADR 0381](0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md)), and P1-B ([ADR 0383](0383-editor-experiment-review-studio-headless-model-and-zero-package-boundary.md)), two concrete limitations remain:
1. `ExperimentWorkspace.Init` and `WebExporter.BuildDiffOverlay` hardcode `Tidefront` paths and `wave_3` `[2400, 3600)`.
2. M5 live runs showed AI agents lose occasional rounds when lacking pre-flight pulse/breather occupancy diagnostics or concrete diffs explaining what changed on `EX_STALE_BASE_VERSION`.

## Decision

### D1 — Runtime-Safe `Atlantis.Rules.Core` Assembly (Mirroring `Atlantis.Ui.Core`)
- Introduce `src/csharp/Atlantis.Rules.Core/` (`net10.0`, zero NuGet, zero `unsafe`/P/Invoke, AOT-safe, depending only on `Atlantis.Gameplay`).
- Stage `Atlantis.Rules.Core.dll` alongside `Atlantis.Ui.Core.dll` in Windows and Linux SDK distributions (`Atlantis.Sdk.props.in`), allowing standalone game projects (`Tidefront`, `SignalOutpost`, future slices) to consume shared protection/schedule models and deterministic analyzers directly while keeping all `*.Authoring` / `*.Cli` assemblies strictly forbidden from runtime/game projects (`check_csharp_rules.cmake`).

### D2 — Generic Versioned Schemas with Lossless `Tidefront` Backward Compatibility
- Define `atlantis.rules.protection/1` and `atlantis.rules.schedule/1` in `Atlantis.Rules.Core` while accepting existing `tidefront.protection/1` and `tidefront.waves/1` aliases and preserving canonical round-trip serialization verbatim.
- Generalize `ExperimentWorkspace.Init` to discover scene/protection/schedule/component/replay paths from `atlantis.project.json` and project folders, and drive `WebExporter.BuildDiffOverlay` from `prot.EditableWindow` instead of hardcoded `wave_3` bounds.

### D3 — First-Class Pre-Flight Schedule & Stale-Base Rebase Diagnostics
- Provide pure deterministic `RuleScheduleAnalyzer.Analyze` (pulses, peak concurrent active with pre-window carryover, interior breathers, max-per-tick) and `RuleRebaseSummary` (intervening ledger entries, entity TRS deltas, schedule moves) inside `Atlantis.Rules.Core`.
- Surface them read-only through `ExperimentWorkspace.DiagnoseWorkspace`, inline `EX_STALE_BASE_VERSION` rebase hints, CLI `diagnose`, MCP `experiment.diagnose` (extending the closed surface 9 → 10 read-only tools), and `Atlantis.Editor`'s `ExperimentReviewInspectorPanel`.

### D4 — Second Vertical Slice Proof (`examples/csharp/SignalOutpost/`)
- Validate D1–D3 against a second distinct vertical slice (`SignalOutpost`: locked relay tower hierarchy, writable sensor pods, `phase_1`/`phase_2` signal schedule) sharing the exact same workspace, WebExporter, MCP, and Editor Review Studio stack with zero per-game branching.

## Consequences

- **Positive:** Eliminates `Tidefront` hardcoding across P0/P1 tooling; gives game logic and authoring tools one zero-NuGet runtime-safe rules contract; reduces AI agent stale-rebase and pacing-constraint retries without weakening verification gates.
- **Negative / Trade-offs:** Adds one small (~15 KiB) pure-managed assembly (`Atlantis.Rules.Core.dll`) to SDK distributions and one read-only tool to `Atlantis.Mcp --experiment-workspace`.
- **Neutral:** Zero impact on C++ engine modules, Vulkan backend, `Atlantis.Engine`, `NuGet.config`, `allowed_packages.txt`, or sealed `official_30_rounds.json`.

## Alternatives Considered

- **Embed rules models directly inside `Atlantis.Engine`:** Rejected — couples core engine runtime to optional authoring/schedule schemas, violating ADR 0362 D5.
- **Add a second game-specific validator for `SignalOutpost`:** Rejected — defeats the purpose of generalizing P1 tooling across games.
