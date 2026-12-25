# Spec 0314: Scene Editor ↔ VFX Studio Co-Editing: Built-In `VfxEmitter` Component, Scene VFX Picker, Viewport Live Preview & Hot-Reload Sync

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-26
- **Related Plan(s):** [Plan 0314](../plans/0314-vfx-scene-editor-coediting-and-vfx-emitter-component.md)
- **Related Spec(s):** [Spec 0221](0221-scene-physics-collider-sync-and-data-driven-levels.md), [Spec 0222](0222-editor-gameplay-components-authoring.md), [Spec 0298](0298-vfx-v1r1-asset-safety-and-coauthoring.md), [Spec 0307](0307-vfx-studio-authoring-loop.md), [Spec 0310](0310-vfx-project-packaging-release-check-and-publish-integration.md), [Spec 0312](0312-vfx-runtime-package-loader-and-ruins-adventure-integration.md)
- **Related ADR(s):** [ADR 0348](../adr/0348-builtin-vfx-emitter-component-and-scene-vfx-viewport-coediting.md) (Accepted; extends ADR 0262, ADR 0333, ADR 0344, ADR 0346)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem Statement

After Spec 0310 and Spec 0312, Atlantis has complete project VFX packaging (`atlantis.vfx_package/1`), standalone VFX Studio authoring (`VfxEditorWindow`), and a pure-runtime `VfxPackageLoader` wired into `RuinsAdventure`. However, main **Scene Editor** and **VFX Studio** remain disconnected:

1. **No declarative scene-entity VFX binding:** Game code must manually hardcode `VfxPackageLoader.PlayAttachedLooping(id, entity, offset)` in C# rather than attaching a data-driven VFX component to entities in `gameplay/scenes/<sceneGuid>.components.json` alongside `BoxCollider` and `TriggerBox`.
2. **No Scene Inspector picker or jump-to-Studio workflow:** Selecting an entity in Main Scene Editor provides no project `.vfx.json` asset picker, budget badge, or one-click jump into `VfxEditorWindow` (nor does the Project Assets pane offer quick-open for `.vfx.json` sources).
3. **No live Scene Viewport preview or real-time Studio hot-reload back to Scene:** Artists editing a VFX asset in `VfxEditorWindow` cannot see the effect positioned on its scene entity in the Main Scene Viewport, nor watch live parameter/curve/gradient edits propagate back to the scene without restarting Playtest.

## Goals

1. **G1 — Built-In `VfxEmitter` Scene Component & Runtime Host (`Atlantis.Engine`):** Add a pure-value C11-blittable `Atlantis.Engine.VfxEmitter` built-in component (`40 B`, align `4`) persisted inside existing `atlantis.scene_components/1` sidecars (`gameplay/scenes/<sceneGuid>.components.json`), deterministic `DeriveEffectGuid(string documentId)` identity shared by contract across Engine & Authoring, `AssetGuid`-keyed lookup on `VfxPackageCatalog` / `LoadedVfxPackage`, and a zero-P/Invoke `SceneVfxEmitterHost` that binds, spawns, updates, and cleans up entity-attached VFX at runtime.
2. **G2 — Project VFX Asset Index & Scene Inspector Picker (`Atlantis.Editor.Model` + `Atlantis.Editor`):** Scan `<projectRoot>/assets/vfx/**/*.vfx.json` (plus optional `asset_catalog.txt` `type=vfx` GUIDs) into `VfxProjectAssetIndex`, mirror `BuiltInVfxEmitterSchema` in `GameplaySchemaInspectorModel`, and render a specialized `VfxEmitter` card in `GameplayComponentsInspectorControl` with a friendly project VFX dropdown picker, Desktop/Mobile budget status indicator, unresolved-GUID diagnostic warning, and one-click **"Edit in VFX Studio"** / **"Preview"** / **"Replay"** / **"Vulkan Preview"** controls.
3. **G3 — Live Scene Viewport Preview & Real-Time Studio-to-Scene Hot-Reload (`ViewportOverlay`):** Add `SceneVfxPreviewOverlay` (pure headless model) and additive `EditorWorker.SetSceneVfxOverlay(OverlayGroup?)` projecting deterministic 60 Hz CPU-simulated particles (`OverlayDepth.Tested` world-space points/segments + emitter anchor marker within strict primitive caps) directly into the Main Scene Viewport via the existing `control.setViewportOverlay` path. When the referenced `.vfx.json` is open in the shared `VfxEditorWorkspaceModel`, preview resolves the **live in-memory draft first**, so edits/undo/redo/AI proposals in VFX Studio hot-reload into the Main Scene Viewport in real time even before saving.
4. **G4 — Project Assets Quick-Open:** Allow selecting or double-clicking any `.vfx.json` source in the Main Editor Project Assets pane to jump directly to `VfxEditorWindow` with that file opened/activated (preserving unsaved drafts per Spec 0298 asset safety).

## Non-Goals

- **Zero C++ / Vulkan / Shader / RHI / RenderGraph / C ABI / `atlantis.remote/1` wire-protocol changes.** All scene viewport VFX preview uses the existing `control.setViewportOverlay` contract (`Spec 0066`).
- **Zero `.avfx` v5 format changes, zero `atlantis.scene_components/1` schema-version bumps, and zero NuGet package changes.**
- **Zero Authoring references in `Atlantis.Engine.csproj`:** `VfxEmitter`, `VfxPackageLoader.DeriveEffectGuid`, and `SceneVfxEmitterHost` remain strictly zero-Authoring pure runtime.
- **No replacement of existing `RuinsAdventure` recorded replays:** existing `RuinsAdventure` sidecar and 4 recorded replays stay unchanged and bit-identical; new unit, headless, and live Vulkan tests exercise `VfxEmitter` + `SceneVfxEmitterHost` directly against `RuinsAdventure`'s cooked catalog & 5 packaged `.avfx` effects.
- **No new scene authoring format or second sidecar file** outside `gameplay/scenes/<sceneGuid>.components.json`.

## Requirements

### R1 — Built-In `VfxEmitter` Component, Deterministic Effect GUID & `SceneVfxEmitterHost` (`Atlantis.Engine`)
1. `public struct VfxEmitter` (`[StructLayout(LayoutKind.Sequential)]`, `40 B`, align `4`, zero internal padding) in `src/csharp/Atlantis.Engine/VfxTypes.cs`:
   - `AssetGuid EffectAsset` (offset `0`, 16 B)
   - `Vector3 LocalOffset` (offset `16`, 12 B)
   - `float Scale` (offset `28`, 4 B; default `1.0f`)
   - `uint Seed` (offset `32`, 4 B; default `0u`)
   - `byte AutoPlay` (offset `36`, 1 B; `0` or `1`, default `1`)
   - `byte Loop` (offset `37`, 1 B; `0` or `1`, default `1`)
   - `byte FollowRotation` (offset `38`, 1 B; `0` or `1`, default `0`)
   - `byte Enabled` (offset `39`, 1 B; `0` or `1`, default `1`)
2. Registered in `BuiltInComponents` (`VfxEmitterTypeName = "Atlantis.Engine.VfxEmitter"`, `VfxEmitterLayout`, `VerifyAllLayouts()`, `RegisterAll()`, `MergeIntoSchema()`), with `GSC005` domain validation requiring finite `LocalOffset`, finite `Scale > 0`, and `AutoPlay`/`Loop`/`FollowRotation`/`Enabled` in `{0, 1}`.
3. Canonical deterministic effect GUID derivation:
   - `VfxPackageLoader.DeriveEffectGuid(string documentId)` (`Atlantis.Engine`) and `VfxDocumentCodec.DeriveEffectGuidString(string documentId)` (`Atlantis.Vfx.Authoring`) both compute SHA-256 of UTF-8 `"atlantis.vfx.effect.guid/1:" + documentId.Trim()`, take bytes `[0..16]`, stamp RFC-4122 version 5 (`bytes[6] = (bytes[6] & 0x0F) | 0x50`) and variant 2 (`bytes[8] = (bytes[8] & 0x3F) | 0x80`), and format as canonical lowercase UUID (`xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx`). Cross-assembly parity test asserts bit-identical output.
4. `VfxPackageCatalog` and `LoadedVfxPackage` index each packaged effect by both explicit `CatalogGuid` (if present and non-nil) and `DeriveEffectGuid(DocumentId)`, exposing `TryGetEffect(AssetGuid, out VfxPackageEffectMetadata?)` and `TryGetProgram(AssetGuid, out VfxProgramHandle)`.
5. `SceneVfxEmitterHost : IDisposable` in `src/csharp/Atlantis.Engine/SceneVfxEmitterHost.cs`:
   - `Sync(IWorldView world, ComponentStore components, IVfxView vfx, LoadedVfxPackage? package)`:
     - Spawns entity-attached instances (`PlayAttachedLooping` when `Loop != 0`, `PlayOneShot` + `AttachToEntity` when `Loop == 0`) for every entity with a `VfxEmitter` where `Enabled != 0`, `AutoPlay != 0`, `world.Exists(entity)`, `world.IsActive(entity)`, and `!EffectAsset.IsNil` resolves in `package`.
     - Re-spawns cleanly if `EffectAsset`, `LocalOffset`, `Scale`, `Seed`, `Loop`, or `FollowRotation` changes on an entity.
     - Detaches and stops (`VfxStopMode.Drain` on disable/deactivate/remove, `VfxStopMode.Kill` on `ClearAll()` / `Dispose()`) whenever an entity is removed, deactivated, disabled, or disappears from `World`.
     - Exposes `Trigger(EntityGuid entity, IWorldView world, ComponentStore components, IVfxView vfx, LoadedVfxPackage? package)` for manual playback of `AutoPlay == 0` emitters, plus read-only `ActiveBindingCount` telemetry.

### R2 — Editor Model: Built-In Schema Parity, `VfxProjectAssetIndex` & `SceneVfxPreviewOverlay` (`Atlantis.Editor.Model`)
1. `GameplaySchemaInspectorModel` adds `BuiltInVfxEmitterTypeName = "Atlantis.Engine.VfxEmitter"` and `BuiltInVfxEmitterSchema` (`40 B`, align `4`, exact field names/kinds/offsets/TypeId matching `Atlantis.Engine.BuiltInComponents.VfxEmitterLayout`), included in `BuiltInComponents` and `MergeWithBuiltIns`.
2. `GameplayComponentsCodec` provides default field values for `VfxEmitter` (`Scale = 1.0f`, `AutoPlay = 1`, `Loop = 1`, `FollowRotation = 0`, `Enabled = 1`, `LocalOffset = (0,0,0)`, `Seed = 0`, `EffectAsset = Nil`), checkbox flag classification (`IsBuiltInVfxFlag`), and `GSC005` domain validation matching `Atlantis.Engine`.
3. `VfxProjectAssetIndex` (`src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxProjectAssetIndex.cs`) scans `<projectRoot>/assets/vfx/**/*.vfx.json` (plus optional `asset_catalog.txt` `type=vfx` GUID overrides), producing deterministically sorted `VfxProjectAssetEntry` items with `TryFindByGuid`, `TryFindByDocumentId`, and `TryFindByPath`.
4. `VfxEditorWorkspaceModel.OpenOrActivateProjectFile(string filePath, string? catalogPath = null)` opens or activates the target `.vfx.json` file non-destructively (preserving dirty edits on already-open drafts per Spec 0298), loads project catalog StaticMeshes if `catalogPath` exists, and raises `StateChanged`.
5. `SceneVfxPreviewOverlay` (`src/editor_app/Atlantis.Editor.Model/VfxEditor/SceneVfxPreviewOverlay.cs`):
   - Resolves each visible scene entity's `VfxEmitter` (`Enabled != 0`) to a `VfxEffectDocument`, checking open in-memory drafts in `VfxEditorWorkspaceModel` FIRST (by `documentId` or path) and falling back to disk `.vfx.json` via `VfxProjectAssetIndex` (with mtime cache).
   - Evaluates `VfxCpuSimulator.Simulate` at the current preview tick (wrapping on loop duration or clamping on one-shot) and projects particles into a single world-space `OverlayGroup` (`OverlayDepth.Tested`):
     - Emitter origin marker (3-axis diamond + `+Y` emission arrow in world space at entity world transform + `LocalOffset`).
     - Particle world-space `OverlayPoint`s (color from simulated `Rgb`/`Alpha`, size proportional to `Width * Scale`, clamped finite `[1..24] px`) and `OverlaySegment`s for `StretchedBillboard` velocity streaks and `Ribbon` trails.
     - Hard primitive caps (`MaxPreviewPoints = 2048`, `MaxPreviewSegments = 1024`) guaranteeing well-formed `ViewportOverlay` well below `atlantis.remote/1` limits (`16384` / `65536`).

### R3 — Main Scene Editor ↔ VFX Studio UI Integration (`Atlantis.Editor`)
1. `GameplayComponentsInspectorControl` renders `Atlantis.Engine.VfxEmitter` with:
   - Project VFX asset dropdown (`ComboBox`) showing `documentId · relativePath` + Desktop/Mobile budget status tag, plus inline warning when an `EffectAsset` GUID is non-nil and missing from the project index.
   - Boolean checkboxes for `AutoPlay`, `Loop`, `FollowRotation`, `Enabled`, typed `Vector3` for `LocalOffset`, positive finite `float` for `Scale`, and `uint` for `Seed`.
   - Action row: **`Edit in VFX Studio`**, **`Preview` / `Stop`**, **`Replay`**, and **`Vulkan Preview`** (disabled gracefully during Playtest / read-only mode).
2. `MainWindow.VfxCoediting.cs` & `EditorWorker.Viewport.cs`:
   - `EditorWorker.SetSceneVfxOverlay(OverlayGroup? overlay)` composes the optional VFX preview group into `SendOverlay` cleanly without overriding selection outlines, gizmos, guides, alignment, or mesh placement previews, and clears on document close/switch.
   - Viewport command bar adds a `--project`-scoped **"VFX Preview"** toggle button driving a 30 Hz preview tick timer.
   - `MainWindow` subscribes to `_vfxWorkspace.StateChanged`: any edit, undo/redo, AI proposal acceptance, or save in `VfxEditorWindow` immediately recomputes and pushes the updated `SceneVfxPreviewOverlay` to the Main Scene Viewport (real-time live hot-reload) and refreshes `VfxProjectAssetIndex` + Inspector when saved.
3. `MainWindow.ProjectAssets.cs`:
   - Adds an **"Edit in VFX Studio"** button (and double-click action) when the selected project source row ends with `.vfx.json`, jumping straight to `VfxEditorWindow` with that file active.

## Proposed Design & Architectural Impact

**Yes** — adds the 3rd built-in C11 scene component (`Atlantis.Engine.VfxEmitter`) to `BuiltInComponents` & `GameplaySchemaInspectorModel`, defines the canonical deterministic `DeriveEffectGuid` contract across `Atlantis.Engine` and `Atlantis.Vfx.Authoring`, adds `SceneVfxEmitterHost` to `Atlantis.Engine`, and adds live Studio-to-Scene `ViewportOverlay` preview composition in `Atlantis.Editor.Model` / `Atlantis.Editor`. Recorded in [ADR 0348](../adr/0348-builtin-vfx-emitter-component-and-scene-vfx-viewport-coediting.md). Zero C++, Vulkan, shader, RHI, C ABI, `atlantis.remote/1`, `.avfx` v5, `Atlantis.Engine.csproj`, or NuGet changes.

## Risks & Mitigations

- **Built-in component count assumptions in existing tests:** Existing tests assert `BuiltInComponents.Count == 2` (`BoxCollider`, `TriggerBox`). *Mitigation:* Update exact built-in count assertions in `Atlantis.Engine.Tests` and `GameplayComponentsAuthoringTests` and add explicit `VfxEmitter` C11 layout & cross-assembly parity tests.
- **Overlay primitive budget / remote latency on large scenes:** Too many particles in `control.setViewportOverlay` could bloat JSON payloads or hit `kMaxOverlayPoints`. *Mitigation:* Hard-cap `SceneVfxPreviewOverlay` at `<= 2,048` points and `<= 1,024` segments across all previewed emitters, stride-sampling deterministically when exceeded, and disable preview timer automatically during Playtest or when minimized/hidden.
- **Live draft vs disk divergence:** Artist edits in VFX Studio before saving could differ from disk `.vfx.json`. *Mitigation:* `SceneVfxPreviewOverlay` explicitly prioritizes open drafts in `VfxEditorWorkspaceModel` (displaying `"Live Draft"` indicator in Inspector) and refreshes the disk index automatically on save.

## Verification Plan

1. **Cross-assembly & unit tests (`Atlantis.Vfx.Tests`, `Atlantis.Engine.Tests`, `Atlantis.Editor.Tests`):**
   - `VfxEmitter` C11 layout (`40 B`, align `4`), `BuiltInComponents.VerifyAllLayouts()`, `GSC005` domain validation (`Scale <= 0`, non-finite, flag > 1), `DeriveEffectGuid` cross-assembly parity (`Atlantis.Engine` vs `Atlantis.Vfx.Authoring`), and `SceneVfxEmitterHost` spawn/update/disable/destroy/reload lifecycle.
   - `VfxProjectAssetIndex` scan over `RuinsAdventure` 5 `.vfx.json` assets, `GameplaySchemaInspectorModel` cross-assembly `VfxEmitter` parity, `GameplayComponentsSession` add/edit/undo/redo/save/reopen with `VfxEmitter`, `VfxEditorWorkspaceModel.OpenOrActivateProjectFile` draft safety, and `SceneVfxPreviewOverlay` live-draft hot-reload + primitive cap & well-formedness assertions.
2. **Live Vulkan (`VVL = 0`) verification (`Atlantis.Engine.Tests live-vfx-package`):**
   - Extend live Vulkan verification to spawn `RuinsAdventure`'s packaged `.avfx` effects declaratively via persisted `VfxEmitter` components + `SceneVfxEmitterHost` on real Vulkan (`EnableValidationLayers = true`, `VVL = 0`, non-zero `VfxStats`, clean disposal).
3. **Regression & hygiene:**
   - Out-of-tree Release builds (`-warnaserror -nr:false`) of `Atlantis.Vfx.Tests`, `Atlantis.Engine.Tests`, `Atlantis.Editor.Tests`, and `Atlantis.ComponentsCli`, `STRAY_BIN_OBJ=0`, `git diff --check` clean, `Atlantis.Engine.csproj` & NuGet allow-list untouched.
