# Spec 0189 — Windows Editor Move Gizmo Planar Handles, Configurable Snap Presets, and Drop to Surface

- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Created:** 2026-12-13
- **Related Plan(s):** [Plan 0189](../plans/0189-editor-gizmo-planes-snap-and-drop.md)
- **Approval:** Maintainer joint approval of J1–J5 (2026-12-13); [design PR #546](https://github.com/slmao/Atlantis/pull/546) merged to `main` as `fb7ceaae`.
- **Related ADR(s):** None — see Architectural Impact
- **Baseline:** `18c4afc1` (`main`, post-Spec 0188 implementation PR #545).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Upgrade 3D viewport object placement and transform manipulation in the managed Windows Editor (`src/editor_app/`) with three high-leverage scene-editing tools while preserving all existing conformance vectors and protocol boundaries:

1. **Move Gizmo Planar Handles (`XY`, `XZ`, `YZ`):** Translucent corner plane handles on the Move gizmo for both single-node (World and Local space) and multi-selection Group Gizmo (World space), with 3D ray-plane drag intersection, axis-arrow pick priority, active yellow highlight, single atomic Undo/Redo commits, and consistent `Esc`/right-click drag cancellation.
2. **Configurable Snap Increment Presets & Temporary `Ctrl` Snap Inversion:** User-selectable Move / Rotate / Scale snap step presets exposed from a compact `▾` popover beside `Snap (V)` in the viewport command bar (collapsing into `More` at compact width), shared with Inspector `X`/`Y`/`Z` axis drag-scrubbing (Spec 0188), plus holding `Ctrl` during any Gizmo drag (axis or plane) to temporarily invert Snap (`snapToggle ^ control`).
3. **Drop to Surface (`End` / `Edit → Drop to Surface` / Hierarchy Context Menu):** Ground one or multiple selected roots onto the nearest pickable surface below each root subtree's world AABB bottom (or world origin for non-renderable nodes) using existing `ViewportNavigation` bounds and `ViewportRaycast`, committing all drops in ONE atomic transaction and ONE Undo/Redo step.

## Motivation / Problem Statement

Following Specs 0186–0188 (viewport navigation, unified shortcuts, Hierarchy workflow, and Inspector Transform ergonomics), three routine 3D layout tasks still require unnecessary multi-step friction in `Atlantis.Editor`:

1. **Single-axis-only translation.** Positioning props along a floor (`XZ`) or wall (`XY`/`YZ`) requires two separate Move drags (one per axis, creating two Undo entries). Adding planar handles between axis pairs turns floor/wall placement into a single smooth drag.
2. **Hard-coded Snap increments and modal-only toggle.** `Gizmo.TranslateSnap` (`0.5 m`), `RotateSnapRadians` (`15°`), and `ScaleSnap` (`0.1`) cannot be adjusted for fine interior prop work (`0.1 m` / `5°`) or coarse blockout (`1 m` / `2 m` / `45°` / `90°`), and temporarily snapping during one drag requires toggling `V` twice.
3. **Manual vertical grounding.** Placing meshes, groups, lights, or props flush onto a floor, road, or tabletop currently requires orbiting down to eye level and nudging the Y arrow repeatedly. A dedicated `Drop to Surface` (`End`) action grounds single or multi-selected objects cleanly in one step.

## Goals

- Render and hit-test translucent `XY`, `XZ`, and `YZ` planar move handles on the Move gizmo (single-node World & Local space; multi-selection Group Gizmo World space), projecting screen-constant handle corners identically to `shaders/viewport_overlay/viewport_overlay.slang` and solving drags via exact 3D ray-plane intersection.
- Preserve 100% compatibility with existing `Gizmo.cs` signatures, constants, and `tests/csharp/conformance/gizmo_vectors.jsonl` conformance tests, as well as existing `GizmoOverlay.TranslateGizmo` / `ModeGizmo` / `GroupHandle` default behavior.
- Support clean `Esc` and right-click cancellation of active single-object Gizmo drags (axis or planar), matching Group Gizmo and Inspector axis-scrub cancellation.
- Provide pure, UI-free `GizmoSnapSettings` presets (Move: `0.1 / 0.25 / 0.5* / 1.0 / 2.0 m`, Rotate: `5 / 15* / 30 / 45 / 90°`, Scale: `0.05 / 0.1* / 0.25 / 0.5`) controlled from a viewport command bar `▾` Snap settings popover (never encroaching on the top 78 DIP title+toolbar rows), shared with Inspector `Ctrl` axis drag-scrubbing, and allow holding `Ctrl` dynamically during any Gizmo drag to invert Snap live.
- Add `Drop to Surface` (`End` shortcut, `Edit → Drop to Surface`, and Hierarchy row context menu) using only existing `ViewportNavigation` bounds and `ViewportRaycast` RPCs, committing all moved topmost roots in ONE authoring transaction + ONE Undo/Redo step and refusing invalid/void cases cleanly.
- Keep all changes strictly inside `src/editor_app/` (plus manual updates in `docs/editor/index.html`) with zero native Runtime, Authoring, Platform, wire protocol, C# SDK, or NuGet changes.

## Non-Goals

- Changing `atlantis.remote/1`, `Atlantis.Gameplay`, `src/authoring/`, `src/runtime/`, `src/renderer/`, `src/platform/`, or `src/editor/`.
- Persisting Snap presets to disk or extending `WorkspaceLayoutStore` settings schema (session-scoped presets first; defaults remain `0.5 m / 15° / 0.1`).
- Planar handles on Rotate or Scale modes, screen-space center free-move handles, or vertex/surface-normal snapping during Gizmo drag.
- Aligning dropped object rotation to the hit surface normal (`Drop to Surface` translates along world `-Y` only; full face-to-face alignment already exists in `Surface → Align Surfaces`).
- Adding new `ViewportRaycast` ignore-entity parameters to the native Runtime protocol.

## Requirements

### Functional

#### R1 — Move Gizmo Planar Handles (`XY`, `XZ`, `YZ`) & Single-Gizmo Cancel

1. **Planar handle geometry & picking (`GizmoPlanar` in `Atlantis.Editor.Model`).**
   - Define `GizmoPlane` (`XY`, `XZ`, `YZ`) with constituent axes `(AxisU, AxisV)` and normal axis (`Z`, `Y`, `X`):
     - `XY` → `(X, Y)`, normal `Z` (blue tint)
     - `XZ` → `(X, Z)`, normal `Y` (green tint)
     - `YZ` → `(Y, Z)`, normal `X` (red tint)
   - Place each plane handle square in anchor-local screen-constant unit space (`1.0 = Gizmo.HandlePixels = 80 px`) across `[PlaneHandleMin .. PlaneHandleMax] = [0.22f .. 0.48f]` along `(u, v)`.
   - Compute screen-space corner pixels using the exact screen-constant anchor scale from `shaders/viewport_overlay/viewport_overlay.slang`:
     `worldScale = Gizmo.HandlePixels * 2.0f * max(clip(origin).w, 1e-5f) / (|camera.Projection[5]| * rect.Height)`,
     `worldCorner = origin + (u * sU + v * sV) * worldScale`, projected via `Picking.PixelOf`.
   - **Hit priority & grazing rejection:**
     - Axis arrows ALWAYS take priority: callers check `Gizmo.Grab` first and test `GizmoPlanar.Grab` only when no axis handle hits within `Gizmo.PickPixels` (8 px).
     - Skip any plane whose unit normal is nearly edge-on to the view ray through `origin` (`|Dot(normal, viewRayDir)| < 0.15f`).
     - Test pointer containment inside the projected 2D convex quad; if multiple quads overlap on screen, select the quad whose 3D center is nearest to the camera (`CameraConvention.ViewDepth`).
   - **3D ray-plane drag (`GizmoPlanar.DragDelta`):**
     - On `LeftDown`, intersect `Picking.RayThroughPixel(camera, rect, pointer.X, pointer.Y)` with plane `(origin, normal)` (requiring `|Dot(ray.Direction, normal)| >= 1e-3f` and `t >= 0` in front of the ray origin) to record `StartHit`.
     - On `Move` and `LeftUp`, intersect the current pointer ray with `(origin, normal)` and project `(hit - StartHit)` onto `(AxisU, AxisV)` to produce `Vector2(deltaU, deltaV)`.
     - Clamp or ignore grazing/behind-camera/non-finite intersections (`|deltaU| > 10000` or `|deltaV| > 10000` or non-finite returns `null`, preserving the last valid preview cleanly without jumping).
2. **Overlay visuals (`GizmoOverlay.cs`).**
   - Preserve existing `TranslateGizmo(Vector3)` and 4-argument `ModeGizmo(position, mode, directions, activeAxis)` and 3-argument `GroupHandle(pivot, mode, active)` behavior unchanged so existing unit tests remain untouched.
   - Add additive optional parameters (`GizmoPlane? activePlane = null, bool showPlanes = false`) on `ModeGizmo` and `GroupHandle` (enabled by `EditorSession.SendOverlay` when `mode == GizmoMode.Translate`):
     - Render each plane square with 2 double-sided translucent `OverlayTriangle`s (`OverlayDepth.OnTop`, alpha `0.32f` using normal-axis color, or `0.55f` using `ActiveColor` yellow when active) plus 2 crisp outer-edge `OverlaySegment`s (`(p10 → p11)` and `(p01 → p11)`, width `1.5 px`, opaque normal-axis color or opaque `ActiveColor` when active).
     - While `activePlane` is dragged, highlight BOTH constituent axis shafts (`AxisU` and `AxisV`) in `ActiveColor` yellow alongside the active plane square.
3. **Single-object & Multi-selection drag execution (`GizmoDrag.cs`, `GroupGizmo.cs`, `EditorSession.cs`, `MainWindow.cs`).**
   - **Single object (`GizmoDragController`):**
     - Supports planar Move in both `GizmoSpace.World` (world axes, works even if world matrix is sheared) and `GizmoSpace.Local` (entity's own orthonormal basis when `Gizmo.Decompose(world)` succeeds, falling back to `World` via `GizmoLayout.EffectiveSpace`).
     - Live previews node + up to `MaxPreviewDescendants` (256) descendants via `IWorldPreview`, and commits **ONE** `SetProperty(Transform.localPosition)` authoring transaction + **ONE** Undo/Redo step on release (reverting preview cleanly on unchanged or non-invertible parent refusal).
   - **Multi-selection (`GroupGizmo`):**
     - Supports planar Move in `GizmoSpace.World` (`SolvePlanar(plane, deltaUV, effectiveSnap, snapSettings)`), previewing group wireframe guides and committing **ONE** `BatchPropertyEdit` + **ONE** Undo/Redo step on release.
   - **Drag cancellation (`Esc` and right-click):**
     - Pressing `Escape` (`EditorShortcutCommand.Cancel`), right-clicking during an active single-object or group Gizmo drag, or window deactivation cancels the drag immediately, restores the Runtime World preview to the start matrices (for single-object) or clears the group preview overlay, and creates zero authoring commits or Undo entries.

#### R2 — Configurable Snap Increment Presets & Temporary `Ctrl` Snap Inversion

1. **UI-free Snap configuration (`GizmoSnapSettings` in `Atlantis.Editor.Model`).**
   - Immutable value type with preset lists and defaults matching `Gizmo.cs` constants:
     - `TranslatePresets`: `[0.1f, 0.25f, 0.5f, 1.0f, 2.0f]` (default `0.5f` = `Gizmo.TranslateSnap`).
     - `RotateDegreesPresets`: `[5.0f, 15.0f, 30.0f, 45.0f, 90.0f]` (default `15.0f`; `RotateRadians` returns exact `Gizmo.RotateSnapRadians` when `15.0f`, else `RotateDegrees * MathF.PI / 180.0f`).
     - `ScalePresets`: `[0.05f, 0.1f, 0.25f, 0.5f]` (default `0.1f` = `Gizmo.ScaleSnap`).
   - `SnapAmount(GizmoMode mode, float amount)` rounds with `MidpointRounding.AwayFromZero` and enforces scale floor `MathF.Max(rounded, Scale)`.
   - `SnapPlanar(Vector2 deltaUV)` snaps both `X` and `Y` independently to `Translate`.
   - `EffectiveSnap(bool toggleEnabled, bool controlHeld) => toggleEnabled ^ controlHeld`.
   - Keep `Gizmo.SnapAmount(mode, amount)` and `Gizmo.DragMatrix(start, mode, space, axis, amount, snap)` completely untouched for conformance (`gizmo_vectors.jsonl`); add additive overloads accepting `GizmoSnapSettings` on `Gizmo`, `GizmoDragController`, `GroupGizmo`, and `TransformAxisScrub`.
2. **Temporary `Ctrl` Snap inversion during Gizmo drag (`MainWindow.cs`, `EditorSession.cs`).**
   - On every `Move` and `LeftUp` during single-object (axis or planar) and multi-selection Group Gizmo drags, compute `effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control)` from `ViewportPointerEvent.Control` and forward it to the worker (`GizmoDragTo`, `EndGizmoDrag`, `MoveGroupGizmo`, `EndGroupGizmo`).
   - Pressing or releasing `Ctrl` mid-drag immediately switches snapping on or off without restarting the drag, and without toggling the persistent `Snap (V)` toolbar checkbox.
3. **Viewport command bar Snap settings popover (`MainWindow.cs`).**
   - Place a compact `▾` trigger button (`AutomationProperties.Name = "Snap settings"`) immediately beside `_snapToggle` in the viewport command bar (never in the top 78 DIP title+toolbar rows).
   - At compact viewport width (`width < 660`), relocate the `Snap settings` entry into the `More` menu so the viewport command bar never wraps or crowds at `1060×700` or `960 px` minimum width.
   - Clicking `Snap settings` opens a native `Flyout` (integrated with `_workspaceMenus`, `CloseWorkspaceMenus()`, `MenuOpen`, and `Esc` dismiss) showing segmented preset buttons for **Move** (`0.1 m`..`2 m`), **Rotate** (`5°`..`90°`), and **Scale** (`0.05`..`0.5`), highlighting the active preset in each row, plus a short hint noting `Ctrl` temporarily inverts Snap during gizmo drags.
   - Update `_snapToggle` and `_snapSettingsButton` tooltips dynamically to reflect active increments (e.g., `"Snap (V) · Move 0.5 m · Rotate 15° · Scale 0.1"`).
   - Propagate active `GizmoSnapSettings` both to `EditorWorker` (for Gizmo & Group Gizmo drags) and to Inspector `X`/`Y`/`Z` axis drag-scrubbing (`TransformAxisScrub.Update(..., snapSettings)`).

#### R3 — Drop to Surface (`End` / `Edit → Drop to Surface` / Hierarchy Context Menu)

1. **Shortcut & menu entry points (`EditorShortcuts.cs`, `MainWindow.Menus.cs`, `MainWindow.cs`).**
   - Add `EditorShortcutKey.End` (`VK_END = 0x23`, Avalonia `Key.End`) → `EditorShortcutCommand.DropToSurface` (no modifiers; yields automatically whenever `PlaytestActive`, `ModalOrLeaveActive`, `MenuOpen`, `TextInputFocused`, `ActiveEditGesture`, or `FlyNavigationActive`).
   - Add `Edit → Drop to Surface` (tooltip `"Drop selection onto surface below (End)"`) in the main `Edit` menu below `Delete`.
   - Add `Drop to Surface` to the Hierarchy row context menu (enabled whenever 1–64 nodes are selected, document is editable, no draft/gesture/playtest/leave guard is active, and selection is visible under active filters).
2. **Pure Drop-to-Surface planner (`DropToSurface.cs` *new* in `Atlantis.Editor.Model`).**
   - **Topmost root reduction:** Given 1–64 selected nodes in tree order, keep only topmost selected roots (if both an ancestor and descendant are selected, drop only the ancestor so the child moves rigidly with its parent).
   - **Per-root support bounds:** For each root `R`, combine all `ViewportBoundsKind.Mesh` world AABBs belonging to `R` and its descendants (`selfSubtree(R)`). If `R`'s subtree contains no `Mesh` bounds (e.g. a Light, Camera, or Empty without renderables), fall back to `R`'s `ViewportBoundsKind.Origin` world position.
     - Support bottom `supportY = min.Y`; horizontal probe `(probeX, probeZ) = ((min.X + max.X) * 0.5f, (min.Z + max.Z) * 0.5f)`.
   - **Downward probe & self-hit avoidance:**
     - Cast `-Vector3.UnitY` from `(probeX, rayStartY, probeZ)` using existing `ViewportRaycast` (automatically honoring temporary hide/lock/isolate rules), where `rayStartY = hasMeshBounds ? supportY - 1e-4f : supportY`.
     - Reject any hit whose `hit.Entity` is in `selfSubtree(R)`: if a self-hit occurs, step `rayY = hitY - 1e-4f` up to `MaxSelfHitSteps = 4` times.
     - Reject misses (empty void), non-finite distances, or `hit.Distance <= 0`.
     - Compute `deltaY = surfaceY - supportY`; treat `|deltaY| <= 1e-4f` as already resting on the surface (skipped/unchanged).
   - **Local transform solve & atomic `EditPlan`:**
     - For each root with a valid drop `deltaY`, shift its world matrix translation by `(0, deltaY, 0)` and convert to local position via `parentInverse * movedWorld` (refusing that root cleanly if its parent world matrix is non-invertible or non-finite).
     - Emit `SetProperty(Transform.localPosition, newLocalPos)` ONLY for roots whose local position actually changes, building **ONE** `EditPlan("drop to surface", commands)`.
     - **Partial multi-root outcome:** If some roots in a multi-selection find valid surfaces and others have no surface below or are already flush, commit the valid drops in ONE atomic transaction + ONE Undo/Redo step and report the summary in the edit status line (e.g., `"Dropped 2 nodes to surface (1 skipped: no surface below)."`). If zero roots can move, commit nothing and display a clear refusal notice (`"Drop to Surface: no pickable surface found below selection."`, `"already resting on surface"`, or `"parent transform is not invertible"`).
3. **Worker guardrails (`EditorSession.cs`).**
   - `DropSelectionToSurface` runs on the worker thread after verifying `RowsCurrent(rows, selection)`, `lifetime == MeshDocumentLifetime`, `_apply?.CanPreview == true`, `ConfirmHostedPicking(session, visibility)`, `!_gizmoActive && _requestedGroup is null && !_batchSettling && !_groupSettling`, and `GroupFilterAllows()`.
   - Queries subtree bounds via `session.Control.ViewportNavigation(...)` (chunked in ≤ 64-entity batches to satisfy `validViewportNavigationTargets`) and surfaces via `ViewportRaycast`.
   - Re-checks `RowsCurrent`, `lifetime`, and `ConfirmHostedPicking` immediately before committing the single `EditPlan` via `EditRecorder` + `_apply.Commit` + `RecordEdit` + `PollDocument` + `SendOverlay` + `PostInspector`.

#### R4 — Documentation Alignment

Update [`docs/editor/index.html`](../editor/index.html) (`#tour`, `#edit`, and footer baseline) to document Move gizmo planar handles (`XY`/`XZ`/`YZ`), configurable Snap increment presets + temporary `Ctrl` snap inversion, `Esc`/right-click Gizmo drag cancellation, and `Drop to Surface` (`End` / `Edit → Drop to Surface` / Hierarchy context menu).

### Non-functional

- **Performance:** Planar drags coalesce identically to existing axis drags (at most one preview write per worker turn); idle CPU/GPU cost is zero (`atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`).
- **Overlay budget:** Adding 3 planar handles adds 6 segments and 6 triangles per Move gizmo (9 segments + 54 triangles total), well within the existing `ViewportOverlay` primitive limits.
- **Portability:** Managed Windows Editor App only (`src/editor_app/`), preserving Android exclusion and zero native changes.
- **Other:** Zero new NuGet packages; `editor_app: package policy`, `editor_app: camera convention`, and `gizmo_vectors.jsonl` conformance checks remain 100% green; top-row 78 DIP budget in `--menu-ui` remains exact.

## Proposed Design

1. **UI-free model layer (`Atlantis.Editor.Model`):**
   - `GizmoPlanar.cs` *(new)*:
     - `GizmoPlane` (`XY`, `XZ`, `YZ`), `GizmoPlaneGrab`, `GizmoPlanar` (screen-constant corner projection matching `viewport_overlay.slang`, grazing rejection, 2D quad hit-test with depth tie-breaking, 3D ray-plane `DragDelta` with horizon safety bounds).
     - `GizmoSnapSettings` (immutable presets for Move / Rotate / Scale, `Default`, `SnapAmount`, `SnapPlanar`, `EffectiveSnap`).
   - `DropToSurface.cs` *(new)*:
     - Topmost root reduction, subtree `ViewportBounds` aggregation (`Mesh` union with `Origin` fallback), downward ray probe loop with self-subtree filtering, local-position solve via parent inverse, and atomic `EditPlan` + per-root diagnostic summary.
   - `Gizmo.cs`: keep all existing methods/constants untouched; add additive `DragMatrix(..., GizmoSnapSettings snapSettings)` overload.
   - `GizmoOverlay.cs`: keep existing signatures and defaults untouched; add optional `GizmoPlane? activePlane = null, bool showPlanes = false` on `ModeGizmo` and `GroupHandle` drawing translucent plane quads, crisp outer border edges, and highlighting both constituent axes while dragging a plane.
   - `GizmoDrag.cs`: add `Plane`, `BeginPlanar`, `Preview(amount, effectiveSnap)` and `PreviewPlanar(deltaUV, effectiveSnap)` with `GizmoSnapSettings`.
   - `GroupGizmo.cs`: add `Solve(mode, axis, amount, snap, snapSettings)` and `SolvePlanar(plane, deltaUV, snap, snapSettings)`.
   - `TransformEditing.cs`: add `TransformAxisScrub.Update(pointerX, fine, snap, snapSettings)` overload (existing 3-arg overload delegates to `GizmoSnapSettings.Default`).
   - `EditorShortcuts.cs`: add `EditorShortcutKey.End` (`0x23`) and `EditorShortcutCommand.DropToSurface`.
2. **Worker layer (`EditorSession.cs`):**
   - Track `_snapSettings = GizmoSnapSettings.Default` updated via `SetGizmo(mode, space, snap, snapSettings)`.
   - Support single-object planar drags (`BeginGizmoPlaneDrag`, `GizmoPlaneDragTo`, `EndGizmoPlaneDrag`, `CancelGizmoDrag`) and dynamic per-sample `effectiveSnap` on both axis and planar drags.
   - Support multi-selection planar drags (`BeginGroupPlaneGizmo`, `MoveGroupPlaneGizmo`, `EndGroupPlaneGizmo`) and dynamic per-sample `effectiveSnap` on `MoveGroupGizmo` / `EndGroupGizmo`.
   - Enable `showPlanes: true` in `SendOverlay` for live Editor Move gizmos (single and group), forwarding active plane highlight.
   - Add `DropSelectionToSurface(IReadOnlyList<HierarchyRow> rows, ulong selection, long lifetime)` using existing `ViewportNavigation` + `ViewportRaycast` + `DropToSurface` planner + atomic `EditRecorder` commit.
3. **Shell UI layer (`MainWindow.cs`, `MainWindow.Menus.cs`, `MainWindow.Playtest.cs`):**
   - Add `_snapSettings` state, compact `▾` Snap settings Flyout button beside `_snapToggle` (relocated into `More` when `< 660 px`), dynamic tooltips, and shared wiring to `EditorWorker` and Inspector `TransformAxisScrub`.
   - Extend `GizmoPointer` and `GroupGizmoPointer` to test `GizmoPlanar.Grab` after `Gizmo.Grab` when in Move mode, pass `GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control)` on Move/LeftUp, and cancel active single-object or group drags on right-click, `Esc`, window deactivation, or Playtest entry.
   - Wire `Key.End` → `DropSelectionToSurface`, `Edit → Drop to Surface`, and Hierarchy row context menu `Drop to Surface`.

## Architectural Impact

**None.** This Spec touches only `src/editor_app/` (and user documentation in `docs/editor/index.html`). It introduces no new subsystem boundary, no native C++ or RHI/Renderer/Platform/Authoring/Runtime change, no wire protocol method, no C# SDK public API change, no threading change, and no NuGet package. Planar Gizmo overlays use existing `ViewportOverlay` segments and triangles (ADR-0132); single/group drags reuse existing `RuntimeWorldPreview` / `BatchPropertyEdit` / `EditRecorder` contracts (ADR-0135, ADR-0136); and `Drop to Surface` uses only existing `ViewportNavigation` bounds and `ViewportRaycast` RPCs (ADR-0128). No ADR is required.

## Alternatives Considered

- **Add an `ignoreEntities` filter parameter to `control.raycast` in native Runtime:** Rejected. That would require a wire protocol revision (`atlantis.remote/1`), C++ Runtime/Connection/Remote changes, C# SDK updates, and an ADR. Using the subtree's exact `ViewportNavigation` world AABB bottom (`min.Y - 1e-4f`) plus bounded client-side self-hit stepping achieves reliable self-hit avoidance with zero protocol or native changes.
- **Give planar squares pick priority over axis arrows:** Rejected. Users frequently click near the base of an axis shaft; giving axis arrows priority within `Gizmo.PickPixels` (8 px) and placing plane squares on `[0.22 .. 0.48]` (starting ~18 px from the origin) ensures intentional, unambiguous grabbing of both axes and planes.
- **Persist Snap presets inside `WorkspaceLayoutStore` immediately:** Rejected as scope creep for this Spec. Keeping `GizmoSnapSettings` session-scoped avoids mutating the workspace layout JSON schema and keeps rollback completely side-effect-free.

## Testing & Verification Plan

1. **Headless Model Unit Tests (`Atlantis.Editor.Tests`, GPU-free, `-L editor_app -LE gpu`):**
   - `GizmoPlanarSnapDropChecks` (`GizmoPlanarSnapDropTests.cs` *new*):
     - `GizmoPlanar`: screen-constant corner projection parity with `viewport_overlay.slang`, axis-arrow priority over plane quad, grazing-plane rejection (`|dot| < 0.15`), 3D ray-plane `DragDelta` accuracy in World and Local space, horizon/behind-camera safety refusal.
     - `GizmoOverlay`: default `ModeGizmo`/`TranslateGizmo`/`GroupHandle` unchanged; `showPlanes: true` adds 6 plane triangles + 6 outer segments and highlights active plane + constituent axes.
     - `GizmoDragController` & `GroupGizmo`: single-object planar Move (World & Local) + 1-step Undo/Redo + `Revert` cancel; multi-selection planar Move + 1-step Undo/Redo; dynamic `effectiveSnap` inversion (`snap ^ ctrl`) with custom `GizmoSnapSettings` presets.
     - `GizmoSnapSettings` & `TransformAxisScrub`: preset rounding parity with `Gizmo.SnapAmount`, `EffectiveSnap` truth table, Inspector scrub respecting custom Move/Rotate/Scale steps.
     - `DropToSurface`: topmost root reduction (parent + child selected drops only parent), subtree mesh AABB union vs non-renderable `Origin` fallback, self-hit skipping, already-flush refusal, void refusal, non-invertible parent refusal, multi-root partial drop in 1 atomic `EditPlan` + 1-step Undo/Redo.
     - `EditorShortcuts`: `End` (`VK_END = 0x23`) resolves `DropToSurface` and yields in TextInput / MenuOpen / Playtest / ActiveEditGesture / FlyNavigation.
   - Existing `GizmoChecks` (`gizmo_vectors.jsonl`), `GizmoDragChecks`, `editor_app: package policy`, and `editor_app: camera convention` remain 100% green.
2. **Existing Editor App CTest Suite (`ctest -L editor_app`):**
   - All 6 tests (`package policy`, `package policy refuses ...`, `camera convention`, `headless smoke`, `integration on the default scene`, `integration on bistro`) pass clean under fatal Vulkan Validation Layers.
3. **Native Windows UI Verification (`--gizmo-placement-0189-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui`):**
   - Verify Snap settings `▾` popover opens in standard width and inside `More` at compact width, selects custom Move/Rotate/Scale presets, updates tooltips, and propagates to Inspector `Ctrl` axis-scrubbing.
   - Verify Move Gizmo planar `XZ` drag (single-node and multi-selection) moves along both X and Z in 1 Undoable edit, respects custom Snap preset and live `Ctrl` snap inversion, and cancels cleanly on `Escape` / right-click with zero document change.
   - Verify `Drop to Surface` via `End` shortcut, `Edit → Drop to Surface`, and Hierarchy row context menu drops a raised mesh and a raised multi-selection cleanly onto the surface below in 1 Undoable step, and refuses cleanly over empty void without modifying the document.
   - Verify `--menu-ui` passes for standard (`1400×860`, 78 DIP top rows) and compact (`1060×700`) layouts.
4. **Performance Gate & Docs Check:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`, `docs/editor/index.html` is updated accurately, and `git diff --check` is clean.

## Risks & Open Questions

- **Overlapping Gizmo planes at oblique camera angles:** Selecting the hit plane with minimum `CameraConvention.ViewDepth` at its 3D square center (and skipping grazing planes with `|dot| < 0.15`) resolves overlaps deterministically toward the frontmost plane facing the viewer.
- **Unapplied edits before `Drop to Surface`:** Because `ViewportNavigation` and `ViewportRaycast` inspect the Runtime's rendered world, `DropSelectionToSurface` requires `_apply?.CanPreview == true` (the current document is applied to the Runtime), refusing clearly with `"Apply the current document before dropping to surface."` otherwise so bounds and raycasts are never computed against stale geometry.

## Out of Scope / Future Work

- Persisting custom Snap increment presets in workspace settings.
- Rotate arc visuals, screen-space center move handle, or vertex-to-vertex snapping.
- Group-under-Empty-Parent (`Ctrl+G`) and Pivot vs Center multi-selection toggle.
