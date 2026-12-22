# Spec 0285 — Animation V1 A6: Release Acceptance, Playtest Diagnostics, Batch Automation & Benchmarks

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-23
- **Plan:** [Plan 0285](../plans/0285-animation-v1-a6-release-acceptance.md)
- **ADR:** [ADR 0322](../adr/0322-playtest-ring-diagnostics-and-headless-verification-report.md)

## Problem

Animation V1 A0–A5 deliver deterministic state-machine clocks, skeleton libraries, clip preview/event authoring, compiled controller packages, continuous 1D locomotion, and masked upper-body overlays with bone sockets. To close V1 release readiness, Atlantis needs bounded playtest observation linked to `PlaytestTrace`, missed-transition condition explanations, windowless clean-room batch verification producing reports that jump directly to the failing object and tick in the Editor, strict 3-mode Editor separation with crash recovery, and full GPU/capture, crowd coexistence, and steady-state `0 B/tick` managed benchmark verification.

## Goals

- **R1 — Playtest Ring-Buffer Diagnostics & `0 B/tick` Steady-State Runtime (`Atlantis.Engine`):** Extend `AnimatorTickTraceEntry` and `AnimatorTraceRecorder` (300-tick default ring buffer, `0 B/tick` when unattached) with overlay slot state, structured `atlantis.anim_playtest_diag/1` diagnostic report export (`ToJson`/`FromJson`), missed-edge condition explanation (`ExplainTransitionAtTick`), and concise `IPlaytestTrace` summary correlation (`EmitPlaytestTraceSummary`).
- **R2 — Windowless Clean-Room Batch Verification, CLI & MCP Parity (`Atlantis.Animation.Authoring` / `Cli` / `Mcp`):** Add `AnimReportJumpTarget`, `AnimVerificationReport` (`atlantis.anim_verification_report/1`), and `AnimationBatchVerifier` to compile, package (standalone runtime data only, zero Editor/source-GLB dependency), simulate, and audit multi-character controllers headlessly; expose `batch-verify` in `Atlantis.Animation.Cli` and missed-edge condition explanations + jump targets in `AnimationAuthoringServer` and `Atlantis.Mcp` (preserving the closed 11-tool `anim.*` tier).
- **R3 — Editor Playtest Observation Mode, Condition Explanation, Error/Report Navigation & Session Recovery (`Atlantis.Editor.Model` / `Editor`):** Add strict read-only `PlaytestObserve` mode in `AnimationControllerWorkspaceModel` (blocks draft edits, scrubs recorded ticks/entities, restores pre-playtest selection and camera state on exit), `ExplainTransitionAtCurrentTick`, `JumpToReportTarget`/`JumpToDiagnostic`, and `RecoverPreviewSession` crash recovery, wired into `AnimationEditorWindow`.
- **R4 — Release Acceptance, GPU/Capture Matrix, Crowd Benchmarks & Showcase Verification (`tests/`):** Verify Forward/Deferred live Vulkan captures of masked overlays + pre-IBM socket prop sync (`Fatal VVL = 0`), dynamic hero + 16/17/1K same-mesh crowd cache coexistence (`16 -> 17 -> 1 -> 17`), steady-state `0 B/tick` managed allocation, Human vs. Agent graph equivalence & concurrency/undo matrix, windowless package-only execution, full V1 speed-ramp/wave/hit determinism (`|normTime delta| <= 1e-4`), and `RuinsAdventure` character visual + single-writer rigid gate compatibility.

## Non-Goals

- New C ABI version bump (remains C ABI v1.17), `.askin`/`.aanim` format changes, Vulkan shader/RenderGraph changes, new NuGet packages, or expanding the closed 11-tool `anim.*` MCP surface.

## Architectural Impact

- **C++ / C ABI / Shaders / RenderGraph / NuGet:** Zero production API or format changes (`ATLANTIS_CAPI_VERSION_MINOR` remains `17u`); only additive GPU/CPU verification tests in `tests/`.
- **Managed Modules:** Preserves ADR 0308 boundaries (`Atlantis.Engine` never references Authoring/CLI; `Atlantis.Editor.Model` stays Avalonia-free; `Atlantis.Mcp` keeps its 11-tool closed tier and 1-package allow-list).
- **ADR:** [ADR 0322](../adr/0322-playtest-ring-diagnostics-and-headless-verification-report.md).
