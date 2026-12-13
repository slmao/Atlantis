# Plan 0189 — Windows Editor Move Gizmo Planar Handles, Configurable Snap Presets, and Drop to Surface

- **Spec:** [Spec 0189](../specs/0189-editor-gizmo-planes-snap-and-drop.md)
- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Joint Human Review:** Approved (J1–J5 and M1–M4 authorized by maintainer on 2026-12-13 after merging [design PR #546](https://github.com/slmao/Atlantis/pull/546) at `fb7ceaae`).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Spec 0189 R1–R4 in the managed Windows Editor App (`src/editor_app/`) and update `docs/editor/index.html`, adding Move gizmo planar handles (`XY`/`XZ`/`YZ`) with single-gizmo cancel, configurable Snap increment presets with live `Ctrl` snap inversion (shared with Inspector axis drag-scrubbing), and `Drop to Surface` (`End` / `Edit → Drop to Surface` / Hierarchy context menu).

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0189 and Plan 0189 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer merges the design PR.
2. **M1 — UI-Free Models & Unit Tests (R1, R2, R3 model core).**
   - Add `GizmoPlanar.cs` in `Atlantis.Editor.Model` implementing `GizmoPlane`, `GizmoPlaneGrab`, `GizmoPlanar` (screen-constant corner projection matching `viewport_overlay.slang`, grazing rejection, 2D quad hit-test with depth tie-break, 3D ray-plane `DragDelta` with horizon safety), and `GizmoSnapSettings` (Move/Rotate/Scale presets, `SnapAmount`, `SnapPlanar`, `EffectiveSnap`).
   - Add `DropToSurface.cs` in `Atlantis.Editor.Model` implementing topmost root reduction, subtree `ViewportBounds` aggregation (`Mesh` union with `Origin` fallback), downward probe with self-subtree rejection, local position solve via parent inverse, and single-transaction `EditPlan` + per-root outcome summary.
   - Extend `Gizmo.cs`, `GizmoOverlay.cs`, `GizmoDrag.cs`, `GroupGizmo.cs`, `TransformEditing.cs`, and `EditorShortcuts.cs` additively (preserving all existing conformance signatures, default overlay counts, and `gizmo_vectors.jsonl` parity).
   - Add GPU-free unit tests in `Atlantis.Editor.Tests` (`GizmoPlanarSnapDropTests.cs` *new*, registered in `Program.cs`) covering R1–R3 model behavior.
3. **M2 — Worker Planar Drag, Live Snap Settings & Drop-to-Surface Execution (R1, R2, R3 worker bridge).**
   - Extend `EditorSession.cs` (`EditorWorker`) to store `_snapSettings`, pass `showPlanes: true` + active plane highlight in `SendOverlay`, support single-object planar drags (`BeginGizmoPlaneDrag`, `GizmoPlaneDragTo`, `EndGizmoPlaneDrag`, `CancelGizmoDrag`) and multi-selection planar drags (`BeginGroupPlaneGizmo`, `MoveGroupPlaneGizmo`, `EndGroupPlaneGizmo`) with per-sample `effectiveSnap`.
   - Add `DropSelectionToSurface` on `EditorWorker` querying chunked `ViewportNavigation` bounds and `ViewportRaycast` surfaces under existing document/visibility/apply guards and committing ONE atomic `EditPlan` via `EditRecorder`.
4. **M3 — Viewport Command Bar Snap Popover, Planar Gizmo Pointer & Drop-to-Surface UI (R1, R2, R3 UI wiring).**
   - Add the compact `▾` `Snap settings` Flyout trigger beside `_snapToggle` in `MainWindow.cs` (relocated into `More` when `< 660 px`), preset selectors for Move / Rotate / Scale, dynamic tooltips, and shared wiring to `EditorWorker` and Inspector `TransformAxisScrub`.
   - Extend `GizmoPointer` and `GroupGizmoPointer` in `MainWindow.cs` to test `GizmoPlanar.Grab` after `Gizmo.Grab` in Move mode, forward `GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control)` on Move/LeftUp, and cancel active single-object or group Gizmo drags on `Escape`, right-click, window deactivation, or Playtest entry (`MainWindow.Playtest.cs`).
   - Wire `Key.End` (`EditorShortcutCommand.DropToSurface`), `Edit → Drop to Surface` (`MainWindow.Menus.cs`), and Hierarchy row context menu `Drop to Surface`.
   - Add native Windows UI verification harness `--gizmo-placement-0189-ui` in `GizmoPlanarSnapDropTests.cs`.
5. **M4 — Verification, Manual Update & Implementation PR (R4).**
   - Run full 6-test `editor_app` CTest suite under fatal Vulkan Validation Layers.
   - Run native Windows `--gizmo-placement-0189-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui` (standard & compact).
   - Update `docs/editor/index.html` (`#tour`, `#edit`, and footer baseline) for R1–R3.
   - Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}` and `git diff --check` is clean, then open the implementation PR for human review and merge.

## Joint Review Decisions

| Item | Recommendation |
|---|---|
| **J1 — Planar handles geometry & priority** | Add translucent `XY`/`XZ`/`YZ` corner squares (`[0.22..0.48]` in screen-constant handle units, normal-axis color, yellow highlight + highlighted constituent axes while active) to Move mode for single-node (World & Local) and multi-selection Group Gizmo (World), keeping axis arrows highest pick priority within `8 px` and skipping grazing planes (`|dot| < 0.15`). |
| **J2 — Snap presets & `Ctrl` snap inversion** | Add session-scoped `GizmoSnapSettings` presets (Move `0.1/0.25/0.5*/1/2 m`, Rotate `5/15*/30/45/90°`, Scale `0.05/0.1*/0.25/0.5`) in a compact `▾` popover beside `Snap (V)` in the viewport command bar (moving into `More` at compact width), shared with Inspector `Ctrl` axis drag-scrubbing, and invert Snap dynamically whenever `Ctrl` is held during a Gizmo drag (`snapToggle ^ control`). |
| **J3 — Single-gizmo drag cancellation** | Cancel active single-object (axis or planar) and multi-selection Gizmo drags cleanly on `Escape`, right-click during drag, window deactivation, or Playtest entry, reverting the Runtime World preview with zero authoring commit or Undo entry. |
| **J4 — Drop to Surface semantics (`End`)** | Trigger `Drop to Surface` via `End`, `Edit → Drop to Surface`, and Hierarchy row context menu; reduce selection to topmost roots, drop each root onto the nearest non-self pickable surface below its subtree mesh AABB bottom (or world origin for non-renderables) using existing `ViewportNavigation` + `ViewportRaycast`, committing all valid drops in ONE atomic transaction + ONE Undo step (reporting any skipped void/flush roots cleanly, and refusing cleanly with zero commit when no root can move or edits are unapplied). |
| **J5 — Verification & authorization** | Approve the Verification Checklist below and authorize M1–M4 implementation through verification and a review-ready implementation PR after design merge. |

## Files / Modules Touched (expected)

| Files | Scope |
|---|---|
| `src/editor_app/Atlantis.Editor.Model/GizmoPlanar.cs` *(new)* | `GizmoPlane`, `GizmoPlaneGrab`, `GizmoPlanar` screen-constant projection / hit-test / 3D ray-plane drag, and `GizmoSnapSettings` presets & snap helpers. |
| `src/editor_app/Atlantis.Editor.Model/DropToSurface.cs` *(new)* | Topmost root reduction, subtree bounds aggregation, self-hit-free downward probe logic, and atomic single-transaction `EditPlan` planner. |
| `src/editor_app/Atlantis.Editor.Model/Gizmo.cs`, `GizmoOverlay.cs`, `GizmoDrag.cs`, `GroupGizmo.cs`, `TransformEditing.cs`, `EditorShortcuts.cs` | Additive `GizmoSnapSettings` overloads, optional Move planar overlay triangles/edges, planar drag support on `GizmoDragController` and `GroupGizmo`, `TransformAxisScrub` shared snap settings, and `End` → `DropToSurface`. |
| `src/editor_app/Atlantis.Editor/EditorSession.cs` | `_snapSettings` tracking, planar overlay emission, single/group planar drag & dynamic `effectiveSnap` worker methods, `CancelGizmoDrag`, and `DropSelectionToSurface`. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, `MainWindow.Menus.cs`, `MainWindow.Playtest.cs` | Viewport command bar `Snap settings` `▾` Flyout (and compact `More` relocation), planar Gizmo pointer & live `Ctrl` snap inversion, `Esc`/right-click Gizmo cancel, `End` shortcut, `Edit → Drop to Surface`, and Hierarchy row context menu `Drop to Surface`. |
| `src/editor_app/tests/Atlantis.Editor.Tests/GizmoPlanarSnapDropTests.cs` *(new)*, `Program.cs` | M1 GPU-free unit tests (`GizmoPlanarSnapDropChecks`) and native Windows UI harness `--gizmo-placement-0189-ui`. |
| `docs/editor/index.html` | M4 documentation updates for planar Move handles, Snap presets & `Ctrl` snap inversion, Gizmo cancel, and Drop to Surface. |
| `docs/specs/0189-editor-gizmo-planes-snap-and-drop.md`, `docs/plans/0189-editor-gizmo-planes-snap-and-drop.md`, `docs/specs/README.md` | Design under review (plus updating 0188's merged PR #545 note in `docs/specs/README.md`). |

## Sequencing & Dependencies

- Spec 0186 (PR #541), Spec 0187 (PR #543), and Spec 0188 (PR #545) are already merged on `main` (`18c4afc1`).
- M1 lands first so planar projection/ray-plane math, `GizmoSnapSettings`, `DropToSurface` planning, and `EditorShortcuts` are fully verified in GPU-free unit tests before wiring worker/UI code.
- M2 (worker planar drags, live snap, Drop-to-Surface RPC orchestration) precedes M3 (UI controls, pointer routing, menus, and live UI harness).
- M4 runs after M1–M3 stabilize. Zero native C++ or wire protocol changes required.

## Verification Checklist

- [ ] **Unit tests (`ctest --test-dir build-editor -C Debug -L editor_app -LE gpu --output-on-failure`):**
  - `GizmoPlanar` verifies screen-constant corner projection parity, axis-over-plane pick priority, grazing rejection (`|dot| < 0.15`), 3D ray-plane `DragDelta` accuracy (World & Local), and horizon safety refusal.
  - `GizmoOverlay` preserves default counts and adds 6 plane triangles + 6 outer border segments with active plane/axes highlighting when `showPlanes: true`.
  - `GizmoDragController` and `GroupGizmo` verify single/multi planar Move, single-step Undo/Redo, cancel revert, custom `GizmoSnapSettings` presets, and dynamic `Ctrl` snap inversion (`snap ^ ctrl`).
  - `TransformAxisScrub` respects custom `GizmoSnapSettings` presets.
  - `DropToSurface` verifies topmost root reduction, subtree mesh AABB vs non-renderable Origin fallback, self-hit avoidance, already-flush & void & non-invertible-parent refusals, and atomic multi-root Undo/Redo.
  - `EditorShortcuts` maps `End` (`0x23`) to `DropToSurface` and yields under text focus / menus / playtest / active gestures / fly navigation.
  - Existing `GizmoChecks` (`gizmo_vectors.jsonl`), `editor_app: package policy`, and `editor_app: camera convention` remain green.
- [ ] **Headless & live GPU integration tests (`ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`):**
  - `editor_app: headless smoke against atlantis_runtime --listen` passes.
  - `editor_app: integration on the default scene` and `editor_app: integration on bistro` pass.
- [ ] **Native Windows UI verification (`--gizmo-placement-0189-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui`):**
  - `Snap settings` `▾` Flyout works in standard layout and inside `More` at compact layout, updates Move/Rotate/Scale increments, updates tooltips, and applies to Inspector `Ctrl` axis-scrubbing.
  - Move Gizmo planar drag (single-node and multi-selection) translates on both plane axes in 1 Undoable edit, honors custom Snap preset and live `Ctrl` snap inversion, and cancels cleanly on `Escape` / right-click.
  - `Drop to Surface` (`End`, `Edit → Drop to Surface`, and Hierarchy context menu) grounds single and multi-selected nodes in 1 Undoable step and refuses cleanly over void without editing the document.
  - `--menu-ui` passes for standard (`1400×860`, 78 DIP top rows) and compact (`1060×700`) layouts.
- [ ] **Image regression tests:** N/A (no rendering/shader changes).
- [ ] **Vulkan Validation Layers clean:** Fatal VVL clean across all `editor_app` GPU runs and native Windows UI checks.
- [ ] **Performance gate:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`.
- [ ] **Documentation:** `docs/editor/index.html` updated accurately; `git diff --check` clean.

## Rollback Plan

Revert the implementation PR (including the M4 manual update). No asset, scene format, wire protocol, workspace settings schema, or native Runtime state is altered, so rollback is cleanly reversible with zero migration impact.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond the Verification Checklist above.
