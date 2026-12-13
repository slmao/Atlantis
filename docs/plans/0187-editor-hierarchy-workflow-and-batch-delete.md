# Plan 0187 — Windows Editor Hierarchy Context Menu, Double-Click Focus, Multi-Selection Delete, and Shift Range Selection

- **Spec:** [Spec 0187](../specs/0187-editor-hierarchy-workflow-and-batch-delete.md)
- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Joint Human Review:** Approved (J1–J5 and M1–M4 authorized by maintainer on 2026-12-13 after merging [design PR #542](https://github.com/slmao/Atlantis/pull/542) at `1b3c936a`).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Spec 0187 R1–R5 in the managed Windows Editor App (`src/editor_app/`) and update `docs/editor/index.html`, adding a native Hierarchy right-click context menu, double-click-to-focus on Hierarchy rows, single-transaction multi-selection Delete with one-step Undo/Redo, and `Shift+Click` / `Shift+Up`/`Down` range selection.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0187 and Plan 0187 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer merges the design PR.
2. **M1 — UI-Free Models & Unit Tests (R3 & R4 model core).**
   - Extend `HierarchyCommands.cs` with `DestroySubtrees(IAuthoringDocument, DocumentTree, IReadOnlyList<EntityGuid>)` (ancestor deduplication, deterministic document-position order, `PrefabOrigin` guard, single `SetActiveCamera(null)` emission) and delegate `DestroySubtree` to it.
   - Add `HierarchyRangeSelection.cs` in `Atlantis.Editor.Model` implementing contiguous visible range selection (`Shift+Click`, `Ctrl+Shift+Click`, `Shift+Up`/`Down` focus stepping, anchor fallback, and 64-node cap refusal).
   - Add comprehensive GPU-free unit tests in `Atlantis.Editor.Tests` (`HierarchyWorkflowTests.cs` *new*, registered in `Program.cs`) verifying `DestroySubtrees` + `EditRecorder` + `StructuralSteps` Undo/Redo round-trips and the complete `HierarchyRangeSelection` truth table.
3. **M2 — Worker Multi-Delete, Range Selection & Double-Click Focus (R2, R3, R4 UI wiring).**
   - Generalize `EditorSession.cs` (`SettleEdit` row freshness check) to accept `IReadOnlyList<HierarchyRow>? rows` and add `EditorWorker.DestroySubtrees(IReadOnlyList<HierarchyRow> rows)`.
   - Wire `DestroySelectedSubtrees()` in `MainWindow.cs` and `MainWindow.Menus.cs`, updating `_destroy`, `Edit → Delete`, and the `Delete` shortcut to support single and multi-selection identically (with dynamic `"Destroy subtree"` / `"Destroy subtrees"` labels and full guard checks).
   - Wire `_hierarchyAnchor`, `_hierarchyFocusNode`, `Shift+Click` / `Ctrl+Shift+Click`, `Shift+Up` / `Shift+Down`, and plain left double-click (`e.ClickCount == 2`) focus in `MainWindow.cs` (`OnHierarchyPointerPressed`, `OnHierarchyKeyDown`, `ResetHierarchyView`, `OnSession`).
4. **M3 — Hierarchy Right-Click Context Menu (R1).**
   - Build reusable row and empty-space native `MenuFlyout` menus (in `MainWindow.Menus.cs` or a dedicated partial `MainWindow.HierarchyContextMenu.cs`), strictly bound to existing guarded commands (`Focus selection`, `Rename…`, `Duplicate`, `Delete`, `Create Empty Child`, reparent/reorder actions, viewport visibility actions, and empty-space `Create` presets).
   - Wire right-click selection preservation (unselected row → single select; already-selected row → keep current selection), `CurrentShortcutContext().MenuOpen` integration, and clean dismissal on deactivation, Playtest, leave/recovery, and session reset.
   - Add native Windows UI verification harness `--hierarchy-workflow-0187-ui` in `HierarchyWorkflowTests.cs`.
5. **M4 — Verification, Manual Update & Implementation PR (R5).**
   - Run full `editor_app` CTest suite (6 tests: package policy, camera convention + new M1 unit tests, headless smoke, default scene integration, Bistro integration) under fatal Vulkan Validation Layers.
   - Run native Windows `--hierarchy-workflow-0187-ui` on both `integrated_showcase_demo` and `bistro`, plus `--menu-ui`.
   - Update `docs/editor/index.html` (`#selection`, `#edit`, and footer) for R1–R4.
   - Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}` and `git diff --check` is clean, then open the implementation PR for human review and merge.

## Joint Review Decisions

| Item | Recommendation |
|---|---|
| **J1 — Hierarchy right-click menu & selection** | Right-clicking an unselected row selects it; right-clicking an already-selected row preserves single or multi-selection. Row menu exposes existing guarded actions (Focus, Rename, Duplicate, Delete, Create Empty Child, Reparent/Reorder, and Visibility); empty-space right-click offers root Create presets (+ Restore all visibility when active). |
| **J2 — Double-click to focus** | Plain left double-click (`ClickCount == 2`, no modifiers, outside inline result buttons) selects the row and focuses the viewport camera without arming a reparent drag; `Ctrl`/`Shift` double-clicks stay pure selection gestures. |
| **J3 — Multi-selection Delete** | Deduplicate selected descendants under selected ancestors, keep the existing `PrefabOrigin` refusal, clear active camera if included, and submit one atomic `DestroyNode` transaction with one-step `EditRecorder`/`StructuralSteps` Undo/Redo; require unfiltered Hierarchy and live visible rows across all four delete entry points. |
| **J4 — `Shift` range selection** | Compute contiguous ranges strictly over displayed `_hierarchyProjection.Rows` via a UI-free `HierarchyRangeSelection` model (`Shift+Click` replaces with `[anchor..target]`, `Ctrl+Shift+Click` unions, `Shift+Up/Down` steps focus), refusing cleanly at the 64-node cap without partial truncation. |
| **J5 — Verification & authorization** | Approve the Verification Checklist below and authorize M1–M4 implementation through verification and a review-ready implementation PR after design merge. |

## Files / Modules Touched (expected)

| Files | Scope |
|---|---|
| `src/editor_app/Atlantis.Editor.Model/HierarchyCommands.cs` | Add `DestroySubtrees(...)` with ancestor deduplication, deterministic order, Prefab guard, and active-camera clearing; delegate `DestroySubtree(...)` to it. |
| `src/editor_app/Atlantis.Editor.Model/HierarchyRangeSelection.cs` *(new)* | Pure UI-free range-selection and keyboard focus-stepping solver over displayed Hierarchy rows. |
| `src/editor_app/Atlantis.Editor/EditorSession.cs` | Generalize `SettleEdit` row freshness guard to `IReadOnlyList<HierarchyRow>? rows` and add `DestroySubtrees(IReadOnlyList<HierarchyRow> rows)`. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, `MainWindow.Menus.cs`, `MainWindow.Playtest.cs` | Unified `DestroySelectedSubtrees()`, `_destroy` multi-selection labels/guards, `_hierarchyAnchor`/`_hierarchyFocusNode`, `Shift+Click`/`Ctrl+Shift+Click`/`Shift+Up`/`Down`, double-click focus, Hierarchy right-click row & empty-space context menus, `MenuOpen` guard, and popup dismissal on Playtest/leave/deactivate. |
| `src/editor_app/tests/Atlantis.Editor.Tests/HierarchyWorkflowTests.cs` *(new)*, `MainWindowMenuTests.cs`, `Program.cs` | M1 model unit tests (`DestroySubtrees` + Undo/Redo, `HierarchyRangeSelection`), updated Edit menu Delete checks, and native `--hierarchy-workflow-0187-ui` harness. |
| `docs/editor/index.html` | M4 documentation updates for Hierarchy context menu, double-click focus, `Shift` range selection, and multi-selection Delete. |
| `docs/specs/0187-editor-hierarchy-workflow-and-batch-delete.md`, `docs/plans/0187-editor-hierarchy-workflow-and-batch-delete.md`, `docs/specs/README.md` | Design under review (and updating 0186's merged PR #541 note in `docs/specs/README.md`). |

## Sequencing & Dependencies

- Spec 0186 implementation PR #541 is already merged on `main` (`d1c374ca`), providing `EditorShortcuts`, `Edit → Delete`, and `CurrentShortcutContext().MenuOpen` that Spec 0187 extends directly.
- M1 lands first so `DestroySubtrees` Undo/Redo and `HierarchyRangeSelection` edge cases are proven in GPU-free unit tests before wiring UI handlers.
- M2 (multi-delete + range selection + double-click focus) precedes M3 (context menu) so the context menu binds directly to the unified `DestroySelectedSubtrees()` helper and range anchor state.
- M4 runs after M1–M3 stabilize. Zero native C++ or protocol changes required.

## Verification Checklist

- [ ] **Unit tests (`ctest --test-dir build-editor -C Debug -L editor_app -LE gpu --output-on-failure`):**
  - `HierarchyCommands.DestroySubtrees` verifies disjoint subtrees, parent+child ancestor deduplication, active camera clearing, `PrefabOrigin` refusal, missing/duplicate refusal, and exact single-step Undo/Redo restoration via `EditRecorder` + `StructuralSteps`.
  - `HierarchyRangeSelection` verifies upward/downward `Shift+Click`, anchor preservation, `Ctrl+Shift+Click` additive union, `Shift+Up`/`Shift+Down` stepping and clamping, filtered row scope, missing-anchor fallback, and 64-node cap refusal without partial mutation.
  - `editor_app: package policy` and `editor_app: camera convention` remain green.
- [ ] **Headless & live GPU integration tests (`ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`):**
  - `editor_app: headless smoke against atlantis_runtime --listen` passes.
  - `editor_app: integration on the default scene` and `editor_app: integration on bistro` pass.
- [ ] **Native Windows UI verification (`--hierarchy-workflow-0187-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui`):**
  - Right-click on unselected row selects it and opens context menu; right-click on multi-selected row preserves multi-selection; context menu respects live guards and sets `MenuOpen == true`; empty-space right-click opens root creation menu.
  - Plain left double-click focuses the viewport without starting reparent drag; `Ctrl`/`Shift` double-click does not focus.
  - `Shift+Click`, `Ctrl+Shift+Click`, and `Shift+Up`/`Down` select contiguous displayed rows cleanly (including under Hierarchy filter and at the 64-node cap on Bistro).
  - Multi-selection `Delete` (via `Delete` key, `Edit → Delete`, and context menu `Delete`) deletes multiple subtrees in one transaction, restores all in one `Ctrl+Z`, and re-deletes cleanly on `Ctrl+Y`.
  - `--menu-ui` passes for standard and compact layouts.
- [ ] **Image regression tests:** N/A (no rendering/shader changes).
- [ ] **Vulkan Validation Layers clean:** Fatal VVL clean across all `editor_app` GPU runs and native Windows UI tests.
- [ ] **Performance gate:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`.
- [ ] **Documentation:** `docs/editor/index.html` updated accurately; `git diff --check` clean.

## Rollback Plan

Revert the implementation PR (including the M4 manual update). No asset, scene format, wire protocol, settings schema, or native Runtime state is altered, so rollback is cleanly reversible with zero migration impact.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond the Verification Checklist above.
