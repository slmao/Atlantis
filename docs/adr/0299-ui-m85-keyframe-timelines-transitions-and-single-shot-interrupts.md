# ADR 0299: UI-M8.5 Keyframe Timelines, Declarative Transitions, and Single-Shot Interrupt Rules

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-21 (joint Spec 0262 + ADR 0299 + Plan 0262 sign-off)
- **Related Spec:** [Spec 0262](../specs/0262-ui-m85-transitions-timelines-and-interrupts.md)

## Context

Atlantis UI (`atlantis.ui/1`) has basic 2-point visual animations (`from`/`to`, 3 easings) in `UiAnimationPlayer`, but lacks multi-keyframe timelines, declarative state/overlay transition triggers, explicit interrupt rules, deterministic start/midpoint/end preview scrubbing, single-shot completion/cancel callbacks, and undoable Human + AI track editing.

## Decision

1. **Additive multi-keyframe tracks & declarative `transitions`:** Extend `UiTweenTrack` with optional `keyframes` (`time`, `value`, per-segment `easing`) and 5 additional curves (`EaseInCubic`, `EaseOutQuad`, `EaseInQuad`, `EaseOutBack`, `Step`), and add top-level `"transitions"` (`controller`/`overlay`/`manual`) on `UiDocument` while keeping existing 2-point animations and documents without transitions byte-identical.
2. **Unified `0 B/frame` keyframe evaluator shared by Editor scrub & live runtime:** `UiAnimationPlayer` flattens keyframes into a growth-only value-type pool and exposes `SampleAt(name, timeSeconds)` alongside `Advance(dt)`. Both Editor preview scrubbing and game playback invoke the identical evaluator so start, midpoint, and end visuals match exactly at `0 B/frame`.
3. **Explicit interrupt policies & generation-guarded single-shot callbacks:** Each `Play` increments a monotonic generation and delivers at most one terminal outcome (`Completed`, `Interrupted`, or `Cancelled`, silent on `Dispose`). `InterruptPolicy` (`Reset`, `SnapToEnd`, `HoldCurrent`, `BlendFromCurrent`) governs interrupted overrides, and `ResetOnReopen` clears target overrides on hide/close/page-switch so reopening always begins from the agreed initial state.
4. **Shared Human + AI track authoring within the closed 9-tool MCP tier:** Add undoable `SetAnimation`, `RemoveAnimation`, `SetTransition`, and `RemoveTransition` operations to `UiAuthoringSession`/`UiAuthoringProtocol` with target lock (`Style`/`Subtree`) and `UiEditScope` checks, plus additive schema enums in `ui.describe`. Zero C++, shader, C ABI, NuGet, or MCP tool-count changes.

## Consequences

### Positive

- Preview and live game match bit-for-bit on sampled visual overrides at start, midpoint, and end.
- Mid-playback page switches, overlay closes, rapid replays, and `Dispose()` never emit duplicate callbacks or leave dirty visual residue on next open.
- Designers and AI agents can safely co-edit the same animation track with OCC revisions, lock protection, dry-run diffs, and Undo/Redo.

### Negative / Trade-offs

- Animations remain restricted to visual channels (`opacity`, `offsetX`, `offsetY`, `scale`, `color`) rather than layout geometry; this preserves `0 B/frame` steady state and zero per-frame layout reflows.
