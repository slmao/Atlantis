# Spec 0353: P2-A — Automated AI Playtest Critique, Anomaly Localization & Closed-Loop Candidate Triage

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-29
- **Related Plan(s):** [Plan 0353](../plans/0353-p2a-automated-ai-playtest-and-triage.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-29), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0387](../adr/0387-declarative-playtest-triage-anomaly-localization-and-bounded-auto-repair.md) (Accepted), [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) (Accepted), [ADR 0383](../adr/0383-editor-experiment-review-studio-headless-model-and-zero-package-boundary.md) (Accepted), [ADR 0385](../adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md) (Accepted)

## Summary

Deliver **P2-A** (Phase 02 Stage 1): close the automated AI playtest and candidate triage loop across `Atlantis.Experiment.Authoring`, CLI, MCP, and `Atlantis.Editor`'s Experiment Review Studio. Adds a declarative playtest critique contract (`atlantis.playtest_spec/1`), deterministic schedule/spatial/protection evaluation plus optional `atlantis.playtest_trace/1` runtime trace ingestion, localized defect reporting (`atlantis.playtest_triage/1`), bounded policy-safe auto-repair candidate synthesis (`ProposeAutoRepairCandidate`, strictly gated by `ExperimentWorkspace` validators), additive CLI/MCP verbs (`playtest` / `auto-repair`, `experiment.playtest` / `experiment.auto_repair`, extending MCP 10 → 12 tools), and one-click Playtest / Auto-Repair triage inside `ExperimentReviewWindow` — with zero C++, shader, `Atlantis.Engine`, `cmake/` SDK, or NuGet changes.

## Motivation / Problem Statement

P1 delivered deterministic Web/Three.js export, Avalonia Experiment Review Studio, multi-game `Atlantis.Rules.Core`, and schedule/rebase diagnostics, but reviewers and AI agents still manually interpret raw diagnostics, inspect runtime `PlaytestTrace` reports separately, and hand-craft repair patches when a candidate violates pacing peaks, interior breathers, spatial clearances, or runtime assertions. Closing the loop with machine-checkable playtest specs, localized anomalies, and bounded repair proposals turns candidate review into an automated **Propose → Playtest & Localize → Bounded Repair → Verify → Human Accept** pipeline.

## Goals

- Define a game-agnostic, versioned playtest critique contract (`atlantis.playtest_spec/1`) and persisted candidate triage report (`atlantis.playtest_triage/1`) working identically on both `Tidefront` and `SignalOutpost`.
- Deterministically localize schedule anomalies (pulse count, carryover concurrency peaks, interior breathers, per-tick burst overflow), spatial anomalies (writable entity bounds and minimum clearance from locked entities), protection anomalies (expected locked world position drift), and optional runtime `atlantis.playtest_trace/1` assertion failures.
- Synthesize deterministic, strictly bounded repair candidates (`ProposeAutoRepairCandidate`) routed exclusively through `ExperimentWorkspace.ProposeCombinedPatch` (never mutating active versions, never touching locked entities/protected groups, never auto-accepting).
- Expose thin additive CLI (`playtest`, `auto-repair`), MCP (`experiment.playtest`, `experiment.auto_repair`, 10 → 12 closed tools), and Avalonia `ExperimentReviewWindow` controls (anomaly badges on the 2D protection map, localized defect list, one-click **Playtest** and **Auto-Repair**).
- Verify end-to-end with a GPU-free, Node-free Tier 1 CTest suite `csharp: playtest-triage` (`PT-01`–`PT-08`, `< 3s`).

## Non-Goals

- Zero edits to C++ `src/`, `shaders/`, `cmake/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `atlantis_runtime_capi`, `atlantis.remote/1`, `NuGet.config`, `allowed_packages.txt`, `Directory.Packages.props`, or `official_30_rounds.json`.
- No LLM/network calls inside `PlaytestTriageEngine` (deterministic rule-based evaluation & repair only; external AI agents invoke it via CLI/MCP).
- No auto-acceptance of repaired candidates (every candidate still requires verification and explicit `accept`).
- No PBR glTF material/animation extensions (Stage 2 / P2-B) or TypeScript rule builder A/B ablation (Stage 3 / P2-C).

## Requirements

### Functional

- **R1 — Playtest Critique Contract (`atlantis.playtest_spec/1`) & Triage Report (`atlantis.playtest_triage/1`):**
  - `PlaytestSpec` (pure data, strict JSON parser rejecting unknown fields/non-finite numbers):
    - `minPulses?`, `maxPulses?`, `minPeakConcurrent?`, `maxPeakConcurrent?`, `minInteriorBreatherTicks?`, `maxItemsPerTick?`, `minDistanceFromLocked?`, `entityBounds[]` (`entityGuid`, `minPosition?`, `maxPosition?`), `requireEffectiveDeltaFromBase` (`bool`, default `false`).
    - Sensible default spec factory (`PlaytestSpec.CreateDefault(ProtectionDocument, WaveDocument)`) when callers omit `--spec`.
  - `PlaytestTriageReport` (`atlantis.playtest_triage/1`):
    - `Schema`, `TargetKind`, `BaseVersion`, `CandidateId?`, `ContentDigest`, `Verdict` (`"PASS" | "FAIL"`), `TriageStatus` (`"READY_FOR_REVIEW" | "NEEDS_REPAIR" | "STALE"`), `Score` (`0..100`), `ScheduleAnalysis`, `Anomalies[]` (`AnomalyId`, `Category`, `Severity`, `Code`, `AtTick?`, `EntityGuid?`, `ItemIds[]`, `Message`, `SuggestedAction`), `RuntimeTraceSummary?` (parsed from optional `atlantis.playtest_trace/1` report), and `SuggestedRepair?` (`WaveMoves[]`, `SceneEdits[]`, `Summary`).
  - Candidate triage artifact `candidates/cand_<id>/playtest_triage.json` is excluded from `WorkspaceIO.MetadataFileNames` hashing so running playtest triage never invalidates `ComputeSnapshotDigest` or `FrozenTemplateFiles`.

- **R2 — Deterministic Playtest Evaluator & Runtime Trace Ingestion:**
  - `ExperimentWorkspace.EvaluatePlaytest(string? candidateId = null, PlaytestSpec? spec = null, string? traceReportPath = null)`:
    - Evaluates active snapshot or isolated candidate in `< 15 ms`.
    - Localizes schedule anomalies (`PT_PULSE_COUNT`, `PT_PEAK_EXCEEDED`, `PT_PEAK_BELOW_MIN`, `PT_BREATHER_TOO_SHORT`, `PT_MAX_ITEMS_PER_TICK`), spatial anomalies (`PT_ENTITY_OUT_OF_BOUNDS`, `PT_LOCKED_CLEARANCE_VIOLATION`), protection drift (`PT_LOCKED_WORLD_DRIFT`), no-op delta (`PT_NO_DELTA_FROM_BASE`), and optional `atlantis.playtest_trace/1` failed assertions (`PT_RUNTIME_ASSERTION_FAILED`).
    - Computes exact world positions across parented hierarchies (matching `SceneSourceDocument` / `GltfTransformMath`).

- **R3 — Bounded Policy-Safe Auto-Repair Synthesis:**
  - `ExperimentWorkspace.ProposeAutoRepairCandidate(string sourceCandidateId, PlaytestSpec? spec = null)`:
    - Refuses stale candidates (`EX_STALE_BASE_VERSION` with rebase hint) and already-passing candidates (`NO_EFFECTIVE_CHANGE`).
    - Deterministically synthesizes bounded schedule redistribution inside `prot.EditableWindow` (redistributing editable items into valid evenly spaced pulse clusters respecting `minPulses`/`maxPulses`, `maxPeakConcurrent`, `maxItemsPerTick`, and `minInteriorBreatherTicks` while avoiding pre-window carryover ticks!) and/or bounded writable-entity clamping/clearance adjustment inside `entityBounds[]` and `minDistanceFromLocked`.
    - Materializes a NEW isolated `PENDING` candidate exclusively via `ProposeCombinedPatch` (enforcing every protection lock and validator rule; never modifying `sourceCandidateId` or active `versions/vN`).

- **R4 — Additive CLI, MCP (10 → 12 Tools) & Avalonia Experiment Review Integration:**
  - `Atlantis.Experiment.Cli`:
    - `playtest --workspace <dir> [--candidate <cid>] [--spec <file> | --spec-json <json>] [--trace <file>] [--json]`
    - `auto-repair --workspace <dir> --candidate <cid> [--spec <file> | --spec-json <json>] [--json]`
  - `Atlantis.Mcp --experiment-workspace <dir>` (extends closed surface 10 → 12 tools; zero new NuGet packages):
    - `experiment.playtest`: evaluates active or candidate snapshot and returns `PlaytestTriageReport`.
    - `experiment.auto_repair`: propose-only bounded auto-repair returning the new isolated `PENDING` `CandidateManifest` (never auto-accepts, never `--as-human`).
  - `Atlantis.Editor.Model` (`ExperimentReviewWorkspaceModel`) + `Atlantis.Editor` (`ExperimentReviewWindow`, `ExperimentProtectionMapPanel`, `ExperimentReviewInspectorPanel`):
    - Automatically loads/runs playtest triage on selected candidate, surfaces `HasAnomaly` markers on the 2D protection map, renders localized anomalies in the inspector, and provides one-click **Playtest** and **Auto-Repair** actions on candidate cards.

- **R5 — Tier 1 Verification (`csharp: playtest-triage`, `PT-01`–`PT-08`):**
  - `tests/csharp/Atlantis.Playtest.Tests/` registered as CTest `csharp: playtest-triage` (`LABELS csharp`, GPU-free, Node-free, `< 3s`, auto-run by Linux CI Tier 1).

### Non-functional

- **Performance:** `EvaluatePlaytest` and `ProposeAutoRepairCandidate` complete in `< 20 ms`; `csharp: playtest-triage` completes in `< 3 s`.
- **Determinism:** Identical snapshot + spec + trace produce byte-identical `playtest_triage.json` and identical suggested repair coordinates/ticks.

## Architectural Impact

**Yes** — recorded in [ADR 0387](../adr/0387-declarative-playtest-triage-anomaly-localization-and-bounded-auto-repair.md) (`Accepted`). Adds cohesive playtest evaluation, trace ingestion, and bounded repair synthesis inside existing `Atlantis.Experiment.Authoring`, two versioned schemas (`atlantis.playtest_spec/1`, `atlantis.playtest_triage/1`), two additive CLI/MCP verbs (`experiment.playtest`, `experiment.auto_repair`, 10 → 12 tools), and non-invasive triage UI bindings in `Atlantis.Editor`. Zero new NuGet packages, zero `packages.lock.json` changes, zero `cmake/` SDK changes, and zero C++ / Vulkan / `Atlantis.Engine` changes.

## Alternatives Considered

- **Create a separate `Atlantis.Playtest.Authoring` `.csproj`:** Rejected — would add 5 redundant lockfile updates and CMake wiring for ~450 LOC of cohesive workspace triage logic that depends directly on `ExperimentWorkspace`, `SceneSourceDocument`, and `WavePatchValidator`.
- **Allow `auto-repair` to auto-verify and auto-accept:** Rejected — breaks single human-approval & oracle-gate safety established in ADR 0365.

## Testing & Verification Plan

1. `tests/csharp/check_csharp_rules.cmake` and `cmake/check_editor_app_packages.cmake` (Editor + MCP) pass 100%.
2. `ctest -R "csharp: playtest-triage"` (`PT-01`–`PT-07`, `< 3s`):
   - `PT-01`: Strict `atlantis.playtest_spec/1` parsing (rejects unknown fields, non-finite numbers) and deterministic `playtest_triage.json` persistence without altering snapshot/template digests.
   - `PT-02`: Localizes schedule anomalies (`PT_PEAK_EXCEEDED`, `PT_BREATHER_TOO_SHORT`, `PT_PULSE_COUNT`) on both `Tidefront` and `SignalOutpost` (including pre-window carryover spike).
   - `PT-03`: Localizes spatial anomalies (`PT_ENTITY_OUT_OF_BOUNDS`, `PT_LOCKED_CLEARANCE_VIOLATION`) on writable entities (`buoy_north`, `sensor_pod_alpha`).
   - `PT-04`: Ingests a real `atlantis.playtest_trace/1` report and maps failed runtime assertions (`PT_RUNTIME_ASSERTION_FAILED`) with exact ticks into `PlaytestTriageReport`.
   - `PT-05`: Closed-loop `ProposeAutoRepairCandidate` repairs a broken candidate (schedule + spatial) into a NEW isolated `PENDING` candidate that passes re-playtest (`PASS` / `READY_FOR_REVIEW`) AND passes `TidefrontOracle verify` → `accept` (`v2`) while leaving the broken source candidate untouched.
   - `PT-06`: Refuses `auto-repair` on stale candidates (`EX_STALE_BASE_VERSION` with rebase hint) and already-passing candidates (`NO_EFFECTIVE_CHANGE`), and guarantees locked entities/protected waves are never modified.
   - `PT-07`: CLI (`playtest`, `auto-repair`) and MCP (`experiment.playtest`, `experiment.auto_repair`, exact 12-tool surface) parity.
3. `PT-08` in `Atlantis.Editor.Tests --repo`: `ExperimentReviewWorkspaceModel` runs playtest triage, marks anomalous entities on `ExperimentProtectionOverlayModel`, executes one-click `RunAutoRepair`, and keeps `EditorArchitectureGuardChecks` 100% green.
4. Full regressions pass 100%: `Atlantis.Rules.Tests`, `Atlantis.WebExport.Tests`, `Atlantis.Experiment.Tests`, `TidefrontOracle headless`, `Atlantis.Mcp.Tests` (12 tools + M3), `self_test.py --fast-ci`, `atlantis_runtime --gate --applies` (`applies: false`), and docs hygiene.

## Risks & Open Questions

- **Over-constrained repair specs:** If a caller submits an infeasible spec (e.g., `maxPeakConcurrent = 1` with 12 items of 180t dwell inside a 1200t window), `ProposeAutoRepairCandidate` returns `EX_REPAIR_INFEASIBLE` explicitly instead of emitting a broken candidate.

## Out of Scope / Future Work

- **P2-B (Stage 2):** Rich `WebExporter` PBR materials/textures (`KHR_materials_*`) and skinned mesh / animation glTF export.
- **P2-C (Stage 3):** Live LLM diagnostics gain validation & lightweight TypeScript rule builder A/B ablation (ADR 0362 D5).
