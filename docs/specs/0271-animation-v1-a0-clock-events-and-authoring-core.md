# Spec 0271 — Animation V1 A0: Clock, Event & Blend Hardening + Co-Authoring Core

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Approval:** Approved (user directive, 2026-12-22, Animation V1 Plan A0)
- **Related Plan(s):** [Plan 0271](../plans/0271-animation-v1-a0-clock-events-and-authoring-core.md)
- **Related ADR(s):** [ADR 0308](../adr/0308-animation-v1-a0-clock-determinism-and-authoring-foundation.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Delivers **A0** of Atlantis Animation V1 (the first of seven staged milestones `A0..A6`: `A0` clock/event/blend hardening & authoring core → `A1` skeleton/library & multi-part sharing → `A2` clip preview & event tracks → `A3` controller asset, state-graph editor, CLI & MCP co-authoring → `A4` 1D locomotion blend & batched pose C ABI → `A5` upper-body override slot, bone masks & sockets → `A6` rewind debug, samples & benchmarks). A0 closes all five runtime edge-case regressions in `AnimationStateMachine` / `AnimationHost` (`R1`–`R5`), adds opt-in zero-overhead per-tick decision tracing (`R6`), and introduces the pure-managed zero-NuGet `Atlantis.Animation.Authoring` library (`R7`) establishing stable IDs, fixed units, operations, structured diagnostics, optimistic revision, idempotent commits, scope/lock policy, selective undo/redo, and fixed-step input scripts.

## Motivation

Existing animation code (Specs 0211, 0232, 0251) has five concrete boundary defects that block multi-part characters, state-graph editing, and AI co-authoring:
1. Missing/ambiguous clip names silently fall back to `1.0 s` or overwrite duplicates; late async clips are never re-bound.
2. Multi-loop advances miss intermediate wraps, `ExitTime == 1` / near-`1` thresholds fail against wrapped phase, and equal-time events use unstable sort.
3. Multiple `AnimatorHost`s collide on system name `"Atlantis.Animator"` or double-step `IAnimationView` when mixed with manual `Step()`.
4. Native `AnimationHost::stepAnimations` and `HeadlessAnimationView.Step` advance deactivated entities, causing 60-tick visual desync on resume.
5. Cross-fades advance the previous clip with the new clip's speed and drop the blended pose on `A → B → C` interrupts.

## Goals & Non-Goals

- **Goals:** Deterministic multi-wrap clocks and exit boundaries; explicit binding & duplicate-step diagnostics; active-state parity across native and headless; independent blend source speed & single-snapshot interrupt blending; opt-in per-tick decision trace (`0 B/tick` when off); pure-managed `Atlantis.Animation.Authoring` validated end-to-end on transition authoring.
- **Non-Goals:** New binary `.askin`/`.aanim` formats (`A1`), C ABI changes (`A4`), Avalonia UI panels (`A2`–`A3`), MCP/CLI servers (`A3`), 1D blend trees (`A4`), bone masks/sockets (`A5`), or shader/RHI/Renderer changes.

## Requirements

### Functional

- **R1 (Clip Binding Diagnostics & Late Binding):**
  - `AnimatorHost` tracks per-state binding status (`Unbound`, `Bound`, `Missing`, `Ambiguous`). Missing or duplicate-named clips emit `AnimationBindingDiagnostic` (with candidate durations on ambiguity) and never dispatch timeline events using a fabricated `1.0 s` duration.
  - When `GetClipCount(entity)` transitions from `0` to `> 0` (late async arrival), `AnimatorHost` re-resolves states automatically.
  - Native `AnimationHost::playAnimation` rejects ambiguous duplicate clip names (`matchCount != 1`) with a warning instead of picking the first match.
- **R2 (Multi-Loop Events, ExitTime Boundary & Stable Ordering):**
  - `AnimationGraphBuilder.AddState` stably preserves definition order for simultaneous `NormalizedTime` events.
  - `AnimatorHost` tracks `(CompletedLoops, StateTimeSeconds)` so multi-loop steps fire every crossed cycle `(prevNorm, 1]` + intermediate `[0, 1]` + final `[0, currNorm]` in deterministic order (e.g. `1 s` loop with events at `0.25`/`0.75` advancing from `0.9` by `2.4 s` fires `5` events).
  - Exit-time comparison uses total normalized progress `CompletedLoops + Phase >= ExitTimeNormalized`, so `ExitTime == 1.0` exits on loop completion and near-`1` thresholds hit even when stepped across wrap.
- **R3 (Single-Step Ownership & Duplicate-Step Diagnostics):**
  - `SystemScheduler.AddAnimators` supports multiple `AnimatorHost` instances (unique deterministic names `"Atlantis.Animator"`, `"Atlantis.Animator#2"`, ...) and routes all `stepAnimationView: true` requests through one deduplicated post-animator step pass.
  - Inside fixed-tick scope (`GameHost` & `ReplayRunner`), `IAnimationView.Step` executes at most once per tick; duplicate manual/auto calls are suppressed and record an `AnimationStepDiagnostic` (`DuplicateStepInTick`, tick, duplicate count). Outside fixed-tick scope (e.g. `OnUpdate` / standalone unit tests), existing behavior is preserved.
- **R4 (Deactivation Pause & Resume Parity):**
  - Native `AnimationHost::stepAnimations` accepts an optional zero-alloc active-entity predicate (`RuntimeApplication` passes `!isEntityInactive(id)`).
  - `HeadlessAnimationView` skips inactive entities when bound to `HeadlessWorldView` inside `ReplayRunner` (zero extra `IWorldView` probe calls, `0 B/tick`).
  - Deactivating an entity for 60 ticks freezes both logical and visual playback; resuming continues seamlessly without jumping.
- **R5 (Blend Source Speed & Interrupt Continuity):**
  - Native `EntityAnimator` (and `HeadlessAnimationView`) tracks `prevSpeed` independently from the target clip's speed.
  - Interrupting an active cross-fade (`A → B` interrupted by `C` with `blendDuration > 0`) snapshots the current blended local pose into one reusable per-animator buffer (`frozenFromPose` / `frozenFromNode`) and fades cleanly from that snapshot to `C` with zero visual pop; non-looping target clip completion still clears all blend state cleanly.
- **R6 (Opt-In Per-Tick Decision Trace):**
  - `AnimatorHost` accepts an optional `AnimatorTraceRecorder` (bounded ring buffer, default `300` ticks) recording per-tick state, normalized time, loop count, clip duration, emitted events, and candidate transition evaluations (`SelfTransitionDisabled`, `ExitTimeNotReached`, `ConditionFailed`, `PreemptedByHigherPriority`, or winning). Zero overhead (`0 B/tick`) when `null`.
- **R7 (`Atlantis.Animation.Authoring` Core):**
  - Pure-managed, zero-NuGet, zero-Avalonia, zero-`Atlantis.Engine` library (`src/csharp/Atlantis.Animation.Authoring/`), forbidden in runtime/game projects via `tests/csharp/check_csharp_rules.cmake`.
  - Versioned `AnimationControllerDocument` (`atlantis.anim_controller/1`) separating semantic data from graph layout, using stable object IDs and fixed units (`seconds`, normalized `[0, 1]`), canonical JSON codec, and layout-invariant semantic hash.
  - Closed operation set (`Add/Remove/Set*` for parameters, states, transitions with optional `ExpectedValue`, state events, and locks), structured diagnostics (`code/objectId/field/tick/expected/actual/suggestion`), host/caller narrowing `AnimScope`, isolated clone `Validate` / `PreviewDiff` (zero mutation), atomic `Commit` with `ExpectedRevision` (`StaleRevision`) and idempotent `RequestId` (`RequestIdConflict` on payload mismatch), forward-revision selective `Undo` / `Redo` (preserving independent edits, blocking dependency deletion), explicit atomic `Save` with external disk modification check, and fixed-step `AnimationInputScript` (`atlantis.anim_input_script/1`).

### Non-functional

- **Performance & Memory:** Steady-state `AnimatorHost` + `HeadlessAnimationView` + `EventBus` remains `0 B/tick` when trace is disabled; native GPU crowd cache (`> 16` threshold) and `0 B` static-scene path remain unchanged.
- **Compatibility:** Existing `IAnimationView`, `AnimationGraphBuilder`, `Play`, `PlayBatch`, C ABI `v1.12`, and legacy tests remain source- and behavior-compatible.

## Architectural Impact

**Yes** — introduces the pure-managed `Atlantis.Animation.Authoring` assembly boundary (mirroring `Atlantis.Ui.Authoring` / ADR 0278) and formalizes fixed-tick single-step ownership, native active-entity filtering, single-snapshot interrupt blending, and opt-in trace recording. Recorded in [ADR 0308](../adr/0308-animation-v1-a0-clock-determinism-and-authoring-foundation.md). Zero C ABI, shader, RHI, Renderer, or NuGet changes.

## Alternatives Considered

See [ADR 0308](../adr/0308-animation-v1-a0-clock-determinism-and-authoring-foundation.md).

## Testing & Verification Plan

- **C++ (`atlantis_runtime_tests`, `atlantis_runtime_gpu_tests`, `atlantis_asset_system_tests`):** Ambiguous clip rejection, inactive-entity pause/resume freeze, independent `prevSpeed` blending, `A → B → C` zero-pop interrupt snapshot, short non-loop clip end cleanup, and existing GPU capture/skinning tests (`VVL=0`).
- **C# (`Atlantis.Engine.Tests`, new `Atlantis.Animation.Tests`, `check_csharp_rules.cmake`):** Binding diagnostics & late arrival, 5-event multi-loop wrap, `ExitTime == 1` & near-`1` wrap exit, stable same-time event order, 2-Host + direct-play single-step + duplicate-step diagnostic, 60-tick deactivation sync, `0 B/tick` steady-state regression, per-tick trace parity, and full `Atlantis.Animation.Authoring` transition preview/commit/retry/conflict/lock/scope/selective-undo/save/input-script matrix.
- **Live & Gate:** `animation-headless`, `anim-sm-async-assets`, `live-animation`, `live-anim-sm-async-assets` (`VVL=0`), and `atlantis_runtime --gate --applies` / `--gate --json` on Release.
