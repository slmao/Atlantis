# ADR 0202 — Editor-Owned Same-Window Scene Handoff

- **Status:** Accepted
- **Date:** 2026-11-30
- **Deciders:** Atlantis maintainer
- **Acceptance:** Maintainer approval at `239dbdd7` in [PR #483](https://github.com/slmao/Atlantis/pull/483#issuecomment-7279332017), merged as `9850f60c`.
- **Related Spec:** [Spec 0160](../specs/0160-project-workspace-scene-switch.md)
- **Related decisions:** [ADR-0126](0126-viewport-embedding-and-input-routing.md), [ADR-0150](0150-local-saved-scene-build-launch.md), [ADR-0166](0166-guarded-authoring-save-and-reopen.md), [ADR-0172](0172-saved-scene-build-receipts.md), [ADR-0175](0175-saved-scene-cleanup-admission-and-recovery.md), [ADR-0201](0201-named-selection-source-identity.md).

## Context

Saved Scenes resolves a fixed, build-time scene slot. Switching the source
inside a running Runtime would change its catalog and authoring ownership.
Closing the current Runtime before validating a replacement loses the
editor state if startup fails. The existing top-level Editor owns one
embedded Runtime, and only the most recent build is durably recorded.

## Decision

**D1 — Split the window lifetime from its editing session.** The top-level
Editor owns the trusted project context. A live scene session owns one
Runtime process, one editor-owned native parent, one Worker and its
derived scene state. The Runtime still creates and owns its child HWND
and remains the sole owner of its authoring document. Each launch gets a
fresh work directory and session file. Runtime launch identity, client
connection, callbacks and native input routes carry the Editor's session
identity. A PID or HWND supplied by a session file is usable only after
matching it to the process just started and its expected native parent.
Reuse the launch flags of 0090 within the caller's authorization.

Use a second editor-owned parent with nonzero extent and gated input to
stage the candidate outside the active viewport's visible/input path.
Launch beneath that parent from the start and promote the same host and
Worker. V1 admits at most one active and one staging or retiring owned
Runtime. Do not reparent an already running Runtime child. Verify this
route on Windows before implementing dependent UI. Keep the existing
independent route.

**D2 — Stage, verify, then commit.** A socket or process-start receipt alone
does not establish readiness. The candidate must have its expected embedded
child and a completed startup frame, live shared connection, known writable
hand-authored document and initialized editor model. Use the ordinary
guarded initial Open on the staged Worker. Verify the scene GUID, canonical
source and clean document token against the selected unit, and match the
Runtime's retained source fingerprint to the build's exact source digest.
The stage retains the same verified document occurrence through promotion.
Do not recover, apply, write or publish scene UI from the stage.

Stage only after the leave decision has settled. Before process start, run
the 0123 receipt checks under the checkout lease.
Release the long-lived checkout operation before waiting for readiness.
Before cutover, confirm the candidate is live, its ready token remains
current, the target source and registration still match, and the build
admission still holds. The final 0112 observation of the original document
is followed by one UI commit for the same intent, with no extra prompt or
await before cutover. Confirm that neither Worker's latest observation
retires the snapshots being consumed, and that the original and candidate
hosts still have the expected ownership and generation. If the old state
changed, abandon the stage and
require a new decision. External writes after observations remain outside
the atomicity of this local handoff.

Invalidate old callbacks and input ownership at commit before publishing
the replacement state. Closed, failed and canceled stages cannot promote.
Stop and dispose only the process and Worker that the Editor owns. Retain
process/build protection until teardown settles. Keep failure logs,
bound launch and editable readiness to the existing startup deadline, and
allow cancellation before promotion, subject to 0112's Save settlement rule. No subsequent
handoff starts until previous retirement is settled. If the source Runtime
fails independently, report that through its ordinary error path.

**D3 — Retain a bounded window-local proof.** Keep the 0123 durable slot
and the 0124 history without format changes. For Open Here, retain at most
two complete existing-version receipts in the same authorized window.
Eligible admissions are successful local builds with complete evidence
and the checked durable receipt when admitted by an Open Here attempt.
Bind each to the canonical unit, scene GUID, managed build inputs and
physical attempt identity. Eagerly drop the target's old proof at Build
admission. When a third proof is admitted, evict the least recently admitted
inactive proof. A mere browse does not change retention. Failure to prove
freshness never falls through to an older result for the same unit.

Use the existing lease for receipt and Build admission. Reuse the exact
0123 verifier against the retained receipt, including independent source
and output checks. Track the observed durable slot transition under that
lease. A supersession outside this window or an unverified slot state
retires retained proofs. A Build in this window for another unit may
supersede the durable slot while the other retained proof remains usable
after full validation.

Hold a checked 0126 ordinary NTFS directory pin that excludes delete
sharing while a retained or pending attempt needs protection. Establish
the pin under the checkout lease. Verify that the existing cleanup path
refuses the root with zero deletion and that an inactive evicted attempt
can become eligible under its existing ownership record. Do not add a
durable cleanup marker or weaken cleanup admission. Runtime in-use
protection and the live launch pin continue even if proof retention ends.
Release pins when no retained/in-use owner needs them.

## Consequences and alternatives

The window can switch with zero CMake invocations while both builds remain
valid. Startup briefly has two Runtime processes and two GPU contexts.
Older builds survive inside the window only with complete receipt checks
and real cleanup protection. The last successful build can still seed a
new launcher via 0123. An independent external writer may change files
after validation. A destination with an unverifiable source witness cannot
be promoted in the same window.

Replacing the live scene in one Runtime would add shared catalog and
document switching. Stopping the old process first prevents preserving its
live state on target failure. Keeping one Runtime per visited scene would
retain unrelated sessions and GPU resources. A multi-scene durable cache
would change 0123's persistent contract and cleanup rules. The proposed
staging route keeps those changes outside V1.
