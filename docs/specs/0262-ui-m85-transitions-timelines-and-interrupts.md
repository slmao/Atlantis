# Spec 0262: UI-M8.5 Transitions, Keyframe Timelines, Easing, Preview Scrubbing & Interrupt Rules

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-21
- **Related Plan(s):** [Plan 0262](../plans/0262-ui-m85-transitions-timelines-and-interrupts.md)
- **Approval:** slmao, 2026-12-21 (joint Spec 0262 + ADR 0299 + Plan 0262 sign-off)
- **Related ADR(s):** [ADR 0299](../adr/0299-ui-m85-keyframe-timelines-transitions-and-single-shot-interrupts.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Extends Atlantis UI (`atlantis.ui/1`, zero C++/shader/C ABI/NuGet changes, closed 9-tool `ui.*` MCP tier unchanged) with **M8.5 Transitions & Keyframe Timelines**: multi-keyframe visual-channel tracks with extended easing curves, declarative state/overlay `transitions`, deterministic start/midpoint/end timeline scrubbing shared between Editor preview and live runtime (`0 B/frame`), explicit interrupt policies (`reset`/`snapToEnd`/`holdCurrent`/`blendFromCurrent`) with single-shot completion/cancel callbacks that never duplicate across page switches or disposal, and undoable Human + AI track editing (`SetAnimation`/`RemoveAnimation`/`SetTransition`/`RemoveTransition`) over the single-writer session.

## Motivation / Problem Statement

After M8.4 (`PR #671`), Atlantis has basic 2-point `from`/`to` visual animations (`UiAnimationDefinition`/`UiAnimationPlayer`) with 3 easings, but lacks multi-keyframe timelines, declarative controller/overlay `Transition` bindings, interrupt policies, deterministic completion/cancel callbacks, timeline preview scrubbing in the Editor, and authoring operations letting designers and AI safely co-edit the same animation track. Per Blueprint Chapter 21 (M8.5), preview and live game must match at start, midpoint, and end; switching pages or disposing during playback must never fire duplicate callbacks; and reopening must always start cleanly from the agreed initial state.

## Goals

- Extend `UiTweenTrack` & `UiAnimationDefinition` additively with multi-keyframe `keyframes` (`time`, `value`, per-segment `easing`), expanded easing curves (`linear`, `easeOutCubic`, `easeInOutCubic`, `easeInCubic`, `easeOutQuad`, `easeInQuad`, `easeOutBack`, `step`), `interrupt` policy, and `onComplete`/`onCancel` action callbacks while remaining 100% compatible with existing 2-point `from`/`to` animations.
- Add top-level declarative `transitions` linking controller page changes and overlay open/close transitions (`Window`/`Popup`/`Modal`) to named animations with deterministic reset-on-reopen semantics.
- Guarantee exact start/midpoint/end parity between Editor preview scrubbing (`SampleAnimation`) and runtime `AdvanceAnimations` at `0 B/frame` steady state.
- Guarantee single-shot terminal callbacks (at most one `Completed` OR `Cancelled`/`Interrupted` notification per play generation; zero duplicate or post-dispose callbacks) and clean initial-state reset when reopening after interruption.
- Enable Human (Editor Timeline drawer + workspace API) and AI (closed 9-tool MCP `ui.preview_diff`/`ui.commit`) to edit the same track atomically with lock/scope protection and forward-revision Undo/Redo.

## Non-Goals

- Layout-mutating (geometry/reflow) keyframe tracks (animations remain strictly visual-channel per ADR 0286), skeletal/2D bone animation, physics springs, or drag-and-drop/gamepad input (`M8.6`).

## Requirements

### Functional

- **R1 (Multi-Keyframe Timelines, Easing Curves & Declarative Transitions):**
  - Add `UiKeyframe` (`time`, `value`, optional per-segment `easing`), optional stable `trackId`, extended `UiEasingKind` (`Linear`, `EaseOutCubic`, `EaseInOutCubic`, `EaseInCubic`, `EaseOutQuad`, `EaseInQuad`, `EaseOutBack`, `Step`), `UiInterruptPolicy` (`Reset`, `SnapToEnd`, `HoldCurrent`, `BlendFromCurrent`), and optional `onComplete`/`onCancel` action names on `UiAnimationDefinition`.
  - Add `UiTransitionDefinition` (`name`, `trigger`: `"controller"`/`"overlay"`/`"manual"`, `source`, optional `fromState`, `toState`, `animation`, `interrupt`, `resetOnReopen`) as an additive `"transitions"` array on `UiDocument` (omitted when empty so existing M1–M8.4 documents remain byte-identical).
  - Validate animations & transitions in `UiDocumentValidator` (positive duration, non-empty valid targets, monotonic keyframe times, matching value kinds, valid transition triggers/animations/sources, and action port checks when catalog attached).
- **R2 (Deterministic Scrubbing, Interrupt Policies & Single-Shot Callbacks):**
  - Flatten keyframes into pre-allocated value-type pools inside `UiAnimationPlayer` so `Advance(dt)` and `SampleAt(name, timeSeconds)` run at `0 B/frame` steady state with identical evaluation math.
  - Enforce monotonic play generations and single-shot terminal delivery (`UiAnimationEndReason`: `Completed`, `Interrupted`, `Cancelled`, `Disposed`): natural finish emits `onComplete` once; mid-play stop/re-play/page-switch/overlay-close applies `InterruptPolicy` (`Reset` clears overrides, `SnapToEnd` snaps to final keyframe, `HoldCurrent` preserves current value, `BlendFromCurrent` starts the replacing track from the live rendered value) and emits `onCancel` at most once (zero emissions after completion or after `Dispose()`).
  - Wire automatic transition playback into `UiInstance.SetControllerPage`, `OpenOverlay`/`CloseOverlay`, and binding-driven overlay transitions; when `resetOnReopen` is true or a subtree hides/closes mid-animation, cancel active subtree tracks and reset overrides so the next open starts cleanly from the agreed initial state.
  - Expose `SampleAnimation(string name, float timeSeconds)`, `TryGetAnimationDuration(string name, out float duration)`, `TriggerTransition(string transitionName)`, and `event Action<UiAnimationCompletedEvent>? AnimationEnded` on `UiInstance`.
- **R3 (Undoable Human + AI Track Editing & Lock/Scope Guards):**
  - Add `UiOpKind.SetAnimation`, `RemoveAnimation`, `SetTransition`, `RemoveTransition` to `UiOperations`, `UiAuthoringSession`, and `UiAuthoringProtocol` with exact Undo/Redo inverses, semantic diff entries, and lock (`Style`/`Subtree`) + `UiEditScope` validation on every track target.
  - Preserve the closed 9-tool `ui.*` MCP tier: add `animationProperties`, `easingKinds`, `interruptPolicies`, and `transitionTriggers` schema arrays to `ui.describe`; accept `setAnimation`/`removeAnimation`/`setTransition`/`removeTransition` inside `ui.preview_diff` and `ui.commit`.
- **R4 (Editor Timeline Preview & Editing):**
  - Extend `UiEditorWorkspaceModel` with `SetAnimation`, `RemoveAnimation`, `SetTransition`, `RemoveTransition`, `ScrubAnimation(name, timeSeconds)`, `PlayPreviewAnimation(name)`, `AdvancePreviewAnimation(dt)`, and `StopPreviewAnimation()` consuming the identical Core `UiInstance.SampleAnimation`/`AdvanceAnimations` path.
  - Add a compact `Timeline` tab in `UiBottomDrawerPanel` displaying document animations, tracks/keyframes, easing/interrupt badges, 0%/50%/100% scrubber controls, Play/Stop, and transitions list.
- **R5 (3-Way Parity Sample & Verification):**
  - Add saveable M8.5 fixture (`m85_transitions/transitions_timeline_m85.ui.json` + `ui_catalog.json`) exercising page-switch controller transitions, overlay open/close transitions, multi-keyframe tracks, and interrupt/reopen reset — verified across manual Editor authoring + timeline scrub parity (start/midpoint/end vs runtime), independent AI MCP track editing, human handoff editing the same track, `T01` round-trip, Release `0 B/frame`, live Vulkan (`VVL=0`), and Avalonia `--ui-smoke`.

### Non-functional

- **Performance:** Steady-state `UiInstance.AdvanceAnimations(dt)` + `BuildBatches()` with active multi-keyframe timelines stays `0 B/frame` in Release.
- **Compatibility:** Existing M1–M8.4 documents and 2-point `from`/`to` animations remain byte-identical and unchanged.
- **Portability:** Pure managed C#/.NET 10, zero NuGet additions, zero C++/shader/C ABI changes; Windows & Android compatible.

## Proposed Design

1. **Core Timelines, Transitions & Single-Shot Player (`Atlantis.Ui.Core`):** Extend `UiAnimationDefinition.cs`, `UiAnimationPlayer.cs`, `UiDocument.cs`, `UiDocumentCodec.cs`, `UiDocumentValidator.cs`, and `UiInstance.cs`.
2. **Authoring & MCP Ops (`Atlantis.Ui.Authoring`):** Extend `UiOperations.cs`, `UiAuthoringSession.cs`, `UiAuthoringProtocol.cs`, and `UiAuthoringServer.cs`.
3. **Editor Model & Timeline Drawer (`Atlantis.Editor.Model`, `Atlantis.Editor`):** Extend `UiEditorWorkspaceModel.cs` and `UiBottomDrawerPanel.cs`.

## Architectural Impact

Yes — adds multi-keyframe visual timeline tracks, declarative `transitions` on `atlantis.ui/1`, explicit interrupt policies with single-shot callback generations, deterministic `SampleAt` preview/runtime parity, and 4 undoable authoring ops (`SetAnimation`, `RemoveAnimation`, `SetTransition`, `RemoveTransition`). Recorded in [ADR 0299](../adr/0299-ui-m85-keyframe-timelines-transitions-and-single-shot-interrupts.md). Zero C++/shader/C ABI/NuGet/MCP-tool-count changes.

## Alternatives Considered

- **Separate Editor preview evaluator from runtime player:** Rejected — risks drift between Editor scrubber and live game at midpoint/easing boundaries; routing both through `UiAnimationPlayer.SampleAt` guarantees exact parity.
- **Add dedicated `ui.edit_animation` MCP tools:** Rejected — violates ADR 0285 closed 9-tool tier; carrying animation/transition ops inside `ui.preview_diff`/`ui.commit` reuses OCC, scope, locks, and forward-revision Undo/Redo automatically.

## Testing & Verification Plan

- **Unit tests (`Atlantis.Ui.Tests`):** New `UiM85TransitionsAndTimelinesTests.cs` covering multi-keyframe evaluation across all 8 easings, exact Editor-scrub vs runtime-playback parity at `t=0`, `t=0.5*dur`, `t=dur`, all 4 interrupt policies (`Reset`, `SnapToEnd`, `HoldCurrent`, `BlendFromCurrent`), mid-play page switch / overlay close / `Dispose()` proving zero duplicate callbacks and clean initial-state reset on next open, `ReducedMotion`, and `T01` round-trip.
- **Editor & MCP tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`):** Editor timeline scrub parity + undoable `SetAnimation`/`SetTransition`, MCP `ui.describe` animation/easing/interrupt schemas, AI editing an existing track via `ui.preview_diff`/`ui.commit` + locked-target refusal, human handoff editing the same track, save/reopen, and 9-tool tier check.
- **Runtime / Vulkan / Zero-Alloc (`Atlantis.Engine.Tests`):** Release `0 B/frame` steady-state `AdvanceAnimations` + `BuildBatches` on `transitions_timeline_m85.ui.json`, live Vulkan `live-ui-batches` (`VVL=0`), Avalonia `--ui-smoke` (`exit=0`), and full regression suite + `--gate --applies`.

## Risks & Open Questions

- **Callback suppression on `Dispose()`:** Terminating playing animations during `UiInstance.Dispose()` must never enqueue actions onto a cleared `UiActionQueue` or invoke user callbacks twice; `UiAnimationPlayer.ClearDefinitions(suppressCallbacks: true)` guarantees clean silent teardown.

## Out of Scope / Future Work

M8.6 complex input (drag-and-drop, multi-select, touch-scroll arbitration, gamepad navigation & device switching) and M9 full RPG Inventory playable sample.
