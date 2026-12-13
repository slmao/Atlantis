# Spec 0188 — Windows Editor Inspector Transform Actions, Axis Drag-Scrubbing, and Color Swatch Picker

- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Created:** 2026-12-13
- **Related Plan(s):** [Plan 0188](../plans/0188-editor-inspector-transform-scrub-and-color.md)
- **Approval:** Maintainer joint approval of J1–J5 (2026-12-13); [design PR #544](https://github.com/slmao/Atlantis/pull/544) merged to `main` as `080132eb`.
- **Related ADR(s):** None — see Architectural Impact
- **Baseline:** `4db75887` (`main`, post-Spec 0187 implementation PR #543).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Upgrade the managed Windows Editor's Inspector editing ergonomics for Transform and Color fields while preserving 100% compatibility with existing text-field automation and draft protection: add a `⋯` action menu on the Transform card (`Reset Transform`, `Reset Position`, `Reset Rotation`, `Reset Scale`, `Copy Transform`, and `Paste Transform` in single atomic Undo steps), support smooth horizontal pointer drag-scrubbing on the colored `X` / `Y` / `Z` axis tags (`Shift` 0.1× precision, `Ctrl` snap step, live Runtime World preview, one commit on release, clean `Esc`/right-click cancel), and add an inline RGB color preview swatch + native picker popover (`R`/`G`/`B` sliders and `#RRGGBB` hex input) for `Light.color` and `Camera.fog.color`.

## Motivation / Problem Statement

Following Specs 0186 and 0187 (viewport navigation, unified shortcuts, viewport multi-selection, and Hierarchy workflow), three high-frequency Inspector editing tasks still create friction in `Atlantis.Editor`:

1. **No Reset or Copy/Paste on Transform.** Every removable component card (`Renderable`, `Camera`, `Light`) has a `⋯` header action menu, while the `Transform` card has none. Resetting a node to identity `(0,0,0) / (0,0,0) / (1,1,1)` or copying a local Transform between nodes requires typing nine space-separated numbers across three fields (producing three separate Undo entries).
2. **No drag-scrubbing on `X`/`Y`/`Z` axis lanes.** The Spec 0184 redesign gave `Position`, `Rotation (rad)`, and `Scale` distinct colored `X`, `Y`, `Z` tags, yet dragging horizontally on those tags does nothing — fine visual alignment requires either grabbing viewport gizmos or manually typing numbers and pressing Enter repeatedly.
3. **Raw numeric RGB entry for Light and Fog colors.** `Light.color` and `Camera.fog.color` are rendered as bare space-separated floats (e.g. `1 0.94 0.86`) with no visual swatch preview and no slider/hex color picker.

## Goals

- Add a `⋯` action menu to the Inspector's `Transform` card providing `Reset Transform` (all three fields in one atomic Undo step), `Reset Position`, `Reset Rotation`, `Reset Scale`, `Copy Transform`, and `Paste Transform` (one atomic Undo step), refusing cleanly when unchanged or blocked by active drafts/gestures.
- Enable horizontal drag-scrubbing on the `X`, `Y`, and `Z` axis tags of `Transform` (`Position`, `Rotation (rad)`, `Scale`) with live Runtime World viewport preview (node + up to 256 descendants, reusing existing `IWorldPreview`), `Shift` fine mode (0.1×), `Ctrl` snap mode (`Gizmo.TranslateSnap` / `RotateSnapRadians` / `ScaleSnap`), one coalesced `SetProperty` commit + Undo entry on release, and full cancel/revert on `Esc`, right-click, capture loss, or window deactivation — while preserving plain click (< 3 px movement) opening the existing `Position, X Y Z` `TextBox` untouched.
- Display an inline clickable RGB swatch beside `Light.color` and `Camera.fog.color` (sRGB-encoded visual preview of the linear RGB value) that opens a native Flyout popover with `R`/`G`/`B` `[0..1]` sliders, numeric readouts, `#RRGGBB` hex entry, and explicit `Apply` / `Cancel` (one undoable commit on Apply), keeping the existing raw `TextBox` intact beside it.
- Keep all changes strictly inside `src/editor_app/` (plus manual updates in `docs/editor/index.html`) with zero native Runtime, Authoring, Platform, protocol, or NuGet changes.

## Non-Goals

- Changing `atlantis.remote/1`, `Atlantis.Gameplay`, `src/authoring/`, `src/runtime/`, `src/platform/`, or `src/editor/`.
- Replacing or renaming the existing `Position, X Y Z` / `Rotation (rad), X Y Z` / `Scale, X Y Z` `TextBox` controls (existing automation and draft-protection tests depend on them directly).
- Adding a 2D HSV color wheel, eyedropper, HDR exposure multiplier UI, or material-editor color pickers (scoped to scene-node Inspector `Light.color` and `Camera.fog.color` first).
- Converting stored `Transform.localEulerAnglesRadians` or `Rotation (rad)` text-box syntax to degrees (radians remain canonical; rotation tooltips may show degrees for convenience without altering text parsing).
- Multi-selection Batch Inspector drag-scrubbing or batch Transform Copy/Paste (single-node Inspector scope first).

## Requirements

### Functional

#### R1 — Transform Card `⋯` Menu (Reset & Copy/Paste Transform)

1. **Atomic multi-field Transform planning (`InspectorModel` / `TransformEditing`).**
   - Add `InspectorModel.CommitTransform(LocalTransform target, string label)`:
     - Reads the subject's current `Transform.localPosition`, `Transform.localEulerAnglesRadians`, and `Transform.localScale`.
     - Refuses if no subject is selected, any Transform field is missing or read-only, or any component of `target` is non-finite.
     - Emits `SetProperty` commands ONLY for the fields whose value actually differs from `target` (preserving exact float bit comparison / `PropertyValue.Equals`), refusing with `"unchanged"` if all three already match.
     - Produces ONE `EditPlan` (e.g. `"reset Transform"` or `"paste Transform"`) submitted as ONE authoring transaction and recorded as ONE Undo/Redo step via existing `EditRecorder`.
   - Individual reset helpers (`Reset Position` → `Vector3.Zero`, `Reset Rotation` → `Vector3.Zero`, `Reset Scale` → `Vector3.One`) commit a single `SetProperty` (refusing `"unchanged"` when already at identity).
2. **Session-scoped Transform clipboard.**
   - Store a lightweight in-memory `LocalTransform? _copiedTransform` on `MainWindow` (not persisted to OS clipboard or disk; cleared or kept across same-window scene switches? Keep across same-window scenes within the Editor window, cleared only when overwritten; finite-validated before paste).
3. **Transform card `⋯` menu UI.**
   - Add a `⋯` button on the `Transform` card header matching removable component cards (`AutomationProperties.Name = "Transform component actions"`), opening a native `Flyout` (`Placement = PlacementMode.BottomEdgeAlignedRight`) with:
     - `Reset Transform` — enabled when editable and at least one of Position/Rotation/Scale differs from identity (`(0,0,0) / (0,0,0) / (1,1,1)`).
     - `Reset Position` — enabled when editable and `localPosition != (0,0,0)`.
     - `Reset Rotation` — enabled when editable and `localEulerAnglesRadians != (0,0,0)`.
     - `Reset Scale` — enabled when editable and `localScale != (1,1,1)`.
     - Separator
     - `Copy Transform` — enabled whenever a valid finite `LocalTransform` is shown for the selected node.
     - `Paste Transform` — enabled when `_copiedTransform is LocalTransform copied`, Transform is editable, and at least one field differs from `copied`.
   - All actions block while an uncommitted text draft (`CurrentSceneInput() is not null`), active scrub, or gizmo/leave/recovery/playtest guard is active.
   - The `Transform` `⋯` flyout integrates with `CloseWorkspaceMenus()` and `CurrentShortcutContext().MenuOpen` (alongside other open Inspector flyouts).

#### R2 — Transform `X` / `Y` / `Z` Axis Tag Drag-Scrubbing

1. **Pure scrub state machine (`TransformAxisScrub` in `Atlantis.Editor.Model`).**
   - Tracks `FieldPath`, `AxisIndex` (`0 = X`, `1 = Y`, `2 = Z`), `StartLocal` (`LocalTransform`), `StartVector` (`Vector3`), `StartPointerX` (`double`), `DragThresholdPixels = 3.0`, `IsDragging`, and `CurrentVector`.
   - Base sensitivity per horizontal pixel:
     - `Transform.localPosition`: `0.02f` world units / px (fine `Shift`: `0.002f` / px; `Ctrl` snap: `Gizmo.TranslateSnap` = `0.5f`).
     - `Transform.localEulerAnglesRadians`: `0.01f` rad / px (fine `Shift`: `0.001f` / px; `Ctrl` snap: `Gizmo.RotateSnapRadians` = `15°`).
     - `Transform.localScale`: `0.01f` / px (fine `Shift`: `0.001f` / px; `Ctrl` snap: `Gizmo.ScaleSnap` = `0.1f`, clamped so dragged scale stays finite and never snaps through `0` when stepping with `Ctrl`).
   - Computes deterministic updated `Vector3` and `LocalTransform` from `(pointerX - startX, fine: Shift, snap: Ctrl)`, rejecting non-finite results safely.
2. **Pointer interaction on `X`/`Y`/`Z` axis tags (`MainWindow.cs`).**
   - Each 16 px colored axis `tag` inside `axisCells[i]` displays `Cursor = SizeWestEast` when `field.Editable` (while the numeric value side keeps `Cursor = Ibeam`).
   - Pressing left mouse button on `tag` (when `field.Editable`, `!PlaytestActive`, `!_leaveInProgress`, `!_recoveryDecision`, `CurrentSceneInput() is null`, `_gizmoGrab is null`, `_groupGrab is null`) starts a pending `TransformAxisScrub` and captures the Avalonia pointer (`e.Pointer.Capture(tag)`).
   - **Plain click (movement < 3 px before release):** releases capture without previewing or committing, focuses the existing `Position/Rotation/Scale, X Y Z` `TextBox`, and selects all — preserving 100% existing click-to-type behavior.
   - **Drag (movement ≥ 3 px):**
     - Enters active scrub (`IsDragging = true`), sets `ActiveEditGesture` guard (`CurrentShortcutContext().ActiveEditGesture == true`), updates the displayed axis text in real time, and sends coalesced Runtime World preview updates via `EditorWorker.PreviewLocalTransform(subject, previewLocal)` (updating the node and up to `GizmoDragController.MaxPreviewDescendants = 256` descendants in the Runtime World only, zero authoring commits).
     - **Release (left button up):** releases pointer capture, ends active scrub, clears Runtime preview tracking, and if `CurrentVector != StartVector` commits **ONE** `CommitField(field.Path, formatted)` authoring transaction (one Undo/Redo step + Apply); if unchanged, reverts Runtime World preview cleanly with zero commit.
     - **Cancel (`Escape`, right mouse press during drag, `PointerCaptureLost`, `Window.Deactivated`, selection/document change, or Playtest/leave transition):** releases capture, reverts the axis label text to `StartVector`, and invokes `EditorWorker.CancelLocalTransformPreview()` so the Runtime World immediately returns to the committed pose with zero authoring edit or Undo entry.
3. **Live preview safety (`EditorSession.cs`).**
   - `EditorWorker.PreviewLocalTransform` writes only to `IWorldPreview` (`RuntimeWorldPreview`) when `_apply.CanPreview`, `_selected == node`, `lifetime == MeshDocumentLifetime`, and `_tree.Contains(node)`, computing world matrices from `_transforms.WorldOf(_document, _tree, parent)` × `WorldMatrices.ComposeLocal(previewLocal)` (and child relative deltas up to 256 descendants). It never mutates `_document`, `_history`, or `_transforms` cache.
   - `CancelLocalTransformPreview()` restores the committed world matrices for the node and its previewed descendants via `IWorldPreview`.

#### R3 — Inline RGB Color Swatch & Quick Picker (`Light.color`, `Camera.fog.color`)

1. **Pure color helper (`InspectorColor` in `Atlantis.Editor.Model`).**
   - `IsColorField(InspectorField field)` returns `true` for `FieldControl.Float3` fields whose `Path` is `"Light.color"` or `"Camera.fog.color"`.
   - `ToPreviewSrgb(Vector3 linear)` clamps each channel to `[0, 1]` and converts linear RGB to sRGB bytes `(byte R, byte G, byte B)` using the IEC 61966-2-1 transfer curve (`c <= 0.0031308 ? 12.92*c : 1.055*pow(c, 1/2.4) - 0.055`) so the swatch accurately previews how the linear light/fog color appears on an sRGB display.
   - `ToHex(Vector3 linear)` formats `#RRGGBB` from `ToPreviewSrgb(linear)`.
   - `TryParseHex(string text, out Vector3 linear)` accepts `#RRGGBB` or `RRGGBB` (case-insensitive) and converts sRGB bytes back to linear `[0, 1]` `Vector3` (exact inverse IEC 61966-2-1 transfer).
   - `FormatLinearVec3(Vector3 color)` formats `R G B` using shortest round-trip `Float` text (`InspectorModel.Format`).
2. **Inline Swatch + Native Picker Popover (`MainWindow.cs`).**
   - For `InspectorColor.IsColorField(field)`, render a clickable 22×22 rounded color swatch `Button` (`AutomationProperties.Name = name + " color swatch"`) inline next to the existing `TextBox` (keeping the `TextBox` editable and visible for direct numeric entry, and keeping the swatch updated whenever the `TextBox` value changes).
   - Clicking the swatch (when `field.Editable` and no active draft/gesture) opens a native `Flyout` (`Placement = PlacementMode.BottomEdgeAlignedRight`, tracked by `MenuOpen` and `CloseWorkspaceMenus()`) containing:
     - Live color preview bar + `R`, `G`, `B` `[0.0 .. 1.0]` sliders with 3-decimal linear readouts (`0.000`–`1.000`),
     - `#RRGGBB` hex `TextBox` synchronized bidirectionally with the sliders (with invalid-hex hint without crashing),
     - `Apply` and `Cancel` buttons: `Apply` closes the popover and commits **ONE** `CommitField(field.Path, formatted)` authoring transaction (one Undo/Redo step); `Cancel` / dismiss closes without modifying the document.
   - If a `Camera.fog.color` currently holds an HDR component > `1.0`, the swatch clamps its visual preview to `[0, 1]` and notes `"HDR (>1.0) values shown clamped in sliders"` inside the popover so users are never surprised.

#### R4 — Documentation Alignment

Update [`docs/editor/index.html`](../editor/index.html) (`#edit` and `#look` sections, plus footer baseline) to document the Transform `⋯` actions (Reset & Copy/Paste), `X`/`Y`/`Z` axis drag-scrubbing (`Shift` fine / `Ctrl` snap / `Esc` cancel), and inline Light/Fog RGB color swatch pickers.

### Non-functional

- **Performance:** Drag-scrubbing coalesces preview writes (at most one `RuntimeWorldPreview.Write` per worker turn) and commits a single authoring transaction on release; idle CPU/GPU cost is zero (`atlantis_runtime --gate --applies` reports `applies: false`).
- **Memory:** Negligible fixed UI state (`LocalTransform? _copiedTransform`, one active `TransformAxisScrub`, and lazy picker Flyout).
- **Portability:** Managed Windows Editor App only (`src/editor_app/`), preserving Android exclusion and zero native changes.
- **Other:** Zero new NuGet packages; `editor_app: package policy` and `editor_app: camera convention` remain green; all existing Inspector/Transform automation tests (`Position, X Y Z`) remain 100% compatible.

## Proposed Design

1. **UI-free model layer (`Atlantis.Editor.Model`):**
   - `TransformEditing.cs` *(new)*:
     - `TransformAxisScrub` state machine (drag threshold, `Shift` fine / `Ctrl` snap math, finite/non-zero scale guards, `LocalTransform` builder).
     - `InspectorColor` (`IsColorField`, `ToPreviewSrgb`, `ToHex`, `TryParseHex`, `FromPreviewSrgb`, `FormatLinearVec3`).
   - `Inspector.cs`: add `CommitTransform(LocalTransform target, string label)` emitting ONE `EditPlan` with `SetProperty` for only the changed Transform fields.
2. **Worker layer (`EditorSession.cs`):**
   - Add `CommitTransform(EntityGuid node, LocalTransform target, string label)` submitting `_inspector.CommitTransform(target, label)` (guarded by `_selected == node` and `MeshDocumentLifetime`).
   - Add coalesced `PreviewLocalTransform(EntityGuid node, LocalTransform local)` and `CancelLocalTransformPreview()` reusing existing `RuntimeWorldPreview` (`IWorldPreview`) for live viewport feedback during axis scrubbing.
3. **Shell UI layer (`MainWindow.cs`):**
   - Add `⋯` action menu on the `Transform` component card header (`Reset Transform`, `Reset Position`, `Reset Rotation`, `Reset Scale`, `Copy Transform`, `Paste Transform`), keeping `_copiedTransform` on `MainWindow`.
   - Wire `X`/`Y`/`Z` axis tag pointer press/move/release/capture-lost handlers onto `TransformAxisScrub`, routing plain clicks (< 3 px) to `box.Focus(); box.SelectAll();`, active drags to `PreviewLocalTransform` + live axis label updates, release to single `CommitField`, and `Esc`/right-click/deactivation/capture-loss to `CancelTransformScrub()`.
   - Render the inline RGB swatch button + native picker `Flyout` for `InspectorColor.IsColorField(field)` (`Light.color`, `Camera.fog.color`).
   - Track open Inspector Transform/Color flyouts in `CloseWorkspaceMenus()` and `CurrentShortcutContext().MenuOpen`, and track active scrub in `CurrentShortcutContext().ActiveEditGesture` and `EditorShortcutCommand.Cancel` (`Escape`).

## Architectural Impact

**None.** This Spec touches only `src/editor_app/` (and user documentation in `docs/editor/index.html`). It introduces no new subsystem boundary, no native C++ or RHI/Renderer/Platform/Authoring/Runtime change, no wire protocol method, no C# SDK public API change, no threading change, and no NuGet package. All edits use existing `SetProperty` authoring transactions and `EditRecorder` undo history (ADR-0135, ADR-0136), and live scrub preview reuses existing `RuntimeWorldPreview` (`WorldMatrix` writes, ADR-0135 D1). No ADR is required.

## Alternatives Considered

- **Replace the `Position, X Y Z` `TextBox` with three separate per-axis `TextBox` controls:** Rejected. Seven existing UI test suites directly query `AutomationProperties.Name == "Position, X Y Z"` and test whole-vector draft protection on it. Adding drag-scrubbing directly onto the existing colored `X`/`Y`/`Z` axis tags while preserving click-to-focus on the existing `TextBox` delivers smooth per-axis manipulation with zero regression risk.
- **Commit authoring transactions on every mouse-move during drag-scrubbing:** Rejected. That would flood Undo history with dozens of entries per drag and trigger continuous `authoring.applyTracked` scene reloads. Reusing `RuntimeWorldPreview` during the drag and committing ONE `SetProperty` on release matches the existing Gizmo drag contract (Spec 0068 / ADR-0135 D1).
- **Use linear 0–255 hex without sRGB transfer in the color swatch:** Rejected. Showing raw linear values on an sRGB monitor makes mid-tone light colors look far too dark compared to what renders in the tone-mapped viewport; converting linear ↔ sRGB via IEC 61966-2-1 for swatch & `#RRGGBB` while keeping the `R`/`G`/`B` sliders and `TextBox` explicitly in linear `[0, 1]` gives both accurate visual preview and exact numeric fidelity.

## Testing & Verification Plan

1. **Headless Model Unit Tests (`Atlantis.Editor.Tests`, GPU-free, `-L editor_app -LE gpu`):**
   - `TransformEditingChecks` (`TransformEditingTests.cs` *new*):
     - `InspectorModel.CommitTransform`: full Reset Transform emits only changed fields in 1 transaction, single Undo restores all three fields simultaneously, single Redo reapplies; unchanged returns `"unchanged"` refusal; non-finite rejected; Copy/Paste round-trips cleanly.
     - `TransformAxisScrub`: drag threshold (< 3 px stays inactive click, ≥ 3 px activates), Position / Rotation / Scale sensitivities, `Shift` 0.1× precision, `Ctrl` snap rounding (including non-zero scale clamp), cancel restores `StartVector`, non-finite rejection.
     - `InspectorColor`: `IsColorField` matches only `Light.color` and `Camera.fog.color`, linear ↔ sRGB IEC 61966-2-1 round-trip accuracy, `#RRGGBB` / `RRGGBB` parsing & invalid-hex refusal, HDR > 1.0 clamping for preview swatch.
2. **Existing Editor App CTest Suite (`ctest -L editor_app`):**
   - All 6 tests (`package policy`, `package policy refuses ...`, `camera convention`, `headless smoke`, `integration on the default scene`, `integration on bistro`) pass clean under fatal Vulkan Validation Layers.
3. **Native Windows UI Verification (`--inspector-ergonomics-0188-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui`):**
   - Verify Transform `⋯` menu exposes Reset Transform / Reset Position / Reset Rotation / Reset Scale / Copy Transform / Paste Transform with exact enablement; verify Reset Transform commits in 1 transaction and single `Ctrl+Z` restores all changed fields; verify Copy Transform → select second node → Paste Transform copies all fields in 1 Undo step.
   - Verify `X`/`Y`/`Z` axis tag plain click (< 3 px) focuses existing `"Position, X Y Z"` `TextBox`; dragging ≥ 3 px enters active scrub, updates axis readout, cancels cleanly on `Escape` with zero commit, and commits 1 Undoable edit on release (including `Shift` fine and `Ctrl` snap).
   - Verify `Light.color` swatch renders beside the `Light.color` `TextBox`, opens the color picker popover, updates sliders from `#RRGGBB` hex input, cancels without committing, and commits 1 Undoable edit on `Apply`.
   - Verify `--menu-ui` passes for standard and compact layouts.
4. **Performance Gate & Docs Check:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`, `docs/editor/index.html` is updated accurately, and `git diff --check` is clean.

## Risks & Open Questions

- **Interaction between axis scrub capture and Inspector refresh:** If an external event arrives while dragging an axis tag, `BuildInspector` must defer rebuilding the Inspector panel until the active scrub finishes or cancels (reusing the existing `_inspectorDeferred` deferral mechanism already used while a `TextBox` is focused) so pointer capture is never orphaned mid-drag.
- **Avalonia `Slider` vs `TextBox` focus inside Color Picker Flyout:** While the color picker Flyout is open, `CurrentShortcutContext().MenuOpen` returns `true` so typing hex letters (`A`–`F`, `E`, `R`, `F`) never triggers single-key viewport shortcuts.

## Out of Scope / Future Work

- Gizmo planar move handles (`XY`/`XZ`/`YZ`), configurable Snap increment presets, and Drop-to-Surface placement.
- Multi-selection Batch Inspector axis scrubbing and Group-under-Empty-Parent.
- Degree-mode toggle for `Rotation` display or HSV 2D color wheel.
