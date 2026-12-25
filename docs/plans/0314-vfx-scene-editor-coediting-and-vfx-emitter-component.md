# Plan 0314: Scene Editor ↔ VFX Studio Co-Editing: Built-In `VfxEmitter` Component, Scene VFX Picker, Viewport Live Preview & Hot-Reload Sync

- **Spec:** [Spec 0314](../specs/0314-vfx-scene-editor-coediting-and-vfx-emitter-component.md)
- **ADR:** [ADR 0348](../adr/0348-builtin-vfx-emitter-component-and-scene-vfx-viewport-coediting.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** 2026-12-26 (joint Human Review sign-off by slmao authorizing implementation through verification and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Connect Main Scene Editor and VFX Studio end-to-end by introducing the built-in C11 `Atlantis.Engine.VfxEmitter` scene component, canonical deterministic effect GUID resolution, runtime `SceneVfxEmitterHost`, Editor `VfxProjectAssetIndex` + specialized `VfxEmitter` Inspector picker with one-click jump to `VfxEditorWindow`, Project Assets `.vfx.json` quick-open, and live Main Scene Viewport `ViewportOverlay` preview with real-time Studio-to-Scene hot-reload — with zero C++, shader, C ABI, `atlantis.remote/1`, or NuGet changes.

## Milestones / Task Breakdown

1. **M1 — Built-In `VfxEmitter`, Deterministic Effect GUID & `SceneVfxEmitterHost` (`Atlantis.Engine` + `Atlantis.Vfx.Authoring`):**
   - Add `public struct VfxEmitter` (`40 B`, align `4`) in `src/csharp/Atlantis.Engine/VfxTypes.cs`.
   - Register `VfxEmitter` in `BuiltInComponents` (`src/csharp/Atlantis.Engine/SceneComponents.cs`) including `VfxEmitterLayout`, `VerifyAllLayouts()`, `RegisterAll()`, `BindVfxEmitter`, and `GSC005` domain validation.
   - Add `VfxPackageLoader.DeriveEffectGuid(string documentId)` and `AssetGuid`-keyed lookup on `VfxPackageCatalog` & `LoadedVfxPackage` in `src/csharp/Atlantis.Engine/VfxPackageLoader.cs`; mirror identical `VfxDocumentCodec.DeriveEffectGuidString(string documentId)` in `src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`.
   - Create `src/csharp/Atlantis.Engine/SceneVfxEmitterHost.cs` implementing declarative entity-attached runtime VFX lifecycle (`Sync`, `Trigger`, `ClearAll`, `Dispose`).
2. **M2 — Editor Model: Schema Mirror, `VfxProjectAssetIndex` & `SceneVfxPreviewOverlay` (`Atlantis.Editor.Model`):**
   - Mirror `BuiltInVfxEmitterSchema` in `src/editor_app/Atlantis.Editor.Model/GameplaySchemaInspectorModel.cs` and defaults/flags/`GSC005` validation in `src/editor_app/Atlantis.Editor.Model/GameplayComponentsDocument.cs`.
   - Create `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxProjectAssetIndex.cs` scanning `<projectRoot>/assets/vfx/**/*.vfx.json` + optional catalog GUID overrides.
   - Create `src/editor_app/Atlantis.Editor.Model/VfxEditor/SceneVfxPreviewOverlay.cs` projecting live in-memory `VfxEditorWorkspaceModel` drafts (falling back to disk `.vfx.json`) into a bounded, depth-tested `OverlayGroup`.
   - Add `OpenOrActivateProjectFile(string filePath, string? catalogPath = null)` and `TryGetOpenDocument(string documentIdOrPath, out VfxEffectDocument?)` on `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`.
3. **M3 — Main Scene Editor ↔ VFX Studio UI & Live Viewport Wiring (`Atlantis.Editor`):**
   - Update `src/editor_app/Atlantis.Editor/GameplayComponentsInspectorControl.cs` and `src/editor_app/Atlantis.Editor/MainWindow.GameplayComponents.cs` to render the specialized `VfxEmitter` Inspector card (project VFX dropdown picker, budget badge, unresolved-GUID warning, `Edit in VFX Studio` / `Preview` / `Replay` / `Vulkan Preview` buttons).
   - Create `src/editor_app/Atlantis.Editor/MainWindow.VfxCoediting.cs` wiring shared `_vfxWorkspace` live `StateChanged` hot-reload subscription, `VfxProjectAssetIndex` refresh, 30 Hz scene viewport preview timer, and jump-to-VFX-Studio helpers.
   - Update `src/editor_app/Atlantis.Editor/MainWindow.ProjectWorkflow.cs`, `src/editor_app/Atlantis.Editor/MainWindow.ProjectAssets.cs`, `src/editor_app/Atlantis.Editor/MainWindow.Viewport.cs`, and `src/editor_app/Atlantis.Editor/Session/EditorWorker.Viewport.cs` to expose the Viewport "VFX Preview" toggle, Project Assets `.vfx.json` "Edit in VFX Studio" shortcut, and additive `EditorWorker.SetSceneVfxOverlay(OverlayGroup?)` composition.
4. **M4 — Comprehensive Unit, Headless, Editor & Live Vulkan Verification:**
   - Extend `tests/csharp/Atlantis.Vfx.Tests/Program.cs` (`DeriveEffectGuid` cross-assembly parity + `VfxPackageLoader` GUID lookup).
   - Extend `tests/csharp/Atlantis.Engine.Tests/Program.cs` (`BuiltInComponents` `VfxEmitter` layout/validation, `SceneVfxEmitterHost` headless lifecycle, and live Vulkan `VVL=0` `VfxEmitter` + `SceneVfxEmitterHost` pass in `live-vfx-package`).
   - Extend `src/editor_app/tests/Atlantis.Editor.Tests/GameplayComponentsAuthoringTests.cs` and `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs` (cross-assembly `VfxEmitter` parity, `VfxProjectAssetIndex`, `OpenOrActivateProjectFile`, and `SceneVfxPreviewOverlay` live-draft hot-reload + primitive caps).

## Files / Modules Touched (expected)

- `src/csharp/Atlantis.Engine/VfxTypes.cs`
- `src/csharp/Atlantis.Engine/SceneComponents.cs`
- `src/csharp/Atlantis.Engine/VfxPackageLoader.cs`
- `src/csharp/Atlantis.Engine/SceneVfxEmitterHost.cs` (new)
- `src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`
- `src/editor_app/Atlantis.Editor.Model/GameplaySchemaInspectorModel.cs`
- `src/editor_app/Atlantis.Editor.Model/GameplayComponentsDocument.cs`
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxProjectAssetIndex.cs` (new)
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/SceneVfxPreviewOverlay.cs` (new)
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/GameplayComponentsInspectorControl.cs`
- `src/editor_app/Atlantis.Editor/MainWindow.GameplayComponents.cs`
- `src/editor_app/Atlantis.Editor/MainWindow.VfxCoediting.cs` (new)
- `src/editor_app/Atlantis.Editor/MainWindow.ProjectWorkflow.cs`
- `src/editor_app/Atlantis.Editor/MainWindow.ProjectAssets.cs`
- `src/editor_app/Atlantis.Editor/MainWindow.Viewport.cs`
- `src/editor_app/Atlantis.Editor/Session/EditorWorker.Viewport.cs`
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/GameplayComponentsAuthoringTests.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`
- `docs/specs/0314-vfx-scene-editor-coediting-and-vfx-emitter-component.md`
- `docs/plans/0314-vfx-scene-editor-coediting-and-vfx-emitter-component.md`
- `docs/adr/0348-builtin-vfx-emitter-component-and-scene-vfx-viewport-coediting.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

1. Joint Human Review sign-off on Spec 0314 + Plan 0314 + ADR 0348 precedes all implementation edits.
2. M1 lands first (`Atlantis.Engine` + `Atlantis.Vfx.Authoring` contracts).
3. M2 lands second (`Atlantis.Editor.Model` headless models & preview overlay builder).
4. M3 lands third (`Atlantis.Editor` UI & `EditorWorker` overlay wiring).
5. M4 executes full unit, headless, Editor, `Atlantis.ComponentsCli`, and live Vulkan (`VVL=0`) verification before opening the PR.

## Verification Checklist

- [x] Unit tests (`Atlantis.Vfx.Tests`): all 5 suites pass 100% (264/264: `vfx-codec-sim` 90, `vfx-session-guards` 30, `vfx-review` 75, `vfx-selective-undo` 11, `vfx-loopback-cli` 58), including `DeriveEffectGuid` cross-assembly parity and `VfxPackageLoader` `AssetGuid` lookup across all 5 `RuinsAdventure` effects.
- [x] Engine headless & live Vulkan tests (`Atlantis.Engine.Tests`): `scene-physics-headless`, `vfx-headless`, `ruins-adventure-headless`, and `live-vfx-package` (declarative `VfxEmitter` + `SceneVfxEmitterHost` live Vulkan `VVL=0` pass) all pass 100%.
- [x] Editor tests (`Atlantis.Editor.Tests --repo`): 1946/1946 checks pass (0 failed) including cross-assembly `VfxEmitter` schema parity against compiled `Atlantis.Engine.dll`, `VfxEmitter` sidecar round-trip/undo/redo/`GSC005`, `VfxProjectAssetIndex`, `OpenOrActivateProjectFile`, and `SceneVfxPreviewOverlay` live unsaved-draft hot-reload & primitive bounds.
- [x] Build & hygiene: out-of-tree Release builds (`-warnaserror -nr:false`) of `Atlantis.ComponentsCli`, `Atlantis.Vfx.Cli`, `Atlantis.Vfx.Tests`, `Atlantis.Engine.Tests`, and `Atlantis.Editor.Tests` pass with 0 warnings / 0 errors; `STRAY_BIN_OBJ=0`; `git diff --check` clean; `Atlantis.Engine.csproj` and NuGet allow-list untouched.

## Rollback Plan

Revert the PR commit(s). Zero C++, Vulkan, shader, C ABI, `atlantis.remote/1`, or `.avfx` v5 changes mean rollback cleanly restores pre-0314 state without affecting any scene binary format or existing project sidecars.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Image regression goldens are N/A (zero renderer/shader changes); live Vulkan `VVL=0` validation is executed on `VfxEmitter` + `SceneVfxEmitterHost`.
