# Plan 0186 — Windows Editor Viewport Navigation, Scene-Editing Shortcuts, and Ctrl-Pick Multi-Selection

- **Spec:** [Spec 0186](../specs/0186-editor-viewport-navigation-and-shortcuts.md)
- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Joint Human Review:** Approved (J1–J5 and M1–M4 authorized by maintainer on 2026-12-13 after merging [design PR #540](https://github.com/slmao/Atlantis/pull/540) at `55b7845b`).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Spec 0186 R1–R4 in the managed Windows Editor App (`src/editor_app/`) and update `docs/editor/index.html`, adding complete edit-mode viewport navigation, unified scene-editing shortcuts across Avalonia and the hosted viewport, and viewport `Ctrl + Left-Click` multi-selection toggling.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0186 and Plan 0186 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer merges the design PR.
2. **M1 — UI-Free Models & Unit Tests (R1, R2, R3 model core).**
   - Extend `ViewportMotion` (`ViewportNavigation.cs`) with `Orbit`, `Look`, `Pan`, `Dolly`, `DollyDrag`, `Fly`, and `ScaleFlySpeed` delegating to `EditorCamera`.
   - Add `ViewportNavigationSession` (gesture classification, drag threshold, fly-key mask, clamped `dt`, wheel fly-speed vs dolly, capture/cancel hygiene) and `EditorShortcuts` (unified chord + focus/mode guard resolver) under `Atlantis.Editor.Model`.
   - Add comprehensive GPU-free unit tests in `Atlantis.Editor.Tests` (`ViewportNavigationTests.cs`, new `EditorShortcutsTests.cs`) covering every motion, pending-motion replay, gesture cancellation, shortcut guard, and additive pick-toggle transition.
3. **M2 — Viewport Input, Capture & Full Edit-Mode Navigation (R1, R3).**
   - Update `ViewportWindow.cs` to report `Control` consistently across pointer messages and expose edit-mode `BeginNavigationCapture()` / `EndNavigationCapture()` hooks with clean release on `WM_CAPTURECHANGED`, `WM_KILLFOCUS`, `WM_CANCELMODE`, and `Dispose`.
   - Wire `ViewportNavigationSession` in `MainWindow.cs` (`OnPointer`, `OnWheel`, `OnUiTick`, `window.Key`, Avalonia `KeyDown`/`KeyUp`, `Deactivated`, `CaptureLost`, Playtest/dialog cancellation), cancelling `_menuAltPressed` when `Alt+Left`/`Alt+Right` drags start so releasing `Alt` does not open the menu bar.
   - Wire `Ctrl + Left-Click` multi-selection toggle in `MainWindow.cs` and `EditorSession.cs` (`Pick`, `OnPicked`, marker confirmation), binding toggle intent and selection generation to `_pickRequest`, preserving selection on miss, and enforcing the 64-node cap and visibility rules.
4. **M3 — Unified Keyboard Shortcuts & Menu Discoverability (R2).**
   - Route both Avalonia `KeyDownEvent` and `ViewportWindow.Key` through `EditorShortcuts` to the existing guarded handlers (`W/E/R/X/V/F`, `Ctrl+S`, `Ctrl+D`, `Delete`, `F2`, `Ctrl+Z`, `Ctrl+Y`/`Ctrl+Shift+Z`, `Escape`).
   - Add `Duplicate` and `Delete` routes to the `Edit` menu in `MainWindow.Menus.cs` (bound to `_duplicate` and `_destroy`) and add concise shortcut hints to menu and viewport tooltips.
   - Add UI-level tests verifying shortcut routing, guard adherence, `TextBox` pass-through, Fly suppression, and `Edit` menu routes.
5. **M4 — Verification, Manual Update & Implementation PR (R4).**
   - Run full `editor_app` CTest suite (unit, package policy, camera conformance, headless smoke, default scene integration, Bistro integration) under fatal Vulkan Validation Layers.
   - Perform native Windows verification on both a writable scene and Bistro for navigation, focus-agnostic shortcuts, and `Ctrl+Click` multi-selection.
   - Update `docs/editor/index.html` with the new viewport controls, shortcuts, and `Ctrl+Click` multi-selection behavior.
   - Confirm `atlantis_runtime --gate --applies` reports `applies: false` and open the implementation PR for human review and merge.

## Joint Review Decisions

| Item | Recommendation |
|---|---|
| **J1 — Right-drag navigation** | Reassign plain Right-drag in edit mode from duplicate Orbit to First-Person **Look + WASD/QE Fly** (+ wheel fly-speed scaling), matching `EditorCamera` (`Camera.cs`) and E1 Spec 0062, while retaining plain Left-drag and `Alt+Left-drag` as Orbit, Middle-drag as Pan, and `Alt+Right-drag` as Dolly-drag. |
| **J2 — `Ctrl+Click` miss behavior** | Keep the current selection intact when `Ctrl + Left-Click` misses geometry and markers in the viewport (plain Left-Click on empty space still clears selection). |
| **J3 — `F2` rename target** | Focus and select all in Inspector's existing `_nameBox` for single selection (switching to the Inspector tab if needed), and open existing `BatchRenameWindow` for multi-selection (≥ 2). |
| **J4 — `Edit` menu discoverability** | Add `Duplicate` (`Ctrl+D`) and `Delete` (`Delete`) routes to the `Edit` menu alongside `Undo`/`Redo` using the exact existing guards, and include shortcut hints in tooltips. |
| **J5 — Verification & authorization** | Approve the verification checklist below and authorize M1–M4 implementation through verification and a review-ready implementation PR after design merge. |

## Files / Modules Touched (expected)

| Files | Scope |
|---|---|
| `src/editor_app/Atlantis.Editor.Model/ViewportNavigation.cs` | Extended `ViewportMotion` (`Orbit`, `Look`, `Pan`, `Dolly`, `DollyDrag`, `Fly`, `ScaleFlySpeed`) and `ViewportNavigationSession` state machine. |
| `src/editor_app/Atlantis.Editor.Model/EditorShortcuts.cs` *(new)* | UI-free shortcut mapping and focus/mode guard resolver shared by Avalonia and Win32 viewport keys. |
| `src/editor_app/Atlantis.Editor/ViewportWindow.cs` | Consistent `Control` modifier population on pointer events; edit-mode `BeginNavigationCapture()` / `EndNavigationCapture()` lifecycle. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, `MainWindow.Menus.cs` | `ViewportNavigationSession` wiring (pointer, wheel, 16 ms fly tick, capture/focus cleanup), `EditorShortcuts` dispatch from Avalonia + `ViewportWindow.Key`, `Ctrl+Click` viewport pick toggling, `Edit` menu `Duplicate`/`Delete` routes, shortcut tooltips, `Alt+drag` menu-key suppression. |
| `src/editor_app/Atlantis.Editor/EditorSession.cs` | Carry `Toggle` and `SelectionGeneration` metadata on `PickResult` / `Raycast` (only if not held purely in `MainWindow` by `_pickRequest`); replay extended `ViewportMotion` items cleanly in `SettleCameraMotion`. |
| `src/editor_app/tests/Atlantis.Editor.Tests/ViewportNavigationTests.cs`, `MainWindowMenuTests.cs`, `Program.cs`, new `EditorShortcutsTests.cs` | Model unit tests for motions, fly ticks, capture reset, shortcut truth table, `Ctrl+Click` toggle & stale-pick rejection, and UI route/guard checks. |
| `docs/editor/index.html` | M4 documentation updates for viewport navigation, shortcuts, and viewport `Ctrl+Click` multi-selection. |
| `docs/specs/0186-editor-viewport-navigation-and-shortcuts.md`, `docs/plans/0186-editor-viewport-navigation-and-shortcuts.md`, `docs/specs/README.md` | Design under review. |

## Sequencing & Dependencies

- M1 lands first so every camera motion, fly tick, and shortcut guard is proven in pure UI-free unit tests before touching Win32/Avalonia handlers.
- M2 (viewport navigation + `Ctrl+Click` picking) precedes M3 (shortcuts) because `R2` depends on `ViewportNavigationSession.IsFlyActive` to suppress `W/E/R/...` tool shortcuts while flying.
- M4 runs after M1–M3 stabilize.
- No dependency on any open PR; zero native/protocol changes required.

## Verification Checklist

- [ ] **Unit tests (`ctest --test-dir build-editor -C Debug -L editor_app -LE gpu --output-on-failure`):**
  - `ViewportMotion` applies `Orbit`, `Look`, `Pan`, `Dolly`, `DollyDrag`, `Fly`, and `ScaleFlySpeed` matching `EditorCamera` exactly, including queued replay after delayed camera clear.
  - `ViewportNavigationSession` covers click-vs-drag threshold, `LeftOrbit`, `AltLeftOrbit`, `MiddlePan`, `AltRightDolly`, `RightLookFly`, clamped `dt`, `Shift` fast fly, wheel speed scaling vs dolly, and complete key/gesture reset on cancel/capture-loss/deactivation.
  - `EditorShortcuts` verifies every binding (`W/E/R/X/V/F/Ctrl+S/Ctrl+D/Delete/F2/Ctrl+Z/Ctrl+Y/Ctrl+Shift+Z/Escape`) across Avalonia and Win32 virtual keys, plus `TextBox`, Fly, Playtest, menu, and active-gesture guards.
  - `Ctrl+Click` toggle tests verify hit add/remove, 64-node cap refusal, miss preservation, visibility filtering, and stale-pick discard.
  - `editor_app: package policy` and `editor_app: camera convention` remain green.
- [ ] **Headless & live GPU integration tests (`ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`):**
  - `editor_app: headless smoke against atlantis_runtime --listen` passes.
  - `editor_app: integration on the default scene` and `editor_app: integration on bistro` pass.
- [ ] **Image regression tests:** N/A (no rendering/shader changes).
- [ ] **Vulkan Validation Layers clean:** Fatal VVL clean across all `editor_app` GPU runs and manual Windows checks.
- [ ] **Performance gate:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`.
- [ ] **Native Windows manual checks (writable scene + Bistro):**
  - Middle-drag Pan, Right-drag Look + `WASD/QE` + `Shift` Fly + wheel speed feedback, `Alt+Right-drag` Dolly, Left-drag / `Alt+Left-drag` Orbit, clean release after dragging past viewport edge and after Alt+Tab, and `Alt+drag` does not activate the menu bar on release.
  - `W/E/R/X/V/F/Ctrl+S/Ctrl+D/Delete/F2/Ctrl+Z/Ctrl+Y` work identically from Hierarchy, Inspector buttons, and embedded Viewport, and do not hijack text entry inside Inspector `TextBox` fields or Hierarchy search.
  - `Ctrl+Left-Click` adds/removes meshes and markers into multi-selection (showing Group Gizmo & Batch Inspector), and `Ctrl+Left-Click` on empty sky keeps the current selection.
- [ ] **Documentation:** `docs/editor/index.html` updated accurately; `git diff --check` clean.

## Rollback Plan

Revert the implementation PR (and the M4 manual update). No asset, scene format, protocol, settings schema, or native Runtime state is altered, so rollback is cleanly reversible with zero migration impact.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond the Verification Checklist above.
