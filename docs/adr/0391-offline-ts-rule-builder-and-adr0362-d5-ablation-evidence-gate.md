# ADR 0391: Offline Pure-Data TypeScript Rule Builder & Pre-Registered ADR 0362 D5 Ablation Evidence Gate

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-30) alongside Spec 0357 and Plan 0357
- **Related Spec:** [Spec 0357](../specs/0357-p2c-diagnostics-gain-and-ts-rule-builder-ablation.md)

## Context

[ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D5 deferred any lightweight TypeScript rule builder until a controlled A/B ablation proves net cost reduction per verified task with zero quality regression. After shipping P1-C (`diagnose`) and P2-A (`playtest` + `auto-repair`), Phase 02 Stage 3 (P2-C) needs a rigorous, reproducible 3-arm harness (`Arm A0` baseline vs `Arm A1` diagnostics/playtest vs `Arm A2` TS rule builder) that evaluates real cost/quality deltas without prematurely pulling a JS/TS runtime into Atlantis's engine or C# authoring assemblies.

## Decision

### D1 — Keep TS Rule Builder Strictly Offline Inside `benchmarks/p0c_tidefront/ts_rule_builder/`
- Implement the lightweight fluent TypeScript rule builder exclusively under `benchmarks/p0c_tidefront/ts_rule_builder/` using existing pinned Node.js (`--experimental-strip-types`) and `typescript 5.8.2` from `threejs_baseline` (zero new npm/NuGet packages, zero `src/csharp/` or C++ dependencies).
- Enforce a static safety pre-check (`compile_rule.ts`) rejecting non-allowlisted imports (`node:fs`, `child_process`, `node:net`, etc.) and dynamic code execution (`eval`, `Function`, `process`, `fetch`), executing in an isolated subprocess emitting only canonical pure-data `tidefront.wave_patch/1` + `tidefront.scene_patch/1` JSON.
- Every compiled patch MUST still pass through `Atlantis.Experiment.Cli` (`ExperimentWorkspace` single-validator locks) and `TidefrontOracle verify-round` — the TS layer holds zero write or bypass authority.

### D2 — Controlled 3-Arm Subclass Architecture (`A0` / `A1` / `A2`)
- Keep `Arm A0` (`atlantis_structured`) unchanged to preserve historical P0-C baseline comparability.
- Implement `Arm A1` (`atlantis_diagnostics`) and `Arm A2` (`atlantis_ts_builder`) as subclasses of `AtlantisStructuredArm` sharing the exact same blind task payload, human-edit injection schedule, snapshot lifecycle, and shared oracle adjudication.

### D3 — Enforceable Pre-Registered D5 Evidence Gate & Live Budget Guard
- Adjudicate paired 1:1 `trajectoryId` results (`A1 vs A0`, `A2 vs A1`, `A2 vs A0`) strictly on full-trajectory `Σ totalDeliveryWallSeconds / totalVerifiedSuccesses` (all rounds incl. failed attempts; `0` successes = `∞`, matching the token denominator; late-block cost reported separately with zero implicit fallback) with verdicts: `DRY_RUN_ONLY` (any mock/non-official run), `NO_GO_QUALITY_REGRESSION` (any landed protected regression or completion drop), `INCONCLUSIVE_BUDGET_EXHAUSTED` (hard token cap hit mid-run), `INELIGIBLE_SAMPLE` (missing manifest provenance, duplicate/unpaired trajectories, or incomplete 30-round `R01..R30` sets), `INCONCLUSIVE_EXPLORATORY` (live `N < 3`), `ADOPT_DIAGNOSTICS` / `ADOPT_TS_BUILDER` (live `N >= 3`, 0 protected regressions, non-regressing completion, `>= 15%` net full-trajectory wall-time or token reduction per verified task with non-negative wall-time gain), or `DEFER_NO_NET_GAIN`.
- Require explicit non-mock `--adapter live --model <id>` + `OPENAI_API_KEY` + positive `--max-tokens` cap for paid LLM runs, print a pre-flight eligibility/budget banner before the first request, reserve estimated prompt+tools input tokens and cap per-request output `max_tokens` before every HTTP POST, and halt the entire run cleanly on budget exhaustion; automated CI runs strictly zero-LLM deterministic verification (`ablation_self_test.py`).

## Consequences

- **Positive:** Fulfils ADR 0362 D5 scientifically with zero speculative runtime complexity, zero new packages, and full readiness for immediate human-budgeted live LLM execution.
- **Negative / Trade-offs:** Live LLM adoption proof requires a separate human-budgeted execution pass (`run_ablation.py --adapter live`); mock runs intentionally cap at `DRY_RUN_ONLY`.
- **Neutral:** Existing P0-C `official_30_rounds.json` seal, `self_test.py --fast-ci`, C# SDK, MCP, and Avalonia Editor remain completely untouched.

## Alternatives Considered

- **Embed TS compilation inside `Atlantis.Experiment.Authoring` or MCP now:** Rejected — violates ADR 0362 D2/D5 by locking in JS/Node dependencies before live A/B proof.
- **Evaluate TS rules via in-process `node:vm`:** Rejected — weaker isolation than static allow-list + short-lived subprocess emitting pure JSON.
