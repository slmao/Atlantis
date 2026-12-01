# Spec 0162: Game View and In-Editor Playtest V1

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-01
- **Related Plan:** [Plan 0162](../plans/0162-editor-playtest.md)
- **Approval:** Maintainer approved `efd2e9b7` on 2026-12-01 in [PR #487](https://github.com/slmao/Atlantis/pull/487#issuecomment-7312389750)
- **Related ADR:** [ADR-0204](../adr/0204-hosted-playtest-view-ownership.md) (Accepted)

## Summary

Let a level author walk through the current applied hand-authored scene from a
chosen camera in the existing Editor window. Stop returns to editing with the
previous view, selection, drafts and history. The walk is an observation mode.

## Motivation / Problem Statement

Editor Play currently resumes the Runtime's frame command processing. Pause
holds command application and scene reload, while Step advances that work for
one frame. The normal presentation loop continues while paused. The Editor's
existing camera navigation is an editing tool. Its camera override can also
affect an ordinary Runtime capture. Neither mechanism alone provides a
first-person walk with a predictable start, input ownership and an isolated view.

## Goals

- Start, walk, release input and stop inside the current Editor.
- Observe placement and scale from a reproducible start in the latest confirmed
  authoring projection. Carry no movement into the next Play.
- Preserve the editing session across healthy entry and exit. Keep ordinary
  clients' queries and captures on their existing paths.

## Non-Goals

Collision, gravity, gameplay simulation controls, player entities, a forked
World, separate game process or tab, saved start settings, multi-window play,
configurable controls and blockout tools.

## Requirements

### Functional

- **R1 — Start and projection.** Play is available in an owned, embedded
  perspective viewport with a hand-authored document and a confirmed successful
  Apply matching the current document identity, revision and Runtime projection
  generation. A revision changed since Apply, a pending/failed/unknown Apply,
  or startup with no proven successful Apply requires the existing explicit
  Apply flow before Play. Applied but unsaved edits and unsubmitted Inspector
  text are allowed. Show the start camera and actionable refusal reason.
- **R2 — Movement and input.** The game image is shown on entry. Click inside
  the hosted view to take input, use W/A/S/D and mouse look, and press Esc to
  release input. Stop is available without owning the pointer. Input release
  clears held keys and pending movement on capture or focus loss and lifecycle
  changes. Play keeps the existing Runtime pause state.
- **R3 — Preservation.** Play, movement and Stop perform no authoring writes,
  save, Apply, history change or selection edit. Preserve edit camera, local
  visibility controls, selection, draft text and caret on healthy Stop. While
  active, inhibit the owning Editor's editing and viewport gestures, including
  already queued inputs from the previous mode. If an external edit or session
  change invalidates that context, release input and follow existing Editor
  invalidation and draft protection rules.
- **R4 — Shared isolation.** The hosted presentation uses the play pose and
  shows the full applied scene without edit aids. Existing editing camera,
  overlay, visibility, and ordinary captures, reports and query contracts remain
  available under their current rules. One connection owns a playable view at
  a time. A stale command, response or projection cannot revive an ended view.

### Non-functional

- Render using the existing perspective camera, extraction and RenderGraph.
  No second World, render target or scene asset load is needed.
- Reuse the viewport's current input host and transport. Bound outbound motion
  work to one request in flight, at most 30 pose sends per second and one
  coalesced latest pose. No per-frame RPC or pose send when idle.
- Windows hosted Editor is the interactive target. Existing standalone,
  headless and Android entry points retain their behavior.

## Proposed Design

**Start.** The Editor shows the session-local Play Start in Scene. “Use Selected
Camera as Play Start” accepts a single current Camera node, identified by
document lifetime, node incarnation and GUID. “Use Active Camera” clears the
explicit choice. Runtime resolves the start in the proved applied projection,
including when the user uses the active camera by default. An explicit start
that was deleted, replaced, or cannot be resolved is refused with guidance.
There is no silent fallback. Start at the camera's world-space eye position
with its perspective lens. Use its direction with world-up, strip roll and
reject an indeterminate horizontal heading. Retain the active scene camera's
exposure, fog and Bloom. Start every Play from the resolved seed.

**Walk.** W/A/S/D move on the world-horizontal plane at 2 world units per second
with normalized diagonal movement, at the start eye height. Mouse look changes
yaw and pitch, clamped to ±89°. Integrate monotonic elapsed time, capped at
50 ms per sample, with no elapsed-time catch-up. Use the current hosted
application's input route. After the initiating click is released and native
capture verified free, the Editor may capture input on its own viewport host.
The launch click never becomes an edit or view gesture. Release locally on Esc,
focus or capture loss, deactivation, minimize, window geometry or DPI changes,
session changes and close or disconnect. Require an explicit click to recapture.
One route handles each physical event; no global hooks or capture outside the
foreground host. The S2 hardware gate validates this ownership and release.

**Mode and settlement.** Toolbar Play becomes Stop during the local play
intent. Surface Ready, Input Captured, Starting or Stopping and the current
start in the existing viewport UI. Keep previous Resume/Pause/Step operations
available from Scene → Runtime in Edit. Block admission while an edit drag,
modal, transaction, handoff or other unsettled edit is active, or the viewport
cannot present. Block editing keyboard shortcuts and frame controls during Play.
End Play before running a document close or scene-switch action, then use the
existing leave guard. Preserve the Inspector draft through the initiating focus
transition using the existing draft guards. Confirm mode changes against the
correct connection, intent and a presented frame. Release input before Stop's
network round trip. Reenable editing once the ordinary view is presented and
the Worker confirms the editing context. Reconcile unknown results by status
for the same intent, with input released while unresolved. The ordinary edit
view and its policy remain parked during
play so restoring them does not depend on undoing camera or overlay writes.
Other clients can independently change the shared World under existing rules;
this mode does not roll back their work. An observed incompatible authoring or
projection change ends play and uses the current edit context.

## Architectural Impact

[ADR-0204](../adr/0204-hosted-playtest-view-ownership.md) proposes an additive
shared RuntimeControl call and a connection-owned presentation layer. Remote
handles connection identity, Runtime owns the layer and Editor owns input.
No changes to scene or asset formats, rendering algorithms, dependencies or
Renderer/RHI boundaries are proposed.

## Alternatives Considered

See [ADR-0204](../adr/0204-hosted-playtest-view-ownership.md#alternatives-considered).

## Testing & Verification Plan

Use the real hosted Windows 100% viewport to validate input admission and
release first. Then use the textured storefront and scene round trip in
[Plan 0162](../plans/0162-editor-playtest.md#verification-checklist). Verify
shared-client compatibility, stale intents and view isolation with focused
tests and a second ordinary client. Follow the existing
[testing strategy](../process/testing-strategy.md) for Vulkan and applicable
graphics, platform and performance checks.

## Risks & Open Questions

The Runtime child already
participates in native pointer capture and forwards input to its Editor parent.
The Editor host's input ownership and return to ordinary picking and Gizmo
must be proved on Windows before the rest of the workflow proceeds.

## Out of Scope / Future Work

Collisions, traversable blockout, authoring player starts and full gameplay
simulation are separate milestone decisions.
