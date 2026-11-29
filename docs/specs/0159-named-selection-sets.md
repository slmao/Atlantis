# Spec 0159 — Named Selection Sets V1

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-11-30
- **Design baseline:** `870986ad` on `main`, maintainer merge of [PR #480](https://github.com/slmao/Atlantis/pull/480).
- **Related Plan:** [Plan 0159](../plans/0159-named-selection-sets.md)
- **Related ADR:** [ADR-0201](../adr/0201-named-selection-source-identity.md) (Accepted)
- **Approval:** J1–J4 and implementation through S4 approved for `9d22f3c0` in [PR #481](https://github.com/slmao/Atlantis/pull/481#issuecomment-7259528866), merged by the maintainer as `6c4a5701`.

## Summary and motivation

Work on the Bistro terrace often alternates between a table and its chairs
and an awning. [0158](0158-viewport-marquee-selection.md) can select the
furniture as a group. [0106](0106-scene-multiselect-batch-edit.md) already
publishes an ordered selection to the Hierarchy, common Inspector and viewport.
[0157](0157-selection-history.md) remembers single-node visits for the current
document occurrence. A named set should let users return to a group explicitly,
including after reopening the same saved scene, with every member verified
before the set can drive a batch edit.

## Requirements and proposed design

### R1 — Save and manage local selection sets

Add **Named Selections** to the existing Hierarchy **Actions** menu. The same
command is reachable in standard and compact layouts. Show each set's name and
member count and offer **Save Current Selection**, **Restore**, **Rename** and
**Delete**. Choosing a row only reveals its actions. Deleting a set requires
explicit confirmation and affects its local record. Stale sets remain available
for renaming or deletion when their library is readable.

Save 2–64 distinct node GUIDs from one settled current selection in a clean,
saved hand-authored document. If the document needs Save, tell the user to Save
it explicitly. Verify the saved-source snapshot and member occurrences before
writing. Keep a stable local set ID across renames. Accept trimmed, nonempty
names up to 64 UTF-8 bytes, following the existing node-name character rules.
Compare names using ordinal case-insensitive equality within a scene and refuse
duplicates. A rename to a different casing of the same set is allowed. Keep up
to 16 sets per scene. Saving a new set never overwrites an existing name or
changes the current selection.

Store one bounded versioned library under
`%LOCALAPPDATA%/Atlantis/NamedSelections/v1/<scope-hash>.json` per Windows user.
Reuse the [0147](0147-scene-view-bookmarks.md) scope of scene Asset GUID and
verified canonical local hand-authored source path. Equivalent supported path
spellings agree. Save As, a source move or another checkout gets a separate
library. An unavailable or unsafe source disables access through that
occurrence. Scope conveys no checkout access, project write permission or
Runtime launch rights. Imported or unverified documents are outside V1.

The file records version, scope and entries. Each entry records ID, name, a
saved-source fingerprint and the canonical GUID-ordered member list. Keep
the file within 64 KiB and validate shape, strict UTF-8, scope, names, IDs,
fingerprint and member bounds before use. Use the existing local-store
conventions for ordinary paths, exclusive write lease, content revision,
same-directory stage and flushed atomic replacement. A stale writer, corrupt
or unsupported file, or failed write preserves the previous bytes and yields
an actionable diagnostic. Refresh is explicit after conflict. There is no
automatic migration, deletion, repair or retry.

### R2 — Verify every member and restore once

Restore replaces the current selection once, in current document order. Use
the same selection publication, common Inspector and overlay as 0106 and
0158. Keep the view camera, active scene camera, document revision, source
bytes, Apply state and edit Undo/Redo unchanged. A restore creates no 0157
single-node visit. The user can still edit the restored selection with the
existing Inspector and Gizmo contracts.

Use [ADR-0201](../adr/0201-named-selection-source-identity.md) to resolve each
saved GUID. Within a verified open occurrence, compare every current member
with the stored live row incarnation. After reopening, a durable record can
bind to current incarnations when the newly opened saved snapshot is verified
and matches the record. Retain a known invalidation for that set within the
Editor process. Missing, recreated or unverifiable members refuse the whole
restore. Report the reason and identify affected members by name where known
and GUID. A stale source asks the user to review the group and save a new set
explicitly.

Read a stable authoring observation through the Worker before publication.
Recheck session, document occurrence and revision, row incarnations,
projection, filter and visibility intent, local entry and library revision,
selection intent and draft/action protection at consumption. A later
selection, competing action or changed context retires the reply. Restore
requires the presented projection to represent the verified authoring state
under the existing 0158 proof. When Apply is needed or its result is unknown,
keep the current selection and tell the user which prerequisite is missing.
Disconnection and malformed replies follow the same whole-restore rule.

Require all members to be included by the current Hierarchy filter and visible
under the current viewport hide/isolation policy. Report any filtered or
hidden members and offer the existing ways to reveal them. Keep the filter and
viewport policy as chosen. Pick locks keep their existing meaning for viewport
picking and Gizmo eligibility. Explicit restore is a Hierarchy selection
action. Reveal collapsed ancestors if needed and scroll to the first restored
row after success. A refused or canceled operation keeps selection, draft,
focus and navigation context. Protect active drafts and tools before opening
or running a Named Selections action.

## Architectural Impact

[ADR-0201](../adr/0201-named-selection-source-identity.md) adds an opt-in saved
source fingerprint to the existing shared document state read. It comes from
the Runtime's existing authoring recovery baseline and supports a conservative
cross-open identity proof. The named sets and all their mutations stay in the
managed Windows Editor. No new scene fields, rendering behavior, input route,
dependencies or engine-owned selection state are introduced.

A GUID alone cannot distinguish a recreated live node. Names, parent paths or
asset bindings can match after a replacement and can also legitimately change.
Storing a scene-side selection component would introduce shared authoring
writes and move personal browsing state into project content. V1 uses live
incarnations and an exact saved-source fence to avoid guessing.

## Verification

[Plan 0159](../plans/0159-named-selection-sets.md) maps the rules to local store,
shared-client and Worker tests and to the Windows 100% Bistro workflow.

## Out of scope

Set membership editing in place, single-node sets, imported scenes, merging
sets, cross-scene transfer or sharing, automatic partial restoration, and
persistent per-node incarnation IDs across changed source snapshots.
