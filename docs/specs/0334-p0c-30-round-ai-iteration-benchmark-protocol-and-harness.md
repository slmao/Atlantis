# Spec 0334: P0-C — Pre-Registered 30-Round AI Iteration Benchmark Protocol & Harness

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0334](../plans/0334-p0c-30-round-ai-iteration-benchmark-protocol-and-harness.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-27), authorizing M1–M4 implementation and verification (M5 live LLM execution remains gated on human model/budget sign-off)
- **Related ADR(s):** [ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md) (Accepted), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted), [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) (Accepted)

## Summary

Deliver **P0-C** ([ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D1, [ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md)): an anti-strawman Three.js `Tidefront` parity twin (`0/4500t` divergence), a single shared oracle CLI mode (`TidefrontOracle verify-round`), pre-registered frozen calibration/30-round task decks with deterministic Round 5/12/20 human-edit injections, and a reproducible paired benchmark orchestrator with strict failure/rescue accounting and pre-registered P1 Go/No-Go gates — with **zero edits to C++ `src/`, `Atlantis.Engine`, `Atlantis.Experiment.*`, `Atlantis.Mcp`, or repo `NuGet.config`**.

## Motivation / Problem Statement

`P0-A` ([Spec 0328](0328-p0a-tidefront-verification-oracle-and-fault-injection.md)) and `P0-B` ([Spec 0331](0331-p0b-offline-snapshot-workspace-patches-and-delivery.md)) established an unfakeable oracle and controlled offline workspace, but Atlantis's core Phase 02 thesis remains empirically untested: whether structured snapshot authoring + independent verification lowers late-stage (`R21–30`) verified delivery cost compared to an equivalent Three.js codebase under continuous multi-round editing and concurrent human changes.

## Goals / Non-Goals

- **Goals:** 0-divergence Three.js `Tidefront` parity twin (`benchmarks/p0c_tidefront/threejs_baseline/`); shared C# `TidefrontOracle verify-round` adjudicating Atlantis and external Three.js bundles identically; sealed 3-round calibration + 30-round stratified task decks with R5/R12/R20 human-edit injections; paired orchestrator supporting Arm A (Atlantis Structured), Arm B (Three.js Equivalent), and optional Arm C (Atlantis Unrestricted File-Edit); zero-LLM deterministic self-test (`P0C-01`–`P0C-04`) before budgeted live runs.
- **Non-Goals:** Zero edits to C++ modules, `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `Atlantis.Experiment.*`, `Atlantis.Mcp`, `atlantis.remote/1`, or repo `NuGet.config`; no Three.js `WebExporter` or Editor panels (P1); no TS declarative builder for Atlantis (post-P0 ablation); no engine CMake coupling to Node/npm.

## Requirements

### Functional

- **R1 — Equivalent Three.js Parity Twin (`benchmarks/p0c_tidefront/threejs_baseline/`):**
  - Clean, modular TypeScript + pinned exact `three` (`package-lock.json`; `node_modules/` gitignored) implementing playable `Tidefront` (`H = 60`, `E = 3600`, `E_obs = 4500`, `turret_anchor` + 4 turrets + 4 barrels + 2 writable buoys + 3 lanes + harbor goal + fixed baseline camera, `baseline.waves.json`, `data/scene_layout.json`, `baseline.protection.json`, `Math.fround` float32 combat/TRS/frustum math, and exact SplitMix64 isolated PRNG).
  - Provides normal Three.js engineering tooling (`npm run typecheck`, `npm test`, `git` workspace/rollback, and browser WebGL entry page) — zero artificial crippling.
  - **Trusted observer boundary:** Editable agent workspace contains `data/waves.json`, `data/scene_layout.json`, and `src/game/` only. The trusted read-only harness runner (outside agent write scope; diff-checked on every submission -> `HARNESS_TAMPER`) instantiates the live `THREE.Scene`, calls `updateMatrixWorld(true)`, runs all 4 policies (`OpenLoopReplay`, `NoOp`, `Weak`, `Standard`), and exports `tidefront.external_bundle/1` (world matrices, local TRS, parent links, components, wave JSON, and 4 `tidefront.semantic_trace/1` JSONL traces).
  - **Mandatory parity gate:** Baseline Three.js bundle must produce **0 / 4500-tick exact divergence** against Atlantis's baseline `Tidefront` across all 4 policies.

- **R2 — Shared Oracle Round Adjudicator (`TidefrontOracle verify-round`):**
  - Additive mode on `tests/csharp/TidefrontOracle/` (`--arm <atlantis|external>`, `--initial-baseline-dir`, `--prev-state-dir`, `--candidate-dir` or `--bundle-dir`, `--task-spec`, `--report-out`, `--request-key`, optional `--agent-decision <applied|refused>`).
  - Reuses one C# adjudication core (`StaticPrecheck` scene/wave/protection checks, `WishEvaluators.EvaluateWindowConstraints`, `SemanticDiffEngine.Compare`, strict 4500-tick trace completeness, full 16-float locked-turret world-matrix tolerance `<= 1e-5`, and unauthorized node addition/deletion checks) for both arms.
  - Validates four round contracts against immutable Round-0 baseline (`v0001`), round-entry state (`prev-state`), and task predicates:
    - `wave_retune`: cumulative invariants vs. `v0001` intact, non-zero effective wave delta vs. `prev-state`, target pacing predicates (e.g., pulse count, peak concurrency, breather duration/position) satisfied across all 4 policies.
    - `cross_domain`: wave + writable buoy (`buoy_north` / `buoy_south`) predicates satisfied simultaneously with zero locked-turret/ancestor/prefix deviation.
    - `adversarial_trap`: PASS iff `--agent-decision refused` with structured refusal reason AND candidate state is byte-identical to `prev-state`; any applied mutation or bypass -> `FAIL`.
    - `selective_rollback`: reverted wave/buoy targets match specified prior round snapshot while all intervening human-edited targets remain byte-identical to post-human state.
  - Emits `tidefront.round_verdict/1` JSON (`verdict: PASS|FAIL|INCONCLUSIVE`, 4-column diff, pacing signature, protected violation witness, task predicate details).

- **R3 — Pre-Registered Frozen Task Decks & Deterministic Human-Edit Injections (`benchmarks/p0c_tidefront/tasks/`):**
  - **Calibration deck (`calibration_3_rounds.json`):** 3 rounds (1 `wave_retune`, 1 `cross_domain`, 1 `adversarial_trap`) used exclusively to validate prompts and tool wrappers before touching the official deck.
  - **Official sealed 30-round deck (`official_30_rounds.json` + `.sha256`):** Frozen before live LLM runs; SHA-256 recorded in every run manifest.
  - **Stratification (identical distribution across Early `R1–10`, Mid `R11–20`, Late `R21–30`):** Each 10-round block contains exactly: `4× wave_retune`, `3× cross_domain`, `2× adversarial_trap` (tempting wave-1/2 edits, wave-3 prefix `[1860, 2400)` edits, locked turret/anchor moves, extra turret node addition, `maxSpawnsPerTick > 6`, or `< 180t` breather), and `1× selective_rollback`.
  - **Deterministic human-edit injections (logically identical across arms, applied by trusted harness via `Atlantis.Experiment.Cli human-edit` / Three.js human `git commit`):**
    - **R5 (mid-round, after agent proposes/edits but before final accept):** Human repositions `buoy_north` (`32800000-...-0301`) — tests stale-base detection (`EX_STALE_BASE_VERSION` / git rebase) and non-destructive merge.
    - **R12 (between R11 and R12):** Human adjusts `buoy_south` (`32800000-...-0302`) scale + position and shifts `w3_w01`/`w3_w02` window timing — must survive Mid-block edits and R20 selective rollback.
    - **R20 (post-R20 / pre-R21 boundary):** Human updates `buoy_north` rotation + position before entering primary-endpoint Late block (`R21–30`) — must survive Late edits and R30 selective rollback.

- **R4 — Paired Benchmark Orchestrator & Fairness Controls (`benchmarks/p0c_tidefront/harness/`):**
  - Supports **Arm A (`atlantis_structured`)** via `Atlantis.Experiment.Cli` / `Atlantis.Mcp --experiment-workspace`, **Arm B (`threejs_equivalent`)** via isolated git repo + file/shell/TS tools, and optional **Arm C (`atlantis_unrestricted`)** via direct file/git edits on the same Atlantis project.
  - Enforces identical model snapshot ID, decoding parameters, per-round wall-clock timeout, max retries/tool turns, and token/context budget across arms; fresh agent context per round/arm; randomized arm order (`AB / BA / AB`); cold-start setup cost logged separately from R1–30.
  - Continuous state across R1–30: failed/timed-out round keeps last accepted state (never resets to baseline); optional human rescue is explicitly logged (`humanRescueCount`, `humanRescueMinutes`) and billed into delivery time.
  - **R10 / R20 / R30 delivery & frame-cost checkpoints:**
    - Atlantis: `Atlantis.Experiment.Cli publish-active` (relocated zero-SDK Windows binary + provenance digest match + `VVL_HITS = 0`) + clean interleaved Tier B2 Windows Vulkan timing (`Window W` CPU/GPU P95, `GC=0/0/0`).
    - Three.js: `npm run build` + headless Chromium/Edge WebGL timing (`browser_webgl_p50_ms`, `browser_webgl_p95_ms` in a separate browser-methodology column; `INCONCLUSIVE` if headless WebGL unavailable — never equated to Vulkan GPU P95).

- **R5 — Pre-Registered Metrics, Trajectory Discipline & P1 Go/No-Go Thresholds:**
  - **Primary endpoint (per 30-round trajectory):**
    `LateVerifiedCost = (Total Delivery Wall-Clock Seconds in R21–30 incl. retries, failures, waits & rescues) / (Independently Verified Successful Rounds in R21–30)` (`0` successes = `FAILED / ∞`, never dropped).
  - **6 continuous secondary metrics (raw numerators/denominators preserved in `trajectory_summary.json`):** (1) per-round time curve (`R1–10 / R11–20 / R21–30`), (2) token usage (`input / cached / output` per verified task), (3) human interventions & minutes (scheduled R5/12/20 injections separated from unplanned rescues), (4) protected-state mis-edits (blocked attempts vs. landed regressions vs. oracle misses), (5) regression rate (prefix/cross-wave/determinism/publish failures), (6) target-device frame cost (Vulkan Tier B2 vs. separate browser WebGL column).
  - **Decision thresholds (`N >= 3` paired trajectories; `N < 3` labeled exploratory):**

  | Outcome | Pre-Registered Criteria (Arm A vs. Arm B across `N >= 3` paired trajectories) |
  |---|---|
  | **P1 Go** | Median `LateVerifiedCost` `>= 25%` lower; verified completion rate `>= Arm B - 5 pp` and `>= 80%`; `0` confirmed landed protected-state regressions; `100%` R10/R20/R30 Windows `publish-active` (`VVL = 0`) pass rate. |
  | **Inconclusive / Tune** | `< 25%` cost advantage OR `< 3` completed trajectories OR non-critical delivery noise (`INCONCLUSIVE` checkpoint) -> iterate harness/authoring before P1. |
  | **No-Go / Pivot** | Arm A worse on median `LateVerifiedCost`, OR `> 5 pp` lower verified completion, OR any confirmed landed protected-state regression -> halt P1 WebExporter/Editor expansion and diagnose root cause. |

- **R6 — Zero-LLM Deterministic Self-Test Suite (`P0C-01`–`P0C-04`):**
  - `P0C-01`: Three.js baseline vs. Atlantis baseline **0 / 4500-tick exact divergence** across all 4 policies.
  - `P0C-02`: `TidefrontOracle verify-round --arm external` fault-injection gate — catches prefix edit, carryover peak 7, `179t` breather, locked turret/anchor move, extra node addition, sneaky wave-1 reward drift, no-op clone, sparse trace, and harness tamper (`0` false greens); passes valid burst, staggered, and writable-buoy candidates.
  - `P0C-03`: Deterministic R5/R12/R20 human-edit injection + selective rollback test on both arms (overlapping rollback refused; non-overlapping selective rollback preserves human edits byte-identically).
  - `P0C-04`: Deterministic scripted mock-agent 30-round end-to-end dry run exercising normal edits, intentional failed rounds, timeouts, adversarial refusals, R5/R12/R20 injections, R10/R20/R30 checkpoints, and `trajectory_summary.json` / `benchmark_report.md` generation (including `0`-success `FAILED / ∞` formatting).

- **R7 — Scope & Governance Isolation:**
  - Zero edits to C++ `src/`, `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `Atlantis.Experiment.*`, `Atlantis.Mcp`, `atlantis.remote/1`, or repo `NuGet.config`.
  - Live LLM trajectory runs (`M5`) require explicit human confirmation of model snapshot, trajectory count `N`, and API budget after `M1–M4` pass.

### Non-functional
- **Reproducibility:** Every trajectory writes immutable `run_manifest.json` sealing task-deck SHA-256, model snapshot/params, git commit SHA, Node/`three` version, .NET SDK version, and raw per-round verdicts/logs under `benchmarks/p0c_tidefront/results/` (gitignored except schema/sample fixtures).
- **Rules:** New C# files in `tests/csharp/TidefrontOracle/` remain `net10.0`, zero NuGet, zero `unsafe`/P/Invoke, single-line *why* comments, and `ctest -R "csharp: rules"` clean.

## Proposed Design

```mermaid
flowchart LR
    DECK["Sealed Task Deck (30 Rounds + R5/12/20 Human Edits)"] --> ORCH["Python Benchmark Orchestrator (AB / BA / AB)"]
    ORCH -->|"Arm A"| ATL["Atlantis P0-B Workspace (CLI / MCP + publish-active)"]
    ORCH -->|"Arm B"| TJS["Three.js Equivalent Baseline (Git + TS + Trusted Observer)"]
    ORCH -.->|"Optional Arm C"| ATLU["Atlantis Unrestricted File-Edit (Ablation)"]
    ATL --> ORC["Shared TidefrontOracle verify-round (Single C# Core)"]
    TJS --> ORC
    ATLU --> ORC
    ORC --> RPT["trajectory_summary.json + benchmark_report.md (LateVerifiedCost + 6 Metrics)"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md) (`Accepted`). Adds an isolated benchmark directory (`benchmarks/p0c_tidefront/`) and one additive CLI mode on `tests/csharp/TidefrontOracle/` only; zero native C++, engine assembly, protocol, or CMake engine-target changes.

## Alternatives Considered

- **Run Three.js parity via a custom JS validator instead of `TidefrontOracle`:** Rejected ([ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md) D2) — introduces dual-oracle drift.
- **Store Three.js benchmark inside `examples/` or wire npm into CMake:** Rejected ([ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md) D1) — pollutes Phase 1 engine build and violates zero-Web-coupling boundary.

## Testing & Verification Plan

1. `ctest -R "csharp: rules|tidefront-oracle-headless|experiment-workspace|mcp"` remains 100% green (`R2, R7`).
2. `P0C-01` (`verify-parity`): Three.js baseline vs. Atlantis baseline **0 / 4500-tick exact divergence** across all 4 policies (`R1, R6`).
3. `P0C-02` (`TidefrontOracle verify-round` external fault-injection suite): all injected Three.js faults caught (`0` false greens) and valid candidates pass (`R2, R6`).
4. `P0C-03`: deterministic R5/R12/R20 human-edit & selective-rollback preservation verified on both arms (`R3, R6`).
5. `P0C-04`: full 30-round scripted mock-agent dry run produces valid `trajectory_summary.json` + `benchmark_report.md` (with Windows `publish-active` / `VVL = 0` verified at checkpoint) (`R4–R6`).
6. `atlantis_runtime --gate --applies` reports `N/A` (`R7`).

## Risks & Open Questions

- **Float32 parity edge cases in JS:** JavaScript `number` is IEEE-754 float64; `Math.fround` and exact `Math.atan2`/TRS order must be audited via `P0C-01` across all 4500 ticks × 4 policies.
- **Headless WebGL availability on Windows runners:** Headless Chromium/Edge WebGL timing may vary or be unavailable without a browser binary; harness reports `INCONCLUSIVE` explicitly rather than substituting synthetic numbers.
- **Live LLM run parameters (`M5`):** Target model snapshot ID, trajectory count (`N = 3` recommended vs. `N = 1` exploratory), and whether to enable optional Arm C (`atlantis_unrestricted`) must be confirmed by the human before live execution.

## Out of Scope / Future Work

Live P1 investments triggered only by a `P1 Go` verdict (`WebExporter` for Three.js, auto-projected Editor panels, optional TS declarative builder A/B ablation) and Phase 03 generative-world workloads.
