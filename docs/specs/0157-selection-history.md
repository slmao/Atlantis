# Spec 0157 — Selection History Back and Forward

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-11-29
- **Approval:** [Maintainer joint approval at `f3ed170e`](https://github.com/slmao/Atlantis/pull/477#issuecomment-7257198749), 2026-11-29 (Asia/Singapore).
- **Related Plan:** [Plan 0157](../plans/0157-selection-history.md)
- **Related ADR:** None. See Architectural Impact.
- **Baseline:** `d3f3d674`, the maintainer merge of [PR #476](https://github.com/slmao/Atlantis/pull/476).

## Summary and motivation

When comparing two similarly named objects, users currently have to find each one again. [Spec 0156](0156-hierarchy-duplicate-name-navigation.md) resolves a search result to a specific row, shows its parent path and GUID in the Inspector, and publishes the ordinary viewport highlight. Back and Forward make previously selected objects reachable from the same window without another search or a camera move.

## Requirements and proposed design

### R1 — Record explicit single-node selections

Keep one in-memory history for each Editor's open authoring document and session. Record an explicit Hierarchy row choice, an accepted viewport pick, or a successful **Reveal in tree** when the action selects a single live document node. A deliberate multiselect gesture which ends with one node is a single-node choice. Identify each entry by document lifetime, node GUID and the existing row incarnation. Retain at most 64 entries, dropping the oldest when adding beyond the limit.

Repeating the current entry does not append a duplicate. Returning to a node after visiting a different one is a separate visit. A different explicit selection after Back discards the forward branch and appends the visit. Back and Forward only move the cursor. Clearing selection, choosing multiple nodes, and programmatic selection after edits, refreshes or deletion preserve the history and cursor. With multiple nodes selected, navigation is unavailable and the selection stays intact.

### R2 — Restore a selection and keep the camera

Add **Back** and **Forward** near Hierarchy Search. Both are reachable by pointer and keyboard at both window sizes, with accessible names and tooltips for compact glyphs. Use the existing Fluent styles and normal tab order. Keep the controls distinct from document Undo and Redo.

If the active node instance matches the history cursor, search strictly in the chosen direction. With no selection or a single selection outside the cursor, Back first considers the cursor and then older entries. Forward starts after the cursor. Skip candidates that represent the already active node instance. End-of-history and skipped or unavailable target feedback must be readable without relying on color.

Publish the validated selection once through the existing Hierarchy, Inspector and overlay path and bring the verified row into view. Preserve the filter if the row is visible. If it is hidden, use the existing Locate selection rule for clearing filters and scrolling. Keep keyboard focus on the navigation control when it remains enabled, with the other navigation control or verified row as a fallback. History navigation issues no camera, mutation or Apply request. The current camera, fixed or bookmarked view, active scene camera, document and Undo/Redo retain their values.

### R3 — Skip retired identities and protect editing

Reuse 0156's Worker document and row identity checks, and consume results only while the accepted observation is current. History follows the same live node through rename and reparent, using its latest parent path. A deleted node or a new incarnation with the same GUID is a retired entry. Skip retired entries in the chosen direction. If the cursor entry is retired, retain its position for direction. If no eligible entry remains, preserve selection and cursor and explain why. If a candidate cannot be verified, retain selection and cursor and explain how to retry with a current document. An incomplete or unavailable observation is insufficient evidence for skipping it.

Reuse 0156's draft and gesture protections on invocation, on focus transfer, and again before selection publication. Refusal preserves the draft, selection, cursor, filter and camera, with a reason near the controls. Accept at most one validation request at a time. Capture cursor, selection intent and document lifetime. A newer ordinary pick or another selection supersedes a pending history request. An admitted history action invalidates any older pending viewport pick. A newer observed document or row change retires stale selection results and deferred scroll. An external change can still occur after the last check.

### R4 — Keep history local and bounded

Start empty on a new session, detach or disconnect, or confirmed reopen or replacement, including reopening the same source. A canceled or unsuccessful reopen, Save and Apply preserve the history. Selection history never enters scene data or layout preferences. Validate the bounded candidate list against the Worker tree using existing observations on explicit navigation. Add no polling, per-frame requests or per-entry RPCs.

## Architectural Impact

None. A bounded history belongs to the managed Editor model. The UI reuses existing selection publication and reveal behavior. The Worker reuses authoring observations and 0156 row-instance guards. No public API, wire contract, persistence, rendering, dependency, threading model or module boundary changes. No new ADR is required.

## Alternatives considered

A GUID alone can retarget a node recreated by Undo or another client. Persisting names and paths would invalidate live selections on rename or reparent. Coupling this history to Undo or viewport bookmarks would introduce mutations or camera moves into browsing.

## Testing and verification

[Plan 0157](../plans/0157-selection-history.md) covers cursor behavior, identity and draft races, and original native standard and compact Bistro comparisons.

## Out of scope

History for multiple selections or camera navigation, persistent or cross-scene history, global shortcuts, history-list editing, and changes to picking or rendering.
