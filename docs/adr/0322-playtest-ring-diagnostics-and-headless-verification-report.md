# ADR 0322 — Opt-In Playtest Ring Diagnostics, Shared Verification Report & Strict 3-Mode Editor Separation

- **Status:** Accepted
- **Date:** 2026-12-23
- **Spec:** [Spec 0285](../specs/0285-animation-v1-a6-release-acceptance.md)
- **Plan:** [Plan 0285](../plans/0285-animation-v1-a6-release-acceptance.md)

## Context

Animation V1 requires production-grade debugging and release verification across both Human animators and headless AI/CI automation without adding per-frame string allocation to steady-state gameplay or allowing playtest observation to silently corrupt authoring drafts.

## Decision

1. **Opt-In 300-Tick Playtest Ring Buffer & On-Demand Diagnostic Export (`Atlantis.Engine`):**
   - Retain `AnimatorHost.TraceRecorder == null` as the default `0 B/tick` fast path; only collect per-tick state, overlay, event, and candidate transition evaluations when an `AnimatorTraceRecorder` (default 300 ticks) is attached.
   - Export `atlantis.anim_playtest_diag/1` JSON on demand and emit concise tick+entity summaries to `IPlaytestTrace` (`EmitPlaytestTraceSummary`) rather than logging per-bone strings every tick.
2. **Shared Headless Verification Report & Jump Targets (`Atlantis.Animation.Authoring` / `Cli` / `Mcp`):**
   - Standardize `atlantis.anim_verification_report/1` (`AnimVerificationReport`) with structured `AnimReportJumpTarget(DocumentId, ObjectId, Tick, TransitionId, EntityGuid, Reason)` so CLI `batch-verify`, MCP `anim.inspect`/`anim.simulate`, and the Editor open the exact same failing object and tick without manual GUID copying.
   - Preserve the closed 11-tool `Atlantis.Mcp` `anim.*` tier and zero-new-NuGet policy.
3. **Strict 3-Mode Editor Separation (`Atlantis.Editor.Model`):**
   - Enforce explicit `AnimationEditorMode` (`Edit`, `Simulate`, `PlaytestObserve`): `PlaytestObserve` is strictly read-only, snapshots pre-playtest selection and camera state on entry, refuses authoring commits while active, and restores the prior editing context on exit.

## Consequences

- **Positive:** Zero steady-state runtime overhead when debugging is off, single diagnostic contract bridging CI/CLI/MCP and GUI inspection, and guaranteed safety against accidental draft edits during playtest inspection.
- **Trade-offs:** Full pose/socket snapshots are captured only when explicitly requested for debugged entities, keeping ring-buffer memory small and predictable.

## Alternatives Considered

- **Continuous per-frame structured logging of all animated entities:** Rejected — violates steady-state `0 B/tick` managed budget and bloats playtest logs.
- **Allowing live edits directly inside Playtest observation mode:** Rejected — blurs runtime state with authoring drafts and risks silent loss of unsaved animator work.
