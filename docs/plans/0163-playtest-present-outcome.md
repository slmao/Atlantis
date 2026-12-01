# Plan 0163: Confirm Play and Stop from the Presented View

- **Spec:** [Spec 0163](../specs/0163-playtest-present-outcome.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer approved Spec/Plan 0163 and J1–J4 at `8090cfcd` on 2026-12-01 in [PR #489](https://github.com/slmao/Atlantis/pull/489#issuecomment-7313285490). Continuation in #488 authorized after merge `11f55b3b`.
- **ADR:** [ADR-0205](../adr/0205-presentation-acceptance-outcome.md)
- **Continuation:** [Plan 0162](0162-editor-playtest.md) in [PR #488](https://github.com/slmao/Atlantis/pull/488)

## Objective

Remove the S2 presentation confirmation blocker in #488 and complete the
approved 0162 workflow in the same implementation PR.

## Milestones / Task Breakdown

1. **Joint review.** Resolve J1–J4, approve this Spec/Plan, accept ADR-0205
   and have the maintainer merge the design PR.
2. **0162 S2 continuation.** Integrate the merged design from current
   `main` into #488. Map the Vulkan results and wire the normalized RHI
   result to the 0162 frame-thread marker. Run the focused result and
   Play/Stop regressions, then pass the approved physical-input gate. If the
   cause cannot be resolved within the approved boundary, preserve the
   evidence, keep #488 a draft and stop dependent work.
3. **0162 S3–S4.** Complete the shared client and storefront workflow and the
   applicable final-candidate checks under the original Plan. Preserve
   valid evidence and link each applicable gate. Make #488 review-ready
   only after the applicable checks and Windows acceptance pass.

## Files / Modules Touched (additional scope for #488)

| Boundary | Files |
| --- | --- |
| RHI and Vulkan | `src/rhi/include/atlantis/rhi/presentation.h` and `src/vulkan_backend/src/vulkan_presentation.{h,cpp}`. Define the outcome beside the RHI operation and keep the Vulkan mapping private. |
| Runtime | Use the original 0162 Runtime and control-host files for settlement, including `src/runtime/src/runtime_application.cpp` at frame selection and present return. No new runtime flag or endpoint. |
| Tests | Add mapping/recreation coverage to `tests/vulkan_backend/presentation_logic_tests.cpp`. Use the already scoped `tests/runtime/runtime_control_tests.cpp` for the two transition regressions, and existing GPU presentation and child-window checks for integration. |
| Callers and evidence | Build existing Runtime, presentation tests and frame-execution and minimal-renderer demos against the signature. Existing callers using only the error channel need no edits. Place selected real Windows evidence in the existing 0162 evidence location. |

## Sequencing & Dependencies

This supplement is a prerequisite for resuming #488. Reuse the existing
windowed RenderGraph path and 0162 connection, intent and projection
contracts. Settle the focused regressions before the native S2 gate.
Measure the final storefront workflow after S2 passes.

## Verification Checklist

- [ ] **Backend mapping (R1).** Check accepted, suboptimal accepted,
  out-of-date and existing error mapping at the production classification
  point. Check recreation on the next acquire for both resize outcomes.
  Run existing Vulkan presentation/GPU checks with Validation Layers.
- [ ] **Play transition (R2, R3).** Begin Play for a settled projection.
  Return out-of-date on a frame drawn for that request. Confirm Play remains
  pending, its marker is absent and input is unavailable. Skip an acquire
  and verify there is still no marker. After recreation, present an accepted
  frame for the current Game intent and projection. It settles once, and
  subsequent accepted frames keep its first marker.
- [ ] **Stop transition (R2, R3).** From active Game, Stop releases game input
  immediately. Return out-of-date on the first ordinary frame. Confirm Stop
  remains pending and edit picking and Gizmo are inhibited. After recreation,
  the first accepted ordinary frame for that Stop can settle and allow
  interaction after revalidation. The old Game frame cannot settle Stop.
- [ ] **Stale matching evidence (R2).** Exercise an accepted frame for a
  different intent, owner, mode or projection. It cannot settle either
  transition. Include an invalidation before a later accepted result.
  Drive the Runtime's production settlement logic using controlled results
  at its present boundary. Do not introduce a production fault-injection
  switch or depend on a driver yielding an out-of-date result on demand.
- [ ] **Native Windows 100% and two storefront trials (R3).** Pass 0162 S2
  with real mouse and keyboard for capture, Esc and Stop. Verify ordinary
  picking and Gizmo recovery. Then Play and walk the textured storefront,
  Stop, adjust an object's placement and let Apply settle, then Play and
  Stop again. Verify the second Play sees the settled placement and that
  edit camera, selection, draft, unsaved state and history restore on each
  healthy Stop. Collect native screenshots or video and two enter/exit
  timing pairs using the agreed acknowledgement boundary.
- [ ] **Final verification.** Retain Plan 0162's shared-client and output
  isolation checks, affected Windows and Android build/package assessment,
  Vulkan/headless/image checks and final-diff performance applicability.
  Run the original protocol for selected gates and preserve the verdicts.

## Joint Review Decisions

- **J1:** Approve the accepted/out-of-date RHI return and Vulkan mapping,
  with current acquire and recreation behavior.
- **J2:** Confirm Play and Stop settlement only from the first accepted frame
  matching the still-current transition. A skipped, out-of-date or stale
  frame cannot settle it.
- **J3:** Keep immediate game input release on Stop and restore editing only
  after its ordinary frame and edit context are confirmed. Keep the two
  deterministic regressions and real Windows input as distinct evidence.
- **J4:** After approval and maintainer merge, authorize this repair and
  continuation of 0162 S2–S4 in #488, including routine fixes and final gates.

## Rollback Plan

Revert the present outcome and its 0162 settlement consumer together.
The old empty success cannot support an enabled 0162 transition marker.
No stored data requires migration.

## Definition of Done

Follow the [definition of done](../process/definition-of-done.md). Keep the
original implementation PR in draft while a required gate remains open.
