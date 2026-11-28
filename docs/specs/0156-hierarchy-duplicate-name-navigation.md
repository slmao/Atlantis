# Spec 0156 — Hierarchy Duplicate Name Navigation

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-11-29
- **Approval:** [Maintainer joint approval at `178f6eb3`](https://github.com/slmao/Atlantis/pull/475#issuecomment-7244127417), 2026-11-29 (Asia/Singapore).
- **Related Plan:** [Plan 0156](../plans/0156-hierarchy-duplicate-name-navigation.md)
- **Related ADR:** None. See Architectural Impact.
- **Baseline:** `fa2a0966`, the maintainer merge of [PR #474](https://github.com/slmao/Atlantis/pull/474).

## Summary and motivation

Imported Bistro objects often have names such as `subset_0`. [Spec 0113](0113-hierarchy-search-and-filter.md) already filters by name, preserves ancestors and reveals the current selection. On current main, a virtualized row's tooltip contains the complete display path, but the visible search result can look identical to its neighbors. The Inspector header shows the immediate parent's name and a Node details disclosure. [Spec 0109](0109-viewport-navigation.md) already frames the selection with an Editor camera, and the ordinary selection path publishes the viewport highlight.

Give search results enough parent context to choose a specific node, then reveal that row in the ordinary Hierarchy. Use the same selection in the Inspector and with the existing **Focus selection** command.

## Requirements and proposed design

### R1 — Identify name matches by parent path

Keep the existing name match, component and light filters, ancestor context and depth-first order. When the name filter is active, display a secondary parent path on direct matches that share the same displayed node name, comparing names ordinally without case. Ancestor-only rows and unique matches retain their current presentation. Use existing Fluent styles, preserve each node's exact name, and show the nearest parent segment first in constrained space. The full root-to-parent path is available from the row's accessible details, including with the keyboard. Provide explicit labels for a root or unnamed ancestor. If the visible paths collide, also expose the node GUID in result details. A truncated path or GUID fragment is presentation only and is never a lookup key.

In single-selection Inspector, show parent path context for the same selected node. Keep the node name as the heading and make the complete parent path and full node GUID readable and copyable in **Node details**. Refresh the path when an observed ancestor is renamed or the node is reparented, without rebuilding an active property draft just to update its path. Do not show the former path as current when source data is unavailable.

### R2 — Reveal one result, then focus the selection

Expose **Reveal in tree** on a direct name-match row as an explicit action, available by pointer and keyboard. Keep it reachable in a compact window. Opening or invoking its controls leaves the current selection alone until the guarded reveal succeeds, including when the pointer is over an unselected row. A successful reveal replaces the selection with that exact node, clears the Hierarchy filters, and scrolls and moves keyboard focus to its ordinary row. Reuse the existing filter-clear and reveal behavior, with the target overriding the previous scroll anchor. Normal row clicks, multiselect, **Locate selection**, filter refresh and structure guards continue to follow 0113.

Revealing publishes the existing single-selection highlight without moving the camera. The user may then invoke **Focus selection** to frame the same GUID using the existing viewport camera and shared bounds query. If the Runtime target or framing cannot be verified, keep the selection and explain why framing is unavailable. If the Worker knows that the selected node was newly created or replaced since the active projection and cannot establish the association, withhold framing until the existing projection workflow has settled. No alternative matching node may be used. The active scene camera, authoring document, history and Apply state are not edited by reveal or focus.

### R3 — Refuse stale rows and late work

Capture the result GUID, existing row incarnation, displayed ancestor identity and name context, current filter intent, session and document lifetime, and the starting selection intent. Use existing document observations on explicit invocation to check the captured node and path in the Worker. Before applying a successful result in the UI, check against the latest Worker observation and current UI intent. This includes a replaced node with the same GUID, a changed ancestor path, a superseded search or reveal, and a newer selection or document. An unrelated update may be accepted when the current target and its evidence still match. If the association cannot be verified, show **Search result changed. Refresh the results and try again.** Keep the current selection, filters and view. Feedback from a superseded request must not overwrite feedback for a newer action. A genuinely destroyed current selection still follows the existing selection lifecycle.

Guard active Inspector drafts and conflicting gestures using the existing navigation protections. A refused or canceled reveal must not submit a draft, publish a new selection, enqueue a camera request or focus a recycled row. Deferred scroll/focus and viewport framing must still check the relevant lifetimes and latest intent before acting. These checks cover changes observed through the existing Worker and Runtime contracts. External edits can still occur after the last check, and existing document and projection invalidation rules remain in effect.

### R4 — Keep the work local and bounded

Derive paths from existing accepted Hierarchy snapshots. Keep the existing virtualized list, derive collision hints from direct matches and format complete paths on demand for displayed rows or details. Do not add per-frame collection, per-keystroke RPCs, persistent settings or scene data.

## Architectural Impact

None. The changes are presentation and guarded command routing within the managed Editor, with its existing Worker ownership and UI-free model. Authoring observation, single selection, overlay and camera requests retain their shared contracts. There is no change to public APIs, wire format, storage, rendering, dependencies or module boundaries. No new ADR is required.

## Alternatives considered

Renaming imported nodes changes saved content and weakens reproducibility. Automatically framing on a result click makes search and multi-selection move the camera. A new results panel or server-side search duplicates the existing projected Hierarchy and authoring data.

## Testing and verification

[Plan 0156](../plans/0156-hierarchy-duplicate-name-navigation.md) specifies the Windows Bistro comparison, exact fixture GUIDs, stale-identity checks, and affected regression and gate coverage.

## Out of scope

Path/GUID search syntax, bulk rename, saved search, changes to picking or frame selection math, and changes to imported names or asset generation.
