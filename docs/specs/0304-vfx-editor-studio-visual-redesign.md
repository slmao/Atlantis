# Spec 0304: Atlantis VFX Editor Studio Visual Redesign

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-25
- **Approval:** slmao, 2026-12-25 (joint sign-off authorizing Spec 0304 + Plan 0304 implementation, verification, and PR)
- **Related Plan(s):** [Plan 0304](../plans/0304-vfx-editor-studio-visual-redesign.md)
- **Related ADR(s):** None (presentation & additive ViewModel state only; preserves [ADR 0327](../adr/0327-vfx-coediting-and-cpu-reference-simulator.md)–[ADR 0331](../adr/0331-vfx-f6-indirect-hotreload-and-release-acceptance.md), [ADR 0333](../adr/0333-vfx-document-identity-typed-selective-undo-and-synchronized-coauthoring.md), and [ADR 0337](../adr/0337-vfx-gpu-pool-freelist-migration-early-fallback-and-60hz-contract.md) unchanged)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Redesign the Avalonia `Atlantis.Editor` VFX Editor (`VfxEditorWindow`, refactored into cohesive modular panels) to match the confirmed dark-studio HTML design prototype (`Atlantis_VFX_Editor_Redesign.html`), visually unified with the UI Editor ([Spec 0250](0250-ui-editor-studio-visual-redesign.md) / [UiEditorTheme.cs](../../src/editor_app/Atlantis.Editor/UiEditor/UiEditorTheme.cs)) and Animation Editor ([Spec 0297](0297-animation-editor-studio-visual-redesign.md) / [AnimEditorTheme.cs](../../src/editor_app/Atlantis.Editor/AnimationEditor/AnimEditorTheme.cs)) under Atlantis's zero-NuGet constraints.

## Problem

The existing `VfxEditorWindow.cs` (1,454 lines) uses a legacy two-column flat layout (`*,360`) and legacy teal/slate palette (`#0e1116` / `#80e6d2`) that visually diverge from the rest of Atlantis Studio. It also stacks emitter tabs, 9+ force/shading sliders, the StaticMesh picker, the 2D Size-over-Life curve canvas, the RGBA gradient canvas, 5 gradient stop sliders, module stack summary, AND the AI proposal review card into a single cramped scrollable column, lacks multi-document tabs for non-destructive switching, lacks a dedicated emitter hierarchy/DAG dock, lacks a bottom history/selective-undo & diagnostics drawer, and has no standalone `--vfx` / `--vfx-smoke` launch mode.

## Goals & Non-Goals

- **Goals:**
  - Unify VFX Editor visual hierarchy with Atlantis Studio dark graphite tokens (`#0F1014` app base, `#14151A` title bar, `#1D1F26` toolbar, `#17181D` docks, `#1A1C22` grouped cards, `#2867EB` primary blue, `#B68BF5` AI/audit violet, `#F0B03B` lock/dirty amber, Lucide linear vector icons) by reusing `UiEditorTheme` directly.
  - Deliver the confirmed 5-row Studio shell and 3-workspace layout (`Author` | `Compare A/B` | `Audit`): flush-bottom multi-document tabs with dirty dots & `rN` pills + `+` variant button + Loopback status pill, mode-aware Studio toolbar + shortcuts, searchable left Effect Library & Emitter DAG dock, synchronized 3D viewport with Overdraw thermal heatmap & floating HUDs, multi-track scrubbable 60 Hz timeline with lock hatching & Proposal B overlay bars, 3-subtab grouped-card right Inspector (`Properties` | `Curves & Color` | `AI Review`), Release Audit Cockpit (`Desktop` / `Mobile`), and collapsible bottom Studio drawer (`History & Selective Undo` | `Diagnostics & Budgets` | `Loopback / MCP Log`).
  - Keep `Atlantis.Editor.Model` 100% Avalonia-free and preserve all V1 / V1-R1 / V1-R2 authoring, OCC, AI lock, lossless multi-stop gradient, selective undo, hot-reload, and dirty-draft safety guarantees with 100% backward compatibility for existing `VfxEditorTests`.
- **Non-Goals:**
  - No changes to C++, Vulkan renderer/shaders, C ABI, `Atlantis.Vfx.Authoring`, `Atlantis.Engine`, `Atlantis.Mcp`, `.avfx` binary format, or NuGet dependencies (`allowed_packages.txt` untouched).
  - No docking into `MainWindow`'s 3D viewport tab layout (`VfxEditorWindow` remains opened from `MainWindow` via `new VfxEditorWindow(_vfxWorkspace)` and additionally launchable standalone via `--vfx` / `--vfx-smoke`).

## Requirements

1. **R1 (Additive Headless Model State — `Atlantis.Editor.Model`):**
   - Add `VfxWorkspaceMode` (`Author`, `CompareAB`, `Audit`), `VfxInspectorSubTab` (`Properties`, `CurvesAndColor`, `AiReview`), `VfxBottomDrawerTab` (`History`, `Diagnostics`, `ProtocolLog`), `VfxAuditTier` (`Desktop`, `Mobile`), `VfxOpenDocumentTabInfo`, `VfxAuditEntry`, and `VfxProtocolLogEntry` (100% Avalonia-free).
   - Extend `VfxEditorWorkspaceModel` with additive Studio state and methods:
     - `WorkspaceMode` / `SetWorkspaceMode(VfxWorkspaceMode)` (synchronizing `PreviewMode` cleanly when entering `CompareAB`, without altering default initial `PreviewMode = SideBySideAB` on construction).
     - `InspectorSubTab` / `SetInspectorSubTab(VfxInspectorSubTab)`, `BottomDrawerTab` / `SetBottomDrawerTab(VfxBottomDrawerTab)`, `BottomDrawerExpanded` / `SetBottomDrawerExpanded(bool)`.
     - Viewport presentation controls: `ShowGrid` (`true`), `ShowBounds` (`false`), `ShowOverdraw` (`false`), `ShowLighting` (`true`), `OrbitZoom` (`1.0f`, clamped `[0.45f, 2.4f]`), `LoopPlayback` (`true`), plus corresponding setters and `ResetCamera()` resetting yaw, pitch, and zoom.
     - Emitter hierarchy presentation controls: `EmitterSearchFilter` / `SetEmitterSearchFilter(string?)`, preview-only visibility mute set `ToggleEmitterVisibility(string)` / `IsEmitterVisible(string)` (never mutating the authored document or revision).
     - Multi-document tab summary helper `GetOpenDocumentTabs()` reading open draft IDs, revisions, dirty state, staged proposal presence, and emitter counts from `VfxAuthoringSession`.
     - Per-transaction selective undo helper `SelectiveUndoTransaction(string transactionId, VfxSelectiveUndoPolicy policy)` alongside existing `SelectiveUndoLastAiTransaction(...)`, plus bounded `ProtocolLog` ring recording real session/tool operations.
     - Non-destructive local Release Audit helper `RunLocalTemplateAudit(IEnumerable<string>? templateNames = null)` evaluating the 7 official showcase templates (`impact_metal`, `gpu_ember_storm`, `firework_burst`, `arcane_vortex`, `custom_mesh_barrage`, `ribbon_trail`, `debris_shatter`) via real `VfxBinaryCompiler.Compile` + `VfxCpuSimulator.Simulate` + `VfxBatchVerifier.EvaluateBudget` without modifying open drafts.

2. **R2 (Studio Shell, Document Tabs, Mode-Aware Toolbar, Bottom Drawer & Shortcuts):**
   - Add `VfxEditorTheme.cs` reusing `UiEditorTheme` brushes/fonts/controls plus VFX-specific Lucide SVG icon paths and render-mode/tier badges.
   - Rebuild `VfxEditorWindow.cs` as the 5-row Studio shell:
     - Row 1 (`38px`): brand mark (`Atlantis VFX Editor` + `STUDIO`), clickable flush-bottom document tabs (color dot, dirty amber dot, `rN` badge, `+` variant button), live Loopback status pill, and `Auto Hot-Reload` pill toggle.
     - Row 2 (`42px`): segmented `Author` | `Compare A/B` (with pending badge) | `Audit` switcher, context-sensitive center bar (Transport `Play/Pause`, `Step -1/+1`, Speed `0.25x..2.0x`, `Loop`, monospace timecode chip, `Grid` / `Bounds` / `Overdraw` / `Lighting` / `Reset Cam`; in `Audit`: `Desktop` / `Mobile` segmented switch, `Run Local Audit`, `Stage Mobile Fix`, audit summary chip), and right group (`Undo`, `Redo`, `Compile .avfx`, `Hot-Reload`, `Vulkan Preview`, `AI Propose`, `Save`).
     - Row 3 (`1fr`): `GridSplitter` 3-pane layout (`272 | * | 356` in `Author`/`Compare A/B`; `* | 356` in `Audit`).
     - Row 4 (`Auto`, collapsible): Bottom Studio Drawer with count badges (`History & Selective Undo` with `Human`/`AI` actor badges, policy selector `PreserveHumanOverlap`/`AbortOnOverlap`, and per-AI-transaction `Selective Undo` action; `Diagnostics & Budgets` with validation rows and Desktop/Mobile overdraw meters; `Loopback / MCP Log`).
     - Row 5 (`24px`): Studio status bar (`.avfx v5` badge, live status message, peak/overdraw telemetry, keyboard shortcut legend).
   - Keyboard shortcuts: `Space` (Play/Pause), `,` / `.` (Step -1 / +1 tick), `1` / `2` / `3` (`Author` / `Compare A/B` / `Audit`), `Ctrl+Z` (Undo), `Ctrl+Y` (Redo).

3. **R3 (Left Dock: Effect Library & Emitter Hierarchy DAG):**
   - Top Effect Library grid for quick non-destructive switching across the 7 official templates (`impact_metal`, `gpu_ember_storm`, `firework_burst`, `arcane_vortex`, `custom_mesh_barrage`, `ribbon_trail`, `debris_shatter`), secondary template picker (`muzzle_flash`, `smoke_column`, `fire_loop`, `blank`), and dirty-safe `Reset`.
   - Searchable Emitter Hierarchy list with render-mode color dot, emitter ID, sub-emitter relationship indicator (`TriggeredOnly` / parent-child trigger cue), `CPU` / `GPU` tier pill, preview visibility eye toggle, and amber `AI Lock` toggle button.

4. **R4 (Center Stage: 3D Viewport Panel & Multi-Track Timeline Panel):**
   - `VfxViewportPanel.cs`: renders real `VfxCpuSimulator` snapshots for `Author` (single Draft A, with A / A|B / B preview switch when proposal exists) and `Compare A/B` (synchronized side-by-side Draft A | Proposal B); left-drag yaw+pitch orbit, wheel zoom, perspective ground grid, optional bounding box, optional Overdraw thermal heatmap rendering, and translucent floating HUD pills (`60 Hz Fixed · Seed`, live CPU/GPU counts, `Desktop PASS`, `Mobile PASS/WARN · Overdraw`, camera angle/zoom reset chip).
   - `VfxTimelinePanel.cs`: multi-track 60 Hz timeline with header, left emitter track labels (color dot, lock icon, click-to-select), right tick ruler (`t0..t72`), per-emitter horizontal lifetime bars, burst diamond markers, amber diagonal hatch on AI-locked lanes, violet dashed Proposal B comparison bars, and direct pointer scrubbing along the ruler/tracks.

5. **R5 (Right 3-Subtab Card Inspector & Release Audit Cockpit):**
   - `VfxInspectorPanel.cs`: segmented subtabs (`Properties` | `Curves & Color` | `AI Review` with pending badge):
     - `Properties`: Emitter Hero Card (render/blend/tier badges + `Visible` / `AI Lock` / `Curves →` buttons), AI Lock info banner, grouped Studio cards (`Spawn & Timing`, `Motion, Forces & Shading` covering all existing sliders, `Catalog StaticMesh Picker`, `Module Stack Summary`).
     - `Curves & Color`: dedicated interactive 2D Size-over-Life curve canvas (5 draggable handles + `Bell`/`FadeOut`/`Pop`/`Reset` presets -> 1-Undo `CommitSizeCurve`) and lossless multi-stop RGBA gradient editor (interactive gradient bar with clickable/draggable stop markers, preset chips, `+ Stop` / `− Stop` / `Apply Stops` -> `CommitColorStops`, Position & RGBA sliders).
     - `AI Review`: violet-accented Proposal Card with structured field diff list, trajectory invariance & budget verification summary, `Accept` / `Reject` / `Compare A/B` / Studio-styled `Inspect / Trial JSON…` modal, and idle quick-stage actions.
   - `VfxAuditPanel.cs`: Release Audit Cockpit with 4 KPI cards (`Budget Pass Rate`, `60Hz Determinism`, `StaticMesh GUID`, `Max Peak / Overdraw`) and interactive 7-asset Audit Matrix with overdraw progress bars, `Desktop`/`Mobile` verdict pills, `Edit` jump button, and one-click `AI Fix` button.

6. **R6 (Standalone `--vfx` / `--vfx-smoke` Launch):**
   - Mirror `--anim` / `--anim-smoke` in `Program.cs` with `--vfx [<template-or-path>]`, `--vfx-mode <author|compare|audit>`, and `--vfx-smoke` (`VfxEditorApplication`) for standalone launch without Vulkan, automated smoke verification, and visual screenshot verification.

## Architectural Impact

**No** — stays strictly inside existing `Atlantis.Editor.Model` (pure-managed headless) and `Atlantis.Editor` (Avalonia presentation) boundaries. No new ADR, native/C++/shader change, wire protocol change, or NuGet dependency is required.

## Verification Plan

1. Unit tests in `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`:
   - Existing `VfxEditorTests` suite stays 100% green unchanged.
   - New `vfx-0304` checks covering `WorkspaceMode` / `InspectorSubTab` / `BottomDrawerTab`, viewport overlay toggles & `OrbitZoom` clamping/reset, `EmitterSearchFilter` & preview-only visibility mute (zero document mutation), `GetOpenDocumentTabs()`, `SelectiveUndoTransaction(txId, policy)`, `RunLocalTemplateAudit()` across all 7 official templates (non-destructive to open drafts), `ProtocolLog` capture, and `Program.ParseArgs` for `--vfx`, `--vfx-mode`, and `--vfx-smoke`.
2. Full managed verification: Release out-of-tree build (`--artifacts-path build/csharp_extra`, 0 warnings, 0 errors), `Atlantis.Editor.Tests --repo`, `editor_app: package policy`, `csharp: rules`, and standalone `Atlantis.Editor.exe --vfx-smoke` (exit `0`).
3. Visual verification: live desktop screenshots of `Atlantis.Editor.exe --vfx` across `Author`, `Compare A/B`, and `Audit` workspaces visually compared against `Atlantis_VFX_Editor_Redesign.html`.
