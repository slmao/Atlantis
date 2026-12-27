# Spec 0331: P0-B — Offline Immutable Snapshot Workspace, Restricted Cross-Domain Patches & Delivery Gate

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0331](../plans/0331-p0b-offline-snapshot-workspace-patches-and-delivery.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-27), authorizing implementation through verification and review-ready PR (renumbered `0329/0363 -> 0331/0365` on rebase onto `a78179d7` / PRs #745 & #747)
- **Related ADR(s):** [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) (Accepted), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted), [ADR 0138](../adr/0138-agent-tool-layer-host.md) (Accepted)

## Summary

Deliver **P0-B** ([ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D1, [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md)): an isolated single-writer offline snapshot workspace (`Atlantis.Experiment.Authoring`), unified CLI (`Atlantis.Experiment.Cli`), and opt-in thin MCP toolset (`Atlantis.Mcp --experiment-workspace`) supporting restricted cross-domain patches (`proposeWavePatch`, `proposeScenePatch`, `proposeCombinedPatch`), oracle-gated atomic acceptance, overlap-safe monotonic rollback, and relocated zero-SDK Windows `publish` delivery proof — with **zero modifications to C++ `src/` or `Atlantis.Engine`**.

## Motivation

`P0-A` ([Spec 0328](0328-p0a-tidefront-verification-oracle-and-fault-injection.md)) proved the verification oracle catches faults on hand-authored files, but `P0-C` (30-round continuous iteration) requires a trustworthy delivery pipeline where: (1) parallel candidates never pollute each other or the read-only source project; (2) concurrent human edits invalidate stale proposals instead of being overwritten; (3) mid-commit crashes or retried requests never duplicate or tear state; (4) fine-grained neighbor-scene edits pass while locked turrets, ancestors, and unlisted node additions fail; and (5) CLI and MCP execute identical validation and deliver verified digests all the way into published Windows binaries.

## Goals / Non-Goals

- **Goals:** Immutable snapshot workspace (`atlantis.experiment_workspace/1`) with single-writer lock, durable `requestKey` ledger, and atomic `active_version.json` switch; restricted wave, neighbor-scene, and combined patch submission sharing one C# validator across CLI and MCP; oracle-gated `accept` + overlap-safe monotonic `rollback`; rule-only incremental Windows `publish-active` digest proof; 8 automated resilience tests (`EX-01`–`EX-08`).
- **Non-Goals:** Zero C++ (`src/core`..`src/tools`) or `Atlantis.Engine` / `atlantis.remote/1` changes; no new NuGet packages; no TypeScript/Node/QuickJS/Three.js; no live multi-process Avalonia Editor online Undo; no mid-match rule hot-swap; no 30-round LLM benchmark run (`P0-C`).

## Requirements

### Functional

- **R1 — Assembly & Dependency Boundaries ([ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) D2):**
  - Add `src/csharp/Atlantis.Experiment.Authoring/` (`net10.0`, zero NuGet, zero `unsafe`/P/Invoke, referencing `Atlantis.Gameplay` only) and `src/csharp/Atlantis.Experiment.Cli/` (referencing `Atlantis.Experiment.Authoring` only).
  - Extend `tests/csharp/check_csharp_rules.cmake` so `Atlantis.Engine`, `Atlantis.Android`, `examples/csharp/`, and `templates/` can never reference `Atlantis.Experiment.(Authoring|Cli)`.
  - Zero edits to C++ modules, `shaders/`, `Atlantis.Engine`, or `atlantis.remote/1`.

- **R2 — Immutable Snapshot Workspace & Single-Writer Atomicity (`atlantis.experiment_workspace/1`):**
  - `init --source <projectDir> --workspace <dir>`: copies source project read-only inputs into immutable `versions/v0001/`, writes `workspace_manifest.json` (sealing source digests, `policyVersion`, `handlerRegistryVersion`), initializes `active_version.json` (`v0001`), and initializes `ledger.jsonl`. Original `--source` directory is never mutated.
  - Exclusive OS file lock (`workspace.lock`) guards `accept`, `rollback`, and `human-edit`.
  - Atomic commit writes complete immutable `versions/vNNNN.staging/` (all files + `snapshot_digest.json`), renames to `versions/vNNNN/`, appends durable `ledger.jsonl` entry (`requestKey`, `payloadDigest`, `version`, `kind`, `actor`, `touchedTargets`), and atomically replaces `active_version.json` (`.tmp` + flush-to-disk + overwrite rename).
  - Crash recovery: startup ignores/cleans incomplete `*.staging/` directories and replays `ledger.jsonl` to serve idempotent cached receipts for already-committed `requestKey`s; reusing a `requestKey` with a different `payloadDigest` fails with `EX_REQUEST_CONFLICT`.

- **R3 — Restricted Cross-Domain Patches (`proposeWavePatch`, `proposeScenePatch`, `proposeCombinedPatch`):**
  - **Wave patch (`tidefront.wave_patch/1`):** Accepts `baseVersion`, `waveId`, `moves[{ spawnId, atTick, groupId? }]`. Validates strict integer ticks inside `editableWindow`, unique known `spawnId`s, `maxSpawnsPerTick`, immutable wave/prefix protection, and non-zero effective delta (`NO_EFFECTIVE_CHANGE`).
  - **Scene patch (`tidefront.scene_patch/1`):** Accepts `baseVersion`, `edits[{ entityGuid, position?, rotation?, scale? }]`. Validates `entityGuid` is in `writableEntities`, fields are in `allowedFields`, finite floats, zero edits to locked entities/ancestors/unlisted nodes, **rejects unauthorized node additions or deletions**, and requires non-zero effective delta.
  - **Combined patch:** Atomically materializes both wave and neighbor-scene changes into one isolated `candidates/cand_<id>/` directory with canonical diffs and `candidate_manifest.json` (`baseVersion`, `baseDigest`, `candidateDigest`, `touchedTargets`, `verificationStatus: "PENDING"`).
  - Structured rejection diagnostics include error code, field path, allowed interval/list, and first conflict tick or entity GUID.

- **R4 — Oracle-Gated `accept`, Concurrent Human-Edit Protection & Monotonic `rollback`:**
  - `verify --candidate <id>`: invokes `TidefrontOracle` (`Static + Tier A` mandatory; optional `--live` Tier B1/B2) against the sealed candidate and writes signed-by-digest `verification_receipt.json` bound to `(baseDigest, candidateDigest, oracleExitCode, verdict)`.
  - `accept --candidate <id> --expected-version <v> --request-key <k>`: under `workspace.lock`, verifies (a) `activeVersion == expectedVersion == candidate.baseVersion`, (b) `activeDigest == candidate.baseDigest`, (c) `verification_receipt.json` exists with `verdict == PASS` and matching `candidateDigest` (re-hashing candidate files on disk to block post-verify tampering -> `EX_UNVERIFIED_OR_TAMPERED`), and (d) `requestKey` idempotency. Commits monotonic `vN+1` marked `ACCEPTED_PENDING_NEXT_MATCH`.
  - `human-edit` (trusted owner path for P0-B tests & P0-C round 5/12/20 injections): applies an authorized human scene/wave adjustment under `workspace.lock`, committing monotonic `vN+1` with `actor: "human"` and `touchedTargets`, immediately invalidating stale candidates (`EX_STALE_BASE_VERSION`).
  - `rollback --to <v> --expected-version <cur> --request-key <k>`: inspects `ledger.jsonl` for versions `(v, cur]`; if any intervening `actor == "human"` commit overlaps the diff scope between `cur` and `v`, refuses with `EX_ROLLBACK_CONFLICT` (never silently overwriting human edits). Otherwise re-verifies handler compatibility and commits a new monotonic version `v(cur+1)` referencing target snapshot content.

- **R5 — Thin MCP Surface (`Atlantis.Mcp --experiment-workspace <dir>`):**
  - Additive opt-in CLI flag on `Atlantis.Mcp` (`Program.cs` + `ExperimentToolRegistry.cs`), zero changes when flag is omitted.
  - Exposes closed 7-tool surface calling `Atlantis.Experiment.Authoring` directly (zero duplicated validation):
    - `experiment.status`, `experiment.describe_scope` (returns writable entities, locked entities, editable window, current version), `experiment.propose_wave`, `experiment.propose_scene`, `experiment.propose_combined`, `experiment.accept`, `experiment.rollback`.
  - Never exposes `human-edit` or `protection.json` writes to MCP agents.

- **R6 — End-to-End Published Delivery & Incremental Digest Proof (`publish-active`):**
  - `Atlantis.Experiment.Cli publish-active --workspace <dir> --out <dir> --sdk <sdkRoot>`: runs existing `atlantis_project publish --target windows` against the current active snapshot directory, stages into a relocated zero-SDK output, verifies zero forbidden Authoring/CLI binaries (explicitly including `Atlantis.Experiment.Authoring.dll` and `Atlantis.Experiment.Cli.dll`), verifies `Tidefront.exe` provenance readback matches `active_version.json` digests (`VVL_HITS = 0`), and proves a second **wave-only** accept + republish updates the staged `waveSha256` cleanly without stale build cache.

- **R7 — Mandatory 8-Case Resilience & Delivery Test Suite (`EX-01`–`EX-08`):**
  - `EX-01`: Parallel candidates proposed on `v1`, then `human-edit` moves a turret (`v2`) -> accepting stale candidate fails `EX_STALE_BASE_VERSION`, human edit intact.
  - `EX-02`: Same `requestKey` + same payload after commit returns idempotent receipt; same `requestKey` + different payload fails `EX_REQUEST_CONFLICT`.
  - `EX-03`: Accepting an unverified candidate or tampering with a file after `verify` fails `EX_UNVERIFIED_OR_TAMPERED`.
  - `EX-04`: Simulated mid-commit crash (`v0002.staging/` left on disk before `active_version.json` swap) -> reopen reads intact `v0001`, cleans staging, accepts cleanly afterward.
  - `EX-05`: Rollback across an intervening overlapping `human-edit` fails `EX_ROLLBACK_CONFLICT`; clean rollback creates monotonic `vN+1` matching target digest.
  - `EX-06`: `proposeScenePatch` moves writable buoy (`PASS`), while locked turret, parent anchor, unlisted node addition, or `protection.json` tampering fail with exact codes.
  - `EX-07`: `publish-active` on `v1` then wave-only `v2` proves updated `waveSha256` reaches relocated `Tidefront.exe` (`VVL = 0`, zero Authoring/CLI closure) and deleted wave file fails `TW001`.
  - `EX-08`: `Atlantis.Mcp --experiment-workspace` invokes identical validator and matches CLI error codes, receipts, and `human-edit` exclusion.

### Non-functional
- Pure `net10.0`, zero new NuGet packages, zero `unsafe`/P/Invoke, single-line concise comments, and `ctest -R "csharp: rules"` clean.

## Proposed Design

```mermaid
flowchart LR
    CLI["Atlantis.Experiment.Cli"] --> CORE["Atlantis.Experiment.Authoring (Single Validator + workspace.lock)"]
    MCP["Atlantis.Mcp (--experiment-workspace)"] --> CORE
    CORE --> CAND["candidates/cand_<id>/"]
    CAND -->|"verify"| ORC["TidefrontOracle (Spec 0328)"]
    ORC -->|"PASS receipt"| CORE
    CORE -->|"atomic flip"| VER["versions/vNNNN/ + active_version.json + ledger.jsonl"]
    VER -->|"publish-active"| PUB["atlantis_project publish --target windows -> Relocated Tidefront.exe"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) (`Accepted`). Zero native C++, RHI, Vulkan, `Atlantis.Engine`, or `atlantis.remote/1` changes.

## Alternatives Considered

- **Expose raw `write_file` on `waves.json` / `scene.txt` to MCP agents:** Rejected — cannot enforce `baseVersion`, `requestKey` idempotency, ancestor protection, or atomic cross-domain snapshots.
- **Add `experiment` subcommand inside C++ `atlantis_project`:** Rejected — duplicates C# schema/scene/wave parsing in C++ and violates zero-C++-churn P0 boundary.

## Testing & Verification Plan

1. `ctest -R "csharp: rules"` passes with `Atlantis.Experiment.*` forbidden from runtime/game projects.
2. `ctest -R "csharp: experiment-workspace"` passes `EX-01`–`EX-06` and combined wave+buoy accept/rollback cycles.
3. `ctest -R "mcp"` / `Atlantis.Mcp.Tests` passes `EX-08` (7-tool MCP parity + zero regression to existing Runtime/UI/Anim/VFX MCP tests).
4. Live Windows `EX-07` (`publish-active` v1 → wave-only v2 incremental republish + clean Tier B2 timing + `VVL_HITS = 0` + deleted-wave negative test).
5. `atlantis_runtime --gate --applies` reports `N/A`.

## Risks & Open Questions

- **Windows file-lock contention on short-lived reads:** Readers should open `active_version.json` with `FileShare.ReadWrite | FileShare.Delete` and resolve immutable version directories so active readers never block commits.
- **Shared wave/scene parsing between `TidefrontOracle` and `Atlantis.Experiment.Authoring`:** Keep canonical parsing helpers clean and deduplicated without pulling `Atlantis.Engine` into `Atlantis.Experiment.Authoring`.

## Out of Scope / Future Work

`P0-C` (pre-registered paired 30-round Three.js vs. Atlantis benchmark using this workspace), optional lightweight TS declarative builder A/B ablation, and P1 Three.js bidirectional GLB/GUID interop.
