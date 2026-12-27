# Plan 0328: P0-A — `Tidefront` Vertical Slice, Verification Oracle & Fault-Injection Gate

- **Spec:** [Spec 0328](../specs/0328-p0a-tidefront-verification-oracle-and-fault-injection.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-27), approving Spec 0328 + Plan 0328, accepting [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md), and authorizing implementation through verification and review-ready PR

## Objective

Implement **P0-A** ([Spec 0328](../specs/0328-p0a-tidefront-verification-oracle-and-fault-injection.md), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md)) with **zero `src/` edits**: deliver the public-SDK `Tidefront` sample, the independent `TidefrontOracle` verification harness (`Static / A / B1 / B2` + 4-column diff + `FI-01`–`FI-10`), and relocated zero-SDK Windows `publish` delivery verification.

## Milestones / Task Breakdown

1. **M1 — `Tidefront` Public-SDK Sample (`Spec R1, R5`):**
   - Scaffold `examples/csharp/Tidefront/` (mirroring `TimedRacing`) with 4 locked turrets, ≥ 2 writable neighbor buoys/obstacles, 3 lanes, fixed camera, and `baseline.protection.json`.
   - Implement integer-tick (`H = 60`) strict `tidefront.waves/1` loader, domain-isolated PRNG combat loop, startup `tidefront.provenance/1`, and `tidefront.semantic_trace/1`.
   - Author `baseline`, `candidate_burst`, `candidate_staggered`, writable-buoy variant, open-loop replay, and deterministic closed-loop policies (`no_op`, `weak_policy`, `standard_policy`).
2. **M2 — Verification Oracle: Static Pre-check, Tier A & 4-Column Diff (`Spec R2, R3, R4, R5`):**
   - Build `tests/csharp/TidefrontOracle/` (`net10.0`, zero NuGet, zero `unsafe`/P/Invoke): `tidefront.experiment_manifest/1` sealer, canonical/protection/diff/feasibility static pre-check, Tier A `ReplayRunner` evaluator (init preconditions + R2 table + open/closed-loop split), and sequential 4-column diff engine (`PASS / FAIL / INCONCLUSIVE`).
3. **M3 — 10-Case Fault-Injection Suite (`Spec R7`):**
   - Implement automated `FI-01`–`FI-10` fixtures, exact tick boundary tests (`3H - 1`, `3H`, `3H + 1`, `E - 20H`, `E`), and positive neighbor-buoy edit verification.
4. **M4 — Tier B1 Live Parity, Tier B2 Clean Timing & Relocated Publish Proof (`Spec R4, R6`):**
   - Add live Windows `GameHost` parity + provenance match + non-timed capture separation (Tier B1), clean interleaved CPU/GPU/GC timing for `W`/tail/whole (Tier B2), and relocated zero-SDK `atlantis_project publish --target windows` proof including closure audit and `FI-07` negative test.
5. **M5 — CTest Wiring & Final Verification (`Spec Testing & Verification Plan`):**
   - Wire `Tidefront/src/GameLogic` and `TidefrontOracle` into `tests/csharp/CMakeLists.txt` (`csharp: rules`, `tidefront-oracle-headless`, `tidefront-oracle-live`) and run the full checklist.

## Files / Modules Touched (expected)

- **Reviewing PR (Docs only):** `docs/adr/0362-*.md`, `docs/specs/0328-*.md`, `docs/plans/0328-*.md`, plus `docs/specs/README.md` on the PR branch.
- **Sample (`examples/csharp/Tidefront/`, new):** `atlantis.project.json`, `ASSET_LICENSES.md`, `assets/{asset_catalog.txt,meshes/block.mesh.txt,scenes/tidefront_level.scene.txt}`, `gameplay/{scenes/<guid>.components.json,protection/baseline.protection.json,waves/{baseline,candidate_burst,candidate_staggered}.waves.json}`, `replays/tidefront_baseline.atlantis-replay.jsonl`, `src/Launcher/{Launcher.csproj,Program.cs}`, `src/GameLogic/{GameLogic.csproj,TidefrontComponents.cs,TidefrontLevel.cs,TidefrontWaves.cs,TidefrontPolicies.cs,TidefrontSemanticTrace.cs,TidefrontModule.cs}`.
- **Oracle & CTest (`tests/csharp/`, new + 1 edit):** `tests/csharp/TidefrontOracle/{TidefrontOracle.csproj,ExperimentManifest.cs,StaticPrecheck.cs,SemanticDiffEngine.cs,WishEvaluators.cs,FaultInjectionTests.cs,LiveAndPublishVerification.cs,Program.cs}`, `tests/csharp/CMakeLists.txt`.

> **Hard Scope Ceiling:** Zero files under `src/`, `shaders/`, or `cmake/`. Any unexpected engine edit halts dependent work for Spec/ADR review per [AGENTS.md](../../AGENTS.md).

## Sequencing & Dependencies

`Joint Human Review (Spec 0328 + Plan 0328 + ADR 0362)` → `M1` → `M2` + `M3` (headless green) → `M4` (Windows live + relocated publish) → `M5` (CTest + final gates) → unblocks `P0-B` Spec drafting.

## Verification Checklist

- [ ] `ctest -R "csharp: rules"` passes with `Tidefront/src/GameLogic` + `TidefrontOracle` audited and zero `src/` diff (`R1`).
- [ ] Baseline repeat determinism + `3H - 1 / 3H / 3H + 1` and `W` endpoint unit checks pass (`R1–R3`).
- [ ] Valid `baseline`, `burst`, `staggered`, and writable-buoy variant pass Static + Tier A under open-loop replay & closed-loop policies (`R2, R5`).
- [ ] `ctest -R "tidefront-oracle-headless"` passes all 10 fault injections `FI-01`–`FI-10` with exact verdicts/witnesses (`R7`).
- [ ] `ctest -R "tidefront-oracle-live"` passes Tier B1 parity + provenance readback, separate capture pass, Tier B2 interleaved CPU/GPU/GC (`W`/tail/whole), and `VVL_HITS = 0` (`R4`).
- [ ] Relocated zero-SDK Windows `publish` passes replay + digest readback + zero Authoring/CLI closure + `FI-07` negative check with `VVL_HITS = 0` (`R6`).
- [ ] `atlantis_runtime --gate --applies` reports `N/A`.

## Rollback Plan

Remove `examples/csharp/Tidefront/`, `tests/csharp/TidefrontOracle/`, and the three additive CTest entries in `tests/csharp/CMakeLists.txt`; zero engine binaries, SDKs, or existing samples are affected.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md), with zero `src/` changes, `10/10` automated fault injections passing, and relocated Windows `publish` + `VVL_HITS = 0` verified.
