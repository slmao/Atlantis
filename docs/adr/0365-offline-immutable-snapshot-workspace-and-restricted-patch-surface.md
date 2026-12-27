# ADR 0365: Offline Immutable Snapshot Workspace, Restricted Patch Surface & Thin MCP Bridge (`P0-B`)

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** Approved by human reviewer (slmao, 2026-12-27) alongside Spec 0331 and Plan 0331 (renumbered `0329/0363 -> 0331/0365` on rebase onto `a78179d7` / PRs #745 & #747)
- **Related Spec:** [Spec 0331](../specs/0331-p0b-offline-snapshot-workspace-patches-and-delivery.md)
- **Related Plan:** [Plan 0331](../plans/0331-p0b-offline-snapshot-workspace-patches-and-delivery.md)
- **Extends:** [ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md), [ADR 0138](0138-agent-tool-layer-host.md), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md)

## Context

`P0-A` ([Spec 0328](../specs/0328-p0a-tidefront-verification-oracle-and-fault-injection.md)) proved the verification oracle catches all 10 fault classes and matches across headless, live Vulkan, and relocated Windows packages. `P0-B` must now deliver controlled cross-domain authoring (bounded wave edits + writable neighbor-scene edits while protecting locked turrets/ancestors) without modifying live multi-process C++ authoring sessions, `atlantis.remote/1`, `ValidatedSceneData`, or `Atlantis.Engine`.

## Decision

### D1 — Isolated Single-Writer Immutable Snapshot Workspace (`atlantis.experiment_workspace/1`)
- Keep original project source read-only; all proposals materialize inside `<workspace>/candidates/cand_<id>/` and accepted versions live in immutable `<workspace>/versions/vNNNN/`.
- Serialize `accept`, `rollback`, and `human-edit` under one exclusive OS lock (`workspace.lock`), committing via atomic single-reference flip (`active_version.json` `.tmp` → flush → rename) plus an append-only durable ledger (`ledger.jsonl`) for crash-recoverable `requestKey` idempotency.
- Partial `.staging` directories left by crashes never alter `active_version.json` and are cleaned on restart.

### D2 — Zero-Engine-Dependency Tooling Assembly & Shared Validator
- Add `src/csharp/Atlantis.Experiment.Authoring/` (`net10.0`, zero NuGet, zero `unsafe`/P/Invoke, referencing **`Atlantis.Gameplay` only** — never `Atlantis.Engine`, `GameLogic`, or other `*.Authoring`) and `src/csharp/Atlantis.Experiment.Cli/` (referencing `Atlantis.Experiment.Authoring` only).
- `Atlantis.Engine`, `Atlantis.Android`, `examples/csharp/`, and `templates/` are forbidden from referencing `Atlantis.Experiment.*` (enforced by `check_csharp_rules.cmake` and published closure checks).
- CLI and optional MCP mode (`Atlantis.Mcp --experiment-workspace <dir>`) invoke the exact same C# validator and single-writer commit path; zero new NuGet packages.

### D3 — Restricted Structured Patches & Overlap-Safe Monotonic Rollback
- Expose only typed data patches (`proposeWavePatch`, `proposeScenePatch`, `proposeCombinedPatch`) against trusted `baseline.protection.json`; reject unauthorized nodes/fields/additions/deletions, stale `baseVersion`, and unverified/tampered candidate digests.
- `accept` transitions a verified candidate to next-match active; `rollback` always emits a new monotonic version `vN+1` and refuses (`EX_ROLLBACK_CONFLICT`) if intervening human edits overlap the rollback scope.
- `publish-active` invokes existing `atlantis_project publish --target windows` on the active snapshot, proving updated digests reach the relocated zero-SDK binary with zero `src/` C++ or `project_cli` modifications.

## Consequences

- **Positive:** Eliminates cross-session split-brain and AI lock bypasses; zero C++/RHI/Runtime/Engine/protocol churn; CLI and MCP share one authoritative validator.
- **Negative / Trade-offs:** Proves atomic cross-domain switching inside an isolated experiment workspace rather than simultaneous live Avalonia Editor online Undo; live Editor convergence remains post-P0.

## Alternatives Considered

- **Orchestrate sequential applies across live C++ `AuthoringSession` and a new C# rules daemon:** Rejected — partial-failure tear-down, Editor unsaved-draft races, and protocol version churn violate [ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D3.
- **Place workspace/patch classes inside `Atlantis.Engine`:** Rejected — bloats runtime assembly and violates [ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D4/D5 dependency direction.
