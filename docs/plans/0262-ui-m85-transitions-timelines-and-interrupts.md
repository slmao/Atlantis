# Plan 0262: UI-M8.5 Transitions, Keyframe Timelines, Easing, Preview Scrubbing & Interrupt Rules

- **Spec:** [Spec 0262](../specs/0262-ui-m85-transitions-timelines-and-interrupts.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-21 (approved Spec 0262, ADR 0299, and Plan 0262 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement multi-keyframe visual timeline tracks, 8 easing curves, declarative controller/overlay `transitions`, deterministic start/midpoint/end preview scrubbing (`0 B/frame`), explicit interrupt policies with single-shot callbacks and clean reopen reset, undoable Human + AI track editing (`SetAnimation`/`RemoveAnimation`/`SetTransition`/`RemoveTransition`), Editor Timeline drawer controls, and 3-way verified M8.5 sample tests on branch `feat/0262-ui-m85-transitions-timelines-and-interrupts` with zero C++/shader/C ABI/NuGet changes.

## Milestones / Task Breakdown

1. **Core Keyframe Timelines, Transitions & Single-Shot Player (`Atlantis.Ui.Core`):**
   - Extend `UiAnimationDefinition.cs` with `UiKeyframe`, `UiInterruptPolicy`, 8 `UiEasingKind` curves, `UiTransitionDefinition`, `UiAnimationEndReason`, `UiAnimationCompletedEvent`, and `onComplete`/`onCancel` action names (R1).
   - Extend `UiDocument.cs`, `UiDocumentCodec.cs` (parse/serialize `keyframes`, `trackId`, `interrupt`, `onComplete`, `onCancel`, and top-level `transitions` omitted when empty), and `UiDocumentValidator.cs` (animation & transition validation) (R1).
   - Upgrade `UiAnimationPlayer.cs` with growth-only flattened keyframe pool (`0 B/frame`), `SampleAt(name, timeSeconds)`, all 4 `UiInterruptPolicy` modes (`Reset`/`SnapToEnd`/`HoldCurrent`/`BlendFromCurrent`), monotonic play generations, single-shot completion/cancel emission, and silent `Dispose` teardown (R2).
   - Wire automatic controller/overlay transitions, `SampleAnimation`, `TriggerTransition`, `TryGetAnimationDuration`, `AnimationEnded`, and subtree interrupt/reset on overlay close & page switch into `UiInstance.cs` (R2).
2. **Authoring Ops & MCP Shared Schema (`Atlantis.Ui.Authoring`):**
   - Add `UiOpKind.SetAnimation`, `RemoveAnimation`, `SetTransition`, `RemoveTransition` to `UiOperations.cs`, `UiAuthoringSession.cs` (target lock & scope checks + exact Undo/Redo inverses), and `UiAuthoringProtocol.cs` (R3).
   - Enrich `UiAuthoringServer.HandleDescribe` additively with `animationProperties`, `easingKinds`, `interruptPolicies`, and `transitionTriggers` (closed 9-tool MCP tier unchanged) (R3).
3. **Editor Model & Timeline Drawer (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
   - Extend `UiEditorWorkspaceModel.cs` with undoable `SetAnimation`/`RemoveAnimation`/`SetTransition`/`RemoveTransition` and preview scrubbing (`ScrubAnimation`, `PlayPreviewAnimation`, `AdvancePreviewAnimation`, `StopPreviewAnimation`) sharing Core `UiInstance.SampleAnimation` (R4).
   - Add `Timeline` tab to `UiBottomDrawerPanel.cs` displaying animations, tracks/keyframes, 0%/50%/100% scrub buttons, Play/Stop, and transitions list (R4).
4. **M8.5 Sample Fixture, 3-Way Parity Tests & Verification Gate:**
   - Add `Fixtures/m85_transitions/` (`ui_catalog.json`, `transitions_timeline_m85.ui.json`) and `UiM85TransitionsAndTimelinesTests.cs` (R1–R5).
   - Add Editor & MCP M8.5 tests (`UiEditorTests.cs`, `UiMcpTests.cs`) and Release `0 B` + live Vulkan multi-keyframe animation tests (`Atlantis.Engine.Tests`) (R5).
   - Run full CTest gate, Release `0 B`, live Vulkan `live-ui-batches` (`VVL=0`), Avalonia `--ui-smoke`, `--gate --applies`, and open PR.

## Files / Modules Touched (expected)

- **Core (`src/csharp/Atlantis.Ui.Core/`):**
  - `Animations/UiAnimationDefinition.cs`, `Animations/UiAnimationPlayer.cs`
  - `UiDocument.cs`, `UiDocumentCodec.cs`, `UiDocumentValidator.cs`
  - `Runtime/UiInstance.cs`
- **Authoring (`src/csharp/Atlantis.Ui.Authoring/`):**
  - `UiOperations.cs`, `UiAuthoringSession.cs`, `UiAuthoringProtocol.cs`, `UiAuthoringServer.cs`
- **Editor (`src/editor_app/`):**
  - `Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`
  - `Atlantis.Editor/UiEditor/UiBottomDrawerPanel.cs`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM85TransitionsAndTimelinesTests.cs` (new), `Program.cs`, `Fixtures/m85_transitions/*` (new)
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
  - `docs/specs/0262-ui-m85-transitions-timelines-and-interrupts.md`, `docs/adr/0299-ui-m85-keyframe-timelines-transitions-and-single-shot-interrupts.md`, `docs/plans/0262-ui-m85-transitions-timelines-and-interrupts.md`, `docs/specs/README.md`

## Sequencing & Dependencies

1. Core timeline/transition types, codec, validator, zero-alloc player, and `UiInstance` hooks land first.
2. Authoring operations (`SetAnimation`/`RemoveAnimation`/`SetTransition`/`RemoveTransition`) and `ui.describe` schema enums land next.
3. Editor headless scrubbing/ops and `Timeline` drawer tab consume the finalized Core/Authoring APIs.
4. Fixture set, unit/Editor/MCP tests, Release `0 B`, live Vulkan, and Avalonia smoke gates run last.

## Verification Checklist

- [x] Unit tests (`Atlantis.Ui.Tests`): multi-keyframe tracks across all 8 easings, exact Editor-scrub vs runtime parity at start/midpoint/end, all 4 interrupt policies (`Reset`/`SnapToEnd`/`HoldCurrent`/`BlendFromCurrent`), mid-play page switch / overlay close / `Dispose()` zero duplicate callbacks & clean next-open initial state, `ReducedMotion`, and `T01` round-trip (`csharp: ui-m7-stability` + standalone `ui-m85-transitions` PASS).
- [x] Headless integration tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`): Editor timeline scrub parity + undoable `SetAnimation`/`SetTransition`, MCP `ui.describe` animation schemas, AI editing an existing track via `ui.preview_diff`/`ui.commit` + locked-target refusal, human handoff editing the same track, save/reopen, and closed 9-tool tier preserved (`editor_app: camera convention` 1/1 PASS; `mcp: ui authoring tools` PASS).
- [x] Live Vulkan & Release zero-alloc (`Atlantis.Engine.Tests`): Release `0 B/frame` steady-state `AdvanceAnimations` + `BuildBatches` on `transitions_timeline_m85.ui.json` (`Atlantis.Engine.Tests [ui-m7-runtime]: PASS` in Release), live Vulkan `live-ui-batches` (`VVL=0`, PASS), plus Avalonia `--ui-smoke` (`exit=0`).
- [x] Rules & regressions: `csharp: rules`, `editor_app: package policy*`, `mcp: package policy*`, all `csharp: ui-*`, `editor_app:*` (`camera convention`, `headless smoke`, `integration on the default scene`), `mcp: ui` (24/24 CTests PASS), and `--gate --applies` (`{"applies":false,"matched":[]}`).

## Rollback Plan

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
