# Plan 0334: P0-C — Pre-Registered 30-Round AI Iteration Benchmark Protocol & Harness

- **Spec:** [Spec 0334](../specs/0334-p0c-30-round-ai-iteration-benchmark-protocol-and-harness.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-27), approving Spec 0334 + Plan 0334, accepting [ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md), and authorizing M1–M4 implementation through verification and review-ready PR (M5 live LLM runs remain gated on human model/budget sign-off)

## Objective

Implement **P0-C** ([Spec 0334](../specs/0334-p0c-30-round-ai-iteration-benchmark-protocol-and-harness.md), [ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md)) in five ordered milestones: deliver deterministic shared-oracle adjudication, a 0-divergence Three.js parity twin, sealed 3/30-round task decks, and a self-tested mock-verified benchmark orchestrator (`M1–M4`) with **zero engine `src/` edits**, then gate live paired LLM trajectories (`M5`) on explicit human model/budget sign-off.

## Milestones / Task Breakdown

1. **M1 — Shared Oracle Round Adjudicator (`Spec R2`):**
   - Add `tests/csharp/TidefrontOracle/RoundAdjudicator.cs` and `tests/csharp/TidefrontOracle/ExternalBundleLoader.cs`, and wire additive `verify-round` mode in `tests/csharp/TidefrontOracle/Program.cs`.
   - Reuse existing `StaticPrecheck`, `WishEvaluators`, and `SemanticDiffEngine` to adjudicate both `--arm atlantis` and `--arm external` (`tidefront.external_bundle/1`) against immutable `v0001` baseline, `prev-state`, and `wave_retune | cross_domain | adversarial_trap | selective_rollback` predicates, emitting `tidefront.round_verdict/1`.
   - Add unit/negative checks for `verify-round` (external fault injection + valid candidates) in `TidefrontOracle` (`P0C-02`).

2. **M2 — Equivalent Three.js Parity Twin (`Spec R1`):**
   - Create isolated `benchmarks/p0c_tidefront/threejs_baseline/` (`package.json`, `package-lock.json` pinned exact `three`, `tsconfig.json`, `.gitignore` for `node_modules/` & `dist/`).
   - Implement clean modular `src/game/` (`level.ts`, `math_f32.ts`, `prng.ts`, `policies.ts`, `simulation.ts`, `scene_builder.ts`), `src/browser/main.ts` (WebGL entry + frame-timing collector), `data/waves.json`, `data/scene_layout.json`, `data/protection.json`, and trusted read-only `observer/export_bundle.ts`.
   - Prove `P0C-01`: **0 / 4500-tick exact divergence** against Atlantis's baseline `Tidefront` across all 4 policies (`OpenLoopReplay`, `NoOp`, `Weak`, `Standard`) via `TidefrontOracle verify-round`.

3. **M3 — Pre-Registered Sealed Task Decks & Human-Edit Injectors (`Spec R3`):**
   - Author `benchmarks/p0c_tidefront/tasks/calibration_3_rounds.json` and `official_30_rounds.json` (+ `.sha256`), stratified identically across `R1–10`, `R11–20`, `R21–30` (`4× wave_retune`, `3× cross_domain`, `2× adversarial_trap`, `1× selective_rollback` per block).
   - Implement deterministic R5 (mid-round), R12 (inter-round), and R20 (pre-R21) human-edit injectors for both Atlantis (`Atlantis.Experiment.Cli human-edit`) and Three.js (trusted human `git commit`) and verify `P0C-03` selective-rollback preservation.

4. **M4 — Paired Benchmark Orchestrator, Checkpoints & Mock 30-Round Dry Run (`Spec R4–R6`):**
   - Create `benchmarks/p0c_tidefront/harness/` (`orchestrator.py`, `arm_atlantis.py`, `arm_threejs.py`, `arm_atlantis_unrestricted.py`, `agent_adapter.py`, `metrics.py`, `checkpoints.py`, `self_test.py`).
   - Wire R10/R20/R30 checkpoints (`Atlantis.Experiment.Cli publish-active` + Tier B2 Windows Vulkan timing; Three.js build + headless browser WebGL timing with explicit `INCONCLUSIVE` fallback).
   - Run full zero-LLM self-test suite (`P0C-01`–`P0C-04`), including a deterministic scripted mock-agent 30-round paired dry run verifying `LateVerifiedCost`, `0`-success `FAILED / ∞` formatting, failure/rescue billing, and `benchmark_report.md` output.

5. **M5 — Live Paired LLM Benchmark Execution (Human Budget Gate — `Spec R5, R7`):**
   - **Explicit stop before spend:** Present `M1–M4` verification evidence and obtain human confirmation of exact model snapshot, decoding params, trajectory count (`N >= 3` recommended vs. `N = 1` exploratory), optional Arm C toggle, and API budget.
   - Execute 3-round calibration dry run, then frozen 30-round randomized paired trajectories (`AB / BA / AB`), publish sealed `trajectory_summary.json` + `benchmark_report.md`, and record P1 `Go / Inconclusive / No-Go` outcome in PR.

## Files / Modules Touched (expected)

- **Reviewing PR (Docs):** `docs/adr/0368-*.md`, `docs/specs/0334-*.md`, `docs/plans/0334-*.md`, plus `docs/specs/README.md` on PR branch.
- **Shared Oracle Extension:** `tests/csharp/TidefrontOracle/{Program.cs,ExternalBundleLoader.cs,RoundAdjudicator.cs,FaultInjectionTests.cs}`.
- **Isolated Three.js Parity Twin (new):** `benchmarks/p0c_tidefront/threejs_baseline/{package.json,package-lock.json,tsconfig.json,.gitignore,data/*,src/game/*,src/browser/*,observer/*}`.
- **Sealed Task Decks & Harness (new):** `benchmarks/p0c_tidefront/tasks/{calibration_3_rounds.json,official_30_rounds.json,official_30_rounds.json.sha256,schema.json}`, `benchmarks/p0c_tidefront/harness/{orchestrator.py,arm_atlantis.py,arm_threejs.py,arm_atlantis_unrestricted.py,agent_adapter.py,checkpoints.py,metrics.py,self_test.py}`, `benchmarks/p0c_tidefront/README.md`, `benchmarks/p0c_tidefront/.gitignore`.

> **Hard Scope Ceiling:** Zero edits to C++ `src/` (`core`..`tools`), `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `Atlantis.Experiment.*`, `Atlantis.Mcp`, `atlantis.remote/1`, CMake engine targets, or repo `NuGet.config`.

## Sequencing & Dependencies

`Joint Human Review (Spec 0334 + Plan 0334 + ADR 0368)` → `M1` → `M2 (P0C-01 parity)` → `M3 (P0C-03 human-edit/rollback)` → `M4 (P0C-02/P0C-04 mock dry run)` → `Human Model/Budget Gate` → `M5 (live paired trajectories)`.

## Verification Checklist

- [ ] `ctest -R "csharp: rules|tidefront-oracle-headless|experiment-workspace|mcp"` passes with zero regressions (`R2, R7`).
- [ ] `P0C-01`: Three.js baseline matches Atlantis baseline with **0 / 4500-tick exact divergence** across `OpenLoopReplay`, `NoOp`, `Weak`, and `Standard` (`R1, R6`).
- [ ] `P0C-02`: `TidefrontOracle verify-round --arm external` catches all injected Three.js faults (prefix, peak 7, `179t` breather, locked turret/anchor, extra node, wave-1 reward drift, no-op, sparse trace, harness tamper; `0` false greens) and passes valid candidates (`R2, R6`).
- [ ] `P0C-03`: Deterministic R5/R12/R20 human edits and selective rollback verified on both arms with human edits preserved byte-identically (`R3, R6`).
- [ ] `P0C-04`: Scripted mock-agent 30-round paired dry run passes end-to-end, generating `trajectory_summary.json` + `benchmark_report.md` (with `0`-success `FAILED / ∞` verified) and Windows `publish-active` (`VVL_HITS = 0`) checkpoint (`R4–R6`).
- [ ] `atlantis_runtime --gate --applies` reports `N/A` (`R7`).
- [ ] (`M5`, gated) Live paired trajectories sealed with task-deck SHA-256, raw numerators/denominators, and P1 Go/No-Go evaluation (`R5`).

## Rollback Plan

Delete `benchmarks/p0c_tidefront/` and revert the additive `verify-round` files in `tests/csharp/TidefrontOracle/`; zero engine libraries, runtime binaries, MCP tools, or existing `P0-A`/`P0-B` tests are affected.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md), with zero C++/engine/`Atlantis.Experiment.*`/NuGet changes, `P0C-01`–`P0C-04` and existing C# suites green for `M1–M4`, and explicit human budget sign-off before `M5`.
