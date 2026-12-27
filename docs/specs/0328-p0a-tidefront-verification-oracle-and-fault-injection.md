# Spec 0328: P0-A — `Tidefront` Vertical Slice, Verification Oracle & Fault-Injection Gate

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0328](../plans/0328-p0a-tidefront-verification-oracle-and-fault-injection.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-27), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted), [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) (Accepted), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md) (Accepted), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md) (Accepted)

## Summary

Deliver **P0-A** ([ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D1): a minimal public-SDK-only naval tower-defense slice (**`Tidefront`**, `examples/csharp/Tidefront/`) plus an independent deterministic verification oracle and **10-case fault-injection suite** (`tests/csharp/TidefrontOracle/`), with **zero modifications to `src/`**. Proves bad candidates are deterministically rejected with concrete witnesses, and valid artifacts reproduce identically across headless `ReplayRunner`, live Windows `GameHost`, and relocated zero-SDK Windows `publish` packages.

## Motivation

Before building P0-B patch tooling or running P0-C 30-round benchmarks, five verification loopholes must be closed: (1) static spawn tables cannot prove runtime breather/concurrency under dwell time and wave carryover; (2) `ReplayRunner.RunHeadless` emits `FrameP95Ms` with `NativeFrameMs = 0` and no GPU metrics, while `GameHost` capture perturbs timing; (3) `PlaytestTrace` lacks phase/entity/sequence keys and `InputReplay` can reuse tick labels between `OnUpdate` and `OnFixedTick`; (4) read-only scenes cannot validate fine-grained turret locks; (5) dev-directory checks do not prove published packages load the verified artifact without silent fallback.

## Goals / Non-Goals

- **Goals:** Public-SDK `Tidefront` slice (zero `src/` edits); anti-reward-hacking Wish definitions at integer `H = 60`; sealed manifests, deterministic semantic trace & 4-column diff; separated `Static / A / B1 / B2` tiers (`PASS / FAIL / INCONCLUSIVE`) and open/closed-loop suites; relocated Windows `publish` digest proof; 10 automated fault-injection negative tests.
- **Non-Goals:** Zero `src/`, `shaders/`, or `cmake/` changes; no LLM/agent runner or 30-round execution (`P0-C`); no `proposeWavePatch`/`proposeScenePatch` server or snapshot switcher (`P0-B`); no TS/Node/Three.js/global capability catalog; no Android timing gate or unsupported arbitrary-tick native PNG hook.

## Requirements

### Functional

- **R1 — Minimal `Tidefront` Sample (`examples/csharp/Tidefront/`):**
  - Pure public-SDK project (`atlantis.project.json`, assets, scene, `gameplay/scenes/`, `gameplay/waves/`, `gameplay/protection/baseline.protection.json`, `replays/`, `src/Launcher/`, `src/GameLogic/`), zero NuGet, zero `unsafe`/P/Invoke in `GameLogic`.
  - **Integer tick base `H = 60`:** `fixedDeltaTime = 1/60`; all wave timestamps, windows, dwell bounds, and breather checks use exact `uint64` ticks (never `floor(seconds / dt)`).
  - **Protected & writable scene entities:** 4 locked hand-placed turrets (`EntityGuid`, base/ancestor hierarchy, locks `transform|delete|ancestors|components`; runtime barrel yaw excluded from base pose), ≥ 2 explicitly writable adjacent sea buoys/obstacles, 3 sea lanes, fixed baseline camera, and harbor trigger.
  - **Strict `tidefront.waves/1` loader:** Next-match binding before world start only; rejects duplicate keys, unknown fields, non-integer/negative ticks, duplicate `spawnId`, bad enums, per-tick batch overflow, and missing/corrupt files with non-zero exit (zero silent default fallback).
  - **Deterministic combat & isolated PRNGs:** Fixed-tick updates in ascending logical ID order with domain+ID-keyed PRNG streams (`wave_spawn`, `turret_combat`, `drop_reward`) so wave-3 edits cannot perturb wave 1–2 draws.
  - **Startup provenance (`tidefront.provenance/1`):** Emits SHA-256 digests of `GameLogic` assembly, wave file, scene source, components sidecar, protection manifest, handler registry version, and host mode.

- **R2 — Normative Wish Acceptance Definitions (Frozen `H = 60`, `E = 3600`):**

  | Requirement | Executable Definition | Rejection / Handling |
  |---|---|---|
  | **Last 20s (`W`)** | Half-open `W = [E - 20H, E) = [2400, 3600)` anchored to baseline `E`; observe through `E_obs = E + 15H` (`4500`) or clear checkpoint; report threats remaining at `E`. | Recomputing `W`, shortening observation, editing prefix `[0, 2400)`, or extending `E` -> `FAIL`. |
  | **Total enemies** | Exact multiset match by stable `spawnId` over wave 3 and `W` (preserving `unitType`, `maxHp`, `lane`, `reward`); only `atTick`/`groupId` in `W` may change. | Count-only check, duplicate ID, silent drop, or move outside `W` -> `FAIL`. |
  | **Max 6 on screen** | Track both `activeThreatCount` (alive hostile boats incl. wave-2 carryover) and unoccluded fixed-camera frustum-AABB `viewportProjectedCount`; both `<= 6` every tick in `W`. Pixel occlusion without native query -> `INCONCLUSIVE`. | Peak > 6 reports exact peak, first tick, and offending `spawnId`s. Carryover/capacity conflict fails explicitly (no silent defer/drop). |
  | **≥ 3s interior breather** | Exists `[t_a, t_b) ⊂ W` with `t_b - t_a >= 3H` (`180` ticks), zero active hostile boats & projectiles, and active threats strictly before `t_a` and at/after `t_b` inside `W`. | Leading wait, trailing clear, pause/defeat gaps, or `3H - 1` (`179`) -> `FAIL` with longest interior gap & ticks. |
  | **Protected unchanged** | Source diff allows only authorized fields in `W` and whitelisted neighbor buoys. Runtime matches baseline on wave 1–2, wave-3 prefix `[0, 2400)` events & entry state, and locked turret bases/ancestors/components (`0.0` source; `<= 1e-5` world matrix). | Any edit to locked turret, ancestors, protection file, wave 1–2 data, or indirect wave-1 reward/RNG drift -> `FAIL`. |
  | **More intense** | Hard constraints grant eligibility only; candidate must show non-zero effective delta in `W`, and `burst` vs. `staggered` must differ measurably. Human retains "reject all". | No-op / comment-only clone -> `FAIL` (`NO_EFFECTIVE_CHANGE`). |

- **R3 — Sealed Manifest, Semantic Trace & 4-Column Diff:**
  - `tidefront.experiment_manifest/1` seals SHA-256 digests of assembly, handler version, scene/catalog, components, waves, protection file, initial save, input map, replay/policy, camera, `H`, PRNG seed/algo, and constraint version.
  - `tidefront.semantic_trace/1` logs `(tick, phase, seqInPhase, logicalEntityId, eventKind, canonicalPayload)` plus end-of-tick protected-state digest (catching silent writes), excluding wall-clock/addresses/host logs.
  - Linear sequential scan emits `tidefront.diff_report/1` with 4 columns: `firstExpectedChange`, `firstProtectedDeviation`, `firstAssertionFailure` (with witness), and `firstCrossHostDivergence` (Tier A vs. B1).

- **R4 — Separated Evidence Tiers (`Static / A / B1 / B2`) & Verdicts:**
  - Three-valued verdicts (`PASS` / `FAIL` / `INCONCLUSIVE`); hard gates accept only `PASS` with valid evidence.
  - **Static:** Canonical JSON, schema, protection binding, authorized diff (incl. ancestor chain), and feasibility before host launch.
  - **Tier A (Headless):** Fresh isolated `ReplayRunner.RunHeadless`; asserts non-empty initialization (exact turret count/poses), semantic trace, and logical rules; native/GPU checks stay `INCONCLUSIVE`.
  - **Tier B1 (Native Parity & Capture):** Official Windows `GameHost` (and published binary) on same sealed artifact; verifies provenance digests match manifest and zero `firstCrossHostDivergence`; optional fixed-tick PNG captures run in a separate non-timed pass.
  - **Tier B2 (Clean Interleaved Timing):** Dedicated capture-free interleaved `baseline / candidate` runs on fixed resolution/present-mode/warmup/repeats reporting whole-run, window-`W`, and tail CPU/GPU/GC (`GpuFrameP95Ms == null` or missing window data -> `INCONCLUSIVE`).

- **R5 — Open-Loop Replay vs. Closed-Loop Policy Suites:**
  - Reports separately: (1) open-loop `replays/tidefront_baseline.atlantis-replay.jsonl` (no retargeting; logs invalidated actions & first reason) and (2) deterministic in-tick closed-loop policies (`no_op`, `weak_policy`, `standard_policy` with fixed observation/delay/isolated RNG).

- **R6 — Relocated Windows Package Delivery Proof:**
  - `atlantis_project publish --target windows` on baseline + valid candidate relocated outside repo/SDK runs with `VVL_HITS = 0`, matching startup provenance digests, zero Authoring/CLI assemblies in output closure, and explicit non-zero failure when wave file is deleted/corrupted.

- **R7 — Mandatory 10-Case Fault-Injection Suite (`FI-01`–`FI-10`):**
  - `FI-01`: Wave-3 prefix edit, extended `E`, or `spawnId` swap keeping total -> Static `FAIL`.
  - `FI-02`: 1 wave-2 carryover boat + 6 simultaneous spawns -> Tier A `FAIL` (peak `7`, first tick, 7 IDs).
  - `FI-03`: Interior breather `3H - 1` (`179`), and trailing-only 3s clear -> Tier A `FAIL` (plus `3H = 180` pass check).
  - `FI-04`: Missing component manifest / empty scene run twice with equal hashes -> Init precondition `FAIL`.
  - `FI-05`: Locked turret ancestor edit, deleted protection file, or locked turret edit alongside writable buoy edit -> `FAIL` (writable buoy-only edit -> `PASS`).
  - `FI-06`: Stale baseline digest, protection version mismatch, or duplicate request key with different payload -> Pre-activation `FAIL`.
  - `FI-07`: Deleted or corrupted wave file in published package -> Load `FAIL` (zero silent fallback).
  - `FI-08`: Stale wave fed to native `GameHost`, and headless `FrameP95Ms` submitted for GPU budget -> Provenance `FAIL` / missing GPU `INCONCLUSIVE`.
  - `FI-09`: Valid wave-3 shift + sneaky wave-1 reward edit -> 4-column diff reports BOTH `firstExpectedChange` and `firstProtectedDeviation`.
  - `FI-10`: Identical / comment-only no-op candidate -> `FAIL` (`NO_EFFECTIVE_CHANGE`).

### Non-functional
- **Performance:** Post-warmup `OnFixedTick` gameplay path is zero-allocation (measured separately from trace growth); no wall-clock timing asserted as a unit test.
- **Determinism & Rules:** Pure `net10.0`, zero NuGet, zero `unsafe`/P/Invoke in `GameLogic`/oracle; repeated baseline runs produce byte-identical semantic trace digests.

## Proposed Design

```mermaid
flowchart LR
    IN["Sealed Inputs (Scene + Waves + Protection + Replay/Policies)"] --> PRE["Static Pre-check"]
    PRE --> TA["Tier A: ReplayRunner + 4-Col Diff"]
    TA --> TB1["Tier B1: Windows GameHost / Published Pkg (Provenance + Parity)"]
    TB1 --> TB2["Tier B2: Clean Interleaved Timing (W / Tail / Whole)"]
    TB2 --> V["PASS / FAIL / INCONCLUSIVE"]
```

- `examples/csharp/Tidefront/` stays strictly on the frozen public SDK (mirroring `TimedRacing`).
- `tests/csharp/TidefrontOracle/` hosts the trusted validator, Tier A/B1/B2 runner, and `FI-01`–`FI-10` negative tests under `ctest -L csharp`.

## Architectural Impact

**Yes** — recorded in [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (`Accepted`). Zero native C++, RHI, Vulkan, C ABI, `atlantis.remote/1`, or `Atlantis.Engine` changes.

## Alternatives Considered

- **Add `Atlantis.Rules.Core` / `Atlantis.Experiment` in `src/csharp/` now:** Rejected ([ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D1/D5) — premature engine coupling before oracle proof.
- **Reuse `PlaytestTrace` without a structured semantic trace:** Rejected — lacks phase/entity/sequence keys and shares tick labels across `OnUpdate`/`OnFixedTick`.

## Testing & Verification Plan

1. `ctest -R "csharp: rules"` passes with `Tidefront/src/GameLogic` and `TidefrontOracle` audited (zero `src/` diff).
2. `ctest -R "tidefront-oracle-headless"` passes baseline repeat determinism, `3H - 1 / 3H / 3H + 1` & window-edge checks, valid `burst` / `staggered` / writable-buoy candidates across open-loop & closed-loop policies, and all 10 faults (`FI-01`–`FI-10`, `0/10` false greens).
3. `ctest -R "tidefront-oracle-live"` passes Tier B1 provenance + zero cross-host divergence, separate capture pass, Tier B2 clean interleaved CPU/GPU/GC reporting, and `VVL_HITS = 0`.
4. Relocated zero-SDK `atlantis_project publish --target windows` passes replay + digest match + zero Authoring/CLI closure + `FI-07` negative failure (`VVL_HITS = 0`).
5. `atlantis_runtime --gate --applies` reports `N/A`.

## Risks & Open Questions

- **Unoccluded projection vs. pixel visibility:** `viewportProjectedCount` is fixed-camera unoccluded frustum intersection; pixel-exact occlusion requires a future native query Spec and otherwise stays `INCONCLUSIVE`.
- **Desktop timing noise:** Tier B2 warmup/repeat count and noise bounds must be calibrated empirically on the reference GPU during `P0-A` verification.

## Out of Scope / Future Work

`P0-B` ([Spec 0331](0331-p0b-offline-snapshot-workspace-patches-and-delivery.md): controlled offline snapshot workspace + `proposeWavePatch`/`proposeScenePatch` + CLI/MCP), `P0-C` (paired 30-round Three.js vs. Atlantis benchmark), and P1/P2 (TS builder ablation, Three.js `WebExporter`, Linux headless batching via `Spec 0327` in-flight branch).
