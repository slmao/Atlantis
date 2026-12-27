# ADR 0368: P0-C Paired 30-Round AI Iteration Benchmark, Three.js Parity Twin & Shared Oracle Protocol

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** Approved by human reviewer (slmao, 2026-12-27) alongside Spec 0334 and Plan 0334
- **Related Spec:** [Spec 0334](../specs/0334-p0c-30-round-ai-iteration-benchmark-protocol-and-harness.md)
- **Related Plan:** [Plan 0334](../plans/0334-p0c-30-round-ai-iteration-benchmark-protocol-and-harness.md)
- **Extends:** [ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md), [ADR 0365](0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md)

## Context

`P0-A` ([Spec 0328](../specs/0328-p0a-tidefront-verification-oracle-and-fault-injection.md)) proved the verification oracle resists adversarial bypasses, and `P0-B` ([Spec 0331](../specs/0331-p0b-offline-snapshot-workspace-patches-and-delivery.md)) delivered the offline immutable snapshot workspace and restricted CLI/MCP patch surface. Before committing to P1 investments (Three.js `WebExporter`, auto-projected Editor panels, or TS declarative builders per [ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D5), `P0-C` must test whether Atlantis's controlled architecture actually reduces late-stage verified AI iteration cost versus an equivalent-baseline Three.js codebase across 30 continuous rounds — without introducing Web/Node into Atlantis's engine build or suffering strawman-baseline, dual-oracle, or cherry-picked-trajectory bias.

## Decision

### D1 — Isolated Benchmark Directory & Pinned Three.js Parity Twin (`benchmarks/p0c_tidefront/`)
- Place the benchmark orchestrator, sealed task decks, and Three.js comparator strictly under `benchmarks/p0c_tidefront/`, outside CMake engine targets, `src/`, `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `atlantis.remote/1`, and repo `NuGet.config`.
- Pin an exact `three` version via `package-lock.json` (gitignoring `node_modules/`). Node/Three.js is benchmark-only tooling, never an engine runtime/build dependency and never a Phase 1 Web platform target.
- **Anti-strawman parity gate:** Before Round 1, the Three.js baseline must be cleanly structured TypeScript/JSON with normal local engineering tooling (`tsc`, tests, `git`), emit exact `tidefront.semantic_trace/1` JSONL, and achieve **0 / 4500-tick divergence** (`SemanticDiffEngine.FindFirstExactDivergence == null`) against Atlantis's baseline `Tidefront` across open-loop replay and all three closed-loop policies.

### D2 — Single Shared Independent Oracle (`TidefrontOracle verify-round`)
- Extend `tests/csharp/TidefrontOracle/` with one additive CLI mode (`verify-round --arm <atlantis|external>`) sharing one compiled C# adjudication pipeline (`StaticPrecheck` rules, `WishEvaluators`, `SemanticDiffEngine`, and `RoundPredicateEvaluator`) across all arms.
- Both Atlantis snapshots and Three.js candidates (executed inside a trusted, read-only harness observer outside agent write scope) are adjudicated against the same sealed `baseline.protection.json`, immutable Round-0 baseline, round-entry state, and task predicates — eliminating dual-oracle drift and agent self-reporting.

### D3 — Pre-Registered Paired Protocol, Statistical Discipline & P1 Go/No-Go Gate
- **Continuous state & full cost accounting:** Accepted state carries forward continuously from Round 1 to Round 30 without silent resets. Failed/timed-out rounds retain last accepted state (scoring `0` verified successes while billing all elapsed time/tokens) or invoke a logged, cost-billed human rescue.
- **Experimental unit:** One complete 30-round paired trajectory is one sample (`N >= 3` paired trajectories in randomized arm order `AB / BA / AB` for directional P1 decisions; `N < 3` is labeled exploratory; 30 sequential rounds are never treated as 30 i.i.d. trials).
- **Primary endpoint (per trajectory):** `LateVerifiedCost = (Total Delivery Wall-Clock Time in R21–30 incl. retries, failures, waits & rescues) / (Independently Verified Successful Tasks in R21–30)` (`0` successes = `FAILED / ∞`, never dropped).
- **Optional 3rd attribution arm:** Support an optional `Atlantis Unrestricted File-Edit` arm on the same Atlantis project and shared oracle to isolate structured P0-B patch gains from engine/language differences.
- **Pre-registered P1 Go gate:** Atlantis structured arm achieves `>= 25%` lower median `LateVerifiedCost` across `N >= 3` paired trajectories, verified completion rate `>= Three.js - 5 pp` and `>= 80%`, `0` confirmed landed protected-state regressions, and `100%` R10/R20/R30 relocated Windows `publish-active` (`VVL = 0`) pass rate.

## Consequences

### Positive
- Prevents strawman baselines, dual-oracle drift, cherry-picked prompts, and pseudo-replicated round statistics.
- Zero edits to native C++, `Atlantis.Engine`, `Atlantis.Experiment.*`, `Atlantis.Mcp`, `atlantis.remote/1`, or repo `NuGet.config`.
- Separates zero-cost deterministic harness verification (`M1–M4`) from explicit human-budgeted live LLM execution (`M5`).

### Negative / Trade-offs
- Maintaining bit-exact float32 (`Math.fround`) simulation parity between C# and TypeScript requires a dedicated parity test gate whenever `Tidefront` baseline rules change.
- Browser WebGL timing on Three.js uses a different measurement stack from Vulkan GPU timestamps and must be reported in a separate methodology column rather than directly equated.

## Alternatives Considered

- **Separate JS/TS oracle for Three.js arm:** Rejected — risks silent rule divergence and weakens comparative validity.
- **Evaluate only single-turn isolated prompts instead of continuous 30-round trajectories:** Rejected — misses cumulative drift, stale-base collisions with human edits, and late-stage regression debt.
- **Equate headless browser frame time to Windows Vulkan GPU P95:** Rejected — violates [ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D4 evidence discipline.
