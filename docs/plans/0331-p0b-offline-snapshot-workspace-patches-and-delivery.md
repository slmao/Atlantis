# Plan 0331: P0-B — Offline Immutable Snapshot Workspace, Restricted Cross-Domain Patches & Delivery Gate

- **Spec:** [Spec 0331](../specs/0331-p0b-offline-snapshot-workspace-patches-and-delivery.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (slmao, 2026-12-27), approving Spec 0331 + Plan 0331, accepting [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md), and authorizing implementation through verification and review-ready PR (renumbered `0329/0363 -> 0331/0365` on rebase onto `a78179d7` / PRs #745 & #747)

## Objective

Implement **P0-B** ([Spec 0331](../specs/0331-p0b-offline-snapshot-workspace-patches-and-delivery.md), [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md)) with **zero C++ or `Atlantis.Engine` changes**: build `Atlantis.Experiment.Authoring`, `Atlantis.Experiment.Cli`, thin `Atlantis.Mcp --experiment-workspace` tools, `check_csharp_rules.cmake` isolation enforcement, and the `EX-01`–`EX-08` resilience and Windows `publish-active` verification suite.

## Milestones / Task Breakdown

1. **M1 — Workspace Core, Snapshot Store & Single-Writer Atomicity (`Spec R1, R2`):**
   - Create `src/csharp/Atlantis.Experiment.Authoring/` (`Atlantis.Gameplay` reference only, zero NuGet, zero `unsafe`): `WorkspaceModels.cs`, `SceneSourceCodec.cs` (strict parser + round-trip serializer + extra-node rejection), `WavePatchValidator.cs`, `ScenePatchValidator.cs`, `ExperimentWorkspace.cs` (`init`, `status`, `describe`, `workspace.lock`, atomic `active_version.json` swap, crash-safe `.staging` cleanup, durable `ledger.jsonl` idempotency).
   - Update `tests/csharp/check_csharp_rules.cmake` to forbid `Atlantis.Experiment.(Authoring|Cli)` in runtime/game projects and wire `src/csharp/CMakeLists.txt`.
2. **M2 — Restricted Patches, Oracle-Gated `accept`, `human-edit` & Monotonic `rollback` (`Spec R3, R4`):**
   - Implement `proposeWavePatch`, `proposeScenePatch`, `proposeCombinedPatch`, `verify` (delegating to `TidefrontOracle` and writing digest-bound `verification_receipt.json`), `accept` (re-hashing disk files to defeat tampering), `human-edit`, and overlap-checked monotonic `rollback`.
   - Harden `tests/csharp/TidefrontOracle/StaticPrecheck.cs` with extra-node rejection so oracle and workspace scene checks match 1:1.
3. **M3 — Unified CLI & Relocated Windows `publish-active` (`Spec R4, R6`):**
   - Create `src/csharp/Atlantis.Experiment.Cli/` (`init`, `status`, `describe`, `propose-wave`, `propose-scene`, `propose-combined`, `verify`, `accept`, `human-edit`, `rollback`, `publish-active`) with uniform exit codes (`0`/`1`/`2`) and `--json` output.
   - Implement `publish-active` invoking `atlantis_project publish --target windows`, closure check (incl. `Atlantis.Experiment.*`), and `Tidefront.exe` provenance readback.
4. **M4 — Thin MCP Bridge (`Spec R5`):**
   - Add `src/mcp/Atlantis.Mcp/ExperimentToolRegistry.cs` and wire `--experiment-workspace <dir>` in `src/mcp/Atlantis.Mcp/Program.cs` + `Atlantis.Mcp.csproj` (7 closed tools; zero `human-edit`/protection writes; zero new NuGet).
5. **M5 — `EX-01`–`EX-08` Automated Tests & Live Publish Proof (`Spec R7`):**
   - Add `tests/csharp/Atlantis.Experiment.Tests/` (`EX-01`–`EX-06`, CLI parity), `src/mcp/tests/Atlantis.Mcp.Tests/ExperimentMcpTests.cs` (`EX-08`), CTest entries in `tests/csharp/CMakeLists.txt`, and execute live Windows `EX-07` (`v1 -> wave-only v2` incremental republish + Tier B2 timing + `VVL = 0`).

## Files / Modules Touched (expected)

- **Reviewing PR (Docs):** `docs/adr/0365-*.md`, `docs/specs/0331-*.md`, `docs/plans/0331-*.md`, plus `docs/specs/README.md` on PR branch.
- **Managed Tooling (new):** `src/csharp/Atlantis.Experiment.Authoring/{Atlantis.Experiment.Authoring.csproj,WorkspaceModels.cs,SceneSourceCodec.cs,WavePatchValidator.cs,ScenePatchValidator.cs,ExperimentWorkspace.cs}`, `src/csharp/Atlantis.Experiment.Cli/{Atlantis.Experiment.Cli.csproj,Program.cs}`, `src/csharp/CMakeLists.txt`.
- **Thin MCP Integration:** `src/mcp/Atlantis.Mcp/{Atlantis.Mcp.csproj,Program.cs,ExperimentToolRegistry.cs}`, `src/mcp/tests/Atlantis.Mcp.Tests/{Program.cs,ExperimentMcpTests.cs}`.
- **Tests & Rules:** `tests/csharp/Atlantis.Experiment.Tests/{Atlantis.Experiment.Tests.csproj,Program.cs}`, `tests/csharp/TidefrontOracle/StaticPrecheck.cs` (extra-node guard), `tests/csharp/check_csharp_rules.cmake`, `tests/csharp/CMakeLists.txt`.

> **Hard Scope Ceiling:** Zero edits to C++ `src/` (`core`..`tools`), `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, or `atlantis.remote/1`.

## Sequencing & Dependencies

`Joint Human Review (Spec 0331 + Plan 0331 + ADR 0365)` → `M1` → `M2` → `M3` → `M4` → `M5` → unblocks `P0-C` (30-round benchmark).

## Verification Checklist

- [ ] `ctest -R "csharp: rules"` passes with `Atlantis.Experiment.*` isolation enforced (`R1`).
- [ ] `ctest -R "csharp: experiment-workspace"` passes `EX-01`–`EX-06` and combined wave+buoy commit/rollback (`R2–R4, R7`).
- [ ] `ctest -R "csharp: tidefront-oracle-headless"` stays 100% green including extra-node rejection (`R3`).
- [ ] `Atlantis.Mcp.Tests` passes `EX-08` and all existing MCP suites with zero regressions (`R5, R7`).
- [ ] Live Windows `EX-07` passes `v1 -> wave-only v2` relocated `publish-active` digest update, zero Authoring/CLI closure, deleted-wave `TW001` negative check, Tier B2 timing, and `VVL_HITS = 0` (`R6, R7`).
- [ ] `atlantis_runtime --gate --applies` reports `N/A`.

## Rollback Plan

Remove `src/csharp/Atlantis.Experiment.*`, `tests/csharp/Atlantis.Experiment.Tests/`, `ExperimentToolRegistry.cs`, `ExperimentMcpTests.cs`, and the additive CMake/rule lines; zero native engine, SDK runtime, or existing MCP modes are affected.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md), with zero C++/`Atlantis.Engine` changes, `EX-01`–`EX-08` green, and relocated Windows `publish-active` incremental digest proof (`VVL = 0`) verified.
