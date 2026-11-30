# Spec 0160 — Project Workspace and Same-Window Scene Switching V1

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-11-30
- **Design baseline:** `15a3224e` on `main`, maintainer merge of [PR #482](https://github.com/slmao/Atlantis/pull/482).
- **Related Plan:** [Plan 0160](../plans/0160-project-workspace-scene-switch.md)
- **Related ADR:** [ADR-0202](../adr/0202-editor-owned-scene-handoff.md) (Accepted)
- **Approval:** Jointly approved at `239dbdd7` in [PR #483](https://github.com/slmao/Atlantis/pull/483#issuecomment-7279332017). See Plan 0160.

## Summary

Use the existing Saved Scenes tab as a project workspace for opening saved
hand-authored scenes in the same Windows Editor window. The Editor stages the
destination Runtime before relinquishing the current document. A valid build
can open directly. An invalid or unverifiable build has an explanation and an
explicit Build action.

## Current behavior

[0090](0090-saved-scene-build-open.md) discovers saved units under an explicitly
trusted checkout, builds the chosen unit through the offline saved slot and
opens it in a separate Editor. [0123](0123-saved-scene-build-reuse.md) checks
input and output evidence and retains one durable receipt per user and
checkout. Building B supersedes A in that durable slot. [0124](0124-saved-scenes-recent.md)
remembers scene locations separately. [0112](0112-unsaved-document-protection.md)
protects close and Reopen, which reloads the current Runtime's bound source.
The embedded Runtime gets one parent HWND at launch. Today the main window
starts and shuts down that process as part of its own lifetime.

## Requirements

### R1 — Project workspace and explicit actions

Extend the existing tab in an ordinary Windows Editor started with the 0090
trusted checkout and toolchain. Identify the project, the active scene, and
the selected destination separately. Reuse the saved-unit list, Refresh,
Recent and Build. Offer **Open Here** for the current window and keep the
existing independent Open route available. Selecting a row or refreshing
runs readiness checks only. Build prepares the selected unit and reports its
result. Opening the active unit is a no-op with an explanation.

A destination is an ordinary saved unit with a verified scene GUID and
source location in the same checkout. Retain the project context and tools
from this Editor's startup across switches. Recent entries supply neither
trust nor a build. Reuse the 0090 Debug build configuration, managed inputs
and launch authorizations. An attached Runtime, a measurement session,
or a window without checkout authorization keeps its existing behavior.

### R2 — Reuse complete build evidence for both scenes

Use the exact checks from 0123 for target source and registration, asset
inputs, build configuration, executable and launch-required outputs.
Explain checking, ready and specific rebuild reasons. Before starting a
destination, recheck the candidate under the checkout lease, including
its source identity. Missing, stale or incomplete evidence cannot enable
Open Here. A fresh 0090 build without complete evidence can still use
the independent route.

Keep complete evidence for at most two scene units in the current Editor.
The window may admit a verified durable receipt or a successful build
performed in this window. The existing single durable receipt and Recent
format stay in place. Restarting the Editor permits seeding from that one
receipt. Retained evidence still needs validation and cleanup protection.
Use the policy in [ADR-0202](../adr/0202-editor-owned-scene-handoff.md) for
admission, supersession and release. A newer Build for the same unit
invalidates its earlier result when admitted. Selection, Open Here and retry
never launch CMake.

A Save that changes A's source invalidates the old build of A. B's evidence
is evaluated against B's own source and all its covered shared inputs.
Report why a rebuild is needed when returning to a changed A.

### R3 — Leave decision belongs to the current document

Arm 0112 before focus leaves the Inspector, including when invoking Open
Here with the keyboard. Reuse its separation of draft, committed dirty
state and Apply. Review the current source and destination in one decision.
A clean document without a protected draft may continue after review
without a prompt.

| Choice | Effect |
| --- | --- |
| Save and Switch | Guarded Save of the reviewed committed content. A separate acknowledgement covers any draft that would be dropped. Continue after a verified save or explicit re-review and confirmation following a lost receipt. |
| Switch Without Saving | Authorize leaving the reviewed state after destination readiness. Drop drafts and abandon the old live edits only when the switch commits. An independent 0122 recovery copy may remain and keeps its own actions. |
| Cancel | Retire the switch. Keep the document, selection, edit history and valid draft, including focus and caret. Interrupted gestures and pending input previews settle under 0112. |

While a switch is pending, serialize local leave actions and hold new
scene mutations, including commands routed from the native child. An active
authoring or asset operation with unsettled writes keeps its existing
protection. Queued Apply follow-ups cannot cross the handoff. No switch
action sends Apply or discards a recovery copy. Save refusal, loss of proof
or disconnection keeps the switch from committing. A successful Save stays
committed if a later phase is canceled or fails. Keep the original session,
history and still-valid input, and report Save and Open separately.

### R4 — Promote the destination after editable readiness

Create the candidate through the existing saved-slot Runtime launch and
shared client interfaces. Confirm the owned process and child window, the
requested scene GUID and canonical source, the saved bytes accepted by
Authoring, and a ready editable view before changing the active session.
The retained source fingerprint from [0159](0159-named-selection-sets.md)
is the witness for the bytes accepted by Open. If it is unavailable, the
independent Open route remains available.

A failed, canceled or stale candidate leaves the old Runtime, document and
UI usable. Surface a reason and logs. Re-read the current document after
the candidate becomes ready. A changed revision, document identity or saved
state requires a fresh leave decision. Preserve 0112's final-read and
owned-process teardown race boundary with external writers.

At successful cutover, the top-level Editor, workspace layout and project UI
remain. Start a
new editing lifetime for the destination and reset scene-local selection,
navigation, drafts, undo/redo, viewport policy, catalog views and other
per-session state. Reopen an applicable recovery prompt from the new
session after cutover. A successful return to A loads A's saved content.
No Runtime, live draft or edit history is cached for A. Update Recent only
after promotion. Close the retired owned Runtime and suppress its late
callbacks. See [ADR-0202](../adr/0202-editor-owned-scene-handoff.md).

## Architectural impact

[ADR-0202](../adr/0202-editor-owned-scene-handoff.md) assigns ownership of the
staged Runtime, embedded parent and authoring handoff inside one Editor.
It also defines the bounded window-local use of verified build evidence.
Authoring ownership, shared protocol, saved-slot recipe, assets and scene
formats remain on their existing boundaries.

## Verification

[Plan 0160](../plans/0160-project-workspace-scene-switch.md) defines the
Windows 100% staging prerequisite and the editable A/B workflow, including
timing, real CMake counts, Cancel, launch failure and save/reopen checks.

## Out of scope

Multiple projects, scene tabs, concurrently editable Runtimes, restored
editor histories, extra durable build slots, arbitrary executable selection,
new project formats, automated builds, and changes to the renderer or
shared client APIs.
