# Spec 0357: P2-C — Live LLM Diagnostics Gain Validation & Lightweight TypeScript Rule Builder A/B Ablation

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-30
- **Related Plan(s):** [Plan 0357](../plans/0357-p2c-diagnostics-gain-and-ts-rule-builder-ablation.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-30), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0391](../adr/0391-offline-ts-rule-builder-and-adr0362-d5-ablation-evidence-gate.md) (Accepted), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted), [ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md) (Accepted), [ADR 0385](../adr/0385-shared-rules-core-multi-game-discovery-and-authoring-diagnostics.md) (Accepted), [ADR 0387](../adr/0387-declarative-playtest-triage-anomaly-localization-and-bounded-auto-repair.md) (Accepted)

## Summary

Deliver **P2-C** (Phase 02 Stage 3 — fulfilling [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D5): build a controlled, pre-registered **3-arm A/B ablation harness** inside `benchmarks/p0c_tidefront/` measuring (1) real **P1-C + P2-A diagnostics & playtest triage gain** (`Arm A1: atlantis_diagnostics` vs `Arm A0: atlantis_structured`) and (2) **lightweight TypeScript rule builder ROI** (`Arm A2: atlantis_ts_builder` vs `Arm A0` & `Arm A1`), backed by a strictly sandboxed pure-data TypeScript builder (`benchmarks/p0c_tidefront/ts_rule_builder/`) and an enforceable ADR 0362 D5 Go/No-Go adoption gate (`ablation.py` + `run_ablation.py`) supporting both zero-LLM CI verification and budget-capped live LLM runs — with zero C++, shader, `src/csharp/`, `src/mcp/`, `src/editor_app/`, `cmake/`, NuGet, or `official_30_rounds.json` changes.

## Motivation / Problem Statement

P1-C added `diagnose` (pre-flight schedule occupancy + rebase diff) and P2-A added `playtest` + bounded `auto-repair`, while ADR 0362 D5 explicitly prohibits adopting a TypeScript rule builder into Atlantis until a controlled A/B ablation proves net cost reduction per verified task with zero quality regression. Without extending the existing P0-C paired benchmark harness with dedicated `Arm A1` (diagnostics/playtest tools), `Arm A2` (offline pure-data TS builder), and a pre-registered D5 gate adjudicator, neither the live LLM diagnostics gain nor the TS rule builder decision can be measured rigorously or reproducibly.

## Goals

- Implement a standalone, zero-new-dependency lightweight TypeScript rule builder (`benchmarks/p0c_tidefront/ts_rule_builder/`) using pinned Node.js `--experimental-strip-types` and existing `typescript 5.8.2` that compiles compact fluent TS scripts strictly into canonical `tidefront.wave_patch/1` + `tidefront.scene_patch/1` JSON with static import/API safety guards.
- Add `Arm A1` (`atlantis_diagnostics`: Arm A0 tools + real `experiment_diagnose`, `experiment_playtest`, `experiment_auto_repair`) and `Arm A2` (`atlantis_ts_builder`: Arm A1 tools + `experiment_compile_ts_rule`) as subclasses of `AtlantisStructuredArm`, preserving identical blind task views, identical `ExperimentWorkspace` validators, and identical `TidefrontOracle verify-round` adjudication.
- Implement the pre-registered ADR 0362 D5 ablation evaluator (`ablation.py`) and paired runner (`run_ablation.py`) with strict `--max-tokens` budget caps, paired 1:1 `trajectoryId` inner joins, explicit `DRY_RUN_ONLY` labeling on mock runs, and Markdown + JSON ablation reports.
- Verify deterministically with a GPU-free, zero-LLM ablation self-test suite (`ablation_self_test.py`: `AB-01`–`AB-06`, `< 15s`) while keeping `self_test.py --fast-ci` and sealed `official_30_rounds.json` 100% intact.

## Non-Goals

- Zero edits to C++ `src/`, `shaders/`, `cmake/`, `src/csharp/`, `src/mcp/`, `src/editor_app/`, `NuGet.config`, `packages.lock.json`, `package-lock.json`, or `official_30_rounds.json` (and its `.sha256` seal).
- No embedding of a JS/TS runtime or AST sandbox into Atlantis native or C# authoring assemblies (deferred unless live LLM A/B ablation reaches `ADOPT_TS_BUILDER` per ADR 0362 D5).
- No live paid LLM API spend inside automated CI (live runs require explicit `--adapter live --model <id>` + `OPENAI_API_KEY` + human budget cap).

## Requirements

### Functional

- **R1 — Sandboxed Pure-Data Lightweight TypeScript Rule Builder (`benchmarks/p0c_tidefront/ts_rule_builder/`):**
  - Fluent strongly-typed builder (`rule_builder.ts`) supporting `WaveScheduleBuilder` (`pulses`, `moveGroup`, `spreadEvenly`, `preserveSpawns`), `SceneEditBuilder` (`setBuoy`), and deterministic `buildPatch(baseVersion)` emitting canonical `tidefront.wave_patch/1` and `tidefront.scene_patch/1` JSON.
  - Hardened CLI runner (`compile_rule.ts`) enforcing static safety guards before execution: rejects any `import`/`require` outside `./rule_builder.ts`, rejects `eval`, `Function`, `process`, `globalThis`, `fetch`, `child_process`, `node:fs`, `node:net`, and `XMLHttpRequest`; executes in an isolated temp file with finite-number validation and strict timeout (`<= 5s`).
  - Compiled patch JSON is NEVER applied directly — it is routed strictly through `Atlantis.Experiment.Cli propose-wave / propose-scene / propose-combined` so `ExperimentWorkspace` protection locks and `TidefrontOracle` remain the sole authorities.

- **R2 — Controlled 3-Arm Ablation Adapters (`A0` vs `A1` vs `A2`):**
  - `Arm A0` (`atlantis_structured`): untouched P0-B 6-tool baseline.
  - `Arm A1` (`atlantis_diagnostics`, subclass of `AtlantisStructuredArm`): adds real `experiment_diagnose`, `experiment_playtest`, and `experiment_auto_repair` tool dispatch backed by `Atlantis.Experiment.Cli`.
  - `Arm A2` (`atlantis_ts_builder`, subclass of `AtlantisDiagnosticsArm`): adds `experiment_compile_ts_rule` (compiles TS builder source via `compile_rule.ts` and forwards validated `wavePatch`/`scenePatch` verbatim — preserving `waveId` and `baseVersion` — through `Atlantis.Experiment.Cli`) with full OpenAI-compatible tool schemas in `agent_adapter.py`.
  - All three arms receive the exact same blind `build_model_visible_payload` (zero leakage of `task.kind`, `predicates`, or `expectedRefusal`).

- **R3 — Pre-Registered ADR 0362 D5 Gate Evaluator (`ablation.py`) & Budget-Capped Runner (`run_ablation.py`):**
  - Computes paired deltas (`A1 vs A0` diagnostics gain, `A2 vs A1` and `A2 vs A0` TS builder gain) over 1:1 `trajectoryId` inner joins: `costDeltaPercent` strictly on full-trajectory `Σ totalDeliveryWallSeconds / totalVerifiedSuccesses` (all rounds incl. failed attempts; `0` verified = `∞`; P0-C late-block cost reported separately with zero implicit fallback), `tokenDeltaPercent` on the same denominator (`(input + output) / totalVerifiedSuccesses`), `toolTurnDelta`, `completionRateDelta`, and `landedProtectedRegressions`.
  - Enforces exact pre-registered D5 verdicts:
    - `DRY_RUN_ONLY`: any mock or non-official run (never masquerades as live LLM proof).
    - `NO_GO_QUALITY_REGRESSION`: any `landedProtectedRegressions > 0` OR `comp_treatment < comp_control`.
    - `INCONCLUSIVE_BUDGET_EXHAUSTED`: live hard token budget exhausted mid-run (halts immediately, preserves `tokensUsed`, never emits `ADOPT_*`).
    - `INELIGIBLE_SAMPLE`: missing manifest provenance, duplicate/unpaired trajectories, or incomplete 30-round `R01..R30` trajectories.
    - `INCONCLUSIVE_EXPLORATORY`: live paired `N < 3`.
    - `ADOPT_DIAGNOSTICS` / `ADOPT_TS_BUILDER`: live paired `N >= 3`, `landedProtectedRegressions == 0`, `comp_treatment >= comp_control`, AND `>= 15%` net reduction in full-trajectory delivery cost or token cost per verified task with non-negative wall-time gain.
    - `DEFER_NO_NET_GAIN`: otherwise.
  - `run_ablation.py` supports `--adapter mock` (zero-LLM smoke/CI) and `--adapter live --model <id> --max-tokens <N>` (requiring explicit non-mock `--model`, `OPENAI_API_KEY`, and positive `--max-tokens`; prints a `[PREFLIGHT]` banner before any request, reserves estimated prompt+tools input tokens and caps output `max_tokens` pre-flight before every HTTP POST, and halts the full run cleanly on budget exhaustion), writing `ablation_manifest.json`, `ablation_summary.json`, and `ablation_report.md`.

- **R4 — Deterministic Ablation Verification Suite (`ablation_self_test.py`, `AB-01`–`AB-06`):**
  - `AB-01`: Static safety guard rejects hostile TS scripts (`node:fs`, `child_process`, `eval`, `Function`, `process`, `fetch`).
  - `AB-02`: Real Node.js TS builder compiles valid wave + buoy patches byte-identically, passes `Atlantis.Experiment.Cli propose-combined` + `TidefrontOracle verify-round`, and hostile TS patches targeting locked `turret_0` or protected `wave_1` (both wave-only and combined `wave_1` + valid buoy) preserve exact `waveId` and are refused by `ExperimentWorkspace`.
  - `AB-03`: Arm A1 real CLI dispatch (`experiment_diagnose`, `experiment_playtest`, `experiment_auto_repair`) passes rebase-diff and closed-loop auto-repair checks on live Tidefront workspace.
  - `AB-04`: Paired 3-arm (`A0` vs `A1` vs `A2`) deterministic ablation run on `ci_smoke_6_rounds.json` produces exact deltas, `DRY_RUN_ONLY` verdicts, and preserves `official_30_rounds.json` SHA-256 seal.
  - `AB-05`: Pre-registered ADR 0362 D5 gate matrix verifies all verdict branches (`DRY_RUN_ONLY`, `NO_GO_QUALITY_REGRESSION`, `INCONCLUSIVE_BUDGET_EXHAUSTED`, `INELIGIBLE_SAMPLE`, `INCONCLUSIVE_EXPLORATORY`, `DEFER_NO_NET_GAIN`, `ADOPT_*`), full-trajectory cost inversion (`300s` vs `2050s` -> `DEFER_NO_NET_GAIN` across all 3 pairs), and zero late/full estimator mixing.
  - `AB-06`: Blind payload isolation (`task.kind`/`predicates`/`expectedRefusal` absent), valid A0/A1/A2 tool schemas, live `--model`/`--max-tokens` guards + `[PREFLIGHT]` banner, and hard token budget enforcement (`max_tokens=1` zero-POST refusal, output cap + post-response overshoot, mid-tool-loop halt, missing usage rejection, and clean `run_ablation` stop).

### Non-functional

- **Performance:** `ablation_self_test.py` completes in `< 15 s`; `compile_rule.ts` completes in `< 500 ms` per script.
- **Reproducibility:** Identical TS rule inputs produce byte-identical patch JSON across repeated runs; `official_30_rounds.json` and `official_30_rounds.json.sha256` remain untouched.

## Architectural Impact

**Yes** — recorded in [ADR 0391](../adr/0391-offline-ts-rule-builder-and-adr0362-d5-ablation-evidence-gate.md) (`Accepted`). Implements ADR 0362 D5's controlled A/B ablation boundary strictly inside `benchmarks/p0c_tidefront/` without introducing any JS/TS runtime into Atlantis's native or managed engine/authoring modules, and without adding any npm or NuGet dependencies.

## Alternatives Considered

- **Embed a TypeScript compiler or QuickJS runtime directly in `src/csharp/`:** Rejected — explicitly prohibited by ADR 0362 D2/D5 until controlled live LLM A/B ablation proves net cost reduction with zero quality regression.
- **Run arbitrary TS via `node:vm` inside the harness process:** Rejected — `node:vm` is not a security boundary; isolated subprocess execution with strict static allow-list + pure-data JSON output routed through C# `ExperimentWorkspace` validators provides defense in depth.

## Testing & Verification Plan

1. `python benchmarks/p0c_tidefront/harness/ablation_self_test.py` passes `AB-01`–`AB-06` in `< 15s`.
2. `npm.cmd run typecheck` inside `benchmarks/p0c_tidefront/threejs_baseline` + `npx tsc --noEmit` on `ts_rule_builder` pass with 0 errors.
3. `python benchmarks/p0c_tidefront/harness/self_test.py --fast-ci` passes 100% (`P0C-01`–`P0C-04`) with `official_30_rounds.json` SHA-256 unchanged.
4. Governance & scope checks: `tests/csharp/check_csharp_rules.cmake`, `cmake/check_editor_app_packages.cmake`, `atlantis_runtime --gate --applies` (`{"applies":false,"matched":[]}`), `git diff --check`, and relative Markdown link check pass 100%.

## Risks & Open Questions

- **Mock vs. Live LLM Evidence Separation:** Automated CI validates the harness, TS compiler, security guards, and statistical gate deterministically (`DRY_RUN_ONLY`); final `ADOPT_DIAGNOSTICS` / `ADOPT_TS_BUILDER` decisions require executing `run_ablation.py --adapter live --model <id> --trajectories 3` under human-approved API budget.

## Out of Scope / Future Work

- Executing paid multi-trajectory (`N >= 3`, 30-round) live LLM runs and promoting `ts_rule_builder` into first-party SDK tooling ONLY if live results reach `ADOPT_TS_BUILDER` under ADR 0362 D5.
