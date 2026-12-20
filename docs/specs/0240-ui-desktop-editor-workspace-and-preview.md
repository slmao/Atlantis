# Spec 0240: Official Desktop UI Editor Workspace, Interactive Preview & Playtest Integration (UI-M3)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0240](../plans/0240-ui-desktop-editor-workspace-and-preview.md)
- **Approval:** slmao, 2026-12-20 (joint M3+M4 human sign-off authorizing implementation; renumbered `0239→0240` / `ADR 0280→0281` after PR #648 claimed `0239`/`0280`)
- **Related ADR(s):** [ADR 0125](../adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR 0127](../adr/0127-editor-application-managed-dependency-policy.md), [ADR 0137](../adr/0137-csharp-model-port-held-by-vectors.md), [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md), [ADR 0263](../adr/0263-editor-gameplay-component-sidecar-editing-and-undo.md), [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md), [ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md), [ADR 0281](../adr/0281-ui-editor-model-boundary-combined-undo-and-preview-parity.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **UI-M3**: an Avalonia desktop UI authoring workspace integrated into `Atlantis.Editor` (with all testable state in headless `Atlantis.Editor.Model`), providing blank-canvas creation, hierarchy/inspector/palette/diagnostics panes, snap-guided drag editing, live `Atlantis.Ui.Core` interactive preview, `CombinedUndoRouter` integration, optional loopback `ui-session.json` hosting, and isolated Playtest snapshot/restore — with **zero new NuGet packages** and **zero C++/shader/RHI changes**.

## Problem & Goals

- UI-M1 ([Spec 0237](0237-ui-document-schema-and-authoring-foundation.md)) and UI-M2 ([Spec 0238](0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)) delivered the document codec, single-writer authoring session, and runtime/Vulkan renderer, but designers still lack a visual desktop workspace to author, snap-align, inspect, preview, undo, save, and playtest `.ui.json` screens.
- **Goals:** Enable a designer to build a menu from a blank canvas without AI (`T04`), guarantee exact layout/hit-test parity with `Atlantis.Ui.Core` (`T08`), preserve round-trip document identity (`T01`), share one live single-writer session with CLI/AI (`atlantis.ui_authoring/1`), and keep unsaved UI drafts intact across isolated Playtest runs.

## Non-Goals

- No reusable component expansion, semantic themes, controllers, or sample game migrations (UI-M4, [Spec 0241](0241-ui-components-themes-controllers-bindings-and-samples.md)).
- No MCP tool server (`Atlantis.Mcp`, UI-M5) or `atlantis_project` build/publish pipeline changes (UI-M6).
- No new NuGet packages in `src/editor_app/allowed_packages.txt`, no `Atlantis.Engine` or user `GameLogic.dll` references in `Atlantis.Editor*`, and no C++/shader/C ABI changes.

## Requirements

- **R1 — Assembly Boundary & Dependency Hygiene (`ADR 0281`):**
  - `Atlantis.Editor.Model` (`net10.0`, zero Avalonia, zero NuGet) adds `<ProjectReference>` to `Atlantis.Ui.Core` and `Atlantis.Ui.Authoring`, updating its committed `packages.lock.json` cleanly.
  - `Atlantis.Editor` keeps existing Avalonia 11 pins (`Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`) only; `editor_app: package policy` and `csharp: rules` stay green.
  - `src/editor_app/CMakeLists.txt` adds `atlantis_csharp_ui_core` + `atlantis_csharp_ui_authoring` build dependencies/inputs.

- **R2 — Headless `UiEditorWorkspaceModel` & `CombinedUndoRouter` (`Atlantis.Editor.Model`):**
  - Document lifecycle: `NewDocument(id, refWidth, refHeight, theme?)`, `OpenFile(path)`, `Save()`/`SaveAs(path)` (surfacing `ExternalFileModified` without silent overwrite + explicit reload/save-as actions), dirty tracking, and optional loopback `UiAuthoringServer` (`127.0.0.1:0` + `ui-session.json`) so external CLI/AI clients share the live revision, locks, and history.
  - Extend `CombinedUndoRouter` with `UndoLane.Ui` (preserving `Scene` and `GameplayComponents` chronology) routing undo/redo to `UiAuthoringSession.Undo()` / `Redo()`.
  - Drag & snap controller: `BeginDrag` → `UpdateDrag` → `CommitDrag` / `CancelDrag`. Computes live snap guides (canvas/safe-area edges, centers, sibling edges/centers, 8px threshold), reports active constraint owner (anchor/offset vs. parent `Stack` layout), and commits **one atomic `UiAuthoringSession` transaction per drag gesture**.
  - Schema-driven Inspector & Hierarchy projections: generated from `UiWidgetCatalog.Default`, displaying inherited defaults vs. local values with `Reset`, read-only badges for layout-controlled properties (`LayoutControlledProperty`), lock toggles (`position|content|style|subtree`), binding/event editors (fed from zero-load project catalog/mock fixtures), and node insert/reorder/delete commands.

- **R3 — Core-Parity Interactive Preview & Fallback Retention:**
  - `UiEditorWorkspaceModel` evaluates layout, clipping, hit-testing, and `UiBatchFrame` strictly through `Atlantis.Ui.Core` (`UiInstance`, `UiViewportTransform`, `UiLayoutEngine`, `UiBatchBuilder`, `UiInputRouter`) — Avalonia never lays out game widgets.
  - Viewport presets: `1280×720`, `1920×1080`, `2340×1080` (with configurable `SafeAreaInsets`), plus zoom/pan and Safe Area overlay toggle.
  - Mode switch (`UiEditorMode.Edit` vs. `UiEditorMode.InteractivePreview`): Edit mode routes pointer input to selection/drag handles without firing UI actions; Interactive Preview feeds pointer/keyboard into an isolated `UiInstance` with editable mock data fixtures and logs emitted actions.
  - Resilient preview retention: if a candidate fails preview build/evaluation, retain the last valid `UiBatchFrame` visibly tagged with its `lastGoodRevision` alongside clickable diagnostics that select the offending node.

- **R4 — Avalonia `UiEditorWindow` & Isolated Playtest Integration (`Atlantis.Editor`):**
  - Launchable both standalone (`Atlantis.Editor --ui [<path>] [--project <dir>] [--ui-listen] [--ui-smoke]`, no 3D `atlantis_runtime` required) and from `MainWindow` toolbar/menu when a project is open.
  - Workspace layout: Left (Widget Palette + Hierarchy), Center (custom Avalonia `UiCanvasControl` painting exact `UiBatchFrame` rects/clipping/text + snap guides + safe-area overlay), Right (Schema-driven Inspector + Bindings/Events/Locks), Bottom (`Diagnostics` / `Mock Data & Actions` / `Session & History`), Top toolbar (`New/Open/Save`, `Undo/Redo`, Viewport Preset, Safe Area, Snap, `Edit/Preview`, `Playtest`).
  - Isolated Playtest (`BeginUiPlaytest` / `EndUiPlaytest`): captures `UiEditorPlaytestSnapshot` (unsaved draft revision, selection, viewport, mode, undo history), launches standalone game process strictly from explicit saved files via existing `ProjectWorkflowRunner`, never overwrites unsaved drafts, and restores exact canvas/selection/history on Stop (`T04`).

## Architectural Impact

**Yes** — [ADR 0281](../adr/0281-ui-editor-model-boundary-combined-undo-and-preview-parity.md) (Accepted): `Atlantis.Editor.Model` UI references, `CombinedUndoRouter` `UndoLane.Ui`, Core-driven canvas rendering parity, and standalone `--ui` window mode.

## Alternatives Considered

- **Separate Avalonia executable (`Atlantis.Ui.Editor.exe`):** Rejected — duplicates Avalonia app bootstrap, package lock maintenance, `--project` manifest resolution, `CombinedUndoRouter`, and `ProjectWorkflowRunner` Playtest glue.
- **Render preview with native Avalonia `Button`/`StackPanel` controls:** Rejected — diverges from `Atlantis.Ui.Core` layout/wrapping/hit-testing and violates Blueprint §03/§08 parity.
- **Embed a live Vulkan `atlantis_runtime` window for 2D UI editing:** Rejected — adds heavy GPU startup latency for pure 2D layout editing; real Vulkan rendering stays validated by Playtest and runtime screenshot tests.

## Verification Plan

1. `editor_app: package policy` & negative policy test: zero new NuGet packages, locked restore intact.
2. `Atlantis.Editor.Tests` (`UiEditorTests.cs`, headless): blank canvas menu creation → snap drag (1 drag = 1 undo) → `CombinedUndoRouter` interleaving → save/reopen byte-identity (`T01`) → concurrent loopback CLI edit → Interactive Preview hit-test & layout parity against `UiInstance` across `1280×720`, `1920×1080`, `2340×1080` safe area (`T08`) → preview failure retains `lastGoodRevision` → Playtest snapshot preserves unsaved draft & restores selection (`T04`).
3. `Atlantis.Editor --ui-smoke`: headless Avalonia window construction, blank document open, layout render pass, and clean dispose with exit code `0`.
4. Existing `editor_app` model tests & `ctest -L csharp` pass 100%; performance gate N/A (zero C++/shader/runtime paths touched).

## Risks & Future Work

- Desktop Avalonia bitmap/text preview approximates final Vulkan sRGB/atlas rasterization; exact pixel fidelity remains validated by `atlantis_runtime` Playtest and `ui_batch_gpu_tests`.
- Unblocks UI-M4 ([Spec 0241](0241-ui-components-themes-controllers-bindings-and-samples.md)) component/theme/port pickers in the same Inspector and UI-M5 MCP co-editing over `ui-session.json`.
