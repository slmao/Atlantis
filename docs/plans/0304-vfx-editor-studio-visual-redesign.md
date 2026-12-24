# Plan 0304: Atlantis VFX Editor Studio Visual Redesign

- **Spec:** [Spec 0304](../specs/0304-vfx-editor-studio-visual-redesign.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-25 (approved Spec 0304 + Plan 0304 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement the confirmed dark-studio VFX Editor visual redesign (`Atlantis_VFX_Editor_Redesign.html`) across `Atlantis.Editor.Model` and modular `Atlantis.Editor/VfxEditor` panels—unified with UI Editor (`Spec 0250`) and Animation Editor (`Spec 0297`)—with zero new NuGet packages and full automated + visual verification.

## Tasks & Sequencing

1. **M1 — Additive Headless Model State (`Atlantis.Editor.Model`):**
   - Extend `VfxEditorWorkspaceModel.cs` with `VfxWorkspaceMode`, `VfxInspectorSubTab`, `VfxBottomDrawerTab`, `VfxAuditTier`, `VfxOpenDocumentTabInfo`, `VfxAuditEntry`, `VfxProtocolLogEntry`, viewport overlay/zoom/loop state, `EmitterSearchFilter`, preview-only emitter visibility mute, `GetOpenDocumentTabs()`, `SelectiveUndoTransaction(...)`, bounded `ProtocolLog`, and non-destructive `RunLocalTemplateAudit(...)` (100% Avalonia-free; preserves all existing defaults and APIs).
2. **M2 — Modular Studio Panels & Window Shell (`Atlantis.Editor`):**
   - Add `VfxEditorTheme.cs` reusing `UiEditorTheme` tokens/helpers plus VFX-specific Lucide vector icon paths and render-mode/tier badges.
   - Add `VfxViewportPanel.cs` (3D-projected deterministic snapshot renderer over `VfxCpuSimulator`, synchronized single/split A/B views, yaw+pitch orbit & wheel zoom, ground grid, bounding wireframe, Overdraw thermal heatmap mode, translucent floating HUD pills).
   - Add `VfxTimelinePanel.cs` (multi-track 60 Hz timeline with left track labels, tick ruler `t0..t72`, colored emitter bars, burst diamond markers, amber lock hatching, dashed violet Proposal B overlay bars, and direct pointer scrubbing).
   - Add `VfxInspectorPanel.cs` (3-subtab right workbench: `Properties` grouped cards + hero header + StaticMesh picker; `Curves & Color` dedicated 2D Size-over-Life curve canvas with presets & interactive multi-stop lossless RGBA gradient editor; `AI Review` violet proposal diff/invariance card + Studio-styled JSON trial modal).
   - Add `VfxAuditPanel.cs` (Release Audit Cockpit with 4 KPI cards and 7-asset `Desktop`/`Mobile` budget matrix with jump-to-edit and one-click AI Fix actions).
   - Redesign `VfxEditorWindow.cs` as the 5-row Studio shell (flush-bottom multi-doc tabs + `+` variant + Loopback pill, mode-aware Studio toolbar, keyboard shortcuts, `GridSplitter` 3-pane layout, searchable left Effect Library & Emitter Hierarchy DAG dock, collapsible bottom drawer for `History & Selective Undo` / `Diagnostics & Budgets` / `Loopback / MCP Log`, and Studio status bar; preserves `MainWindow` constructor compatibility).
3. **M3 — Standalone Launcher, Tests & Verification:**
   - Add `--vfx [<template-or-path>]`, `--vfx-mode <author|compare|audit>`, and `--vfx-smoke` (`VfxEditorApplication`) in `Program.cs`.
   - Add `vfx-0304` unit tests in `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`.
   - Build Release out-of-tree (`--artifacts-path build/csharp_extra`), run `Atlantis.Editor.Tests --repo`, run `Atlantis.Editor.exe --vfx-smoke` (and `--anim-smoke` / `--ui-smoke` regression checks), and capture/verify live Avalonia screenshots of `Author`, `Compare A/B`, and `Audit` modes.

## Files Touched

- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorTheme.cs` (new)
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxViewportPanel.cs` (new)
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxTimelinePanel.cs` (new)
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxInspectorPanel.cs` (new)
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxAuditPanel.cs` (new)
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorWindow.cs`
- `src/editor_app/Atlantis.Editor/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`
- `docs/specs/0304-vfx-editor-studio-visual-redesign.md`, `docs/plans/0304-vfx-editor-studio-visual-redesign.md`, `docs/specs/README.md`

## Verification Checklist

- [x] Release out-of-tree build (`Atlantis.Editor` + `Atlantis.Editor.Tests` via `--artifacts-path build/csharp_extra -warnaserror -nr:false`) succeeded with 0 warnings, 0 errors, and zero stray `bin`/`obj` folders.
- [x] `Atlantis.Editor.Tests --repo` passed all `1871/1871` checks (`0` failed), including all pre-existing `VfxEditorTests` checks and 15 new `vfx-0304` checks (`WorkspaceMode`, `InspectorSubTab`, `BottomDrawerTab`, viewport overlays/zoom, emitter search/visibility mute, `GetOpenDocumentTabs`, `SelectiveUndoTransaction`, `RunLocalTemplateAudit`, `ProtocolLog`, `--vfx`/`--vfx-mode`/`--vfx-smoke`).
- [x] `editor_app: package policy`, `csharp: rules`, `Atlantis.Editor.exe --vfx-smoke` (exit `0`), `Atlantis.Editor.exe --anim-smoke` (exit `0`), and `Atlantis.Editor.exe --ui-smoke` (exit `0`) passed cleanly.
- [x] Live Avalonia desktop screenshots (`1436×919`) of `Author`, `Compare A/B`, and `Audit` modes visually verified against `Atlantis_VFX_Editor_Redesign.html` with zero overlap, clipping, or broken text.

## Rollback & Definition of Done

Revert the PR commit(s); zero C++/shader/C ABI/runtime/authoring/package changes. See [definition-of-done.md](../process/definition-of-done.md).
