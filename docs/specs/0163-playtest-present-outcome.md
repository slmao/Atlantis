# Spec 0163: Confirm Play and Stop from the Presented View

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-01
- **Approval:** Maintainer approved `8090cfcd` on 2026-12-01 in [PR #489](https://github.com/slmao/Atlantis/pull/489#issuecomment-7313285490)
- **Related Plan:** [Plan 0163](../plans/0163-playtest-present-outcome.md)
- **Related ADR:** [ADR-0205](../adr/0205-presentation-acceptance-outcome.md) (Accepted)
- **Supplement to:** [Spec 0162](0162-editor-playtest.md) and [implementation PR #488](https://github.com/slmao/Atlantis/pull/488)
- **Design baseline:** `8cc13338` on `main`

## Summary

Expose whether a windowed present was accepted so the Runtime can settle
Play and Stop on the correct frame. Keep the existing swapchain recreation
and frame ownership rules.

## Motivation / Problem Statement

[ADR-0204](../adr/0204-hosted-playtest-view-ownership.md) requires evidence
that the corresponding view was presented. Today, Vulkan success and an
out-of-date present both return empty success to the Runtime. A Play or
Stop marker based on that return alone could claim that the new view is
ready while the previous image is still visible.

## Goals

- Distinguish an accepted present from a recoverable out-of-date present.
- Apply that distinction to both 0162 transition markers.
- Resume the approved 0162 workflow on #488 after this design is approved
  and merged.

## Non-Goals

New WSI extensions or display timestamps, new swapchain policy, frame loop
restructuring, or a change to existing input or shared wire contracts.

## Requirements

- **R1 — Present outcome and recovery.** The RHI returns a backend-neutral
  outcome for accepted or out-of-date present. The Vulkan backend keeps
  current borrow consumption and error classification. Out-of-date and
  suboptimal still request recreation at the next acquire. No immediate
  retry, extra GPU synchronization or new allocation.
- **R2 — Match the rendered frame.** At draw time, the Runtime associates
  a pending transition with its connection, intent, projection generation
  and target mode (Game for Play, ordinary view for Stop). Only the first
  accepted present bound to that still-current transition settles it.
  An out-of-date present, skipped frame or other intent, mode or generation
  leaves it unconfirmed. On cancellation, disconnect or invalidation,
  follow 0162 and prevent later frames from confirming the old intent.
- **R3 — Input and reporting.** While Play is pending, game input cannot be
  captured. Stop releases game input immediately and resumes edit picking,
  Gizmo and edit interaction after the matching ordinary frame settles and
  the editing context is reconfirmed. The existing 0162 timing uses the
  Editor's receipt of the accepted-present marker and input readiness,
  with no claim to measure display scan-out.

## Proposed Design

Use the existing frame-thread present call and record the frame's transition
identity when its view is chosen. Let the ordinary next acquire handle any
recreation. Successful presentation of a newly acquired, matching frame can
then settle the request. Apply the new outcome only to the 0162 marker.
Legacy counters, visibility/picking behavior outside the transition and
offscreen capture are outside this change.

## Architectural Impact

[ADR-0205](../adr/0205-presentation-acceptance-outcome.md) refines the public
RHI `Presentation::present` return value from
[ADR-0019](../adr/0019-presentation-acquire-present-and-rendertarget-frame-borrow-contract.md)
and supplies the evidence required by ADR-0204 D1. The renderer, RenderGraph,
platform ownership, threading and client protocol stay within existing
boundaries.

## Alternatives Considered

See [ADR-0205](../adr/0205-presentation-acceptance-outcome.md#alternatives-considered).

## Testing & Verification Plan

[Plan 0163](../plans/0163-playtest-present-outcome.md#verification-checklist)
requires independent Play and Stop regressions for the first matching frame
after recreation, the actual hosted Windows 100% interaction, the two
storefront trials, and applicable graphics and performance checks.

## Risks & Open Questions

A resize alone does not guarantee the driver will
return out-of-date on any particular call. Exercise that outcome deterministically
in the regression and verify the real input and viewing workflow separately.

## Out of Scope / Future Work

Display completion telemetry and presentation policy changes remain separate work.
