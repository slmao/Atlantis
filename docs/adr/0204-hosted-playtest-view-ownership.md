# ADR 0204: Connection-Owned Playtest View for the Hosted Editor

- **Status:** Accepted
- **Date:** 2026-12-01
- **Deciders:** Atlantis maintainer
- **Acceptance:** Maintainer accepted `efd2e9b7` on 2026-12-01 in [PR #487](https://github.com/slmao/Atlantis/pull/487#issuecomment-7312389750).
- **Related Spec:** [Spec 0162](../specs/0162-editor-playtest.md)

## Context

The Editor embeds its Runtime child using [ADR-0126](0126-viewport-embedding-and-input-routing.md).
[ADR-0128](0128-remote-viewport-camera-and-raycast.md) provides a Runtime-wide
ordinary camera override. The ordinary offscreen PNG and frame report resolve
that camera. [ADR-0185](0185-hosted-viewport-presentation-policy.md) already scopes
temporary visibility and picking to the hosted view. A walk needs a temporary
camera and input owner without becoming the ordinary camera, authoring a player
or changing frame command application.

## Decision

- **D1 — Ownership.** Use the currently applied Runtime scene and existing
  render pipeline. The Windows child-window presentation alone can use a play view.
  While that view presents, it bypasses locally parked visibility/isolation
  and editor overlays. The normal viewport camera and policy are retained.
  Ordinary captures, frame reports, diagnostic views and queries continue to
  resolve their original camera and inputs. The Runtime sets a presentation
  marker only after an accepted present of the corresponding view. An
  out-of-date/skipped present cannot settle a transition.
- **D2 — Shared contract.** Add `control.playtestView` to
  `atlantis.remote/1` with closed `status`, `begin`, `pose` and `end`
  operations. The caller keeps a persistent connection. The Runtime main
  thread owns at most one active lease. Remote provides connection identity
  and disconnect cleanup using the existing request dispatch. The executable
  checks the Authoring Apply proof at Begin using existing authority for
  document identity, revision, Apply ID and generation. Check generation before
  use in the presentation path. Reject Begin if another transition is still
  waiting for its ordinary frame to present. End, replaced projection,
  disconnect or host shutdown clears the play view. No persisted game state.
- **D3 — Identity and settlement.** Begin carries a strictly increasing,
  connection-local intent number, the exact projection witness and an optional
  explicit start GUID. It returns the
  resolved start pose/lens on success, together with the status identity.
  Begin and End settle in dispatch order on the connection. Keep a high-water
  intent number so old Begin requests cannot reopen ended views after result
  eviction. Dispose of it with the connection.
  Pose carries the intent, projection generation and strictly increasing
  sequence. Reject stale, non-finite or invalid world poses before mutation
  and hold the start lens fixed. End applies only to that connection's exact
  intent and is safe to repeat for its retained result. Transition status
  distinguishes pending presentation, presented and refused/invalidated. Status
  reports the owner's matching intent, projection, accepted sequence and presentation
  marker. The marker distinguishes the first successfully presented Play frame
  and the first ordinary frame after End. An active intent and the last
  terminal result for its live owner are sufficient. Retain at most one
  terminal per live connection and release it on disconnect. Older unknown
  results never authorize replay. Other callers may see busy status without
  access to the owner's pose or intent and cannot mutate its view.
- **D4 — Compatibility.** Use explicit refusal outcomes for unknown or stale
  intent/pose, stale projection, invalid start/pose, busy and unavailable
  hosted view. Preserve transport error categories. New clients treat an
  unsupported method as unavailable. Older clients keep their existing
  control and capture behavior. Expose the same operations via RuntimeControl,
  Remote, CLI (persistent REPL), C# SDK and MCP's persistent SDK session.
  Native input and draft protection belong to the Editor and are outside the
  wire. No in-process debug Editor feature and no standalone or headless
  play view.

## Consequences

### Positive

- Walk pose, input and scene document have distinct owners. There is no live
  mode change to roll back in the scene.
- Existing clients can use ordinary queries and captures concurrently.
- Enter and exit can be checked against real presentation of the correct
  intent, including lost RPC replies.

### Negative / Trade-offs

- The preview shares the live applied World. Independent client mutations are
  possible and are not rolled back. A conflicting authoring/projection change
  invalidates the observation context.
- A maintained second camera path is required at the presentation boundary.
  Coverage must guard against accidental reuse in ordinary capture or reports.
- Native input acquisition is dependent on the Windows host/input path and
  must pass S2 before integrating the full workflow.

## Alternatives Considered

- **Reuse the ordinary camera override.** Ordinary grabs and frame report
  matrices would observe the walk and other setters could preempt it.
- **Restart, fork or clone Runtime.** Would add process/World ownership,
  duplicate load and create an authoring projection and restore boundary
  disproportionate to basic observation.
- **Move a scene camera through Edit transactions.** Would write temporary
  positions to scene and history and could require Apply or Save to undo them.
