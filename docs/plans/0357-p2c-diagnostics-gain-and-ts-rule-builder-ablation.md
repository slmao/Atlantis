# Plan 0357: P2-C — Live LLM Diagnostics Gain Validation & Lightweight TypeScript Rule Builder A/B Ablation

- **Spec:** [Spec 0357](../specs/0357-p2c-diagnostics-gain-and-ts-rule-builder-ablation.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-30) alongside Spec 0357 and ADR 0391, authorizing implementation through verification and review-ready PR

## Objective

Implement P2-C per [Spec 0357](../specs/0357-p2c-diagnostics-gain-and-ts-rule-builder-ablation.md) and [ADR 0391](../adr/0391-offline-ts-rule-builder-and-adr0362-d5-ablation-evidence-gate.md): offline pure-data lightweight TypeScript rule builder (`ts_rule_builder/`), controlled 3-arm adapters (`A0` baseline vs `A1` diagnostics/playtest vs `A2` TS rule builder), pre-registered ADR 0362 D5 gate evaluator & budget-capped live/mock ablation runner (`ablation.py`, `run_ablation.py`), and deterministic zero-LLM verification (`ablation_self_test.py`: `AB-01`–`AB-06`).

## Milestones / Task Breakdown

1. **M1 — Sandboxed Lightweight TypeScript Rule Builder (`R1`):**
   - Create `benchmarks/p0c_tidefront/ts_rule_builder/rule_builder.ts` (pure-data fluent `WaveScheduleBuilder`, `SceneEditBuilder`, `RulePatchBuilder` emitting canonical `tidefront.wave_patch/1` + `tidefront.scene_patch/1` JSON) and `compile_rule.ts` (strict static import/API guard + isolated subprocess execution + finite-number validation).
   - Add `benchmarks/p0c_tidefront/ts_rule_builder/tsconfig.json` reusing pinned `threejs_baseline/node_modules` TypeScript `5.8.2` (zero new npm packages).

2. **M2 — Controlled 3-Arm Ablation Adapters (`A0` / `A1` / `A2`) & Tool Schemas (`R2`):**
   - Add `benchmarks/p0c_tidefront/harness/arm_atlantis_ablation.py` defining `AtlantisDiagnosticsArm` (`Arm A1`, adding real `experiment_diagnose`, `experiment_playtest`, `experiment_auto_repair`) and `AtlantisTsRuleBuilderArm` (`Arm A2`, adding `experiment_compile_ts_rule` via `compile_rule.ts`).
   - Wire `atlantis_diagnostics` and `atlantis_ts_builder` cleanly into `agent_adapter.py` (OpenAI tool schemas + `--max-tokens` budget tracking + `tool_turns` accounting) and `orchestrator.py` (arm instantiation & turn metrics).

3. **M3 — Pre-Registered ADR 0362 D5 Gate Evaluator & Runner (`R3`):**
   - Add `benchmarks/p0c_tidefront/harness/ablation.py` implementing paired 1:1 `trajectoryId` inner joins, `A1 vs A0` / `A2 vs A1` / `A2 vs A0` deltas, exact 5-branch ADR 0362 D5 Go/No-Go gate, and Markdown + JSON ablation report rendering.
   - Add `benchmarks/p0c_tidefront/harness/run_ablation.py` CLI supporting `--adapter mock|live`, `--model`, `--max-tokens`, `--deck`, `--trajectories`, and `--arms`.

4. **M4 — Zero-LLM Deterministic Ablation Verification Suite (`AB-01`–`AB-06`) (`R4`):**
   - Add `benchmarks/p0c_tidefront/harness/ablation_self_test.py` verifying `AB-01`–`AB-06` in `< 15s` and update `benchmarks/p0c_tidefront/README.md` with exact mock & live ablation run commands.

5. **M5 — Full Verification, Docs Sync & Review-Ready PR (`R1–R4`):**
   - Execute full verification checklist below, confirm zero engine/C#/NuGet/`official_30_rounds.json` changes, update `docs/specs/README.md`, and open review-ready PR linking Spec 0357, Plan 0357, and ADR 0391.

## Files / Modules Touched (expected)

- **New:**
  - `docs/specs/0357-p2c-diagnostics-gain-and-ts-rule-builder-ablation.md`
  - `docs/plans/0357-p2c-diagnostics-gain-and-ts-rule-builder-ablation.md`
  - `docs/adr/0391-offline-ts-rule-builder-and-adr0362-d5-ablation-evidence-gate.md`
  - `benchmarks/p0c_tidefront/ts_rule_builder/tsconfig.json`
  - `benchmarks/p0c_tidefront/ts_rule_builder/rule_builder.ts`
  - `benchmarks/p0c_tidefront/ts_rule_builder/compile_rule.ts`
  - `benchmarks/p0c_tidefront/harness/arm_atlantis_ablation.py`
  - `benchmarks/p0c_tidefront/harness/ablation.py`
  - `benchmarks/p0c_tidefront/harness/run_ablation.py`
  - `benchmarks/p0c_tidefront/harness/ablation_self_test.py`
- **Modified:**
  - `docs/specs/README.md`
  - `benchmarks/p0c_tidefront/README.md`
  - `benchmarks/p0c_tidefront/harness/agent_adapter.py`
  - `benchmarks/p0c_tidefront/harness/orchestrator.py`

## Sequencing & Dependencies

`M1` (TS rule builder + safety guard) → `M2` (`A1`/`A2` arm adapters + tool loop hooks) → `M3` (D5 gate evaluator + ablation runner) → `M4` (`AB-01`–`AB-06` self-tests + README) → `M5` (full verification & PR).

## Verification Checklist

- [x] TypeScript typecheck: `tsc --noEmit` on `benchmarks/p0c_tidefront/ts_rule_builder/tsconfig.json` and `threejs_baseline` pass with 0 errors.
- [x] Ablation self-test: `python benchmarks/p0c_tidefront/harness/ablation_self_test.py` passes `AB-01`–`AB-06` in `< 15s` (`12.94s`).
- [x] P0-C regression: `python benchmarks/p0c_tidefront/harness/self_test.py --fast-ci` passes 100% (`P0C-01`–`P0C-04`) with `official_30_rounds.json` SHA-256 unchanged (`372e58b30f34`).
- [x] Governance & scope isolation: `tests/csharp/check_csharp_rules.cmake` (54 project files, 216 pure-managed files), `cmake/check_editor_app_packages.cmake` (Editor + MCP), and `atlantis_runtime --gate --applies` (`{"applies":false,"matched":[]}`) pass 100%; zero C++, shader, `src/csharp/`, `cmake/`, NuGet, or `package-lock.json` changes.
- [x] Docs hygiene: `git diff --check` and relative Markdown link check pass with 0 broken links.

## Rollback Plan

Revert the PR cleanly; all ablation adapters, TS rule builder files, and evaluators live strictly under `benchmarks/p0c_tidefront/` with zero impact on engine runtime, C# SDK, MCP, or Editor binaries.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: zero native C++, C# SDK, shader, `cmake/`, or render-graph changes, so native builds, VVL, image-regression goldens, and performance gate are N/A (verified by `--gate --applies`).
