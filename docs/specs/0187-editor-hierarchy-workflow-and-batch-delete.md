# Spec 0187 — Windows Editor Hierarchy Context Menu, Double-Click Focus, Multi-Selection Delete, and Shift Range Selection

- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Created:** 2026-12-13
- **Related Plan(s):** [Plan 0187](../plans/0187-editor-hierarchy-workflow-and-batch-delete.md)
- **Approval:** Maintainer joint approval of J1–J5 (2026-12-13); [design PR #542](https://github.com/slmao/Atlantis/pull/542) merged to `main` as `1b3c936a`.
- **Related ADR(s):** None — see Architectural Impact
- **Baseline:** `d1c374ca` (`main`, post-Spec 0186 implementation PR #541).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Complete the managed Windows Editor's core Hierarchy workflow so daily scene organization requires minimal pointer travel and works seamlessly with multi-selection: add a native right-click context menu on Hierarchy rows (and empty Hierarchy space), support plain left double-click on a Hierarchy row to focus the viewport camera, extend `Delete` to destroy multi-selected subtrees in a single atomic undoable transaction, and add `Shift+Click` / `Ctrl+Shift+Click` / `Shift+Up`/`Down` range selection over displayed Hierarchy rows.

## Motivation / Problem Statement

Following Spec 0186 (full viewport navigation, unified shortcuts, and viewport `Ctrl+Click` multi-selection), four high-frequency Hierarchy friction points remain in `Atlantis.Editor`:

1. **No Hierarchy right-click context menu.** Common per-node operations (Focus, Rename, Duplicate, Delete, Create Empty Child, Reparent/Reorder, and Hide/Lock/Isolate) are split across the collapsed `Actions` drawer, the header `Create` button, the top menu bar, and the viewport toolbar. Right-clicking a node in Hierarchy does nothing.
2. **No double-click to focus.** Double-clicking a node in Hierarchy to frame it in the 3D viewport is standard across 3D editors; today users must click the node and then press `F` or click `Focus selection`.
3. **Delete works only on a single node.** `Duplicate` already supports multi-selection (`HierarchyCommands.DuplicateSubtrees`), and users can easily build multi-selections via Hierarchy `Ctrl+Click`, viewport `Ctrl+Click` (Spec 0186), or `Box Select` (Spec 0158), yet `_destroy` / `Edit → Delete` / `Delete` key still check `_selection.Node is not null` and refuse whenever 2 or more nodes are selected.
4. **No `Shift` range selection in Hierarchy.** `OnHierarchyPointerPressed` ignores `Shift`, and `OnHierarchyKeyDown` explicitly swallows `Shift+Up`/`Shift+Down`. Selecting 12 contiguous siblings in a large scene such as Bistro requires 12 individual `Ctrl+Click`s.

## Goals

- Provide a native popup right-click context menu on Hierarchy rows and empty space strictly wired to the Editor's existing guarded actions, with standard right-click selection preservation on multi-selection.
- Frame a Hierarchy node in the viewport on plain left double-click without accidentally arming a reparent drag.
- Support single- and multi-selection subtree deletion in one atomic authoring transaction and one Undo/Redo step, reusing existing `EditRecorder` and `StructuralSteps` replay with full ancestor deduplication, active-camera clearing, Prefab-origin protection, and row-incarnation guards.
- Support `Shift+Click`, `Ctrl+Shift+Click`, and `Shift+Up`/`Shift+Down` contiguous range selection strictly over displayed Hierarchy rows while honoring the 64-node cap and active filters.
- Keep all changes strictly inside `src/editor_app/` (plus manual updates in `docs/editor/index.html`) with zero native Runtime, Authoring, Platform, protocol, or NuGet changes.

## Non-Goals

- Changing `atlantis.remote/1`, `Atlantis.Gameplay`, `src/authoring/`, `src/runtime/`, `src/platform/`, or `src/editor/` (the frozen ImGui debug editor).
- Inline `TextBox` editing directly inside Hierarchy rows (context-menu `Rename…` routes to the existing `F2` target: Inspector `_nameBox` on single selection or `BatchRenameWindow` on multi-selection).
- Provenance-aware Prefab-root delete replay (retains existing single-delete refusal `"linked Prefab roots require provenance-aware replay"` when any selected node or descendant has a `PrefabOrigin`).
- Multi-selection reparenting, multi-selection sibling reordering, or drag-and-drop onto context menus.
- Inspector numeric scrubbing, Transform reset buttons, or Gizmo handle additions (tracked for potential follow-up Specs).

## Requirements

### Functional

#### R1 — Hierarchy Right-Click Context Menu

1. **Row right-click selection semantics.** When the user right-clicks a Hierarchy `ListBoxItem` (outside inline result buttons, and not during Playtest, leave/recovery decisions, modal dialogs, or active Hierarchy/Asset drags):
   - If the clicked row's node is **not** currently in `_selection.Nodes`, replace the selection with that single node (`ApplySelection(row.Node, scroll: false, explicitVisit: true)`) and set the Hierarchy range anchor to it.
   - If the clicked row's node **is** already in `_selection.Nodes`, preserve the existing single or multi-selection unchanged.
   - Focus the clicked row's `ListBoxItem` and show the Hierarchy row context menu (`MenuFlyout`, distinct native Win32 popup matching Spec 0155 so it renders cleanly above the hosted Vulkan child window if it overlaps the viewport edge).
2. **Row context menu actions (all strictly bound to existing guarded predicates and handlers, refreshed on `Opening`):**
   - `Focus selection` (`F`) → `NavigateViewport(_selection.Nodes)` when `_focusSelection.IsEffectivelyEnabled`.
   - `Rename…` (`F2`) → single selection focuses Inspector `_nameBox`; multi-selection (≥ 2) opens `BatchRenameWindow` when `_batchRename.IsEffectivelyEnabled`.
   - Separator
   - `Duplicate subtree` / `Duplicate subtrees` (`Ctrl+D`) → `_duplicate` / `DuplicateSelectedSubtree()`.
   - `Delete subtree` / `Delete subtrees` (`Delete`) → shared guarded `DestroySelectedSubtrees()` (R3).
   - Separator
   - `Create Empty Child` → `_createItems[SceneObjectPreset.EmptyChild]` / `CreateSceneObject(SceneObjectPreset.EmptyChild)`.
   - `Move to Root` (`_toRoot`), `Move Up` (`_moveUp`), `Move Down` (`_moveDown`), `Pick Up for Reparent` (`_pickUp`), and `Move Picked Node Here` (`_moveHere`, enabled only when a reparent source is picked up and target is valid).
   - Separator
   - Viewport visibility actions bound to existing `MainWindow.Visibility.cs` controls: `Hide node` (`_hideViewportNode`), `Hide subtree` (`_hideViewportSubtree`), `Lock viewport pick` (`_lockViewportPick`), `Isolate selection` / `Exit isolation` (`_isolateViewport`), and `Restore all visibility` (`_restoreViewport`).
   - Disabled items remain visible with `ToolTip.ShowOnDisabled = true` carrying the existing refusal reason (or shortcut hint when enabled).
3. **Empty-space right-click menu.** Right-clicking blank Hierarchy space below rows (no `ListBoxItem` hit) opens a compact creation menu listing the existing root presets (`Empty`, `Camera`, `Directional Light`, `Point Light`, `Cube`, `Sphere`, `Plane` via `SceneObjectPresets` / `CreateSceneObject`) plus `Restore all visibility` when a visibility policy is active.
4. **Popup & shortcut hygiene.**
   - Opening the Hierarchy context menu closes any open top-bar workspace menu first; `PublishSelection` (when triggered externally), `Deactivated`, `AskToLeave`, `ReviewRecovery`, Playtest entry, and `OnSession` close any open Hierarchy context menu cleanly.
   - `MainWindow.CurrentShortcutContext().MenuOpen` returns `true` while any Hierarchy context menu is open so global single-key shortcuts (`W/E/R/Delete/...`) cannot leak through an open popup.

#### R2 — Hierarchy Double-Click to Focus Viewport

1. **Gesture rule.** On a plain left double-click (`e.ClickCount == 2` with no `Control`, `Shift`, or `Alt` modifiers) on a Hierarchy `ListBoxItem` (outside inline result buttons), when not in Playtest, leave/recovery, modal dialog, or active drag:
   - Ensure the clicked node is selected (`ApplySelection(row.Node, scroll: false, explicitVisit: true)`) and invoke `NavigateViewport(_selection.Nodes)` if `_focusSelection.IsEffectivelyEnabled`.
   - Do **not** arm `_hierarchyPress` reparent drag on `e.ClickCount >= 2`.
2. **Non-interference.** `Ctrl+Double-Click` and `Shift+Double-Click` are treated strictly as multi-selection / range-selection gestures and never trigger viewport focus. Clicking inline Hierarchy result buttons (e.g., locate/reveal) never triggers double-click focus.

#### R3 — Multi-Selection Delete in One Undoable Transaction

1. **Model planning (`HierarchyCommands.DestroySubtrees`).**
   - Add `HierarchyCommands.DestroySubtrees(IAuthoringDocument document, DocumentTree tree, IReadOnlyList<EntityGuid> selection)`:
     - Refuses if `selection.Count == 0`, contains duplicates, or names any node absent from `tree`.
     - **Ancestor deduplication:** drops any selected node that has a strict ancestor also in `selection` (`roots = selection.Where(n => !selectedSet.Any(a => a != n && tree.IsSelfOrAncestor(a, n)))`), ordered deterministically by `tree.PositionOf(root)` so every node is destroyed at most once.
     - **Subtree expansion:** collects each root followed by `tree.DescendantsOf(root)` into the deduplicated destroy list.
     - **Prefab-origin guard:** refuses with `"linked Prefab roots require provenance-aware replay"` if any node in the expanded destroy list has `tree.PrefabOriginOf(id) is not null` (matching existing single `DestroySubtree`).
     - **Active camera guard:** if `document.ActiveCamera()` is in the expanded destroy list, emits one `SetActiveCamera(null)` command before the `DestroyNode` commands.
     - **Single transaction:** emits one `EditPlan` labelled `"destroy node"` (1 node total) or `$"destroy {nodes.Count} nodes"` (> 1 nodes total). Calling `DestroySubtree(document, tree, node)` delegates to `DestroySubtrees(document, tree, [node])` so single and multi-selection share one implementation.
2. **Atomic Undo / Redo.**
   - Recorded by existing `EditRecorder.Begin(_document, _tree, edit)` and replayed in one transaction by existing `StructuralSteps.Commands(...)` (recreating all nodes in ascending original `Position` order with full components, properties, names, parent links, and active camera).
   - `StructuralSteps.Check` retains full external-modification conflict protection (refusing and dropping history safely if any surviving sibling/parent/camera diverged).
3. **Worker & UI guarding.**
   - Extend `EditorWorker` (`EditorSession.cs`) with `DestroySubtrees(IReadOnlyList<HierarchyRow> rows)` validating `_hierarchyFilter` inactive, matching document lifetime, matching `_requestedSelectionGeneration`, and that **every** row's incarnation is still current in `_tree` before submitting the transaction.
   - In `MainWindow`, route all four delete surfaces — Hierarchy Actions `_destroy` button, `Edit → Delete`, `Delete` keyboard shortcut, and Hierarchy context menu `Delete` — through one shared `DestroySelectedSubtrees()` helper and shared enablement predicate (`!_hierarchyFilter.Active`, `_worker is not null`, `!_referenceSessionFailed`, `_reparentDocumentOpen`, no active gizmo/group/reparent/duplicate/hierarchy-drag operation, `_selection.Nodes.Count > 0`, `!HasHiddenSelection()`, and every selected node present in `_hierarchyRows`).
   - Update `_destroy.Content` dynamically (`"Destroy subtree"` vs `"Destroy subtrees"`) and tooltip (`"Destroy subtree (Delete)"` / `"Destroy subtrees (Delete)"` or active refusal reason), matching `_duplicate`.

#### R4 — Hierarchy `Shift+Click` and `Shift+Up`/`Down` Range Selection

1. **Pure range-selection model (`HierarchyRangeSelection` in `Atlantis.Editor.Model`).**
   - Given the currently displayed `IReadOnlyList<EntityGuid> displayedOrder` (from `_hierarchyProjection.Rows`), current selection, optional anchor node, target node, `additive` flag (`Ctrl` held), and `maxSelection` (`RequireDocumentRevision.MaxWrites` = 64):
     - Resolve `anchorIndex` from `anchor` in `displayedOrder`; if absent, fall back to the first currently selected node present in `displayedOrder`, or to `targetIndex` if none.
     - Compute the contiguous visible slice `[min(anchorIndex, targetIndex) .. max(anchorIndex, targetIndex)]` in display order.
     - When `additive == false` (`Shift+Click` or `Shift+Up`/`Down`): candidate selection is that slice.
     - When `additive == true` (`Ctrl+Shift+Click`): candidate selection is `currentSelection` unioned with that slice (preserving order, deduplicated).
     - If candidate count exceeds `maxSelection` (64), return `LimitReached` without modifying selection or anchor.
2. **Mouse and keyboard wiring (`MainWindow.cs`).**
   - Maintain `_hierarchyAnchor` (set on plain click, single programmatic selection, or `Ctrl+Click` toggle on a row; preserved during `Shift` range gestures so repeated `Shift+Click` / `Shift+Up`/`Down` expands and contracts around the same anchor) and `_hierarchyFocusNode` (the active row for keyboard stepping).
   - In `OnHierarchyPointerPressed`:
     - `Shift+Click` (and `Ctrl+Shift+Click`) computes the range via `HierarchyRangeSelection`, applies `_selection.Set(...)` + `PublishSelection(scroll: false)`, updates `_hierarchyFocusNode = row.Node`, focuses the clicked `ListBoxItem`, and does **not** arm `_hierarchyPress` reparent drag. On `LimitReached`, leaves `_selection` intact and shows `"Select up to 64 nodes."` in `_editLine`.
     - Plain click and `Ctrl+Click` update `_hierarchyAnchor = row.Node` and `_hierarchyFocusNode = row.Node`.
   - In `OnHierarchyKeyDown`:
     - Replace the unconditional swallow of `Shift+Up` / `Shift+Down` with stepping `_hierarchyFocusNode` by ±1 within `_hierarchyProjection.Rows` (clamped to `[0, count - 1]`), applying `HierarchyRangeSelection` from `_hierarchyAnchor`, scrolling the new focus row into view, and focusing its `ListBoxItem`.
   - Filtered Hierarchy: ranges operate strictly over `_hierarchyProjection.Rows` (currently displayed rows) and never silently select hidden/filtered-out rows.
   - Selection history (Spec 0157): a 1-node result records an explicit single-node visit; a ≥ 2-node range leaves single-node selection history unchanged.
   - Clear `_hierarchyAnchor` and `_hierarchyFocusNode` on `OnSession` / `ResetHierarchyView`.

#### R5 — Documentation Alignment

Update [`docs/editor/index.html`](../editor/index.html) (`#selection` and `#edit` sections, plus baseline footer) to document the Hierarchy right-click context menu, double-click to focus, `Shift+Click` / `Shift+Up`/`Down` range selection, and multi-selection `Delete`.

### Non-functional

- **Performance:** All operations are UI-event driven; `DestroySubtrees` sends a single pipelined authoring transaction regardless of selection size, adding zero per-frame Runtime or Renderer overhead (`atlantis_runtime --gate --applies` reports `applies: false`).
- **Memory:** Negligible fixed UI state (`_hierarchyAnchor`, `_hierarchyFocusNode`, and lazy/reused `MenuFlyout` instances).
- **Portability:** Managed Windows Editor App only (`src/editor_app/`), preserving Android exclusion and zero native changes.
- **Other:** Zero new NuGet packages; `editor_app: package policy` and `editor_app: camera convention` remain green.

## Proposed Design

1. **UI-free model layer (`Atlantis.Editor.Model`):**
   - `HierarchyCommands.cs`: generalize `DestroySubtree` via `DestroySubtrees(IAuthoringDocument, DocumentTree, IReadOnlyList<EntityGuid>)` with ancestor deduplication, deterministic position order, `PrefabOrigin` guard, and single `SetActiveCamera(null)` emission.
   - `HierarchyRangeSelection.cs` *(new)*: pure range-selection solver (`ApplyRange`, `StepFocus`, `RangeSelectionOutcome`: `Applied` / `Unchanged` / `LimitReached` / `NotVisible`) with zero UI dependencies.
2. **Worker & session layer (`EditorSession.cs`):**
   - Generalize `SettleEdit`'s single-row freshness check (`HierarchyRow? row`) to `IReadOnlyList<HierarchyRow>? rows` (`RowsCurrent(rows, selection)`), and expose `DestroySubtrees(IReadOnlyList<HierarchyRow> rows)` submitting `HierarchyCommands.DestroySubtrees(...)` through the exact existing `SettleEdit` + `EditRecorder` + `ApplyController` pipeline.
3. **Shell UI layer (`MainWindow.cs`, `MainWindow.Menus.cs`, `MainWindow.HierarchyContextMenu.cs` *or* `MainWindow.Menus.cs`):**
   - Build reusable row and empty-space `MenuFlyout` instances (matching Spec 0155's native popup pattern and `EditorVisuals` styling), track open state for `CurrentShortcutContext().MenuOpen` and lifecycle dismissal, and refresh item labels/enablement/tooltips on `Opening`.
   - Extend `OnHierarchyPointerPressed` for right-click selection + popup opening, plain left double-click focus (`e.ClickCount == 2`), and `Shift+Click` / `Ctrl+Shift+Click` range selection.
   - Extend `OnHierarchyKeyDown` for `Shift+Up` / `Shift+Down` range stepping.
   - Unify all four delete triggers (`_destroy`, `Edit → Delete`, `Delete` key, context menu `Delete`) onto `DestroySelectedSubtrees()` and update `_destroy` enablement/content/tooltips for multi-selection.

## Architectural Impact

**None.** This Spec touches only `src/editor_app/` (and user documentation in `docs/editor/index.html`). It introduces no new subsystem boundary, no native C++ or RHI/Renderer/Platform/Authoring/Runtime change, no wire protocol method, no C# SDK public API change, no threading model change, and no NuGet package. Multi-selection deletion uses the existing closed `AuthoringConnection` command set (`DestroyNode`, `SetActiveCamera`) and existing `EditRecorder`/`StructuralSteps` transactional history (ADR-0135, ADR-0136); the context menu uses Avalonia's existing native popup mechanism proven in Spec 0155. No ADR is required.

## Alternatives Considered

- **Add a new server-side `DestroyBatch` authoring command:** Rejected. `AuthoringConnection` transactions already execute arbitrary lists of `DestroyNode` and `SetActiveCamera` atomically in one revision, and `EditRecorder`/`StructuralSteps` already capture and recreate multi-node deletions in ascending original `Position` order. Adding a protocol verb would require an ADR and native changes for zero functional benefit.
- **Require a confirmation dialog before every `Delete`:** Rejected. Deletions in Atlantis Editor are immediately reversible with one `Ctrl+Z` (including exact node order, hierarchy, components, and active camera); forcing a modal dialog on every delete slows iterative scene cleanup.
- **Let `Avalonia.Controls.ListBox` handle `Shift+Click` / `Shift+Up`/`Down` natively:** Rejected. `MainWindow.OnHierarchyPointerPressed` intercepts `PointerPressedEvent` in `Tunnel` phase to coordinate explicit selection history (Spec 0157), reparent drag arming, and the 64-node cap without partial visual selection flicker. Routing `Shift` through a UI-free `HierarchyRangeSelection` model guarantees deterministic, unit-tested behavior under filters and at the 64-node boundary.

## Testing & Verification Plan

1. **Headless Model Unit Tests (`Atlantis.Editor.Tests`, GPU-free, `-L editor_app -LE gpu`):**
   - `DestroySubtrees` tests (against fake `IAuthoringDocument` + `EditHistory` + `EditRecorder` + `StructuralSteps`): disjoint roots, parent+child ancestor deduplication, active camera inside deleted set, linked `PrefabOrigin` refusal, missing/duplicate node refusal, and full Undo/Redo round-trip verifying exact restored node positions, parent links, names, components, properties, and active camera.
   - `HierarchyRangeSelection` tests: downward and upward ranges, anchor preservation across repeated `Shift+Click` extensions, `Ctrl+Shift+Click` additive union, `Shift+Up`/`Shift+Down` focus stepping and clamping, filtered visible-only subset, fallback when anchor was deleted/filtered out, and 64-node cap refusal without partial mutation.
2. **Existing Editor App CTest Suite (`ctest -L editor_app`):**
   - `editor_app: package policy`, `editor_app: package policy refuses ...`, `editor_app: camera convention`, `editor_app: headless smoke`, `editor_app: integration on the default scene`, and `editor_app: integration on bistro` all pass clean under fatal Vulkan Validation Layers.
3. **Native Windows UI Verification (`--hierarchy-workflow-0187-ui` on writable scene + Bistro, plus `--menu-ui`):**
   - Verify right-click on unselected row selects it and opens context menu; right-click on already-selected multi-selection preserves all selected rows; context menu `Opening` mirrors live guards and blocks global shortcuts (`MenuOpen == true`); empty-space right-click opens root creation menu.
   - Verify plain left double-click on a Hierarchy row triggers `NavigateViewport` without arming `_hierarchyPress`; `Ctrl+Double-Click` and `Shift+Double-Click` do not focus.
   - Verify `Shift+Click`, `Ctrl+Shift+Click`, and `Shift+Up`/`Shift+Down` select contiguous visible rows (including on filtered Hierarchy and Bistro's 2,909+ nodes, respecting the 64-node cap cleanly).
   - Verify multi-selection `Delete` (via `Delete` key, `Edit → Delete`, and context menu `Delete`) deletes multiple subtrees (including parent+child overlap) in one transaction and restores all of them in one `Ctrl+Z`, then re-deletes cleanly on `Ctrl+Y`.
   - Verify `--menu-ui` (standard + compact layouts) remains green.
4. **Performance Gate & Docs Check:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`, `docs/editor/index.html` is updated accurately, and `git diff --check` is clean.

## Risks & Open Questions

- **Context menu overlap with the hosted Vulkan child `HWND`:** On Windows, Avalonia's `MenuFlyout` creates a distinct top-level popup window that floats cleanly above the hosted Win32 Runtime child (as verified for `_create.Flyout` and top-bar menus in Spec 0155). Native Windows UI verification will explicitly confirm that opening and dismissing the Hierarchy context menu leaves the hosted viewport and focus state clean without forwarding stray clicks to `ViewportWindow`.
- **Undo of multi-subtree deletion after later sibling reorders:** Existing `EditHistory.InvalidatePositional()` already invalidates `NodeLife` entries safely if sibling order changes elsewhere, and `StructuralSteps.Check` validates `view.NodeCount` and parent existence before replaying. Unit tests will explicitly cover this safeguard.

## Out of Scope / Future Work

- Inspector numeric drag-scrubbing, Reset Transform buttons, degree rotation display, and color pickers.
- Gizmo planar move handles (`XY`/`XZ`/`YZ`), configurable Snap step sizes, Drop-to-Surface, and spawn-in-front-of-camera placement.
- Inline Hierarchy row rename (`TextBox` inside tree row) and "Group Selected Under Empty Parent".
