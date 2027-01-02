# ADR 0411: Prototype Bridge Gate Soundness, Asset-Only Cache Isolation & Resident Soak Contract

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** slmao
- **Related Spec:** [Spec 0384](../specs/0384-prototype-bridge-p0-p3-audit-hardening.md)
- **Amends:** [ADR 0403](0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md), [ADR 0406](0406-harbor-rush-workload-telemetry-and-generic-actor-rendering.md), [ADR 0408](0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md), [ADR 0409](0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md)

## Context

An independent audit of `main @ 572527c8` identified 15 concrete soundness gaps (`B1–B5`, `M1–M8`, `m1–m2`): candidate-controlled P2 verify scopes, disconnected `O1` runtime toggles, warm caches reverting edited `GameLogic` C#, P3 closed-loop treating process/publish crashes as rejections, summary-only verdict recomputation, restart-only soak masking in-process leaks, unbound touch zones, and cross-runtime clock/overflow/overlap defects.

## Decision

- **D1 — Immutable N0-Derived Verify Matrix & Asset-Only Cache Isolation:** `OptimizationPipeline.Verify` must construct its mandatory checklist (IR, all schedules/workloads, inputStreams, policies, `runtimeData`) exclusively from `N0` and the frozen prototype manifest, failing closed on zero coverage or missing items. `CreateEngine` reads `optimization_state.json` (`o1OptimizedKernel`) so `N0` and `N1` execute their actual configured kernels. The optimization cache stores only transformed `assets/` + `gameplay/optimization/` + `atlantis.project.json`, always copying fresh `src/` from input.
- **D2 — Raw-Artifact Verdict Recompute, Infra-Error Separation & Single-Process Resident Soak:** `run_p3_campaign.py` separates infrastructure/process failures from metric rejections, enforces `vvlLoadedConfirmed`, non-null secondary metrics, per-group joint `(P95 && P99)` and `>= 4/5` threshold compliance, rebuilds `--recompute-dir` strictly from raw disk files, runs a single resident process (`--soak-cycles` / `--soak-seconds`) for soak drift, and rejects non-positive/duplicate visual or soak samples.
- **D3 — Cross-Runtime Shared Int32 Bounds, Pause-Safe Clock & Non-Overlapping 1K Telemetry:** Both TS and C# validate scaled actor HP/reward within shared `Int32` bounds (`[BIR_OVERFLOW]`), browser loops freeze accumulators while paused and retain sub-tick remainders, offline telemetry reports `null` for GPU fields, and `HR-1K` geometry prevents same-lane hull intersection.

## Consequences

- **Positive:** Eliminates all 5 false-positive promotion paths and aligns automated gates with genuine gameplay, visual, memory, and cross-runtime invariants without touching C++ or engine ABI.
- **Trade-offs:** Slightly stricter `OptimizationPipeline.Verify` runtime (evaluates all declared workloads/inputStreams) and regenerated `HarborRush` `HR-1K` golden traces due to hull/spacing adjustment.

## Alternatives Considered

- *Keeping full-project warm cache with expanded hash only:* rejected as primary mechanism because caching untransformed `src/` duplicates risk; caching transformed asset outputs and copying live `src/` is structurally immune to source reversion.
- *Keeping restart-only soak as sole stability proof:* rejected because per-cycle process exits clear in-process leaks and pool growth.
