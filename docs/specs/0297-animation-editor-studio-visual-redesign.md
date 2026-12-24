# Spec 0297: Atlantis Animation Editor Studio Visual Redesign

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-24
- **Approval:** slmao, 2026-12-24 (joint sign-off authorizing Spec 0297 + Plan 0297 implementation, verification, and PR)
- **Related Plan(s):** [Plan 0297](../plans/0297-animation-editor-studio-visual-redesign.md)
- **Related ADR(s):** None (presentation & additive ViewModel state only; preserves [ADR 0313](../adr/0313-isolated-clip-preview-sampling-and-versioned-clip-metadata.md), [ADR 0314](../adr/0314-compiled-animation-controller-package-and-shared-coauthoring-session.md), [ADR 0319](../adr/0319-masked-overlay-slot-sockets-and-capi-v1-16.md), and [ADR 0322](../adr/0322-playtest-ring-diagnostics-and-headless-verification-report.md) unchanged)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Redesign the Avalonia `Atlantis.Editor` Animation Editor (`AnimationEditorWindow`, split into cohesive modular panels) to match the approved dark-studio HTML prototype (`Atlantis_Animation_Editor_Redesign.html`), aligned with [UiEditorTheme.cs](../../src/editor_app/Atlantis.Editor/UiEditor/UiEditorTheme.cs) (Spec 0250) and Atlantis's zero-NuGet constraints.

## Goals & Non-Goals

- **Goals:**
  - Unify Animation Editor visual hierarchy with Atlantis Studio dark graphite tokens (`#0F1014` canvas, `#17181D` docks, `#1D1F26` headers, `#2867EB` primary blue, `AxisX/Y/Z` tags, Lucide-style vector icons) by reusing `UiEditorTheme` directly.
  - Deliver the three-workspace Studio experience validated in the HTML prototype: top document tab bar + live Loopback pill, grouped mode-aware toolbar (`Clip` / `Controller` / `Debug` segmented switch + keyboard shortcuts), interactive 3D-projected FK viewport (orbit/zoom, ground grid, root trajectory, RGB socket triad & prop, floating HUD), multi-track Clip timeline with lockable striped lanes and draggable diamond event markers (`1 Drag = 1 Undo`), dot-grid Controller node graph with curved Bezier arrows + live simulation progress + bottom-left Live Pose PiP + 3-subtab right workbench (`Inspector` / `Masks & Slot` / `Sockets`), and read-only Debug (`PlaytestObserve`) cockpit with 60-tick colored state/failure strip and card-based candidate edge explanations.
  - Keep `Atlantis.Editor.Model` 100% Avalonia-free and preserve all existing A0–A6 authoring, OCC, loopback co-editing, and dirty-draft safety guarantees.
- **Non-Goals:**
  - No changes to C++, Vulkan renderer/shaders, C ABI, `Atlantis.Animation.Authoring`, `Atlantis.Engine`, `Atlantis.Mcp`, or NuGet dependencies (`allowed_packages.txt` untouched).
  - No docking into `MainWindow`'s 3D tab layout (`AnimationEditorWindow` remains owned by `MainWindow` and additionally launchable standalone via `--anim` / `--anim-smoke`).

## Requirements

1. **R1 (Additive Headless Model State):** Add `ShowSockets` / `SetShowSockets(bool)`, `ClipSearchFilter` / `SetClipSearchFilter(string?)`, `SelectedEventId` / `SelectEvent(string?)`, and `SetEventField(string eventId, string field, string value)` on `AnimationEditorWorkspaceModel`; add `AnimLivePosePreview` and `EvaluateLivePosePreview()` on `AnimationControllerWorkspaceModel` for live FK + socket PiP preview without Avalonia references.
2. **R2 (Studio Shell, Document Tabs, Toolbar & Shortcuts):** Replace the flat tab shell in `AnimationEditorWindow` with the Studio header (brand badge, clickable Clip / Controller / Debug document tabs with type dots, dirty amber dots, `rN` badges, live Loopback pill), grouped mode-aware toolbar (segmented `Clip` / `Controller` / `Debug` switcher, transport/graph/debug actions, monospace timecode/sim chip, Undo/Redo/Save), keyboard shortcuts (`Space`, `,`, `.`, `Ctrl+Z`, `Ctrl+Y`, `1/2/3`), `GridSplitter` 3-pane layout, and Studio status bar.
3. **R3 (Clip 3D FK Viewport, Multi-Track Timeline & Card Inspector):**
   - `AnimViewportControl`: interactive 3D-projected FK skeleton + perspective grid + dashed root trajectory + RGB socket triad/prop, left-drag orbit & wheel zoom + `Reset Cam`, and floating top-left HUD pills.
   - `AnimTimelinePanel`: header with event/lock counts + `+ Event @ Playhead`, left track labels with color dots & Lock/Unlock pill toggles, right time ruler (`0.00s · fN`) with blue Slice range bracket, exact playhead scrub (no end-frame wrap), striped locked tracks, and draggable diamond event markers (`1 Drag = 1 Undo`) with crossing highlight.
   - Left dock (searchable Clip Library, Slices, Diagnostics) and right grouped Card Inspector (Selected Event edit/delete, Slice Range, Sampling & FPS, Preview Overlays).
4. **R4 (Controller Dot-Grid Bezier Graph, Live Pose PiP & 3-Subtab Workbench):**
   - `AnimControllerGraphCanvas`: dot-grid canvas with quadratic Bezier curved transition edges, directional arrowheads, clickable priority pills, styled state cards (header bar, `★` default star, `🔒` lock badge, `1D` violet pill, emerald live-sim progress bar), `1 Drag = 1 Undo` dragging, and compact bottom-left `AnimViewportControl` Live Pose PiP.
   - Left dock (Controller switcher, Parameters with live sim sliders/triggers, Layers & Masks, Clip Palette `+ State`, Diagnostics) and right 3-subtab Workbench (`Inspector` for State/Blend1D/Transition cards + outgoing priority list; `Masks & Slot` for indented bone-tree weight painting & live overlay slot trigger/cancel; `Sockets` for socket list, color-coded `X/Y/Z` local offset cards, preview prop & live world position).
5. **R5 (Debug / `PlaytestObserve` Read-Only Cockpit):** `AnimDebugPanel` with purple read-only HUD bar (`Observed rN` + amber `STALE` badge), left Verification Report / Verified Characters / clickable Failure Jump Targets cards, center read-only annotated `AnimControllerGraphCanvas` + colored tick timeline strip & scrubber, and right Evaluated Candidate Edges cards (`WON` / `ConditionFailed` / `ExitTimeNotReached` with `Actual` vs `Expect`), Pose & Out-of-Mask Audit card, and Jump-to-Controller action.
6. **R6 (Standalone `--anim` / `--anim-smoke` Launch):** Mirror `--ui` / `--ui-smoke` in `Program.cs` with `--anim [<path>]`, `--anim-tab <clip|controller|debug>`, and `--anim-smoke` (`AnimEditorApplication`) so the redesigned Animation Editor can run standalone without Vulkan for automated smoke and visual screenshot verification.

## Architectural Impact

**No** — stays strictly inside existing `Atlantis.Editor.Model` (pure-managed headless) and `Atlantis.Editor` (Avalonia presentation) boundaries. No new ADR, protocol change, or NuGet dependency required.

## Verification Plan

1. Unit tests in `Atlantis.Editor.Tests` (`AnimationEditorTests.cs`): `ShowSockets`, `ClipSearchFilter`, `SelectedEventId`, `SetEventField` (1-Undo), `EvaluateLivePosePreview`, and `Program.ParseArgs` (`--anim`, `--anim-smoke`, `--anim-tab`).
2. `Atlantis.Editor.Tests --repo`, `editor_app: package policy`, `csharp: rules`, and standalone `Atlantis.Editor.exe --anim-smoke` (exit `0`).
3. Visual verification: live desktop screenshots of `Atlantis.Editor.exe --anim` across `Clip`, `Controller`, and `Debug` workspaces compared against `Atlantis_Animation_Editor_Redesign.html`.
