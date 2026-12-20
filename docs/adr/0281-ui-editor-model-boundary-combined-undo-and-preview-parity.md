# ADR 0281: Desktop UI Editor Model Boundary, `CombinedUndoRouter` UI Lane & Core Preview Parity

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint M3+M4 human sign-off; renumbered `0280→0281` after PR #648)
- **Related Spec:** [Spec 0240](../specs/0240-ui-desktop-editor-workspace-and-preview.md)
- **Amends:** [ADR 0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md), [ADR 0137](0137-csharp-model-port-held-by-vectors.md), [ADR 0263](0263-editor-gameplay-component-sidecar-editing-and-undo.md)

Follow [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

`Atlantis.Editor.Model` currently depends only on `Atlantis.Gameplay` (zero Avalonia, zero NuGet, zero `Atlantis.Engine`), while `Atlantis.Editor` hosts the Avalonia shell, `CombinedUndoRouter` (Scene + GameplayComponents), and isolated `--project` Playtest ([ADR 0251](0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md), [ADR 0263](0263-editor-gameplay-component-sidecar-editing-and-undo.md)). UI-M3 needs a visual desktop UI editor whose layout/hit-testing matches runtime `Atlantis.Ui.Core`, shares one live authoring session with CLI/AI ([ADR 0278](0278-ui-managed-assembly-boundary-and-single-writer-session.md)), and stays testable headless without adding NuGet dependencies.

## Decision

1. **`Atlantis.Editor.Model` References `Atlantis.Ui.Core` & `Atlantis.Ui.Authoring`:** Both are pure `.NET 10` zero-NuGet project references, keeping `Atlantis.Editor.Model` headless (zero Avalonia, zero `Atlantis.Engine`, zero user DLL loading) and `src/editor_app/allowed_packages.txt` unchanged.
2. **Chronological `UndoLane.Ui` in `CombinedUndoRouter`:** Add a third lane alongside `Scene` and `GameplayComponents`, routing UI undo/redo to `UiAuthoringSession` (1 drag gesture = 1 forward-revision transaction) without altering existing scene/component undo behavior.
3. **Core-Driven Custom Canvas Rendering:** `UiCanvasControl` paints the exact `UiBatchFrame` and `UiViewportTransform` computed by `Atlantis.Ui.Core` (`UiInstance`) rather than delegating layout to Avalonia panels; failed preview evaluations retain the previous valid frame tagged with `lastGoodRevision`.
4. **Integrated `UiEditorWindow` + Standalone `--ui` Mode:** Hosted inside `Atlantis.Editor` to reuse Avalonia packages, `CombinedUndoRouter`, `--project` manifest resolution, and isolated `ProjectWorkflowRunner` Playtest, while `--ui` allows launching directly without starting a 3D Vulkan `atlantis_runtime`.

## Consequences

- **Positive:** Zero new NuGet packages; full headless model verification of drag/snap/undo/preview/Playtest parity; seamless single-writer co-editing via `ui-session.json`; exact layout/hit-test identity with `Atlantis.Ui.Core`.
- **Trade-offs:** `Atlantis.Editor.Model`'s `packages.lock.json` records two additional `"type": "Project"` entries; Avalonia canvas rendering approximates Vulkan linear/sRGB blending (pixel-exact rendering remains verified via Playtest and `ui_batch_gpu_tests`).

## Alternatives Considered

- **Standalone `Atlantis.Ui.Editor.exe` project:** Rejected — duplicates Avalonia lockfiles, `--project` bootstrap, and Playtest infrastructure.
- **Avalonia native control layout for preview:** Rejected — breaks layout/wrapping/hit-test parity with `Atlantis.Ui.Core`.
