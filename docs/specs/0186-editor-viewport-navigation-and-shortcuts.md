# Spec 0186 — Windows Editor Viewport Navigation, Scene-Editing Shortcuts, and Ctrl-Pick Multi-Selection

- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Created:** 2026-12-13
- **Related Plan(s):** [Plan 0186](../plans/0186-editor-viewport-navigation-and-shortcuts.md)
- **Approval:** Maintainer joint approval of J1–J5 (2026-12-13); [design PR #540](https://github.com/slmao/Atlantis/pull/540) merged to `main` as `55b7845b`.
- **Related ADR(s):** None — see Architectural Impact
- **Baseline:** `6b1808a9` (`main`, post-Spec 0184 visual redesign and Spec 0185).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Round out the managed Windows Editor's core scene-editing ergonomics by wiring the remaining already-modeled `EditorCamera` viewport motions (middle-drag Pan, right-drag Look + WASD/QE Fly + wheel fly-speed scaling, and Alt+right-drag Dolly-drag), adding standard scene-editing keyboard shortcuts (`W`/`E`/`R`/`X`/`V`/`F`, `Ctrl+S`, `Ctrl+D`, `Delete`, `F2`, and viewport-forwarded `Ctrl+Z`/`Ctrl+Y`/`Ctrl+Shift+Z`) routed strictly through existing guarded commands, and enabling `Ctrl + Left-Click` multi-selection toggling directly in the 3D viewport.

## Motivation / Problem Statement

Today, three high-frequency 3D scene-editing workflows create friction in `Atlantis.Editor`:

1. **Incomplete viewport camera navigation.** `Atlantis.Editor.Model.EditorCamera` (`Camera.cs`) already implements and conformance-tests `Look`, `Orbit`, `Pan`, `Dolly`, `DollyDrag`, `Fly` (`W/A/S/D/Q/E` + `Shift`), and `ScaleFlySpeed`, yet `MainWindow.OnPointer` currently routes both left-drag and right-drag exclusively to `Orbit` and wheel exclusively to `Dolly`. Users cannot pan or fly freely around large scenes such as Bistro in edit mode.
2. **Missing scene-editing hotkeys and viewport key routing.** Only `Ctrl+Z`, `Ctrl+Y`/`Ctrl+Shift+Z`, `Ctrl+Shift+R`, and `Escape` are wired in Avalonia `MainWindow.KeyDown`, and keys forwarded from the native hosted `ViewportWindow` (`window.Key`) handle only `Escape` during edit mode. Switching gizmo modes (`W/E/R`), coordinate space (`X`), snap (`V`), focusing (`F`), saving (`Ctrl+S`), duplicating (`Ctrl+D`), deleting (`Delete`), and renaming (`F2`) require moving the pointer back to toolbar or drawer buttons.
3. **No viewport additive picking.** Multi-selection requires either `Ctrl+Click` in Hierarchy or arming one-shot Box Select; `Ctrl + Left-Click` on meshes or light/camera markers in the viewport replaces the selection instead of toggling membership.

## Goals

- Expose full 3D edit-mode viewport navigation (`Orbit`, `Pan`, `Look`, `Dolly`, `DollyDrag`, `Fly`, and `ScaleFlySpeed`) backed directly by `EditorCamera` and the existing `ViewportMotion` pending-navigation queue.
- Provide standard, collision-free scene-editing keyboard shortcuts that work identically whether focus sits in Avalonia workspace controls or in the embedded native `ViewportWindow`, while never bypassing existing command guards or hijacking text inputs.
- Support `Ctrl + Left-Click` additive/subtractive selection toggling on both geometry picks and light/camera markers in the viewport, matching Hierarchy `Ctrl+Click` rules and the 64-node selection cap.
- Keep all changes strictly inside `src/editor_app/` (plus manual updates in `docs/editor/index.html`) with zero native Runtime, Platform, protocol, or NuGet changes.

## Non-Goals

- Changing `atlantis.remote/1`, `Atlantis.Gameplay`, `src/runtime/`, `src/platform/`, or `src/editor/` (the frozen ImGui debug editor).
- Adding new Gizmo geometry (planar move handles, uniform single-object scale, or 3D rotate rings), configurable Snap step presets, Inspector degree display, color pickers, or Hierarchy context menus (tracked as potential follow-up Specs).
- User-customizable keybinding remapping or settings persistence for shortcuts.
- Changing Playtest controls (`MainWindow.Playtest.cs`) or `EditorCamera`'s conformance-tested math (`Camera.cs`).

## Requirements

### Functional

#### R1 — Full Edit-Mode Viewport Navigation

1. **Motion coverage.** Extend `ViewportMotion` (`Atlantis.Editor.Model/ViewportNavigation.cs`) so every `EditorCamera` edit-mode motion (`Orbit`, `Look`, `Pan`, `Dolly`, `DollyDrag`, `Fly`, `ScaleFlySpeed`) flows through the same `MoveViewport` / `_pendingCameraMotion` pipeline, including replay after delayed `Scene camera` or `Focus selection` transitions.
2. **Pointer and key bindings (edit mode).** When no Gizmo, Group Gizmo, Marquee, Alignment pick, Surface Material/Glass pick, Measurement drag, Modal dialog, or Playtest owns viewport input:
   - **Left-drag** (> `DragThresholdPixels`, plain or `Alt + Left-drag`): `Orbit(dx * NavigationSpeed, dy * NavigationSpeed)`.
   - **Middle-drag**: `Pan(dx * NavigationSpeed, dy * NavigationSpeed, viewportHeight)`.
   - **`Alt + Right-drag`**: `DollyDrag(dy * NavigationSpeed)`.
   - **Plain Right-button hold / drag**: enters edit-mode **Look + Fly**:
     - Pointer motion applies `Look(dx * NavigationSpeed, dy * NavigationSpeed)`.
     - Held `W`/`S` (forward/back), `D`/`A` (right/left), `E`/`Q` (world up/down) drive `Fly(direction, dt, fast: Shift)` on the 16 ms UI tick, with `dt` clamped to `[0, 0.1]` seconds so UI stalls cannot teleport the camera.
     - Mouse wheel adjusts fly speed via `ScaleFlySpeed(notches)` and displays concise speed feedback (e.g. `Fly speed · 7.8 u/s`) in the viewport feedback line instead of dollying.
   - **Wheel (without Right-button hold)**: unchanged `Dolly(notches * NavigationSpeed)`.
3. **Capture and release hygiene.**
   - Starting an edit-mode viewport navigation drag (`Orbit`, `Pan`, `DollyDrag`, `Look/Fly`) takes Win32 mouse capture on `ViewportWindow` (when hosted) and releases it on button up, `CaptureLost`, `Window.Deactivated`, `Escape`, Playtest entry, leave/recovery transitions, or gizmo/marquee/alignment start.
   - Releasing or cancelling Look/Fly clears all held fly keys (`W/A/S/D/Q/E/Shift`) unconditionally so no key can stick.
   - While Look/Fly is active, single-key tool shortcuts (`W`, `E`, `R`, `X`, `V`, `F`, etc.) are suppressed so fly keys never switch tools.
   - If `NavigationFraming.Projection(...)` rejects a candidate camera pose (e.g. degenerate extreme coordinates), that step is ignored safely as today.

#### R2 — Scene-Editing Keyboard Shortcuts

1. **Unified shortcut dispatch.** Introduce a UI-free shortcut resolver (`EditorShortcuts` in `Atlantis.Editor.Model`) shared by both Avalonia `MainWindow` (`KeyDownEvent`) and forwarded Win32 `ViewportWindow.Key` events, so shortcuts work identically across Avalonia panes and the embedded viewport.
2. **Shortcut bindings (all routed exclusively through existing guarded commands):**

   | Chord | Command | Existing Guarded Target |
   |---|---|---|
   | `W` | Gizmo Move | `_gizmoMode` → Move (`Translate`) |
   | `E` | Gizmo Rotate | `_gizmoMode` → Rotate |
   | `R` | Gizmo Scale | `_gizmoMode` → Scale (or Uniform scale in multi-selection) |
   | `X` | Toggle Gizmo Space | `_gizmoSpace` World ↔ Local (no-op / World-locked in multi-selection) |
   | `V` | Toggle Gizmo Snap | `_gizmoSnap` / `_snapToggle` |
   | `F` | Focus Selection | `_focusSelection` (`NavigateViewport(_selection.Nodes)`) |
   | `Ctrl+S` | Save Scene | Same enablement and draft-settlement guard as `File → Save` (`SaveWorkspaceDocument`) |
   | `Ctrl+D` | Duplicate Subtree(s) | `_duplicate` (`DuplicateSelectedSubtree`) |
   | `Delete` | Destroy Subtree | `_destroy` (`DestroySubtree`, refused while Hierarchy filters are active) |
   | `F2` | Rename Selection | Single selection: switch to Inspector tab if needed, focus and select all in editable `_nameBox`; multi-selection (≥ 2): open `_batchRename` (`OpenBatchRename`) when enabled |
   | `Ctrl+Z` / `Ctrl+Y` / `Ctrl+Shift+Z` | Undo / Redo | Existing `_undo` / `_redo`, extended to also work when focus is inside `ViewportWindow` |
   | `Escape` | Cancel Active Gesture | Existing marquee/alignment/group cancel plus active edit-mode navigation drag |

3. **Safety and focus guards.**
   - All shortcuts are blocked while Playtest, leave/recovery decisions, modal dialogs, or open workspace menu flyouts are active.
   - Tool/edit shortcuts (`W/E/R/X/V/F/Ctrl+D/Delete/F2/Ctrl+Z/Ctrl+Y`) are blocked while a gizmo drag, group-gizmo drag, marquee drag, alignment pick, asset drag, or hierarchy drag is active.
   - When keyboard focus is inside a `TextBox` (or editable text input), single-key shortcuts (`W/E/R/X/V/F/Delete/F2`) and text chords (`Ctrl+Z/Ctrl+Y/Ctrl+D`) pass through untouched to native text editing.
   - `Ctrl+S` honors `_save.IsEffectivelyEnabled` and settles any active Inspector text draft through `SaveWorkspaceDocument()` / `DocumentDraftProtection` identically to `File → Save`.
   - When `MainWindow` is inside an active menu-bar keyboard session (`HandleMainMenuKey`), menu navigation retains priority (Spec 0155 R3/R4).
4. **Discoverability.**
   - `Edit` menu adds `Duplicate` (`Ctrl+D`) and `Delete` (`Delete`) items alongside `Undo` and `Redo`, bound to the exact existing enablement/guards.
   - Menu items and viewport toolbar buttons display concise shortcut hints in tooltips (`Move (W)`, `Rotate (E)`, `Scale (R)`, `World / Local (X)`, `Snap (V)`, `Focus selection (F)`, `Save (Ctrl+S)`, `Duplicate (Ctrl+D)`, `Delete (Del)`, `Rename (F2)`).

#### R3 — Viewport `Ctrl + Left-Click` Multi-Selection

1. **Consistent modifier reporting.** `ViewportWindow` populates `ViewportPointerEvent.Control` consistently on pointer messages (`WM_LBUTTONDOWN`, `WM_LBUTTONUP`, `WM_MOUSEMOVE`, `WM_RBUTTONDOWN/UP`, `WM_MBUTTONDOWN/UP`) via `GetKeyState(VK_CONTROL)` (or `MK_CONTROL`), matching `Alt` and `Shift`.
2. **Toggle semantics on viewport pick.**
   - **Plain Left-Click** (without `Ctrl`, movement ≤ `DragThresholdPixels`): unchanged — selects the hit entity/marker, or clears selection on miss.
   - **`Ctrl + Left-Click` on a pickable mesh or light/camera marker**: calls `_selection.Toggle(entity)` (same model rule as Hierarchy `Ctrl+Click`), enforces `RequireDocumentRevision.MaxWrites` (64 nodes, reporting `"Select up to 64 nodes."` without mutating selection on overflow), respects `ViewportVisibility` (`Pickable` and marker confirmation), records explicit selection history, and calls `PublishSelection(scroll: false)`.
   - **`Ctrl + Left-Click` on empty space (miss)**: leaves the current selection unchanged.
3. **Async stale-pick safety.** The `toggle` intent and the starting `_selection.Generation` are bound to the pick request (`_pickRequest`). If selection, document lifetime, camera intent, or visibility state changes before an async raycast or marker confirmation returns, the stale reply is discarded without mutating selection.

#### R4 — Documentation Alignment

Update [`docs/editor/index.html`](../editor/index.html) (Workspace Tour, Find & Select Objects, Transform/Hierarchy sections) to document the new viewport navigation controls, keyboard shortcuts, and viewport `Ctrl+Click` multi-selection.

### Non-functional

- **Performance:** Viewport navigation and fly ticks reuse existing camera-update coalescing (`EditorWorker.SetCamera` / `QueueCameraMotion`, one `control.setViewportCamera` per worker turn) and add zero per-frame Runtime or Renderer work when idle. No frame-path C++ files are modified (`atlantis_runtime --gate --applies` reports `false`).
- **Memory:** Negligible fixed client-side state (active gesture struct + 6-bit fly-key mask + shortcut lookup).
- **Portability:** Managed Windows Editor App only (`src/editor_app/`), preserving Android exclusion and zero native changes.
- **Other:** Zero new NuGet packages; `editor_app: package policy` and `editor_app: camera convention` conformance tests remain green.

## Proposed Design

1. **UI-free model layer (`Atlantis.Editor.Model`):**
   - Extend `ViewportMotion` in `ViewportNavigation.cs` to a discriminated motion struct supporting `Orbit`, `Look`, `Pan`, `Dolly`, `DollyDrag`, `Fly`, and `ScaleFlySpeed`, delegating directly to `EditorCamera`'s existing conformance-tested methods.
   - Add `ViewportNavigationSession` (UI-free state machine in `ViewportNavigation.cs` or sibling file) encapsulating pointer gesture classification (`LeftOrbit`, `MiddlePan`, `RightLookFly`, `AltRightDolly`), `DragThresholdPixels` click-vs-drag detection, held fly-key bitmask (`W/A/S/D/Q/E/Shift`), clamped fly `dt`, wheel dispatch (`ScaleFlySpeed` vs `Dolly`), and unconditional cancel/reset.
   - Add `EditorShortcuts` (UI-free resolver in `Atlantis.Editor.Model`) mapping normalized key + modifier inputs + context flags (`TextFocused`, `FlyActive`, `MenuOpen`, `PlaytestActive`, `ModalOrGestureActive`) to a closed `EditorShortcutCommand` enum (`Move`, `Rotate`, `Scale`, `ToggleSpace`, `ToggleSnap`, `Focus`, `Save`, `Duplicate`, `Delete`, `Rename`, `Undo`, `Redo`, `Cancel`).
2. **Win32 viewport bridge (`ViewportWindow.cs`):**
   - Populate `ViewportPointerEvent.Control` consistently on all pointer messages.
   - Add lightweight edit-mode pointer capture helpers (`BeginNavigationCapture()` / `EndNavigationCapture()`) separate from Playtest's cursor-recentering capture, releasing safely on `WM_CAPTURECHANGED`, `WM_KILLFOCUS`, `WM_CANCELMODE`, and `Dispose`.
3. **Shell wiring (`MainWindow.cs`, `MainWindow.Menus.cs`, `EditorSession.cs`):**
   - Replace `_pressed`/`_last`/`_dragging` in `MainWindow.OnPointer`/`OnWheel`/`OnUiTick`/`window.Key` with `ViewportNavigationSession`, driving `MoveViewport(...)` on pointer move, wheel, and 16 ms fly ticks.
   - Feed both Avalonia `KeyDown`/`KeyUp` and `ViewportWindow.Key` through `EditorShortcuts` (and into `ViewportNavigationSession` for held fly keys), executing only the existing guarded command paths.
   - Extend `EditorWorker.Raycast` / `PickResult` with `bool Toggle` and `ulong SelectionGeneration` (or track pending toggle metadata by `_pickRequest` in `MainWindow`), applying `_selection.Toggle(...)` on `Ctrl+Click` hits and preserving selection on `Ctrl+Click` misses.
   - Add `Duplicate` and `Delete` routes to `Edit` menu and update control tooltips.

## Architectural Impact

**None.** This Spec touches only `src/editor_app/` (and user documentation in `docs/editor/index.html`). It introduces no new subsystem boundary, no native C++ or RHI/Renderer/Platform/Runtime change, no wire protocol method, no C# SDK public API change, no threading change, and no NuGet package. All viewport navigation uses the existing `control.setViewportCamera` call and `EditorCamera` model (ADR-0128, ADR-0137); all picking uses existing `control.raycast` / `control.pickViewport` (ADR-0128, ADR-0185); all edits route through existing guarded `AuthoringConnection` transactions and undo history (ADR-0135, ADR-0136). No ADR is required.

## Alternatives Considered

- **Keep plain Right-drag as duplicate Orbit and put Look+Fly on a toolbar toggle:** Rejected. Plain Left-drag and `Alt+Left-drag` already provide Orbit; dedicating plain Right-drag to Look+Fly matches `EditorCamera`'s own documented E1 contract (`Camera.cs` lines 261, 305) and standard 3D editors (Unity/Unreal) without adding mode-switching UI chrome.
- **Make `Ctrl+Click` on empty viewport background clear selection:** Rejected. In dense scenes (such as Bistro), misclicking by a few pixels while holding `Ctrl` to add a 15th object should not destroy the in-progress selection; plain Left-Click on empty space already clears selection cleanly.
- **Add inline `TextBox` editing directly inside Hierarchy rows for `F2`:** Deferred to a future Hierarchy-focused Spec. Focusing Inspector's existing `_nameBox` (single selection) and opening existing `BatchRenameWindow` (multi-selection) delivers instant keyboard renaming with zero duplicate draft-protection state.

## Testing & Verification Plan

1. **Headless Model Unit Tests (`Atlantis.Editor.Tests`, GPU-free, `-L editor_app -LE gpu`):**
   - `ViewportNavigationTests`: unit tests for all 7 `ViewportMotion` kinds (including replay through `_pendingCameraMotion` after delayed clear), `ViewportNavigationSession` gesture routing (`LeftOrbit`, `AltLeftOrbit`, `MiddlePan`, `AltRightDolly`, `RightLookFly`), `dt` clamping, `Shift` fast fly, wheel fly-speed scaling vs dolly, capture-loss / cancel key clearing, and suppression of single-key shortcuts during Fly.
   - `EditorShortcutsTests`: complete truth table for every shortcut chord across Avalonia + Win32 virtual keys, verifying `TextBox` pass-through, Fly suppression, Playtest/menu/gesture blocking, and `Ctrl+S` / `Ctrl+Z` / `Ctrl+Y` / `Ctrl+Shift+Z` / `F2` dispatch.
   - `Selection` / `Ctrl+Click` toggle tests: hit toggle add/remove, 64-node cap refusal, miss preserves selection, stale pick-request and stale selection-generation discard, hidden/locked visibility refusal.
2. **Avalonia UI Headless/Window Tests (`MainWindowMenuTests` / new `SceneEditingShortcutsUiTests`):**
   - Verify `Edit` menu `Duplicate` and `Delete` routes mirror `_duplicate` / `_destroy` enablement and guards, tooltips carry shortcut hints, and `W/E/R/X/V/F/Ctrl+S/Ctrl+D/Delete/F2` invoke the exact guarded handlers without bypassing active filters or text drafts.
3. **Existing Editor App Suite & Live GPU Integration (`ctest -L editor_app`):**
   - `editor_app: package policy`, `editor_app: camera convention`, `editor_app: headless smoke`, `editor_app: integration on the default scene`, and `editor_app: integration on bistro` all pass clean with Vulkan Validation Layers enabled.
4. **Native Windows Manual Verification (writable scene + Bistro):**
   - Verify smooth Middle-drag Pan, Right-drag Look + `WASD/QE` + `Shift` Fly + wheel speed adjustment, `Alt+Right-drag` Dolly, Left-drag / `Alt+Left-drag` Orbit, capture release on Alt+Tab / edge drag.
   - Verify `W/E/R/X/V/F/Ctrl+S/Ctrl+D/Delete/F2/Ctrl+Z/Ctrl+Y` both when Hierarchy/Inspector has focus and immediately after clicking inside the embedded Vulkan Viewport.
   - Verify `Ctrl+Left-Click` on multiple meshes & markers toggles multi-selection (updating Group Gizmo and Batch Inspector), and `Ctrl+Left-Click` on sky preserves selection.
5. **Performance Gate Check:** Confirm `atlantis_runtime --gate --applies` reports `applies: false` (zero native/frame-path files changed).

## Risks & Open Questions

- **Win32 focus and key routing while holding Right Mouse Button in the embedded viewport:** Because the Runtime's `WS_CHILD` window never takes activation (ADR-0126 D1), `WM_KEYDOWN`/`WM_KEYUP` during Right-hold Fly may arrive on `MainWindow` (Avalonia) or on `ViewportWindow` depending on prior focus. Routing both sources into the single `ViewportNavigationSession` state machine (keyed by canonical key identity, deduplicating repeat downs) prevents missed releases; native verification on Windows will confirm clean `WASD/QE` fly with zero stuck keys across focus states.
- **Menu/Alt interaction during `Alt+Left-drag` / `Alt+Right-drag`:** Pressing and releasing `Alt` without a drag enters bare-Alt menu mode (Spec 0155 R3). Starting an `Alt+Left` or `Alt+Right` viewport drag must cancel `_menuAltPressed` so releasing `Alt` after orbiting/dollying does not unexpectedly activate the menu bar.

## Out of Scope / Future Work

- Gizmo upgrades (planar `XY`/`XZ`/`YZ` move handles, uniform single-object scale, 3D rotate rings, configurable Snap increments, Drop-to-Surface, spawn in front of viewport camera).
- Inspector ergonomics (degree-based rotation editing, independent axis fields with drag-scrubbing, Reset Transform button, color picker for lights/fog).
- Hierarchy context menu, double-click to focus, `Shift+Click` range selection, inline Hierarchy row rename, and Group-under-Empty-Parent.
