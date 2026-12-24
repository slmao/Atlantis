# Plan 0297: Atlantis Animation Editor Studio Visual Redesign

- **Spec:** [Spec 0297](../specs/0297-animation-editor-studio-visual-redesign.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-24 (approved Spec 0297 + Plan 0297 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement the approved dark-studio Animation Editor visual redesign (`Atlantis_Animation_Editor_Redesign.html`) across `Atlantis.Editor.Model` and modular `Atlantis.Editor/AnimationEditor` panels with zero new NuGet packages and full automated + visual verification.

## Tasks & Sequencing

1. **M1 — Additive Headless Model Helpers (`Atlantis.Editor.Model`):**
   - Extend `AnimationEditorWorkspaceModel.cs` with `ShowSockets` / `SetShowSockets`, `ClipSearchFilter` / `SetClipSearchFilter`, `SelectedEventId` / `SelectEvent`, and `SetEventField`.
   - Extend `AnimationControllerWorkspaceModel.cs` with `AnimLivePosePreview` and `EvaluateLivePosePreview()` for live FK/socket PiP preview (100% Avalonia-free).
2. **M2 — Modular Studio Panels & Window Shell (`Atlantis.Editor`):**
   - Add `AnimEditorTheme.cs` reusing `UiEditorTheme` tokens/helpers plus animation-specific vector icon paths and track/mode badges.
   - Add `AnimViewportControl.cs` (3D-projected FK skeleton, perspective grid, dashed root trajectory, RGB socket triad/prop, orbit/zoom, floating HUD; reusable for full Clip viewport and Controller PiP).
   - Add `AnimTimelinePanel.cs` (multi-track timeline header, lockable striped lanes, time ruler + blue Slice bracket, exact playhead scrub, draggable diamond event markers with 1-Drag=1-Undo).
   - Add `AnimControllerGraphCanvas.cs` (dot-grid canvas, curved Bezier transitions with arrowheads & priority pills, styled state cards with `★`/`🔒`/`1D`/emerald sim progress, 1-Drag=1-Undo node drag, bottom-left PiP overlay).
   - Add `AnimDebugPanel.cs` (purple read-only `PlaytestObserve` HUD, report/character/failure jump cards, read-only annotated graph, colored tick strip + scrubber, candidate edge cards & pose audit).
   - Redesign `AnimationEditorWindow.cs` as the Studio shell (header + doc tabs + loopback pill, grouped mode-aware toolbar, shortcuts, 3-pane `GridSplitter` layouts for Clip / Controller / Debug, right 3-subtab Controller workbench, Studio status bar; preserves `MainWindow` constructor compatibility).
3. **M3 — Standalone Launcher, Tests & Verification:**
   - Add `--anim [<path>]`, `--anim-tab <clip|controller|debug>`, and `--anim-smoke` (`AnimEditorApplication`) in `Program.cs`.
   - Add `anim-0297` unit checks in `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`.
   - Build Release out-of-tree (`--artifacts-path build/csharp_extra`), run `Atlantis.Editor.Tests --repo`, run `Atlantis.Editor.exe --anim-smoke`, and visually verify live desktop screenshots of Clip, Controller, and Debug tabs.

## Files Touched

- `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimEditorTheme.cs` (new)
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimViewportControl.cs` (new)
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimTimelinePanel.cs` (new)
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimControllerGraphCanvas.cs` (new)
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimDebugPanel.cs` (new)
- `src/editor_app/Atlantis.Editor/AnimationEditor/AnimationEditorWindow.cs`
- `src/editor_app/Atlantis.Editor/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`
- `docs/specs/0297-animation-editor-studio-visual-redesign.md`, `docs/plans/0297-animation-editor-studio-visual-redesign.md`, `docs/specs/README.md`

## Verification Checklist

- [x] Release out-of-tree build (`Atlantis.Editor` + `Atlantis.Editor.Tests` via `--artifacts-path build/csharp_extra`) succeeded with 0 warnings, 0 errors, and zero stray `bin`/`obj` folders.
- [x] `Atlantis.Editor.Tests --repo` passed all `1792/1792` checks (`0` failed), including all `anim-0297` checks (`ShowSockets`, `ClipSearchFilter`, `SelectedEventId`, `SetEventField`, `EvaluateLivePosePreview`, `--anim`/`--anim-smoke`/`--anim-tab`).
- [x] `editor_app: package policy`, `editor_app: package policy refuses unpinned, unlisted and unlocked packages`, `csharp: rules`, `Atlantis.Editor.exe --anim-smoke` (exit `0`), and `Atlantis.Editor.exe --ui-smoke` (exit `0`) passed cleanly.
- [x] Live Avalonia desktop screenshots (`1396×899`) of `Clip`, `Controller`, and `Debug` tabs visually matched `Atlantis_Animation_Editor_Redesign.html` with zero overlap, clipping, or broken text.

## Rollback & Definition of Done

Revert the PR commit(s); zero C++/shader/C ABI/runtime/package changes. See [definition-of-done.md](../process/definition-of-done.md).
