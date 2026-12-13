# Spec 0190 — Windows Editor Scene Rendering & Post Processing Settings Panel

- **Status:** Approved (Design [PR #548](https://github.com/slmao/Atlantis/pull/548) merged as `1a15e09e`)
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Created:** 2026-12-13
- **Related Plan(s):** [Plan 0190](../plans/0190-editor-rendering-and-post-processing-panel.md)
- **Related ADR(s):** None — see Architectural Impact
- **Baseline:** `17b4272e` (`main`, post-Spec 0189 implementation PR #547).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Upgrade the managed Windows Editor's existing **Post Processing** panel (`src/editor_app/`) into a complete **Scene Rendering & Post Processing** settings panel: expose all 21 active-camera rendering and post-processing schema fields (including one-click `Off`/`On` toggles for **SSAO**, **SSGI**, **TAA**, **Depth of Field**, and **Shadow Grading**, inline **Fog** RGB color picker, and **3D Look LUT** choose/clear controls), add a top **Scene Rendering** context card showing the active launch render path (`Forward` / `Deferred`), a direct **Scene Environment…** shortcut, and an active **Planar Reflection** surface locator/toggle (`Select & Focus` / `Turn Off` / `Enable on Selected`), and expose **Scene → Rendering & Post Processing** in the main menu while preserving 100% of Spec 0144's revision-guarded commit and stale-draft safety.

## Motivation / Problem Statement

Although Atlantis has shipped SSAO (0168/0179), TAA (0170/0180), SSGI (0171/0182), 3D Look LUT (0172), Far Depth of Field (0173/0181), Shadow Grading (0166), and Single-Pane Planar Reflection (0165/0183) in the scene schema (`src/asset_system/src/asset_system_schema.cpp`), the Editor's dedicated Post Processing panel (`PostProcessingPanel.cs`, originally written in Spec 0144) still hard-codes only 8 fields (`Exposure`, `Fog`, `Bloom`):

1. **Rendering effect toggles are buried inside the Camera node Inspector.** Turning SSAO, SSGI, TAA, Far DoF, Shadow Grading, or 3D Look LUT on/off currently requires finding and selecting the active Camera node in Hierarchy and scrolling through all raw Camera component fields.
2. **No one-click switches or scene-level rendering overview.** `MainWindow.PostProcessing.cs` renders every field as a raw `TextBox` + `Set` button, offers no inline Fog color swatch or LUT chooser, gives no visibility into the active render path (`Forward` vs `Deferred`) or which mesh currently owns the single-pane Planar Reflection slot (`Renderable.planarReflection`), and hides the panel behind a small icon in the Inspector tab row without a `Scene` menu entry.

## Goals

- Expand `PostProcessingPanel` (`Atlantis.Editor.Model`) to organize **all 21** active-camera rendering & post-processing schema fields into 7 canonical workflow cards (`Rendering Effects`, `Depth of Field`, `Exposure`, `Shadow Grading`, `Fog`, `Bloom`, `Color Grading (3D LUT)`), keeping lens fields (`fovYRadians`, `nearZ`, `farZ`) excluded and gracefully omitting fields absent from older Runtime schemas.
- Upgrade `MainWindow.PostProcessing.cs` with one-click `Off`/`On` toggle switches for `SSAO`, `SSGI`, `TAA`, `Depth of Field`, and `Shadow Grading` (with active-state status badges), an inline sRGB color swatch + quick picker for `Camera.fog.color` (reusing Spec 0188 `InspectorColor`), and `Choose…` / `Clear` controls for optional `Camera.lookLutAsset` (`.cube` LUTs) — all committing through the existing revision-guarded `CommitPostProcessing` + single-step Undo/Redo pipeline.
- Add a top **Scene Rendering** summary card displaying the active launch render path (`Forward` or `Deferred`, read-only with clear note that SSR is not implemented and reflections use IBL + single-pane Planar Reflection), a **Scene Environment…** button opening the existing environment dialog, and a **Planar Reflection** locator showing the active reflective mesh (`Select & Focus` / `Turn Off`) or offering `Enable on Selected` when a single `Renderable` mesh is selected.
- Add **Scene → Rendering & Post Processing** to the main menu while preserving `_postProcessingMode`'s existing `AutomationProperties.Name` (`"Post Processing"` when closed, required by `VisualRedesignTests`) and all existing Spec 0144 draft/stale-input/camera-switch protections.
- Keep all changes strictly inside `src/editor_app/` (plus manual updates in `docs/editor/index.html`) with zero native C++, RHI/Renderer/Platform/Authoring/Runtime, wire protocol (`atlantis.remote/1`), C# SDK, or NuGet changes.

## Non-Goals

- Implementing Screen-Space Reflections (SSR) or any new native shader/renderer feature.
- Adding runtime hot-switching between Forward and Deferred render paths (render path remains a `--render-path forward|deferred` Runtime launch setting; displayed read-only here).
- Changing `atlantis.remote/1`, `Atlantis.Gameplay`, `src/authoring/`, `src/runtime/`, `src/renderer/`, or `src/asset_system/`.
- Adding camera lens controls (`fovYRadians`, `nearZ`, `farZ`) or light-node properties (`Light.*`) into the Rendering & Post Processing panel.
- Adding custom presets or disk persistence for rendering toggles.

## Requirements

### Functional

#### R1 — Expanded Camera Rendering & Post Processing Model (`PostProcessingPanel.cs`)

1. **Canonical field grouping & ordering.**
   - Extend `PostProcessingPanel.GroupOf(string path)` to classify all 21 Camera rendering & post-processing schema leaves into 7 ordered groups (preserving exact `"Exposure"`, `"Fog"`, and `"Bloom"` group names for the 8 original Spec 0144 paths, and returning `null` for `Camera.fovYRadians`, `Camera.nearZ`, `Camera.farZ` and any non-rendering field):
     - **`Rendering Effects` (3):** `Camera.ambientOcclusion`, `Camera.screenSpaceDiffuseGi`, `Camera.temporalAntialiasing`
     - **`Depth of Field` (4):** `Camera.depthOfField.mode`, `Camera.depthOfField.focusDistance`, `Camera.depthOfField.farTransition`, `Camera.depthOfField.farBlurRadius`
     - **`Exposure` (1):** `Camera.exposureCompensationEv`
     - **`Shadow Grading` (4):** `Camera.shadowGrade.mode`, `Camera.shadowGrade.strength`, `Camera.shadowGrade.lower`, `Camera.shadowGrade.upper`
     - **`Fog` (5):** `Camera.fog.color`, `Camera.fog.density`, `Camera.fog.height`, `Camera.fog.heightFalloff`, `Camera.fog.maxOpacity`
     - **`Bloom` (2):** `Camera.bloom.strength`, `Camera.bloom.threshold`
     - **`Color Grading (3D LUT)` (2):** `Camera.lookLutAsset`, `Camera.lookLutStrength`
   - Expose `PostProcessingPanel.GroupOrder` so cards render in deterministic workflow order above regardless of schema enumeration order, and only render groups containing at least one field present in the connected Runtime's schema.
2. **Switch detection, friendly labels & optional-field submission.**
   - Add `PostProcessingPanel.IsSwitchField(InspectorField field)` returning `true` for 2-choice `Off` / `On` enum fields (`Camera.ambientOcclusion`, `Camera.screenSpaceDiffuseGi`, `Camera.temporalAntialiasing`, `Camera.depthOfField.mode`, `Camera.shadowGrade.mode`).
   - Add `PostProcessingPanel.DisplayLabel(InspectorField field)` returning concise UI labels consistent with `MainWindow.FieldRow` (`Ambient Occlusion (SSAO)`, `Indirect Light (SSGI)`, `Temporal AA (TAA)`, `Depth of Field`, `Focus Distance (m)`, `Far Transition (1/m)`, `Far Blur Radius`, `Compensation (EV)`, `Shadow Grade`, `Grade Strength`, `Grade Lower Y`, `Grade Upper Y`, `Color`, `Density`, `Height`, `Height Falloff`, `Max Opacity`, `Strength`, `Threshold`, `3D Look LUT`, `LUT Strength`).
   - Update `PostProcessingDraft.CanSubmit(PostProcessingView? current)` to allow `(Input.Field.Present || Input.Field.Optional)` so optional `Camera.lookLutAsset` can be set when previously absent or cleared to `PropertyValue.Absent` via guarded `CommitPostProcessing`.
3. **Planar reflection surface summary model (`PlanarReflectionSummary`).**
   - Add immutable `PlanarReflectionSummary(EntityGuid Node, string Label, BatchPropertyTarget Target)` carried optionally on `PostProcessingView` (`PlanarReflectionSummary? PlanarReflection = null`) plus helper `PostProcessingPanel.FindActivePlanarReflection(IAuthoringDocument document, DocumentTree tree)` scanning `Renderable` nodes for `Renderable.planarReflection == On` (returning `null` if none or schema lacks the field).

#### R2 — Interactive Rendering Controls in `MainWindow.PostProcessing.cs`

1. **One-click `Off` / `On` toggle switches.**
   - Render `PostProcessingPanel.IsSwitchField(field)` rows as clickable `CheckBox` / toggle switches (`AutomationProperties.Name = field.Path`), displaying the friendly label and live `On` / `Off` state.
   - Toggling commits immediately through guarded `EditorWorker.CommitPostProcessing(draft, enumValue, ...)` (one atomic Undo/Redo step + Apply), refusing cleanly and reverting visual check state if read-only (`!view.Writable`), a write is pending, stale input is present, or another text draft is uncommitted (`"Finish or cancel the other field edit first."`).
   - Display concise card status pills: active count (`"0/3 On"` .. `"3/3 On"`) on `Rendering Effects`, and `"On"` / `"Off"` pill on `Depth of Field` and `Shadow Grading`.
2. **Numeric fields & inline Fog color swatch.**
   - Retain exact `TextBox` (`AutomationProperties.Name = field.Path`) + `Set` button (`AutomationProperties.Name = "Set " + field.Path`) controls and full Spec 0144 draft/stale-input/Enter/Esc semantics on every float and float3 field.
   - For `Camera.fog.color`, add the clickable 22×22 inline sRGB color swatch + native RGB/Hex picker Flyout (reusing Spec 0188 `InspectorColor`, tracked by `CloseWorkspaceMenus()` and `MenuOpen`), committing via guarded `CommitPostProcessing` on `Apply` while keeping the `Camera.fog.color` `TextBox` + `Set` button intact beside it.
3. **3D Look LUT (`Camera.lookLutAsset`) controls.**
   - Display the resolved asset display name / GUID (or `"None"` when absent), a **`Choose…`** button (`AutomationProperties.Name = "Choose Camera.lookLutAsset"`, opening a `.cube`-filtered LUT chooser / reusing existing catalog texture entries ending with `.cube` and committing the chosen `PropertyValue.FromAsset(guid)` via guarded `CommitPostProcessing`), and a **`Clear`** button (`AutomationProperties.Name = "Clear Camera.lookLutAsset"`, enabled when present and writable, committing `PropertyValue.Absent` via guarded `CommitPostProcessing`).

#### R3 — Scene Rendering Overview Card & Planar Reflection Shortcut (`MainWindow.PostProcessing.cs`, `EditorSession.cs`)

1. **Scene Rendering overview card (pinned at top of panel).**
   - **Render Path indicator (read-only):** Displays `Deferred` (when `string.Equals(_options.RenderPath, "deferred", StringComparison.OrdinalIgnoreCase)`) or `Forward` (default), with tooltip explaining render path is selected at launch (`--render-path forward|deferred`) and reflections use IBL + single-pane Planar Reflection (SSR is not implemented).
   - **Scene Environment button:** Compact **`Scene Environment…`** button (`AutomationProperties.Name = "Open Scene Environment"`) invoking existing `ShowSceneEnvironment()`, disabled while disconnected or blocked by active drafts/gestures/playtest.
   - **Planar Reflection status & quick actions:**
     - When `view.PlanarReflection` is non-null: displays active surface node label (`"Planar reflection: <Label>"`), **`Select & Focus`** (selects the node in Hierarchy and invokes `NavigateViewport([node])`), and **`Turn Off`** (commits `Renderable.planarReflection = Off` via a guarded single-property transaction + 1-step Undo/Redo when `view.Writable` and no draft/pending edit is active).
     - When `view.PlanarReflection` is `null`: displays `"Planar reflection: Off"`, and if the current single selection is a `Renderable` node and `view.Writable`, offers **`Enable on Selected`** (commits `Renderable.planarReflection = On` via guarded property transaction + 1-step Undo/Redo).
2. **Worker support (`EditorSession.cs`).**
   - Populate `PlanarReflection` in `ReadPostProcessing` via `PostProcessingPanel.FindActivePlanarReflection(document, _tree)` (using one batched `GetProperties` call over `Renderable` nodes so large scenes like Bistro read cleanly in a single round-trip!).
   - Add guarded `CommitPlanarReflection(PostProcessingView view, EntityGuid targetNode, bool enable, Action<BatchReplayResult> completed)` using the exact same `SettlePropertyBatch` + host `RequireDocumentRevision` + `EditTransaction` Undo/Redo + `ApplyVerifiedEdit` flow as `CommitPostProcessing`.
   - Ensure `CommitPostProcessing` allows `target.Value is null || original.IsAbsent` when committing optional `Camera.lookLutAsset` (recording `PropertyValue.Absent` as `Before` when previously absent so Undo cleanly clears it back to absent!).

#### R4 — Main Menu Entry & Panel Discoverability (`MainWindow.Menus.cs`, `MainWindow.PostProcessing.cs`)

1. Add **`Scene → Rendering & Post Processing`** in the `Scene` menu (switches the right pane to the Inspector tab if on Assets/Saved Scenes, opens the Rendering & Post Processing panel if not already open — or toggles it cleanly — respecting active-draft guards).
2. Keep `_postProcessingMode`'s `AutomationProperties.Name` as `"Post Processing"` when closed (preserving `VisualRedesignTests` compatibility), and update its tooltip to `"Rendering & Post Processing (SSAO, SSGI, TAA, DoF, Fog, Bloom, LUT)"`.

#### R5 — Documentation Alignment

Update [`docs/editor/index.html`](../editor/index.html) (`#tour`, `#look`, and footer baseline) to document the upgraded **Rendering & Post Processing** panel (`Scene → Rendering & Post Processing`), one-click SSAO/SSGI/TAA/DoF/Shadow Grading toggles, Fog color picker, 3D Look LUT selection/clear, Render Path indicator, Scene Environment shortcut, and Planar Reflection locator.

### Non-functional

- **Performance:** `FindActivePlanarReflection` batches all `Renderable.planarReflection` reads into ONE `document.GetProperties(addresses)` call when the panel is opened/refreshed (zero idle polling cost when closed; `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`).
- **Compatibility:** Preserves `VisualRedesignTests` (`AutomationProperties.Name == "Post Processing"`), `MainWindowMenuTests` (`--menu-ui`, exact 78 DIP top rows), and all Spec 0144 guarded-revision / stale-draft / camera-switch invariants (updating `PostProcessingPanelTests.cs` for the expanded field count).
- **Portability:** Managed Windows Editor App only (`src/editor_app/`), preserving Android exclusion and zero native changes.
- **Other:** Zero new NuGet packages; `editor_app: package policy` and `editor_app: camera convention` remain green.

## Proposed Design

1. **UI-free model layer (`Atlantis.Editor.Model/PostProcessingPanel.cs`):**
   - Expand `GroupOf` to all 21 Camera rendering/post-processing paths across 7 groups; add `GroupOrder`, `IsSwitchField`, `DisplayLabel`, `PlanarReflectionSummary`, and `FindActivePlanarReflection` (single batched `GetProperties` scan).
   - Extend `PostProcessingView` with optional `PlanarReflectionSummary? PlanarReflection = null` (default `null` keeps existing constructor callers compatible).
   - Allow optional fields in `PostProcessingDraft.CanSubmit`.
2. **Worker layer (`Atlantis.Editor/EditorSession.cs`):**
   - Read `PlanarReflection` during `ReadPostProcessing` and allow optional `PropertyValue.Absent` before/after values in `CommitPostProcessing`.
   - Add guarded `CommitPlanarReflection(PostProcessingView view, EntityGuid targetNode, bool enable, Action<BatchReplayResult> completed)` reusing `SettlePropertyBatch` + `EditTransaction` + `ApplyVerifiedEdit`.
   - Refresh `_postProcessingView` cleanly when `Renderable.planarReflection` changes while the panel is open.
3. **Shell UI layer (`MainWindow.PostProcessing.cs`, `MainWindow.Menus.cs`):**
   - Render the top **Scene Rendering** overview card (Render Path badge, `Scene Environment…` button, Planar Reflection status + `Select & Focus` / `Turn Off` / `Enable on Selected`).
   - Group camera controls by `PostProcessingPanel.GroupOrder`, rendering one-click `Off`/`On` toggles with card status pills, numeric `TextBox` + `Set` rows, inline `Camera.fog.color` RGB swatch + picker Flyout, and `Camera.lookLutAsset` `Choose…` / `Clear` controls.
   - Add **`Scene → Rendering & Post Processing`** in `MainWindow.Menus.cs`.

## Architectural Impact

**None.** This Spec touches only `src/editor_app/` (and user documentation in `docs/editor/index.html`). Every camera effect (`SSAO`, `SSGI`, `TAA`, `Depth of Field`, `Shadow Grading`, `Fog`, `Bloom`, `3D Look LUT`) and `Renderable.planarReflection` already exists in the authoritative scene schema (`asset_system_schema.cpp`) and Runtime renderer. No native C++, RHI/Renderer/Platform/Authoring/Runtime, wire protocol (`atlantis.remote/1`), C# SDK, or NuGet change is required. No ADR is required.

## Alternatives Considered

- **Add a separate 4th tab (`Scene Settings`) beside `Inspector / Assets / Saved Scenes`:** Rejected. The right pane is already width-constrained at compact layouts (`< 330 px` hides tab icons) and `WorkspaceLayout` persists the 3-tab enum (`Inspector / Assets / Saved Scenes`). Upgrading the existing dedicated `Post Processing` mode inside the Inspector pane and exposing **Scene → Rendering & Post Processing** delivers full discoverability with zero tab crowding and zero layout-settings schema migration.
- **Create a brand-new commit path outside `CommitPostProcessing`:** Rejected. Spec 0144's `CommitPostProcessing` already solves active-camera race conditions, host document-revision guards, read-only legacy degradation, stale-draft preservation, and inactive-camera Undo/Redo; reusing it for all 21 fields guarantees identical safety across every toggle and parameter.
- **Add runtime Forward ↔ Deferred switching in the panel:** Rejected. Switching render pipelines dynamically would require native Runtime/Renderer/Protocol changes and an ADR; displaying the active launch render path clearly as read-only sets accurate expectations without expanding scope.

## Testing & Verification Plan

1. **Headless Model Unit Tests (`Atlantis.Editor.Tests`, GPU-free, `-L editor_app -LE gpu`):**
   - Extend `PostProcessingChecks` in `PostProcessingPanelTests.cs`:
     - Verify original 8 paths retain `[Exposure (1), Fog (5), Bloom (2)]` and `Camera.fovYRadians` / `nearZ` / `farZ` stay excluded (`null`).
     - Verify all 21 rendering/post-processing paths map to the 7 expected groups in `GroupOrder`, `IsSwitchField` identifies the 5 `Off`/`On` switches, `DisplayLabel` returns readable labels, and `PostProcessingDraft.CanSubmit` accepts optional `Camera.lookLutAsset` even when absent.
     - Verify `FindActivePlanarReflection` finds the active `Renderable.planarReflection == On` node (and returns `null` when all are `Off`).
   - `editor_app: package policy` and `editor_app: camera convention` remain green.
2. **Existing Editor App CTest Suite (`ctest -L editor_app`):**
   - All 6 tests pass clean under fatal Vulkan Validation Layers.
3. **Existing Post Processing Race & Legacy Harnesses (`--post-processing-race` & `--post-processing-legacy`):**
   - Update field-count assertion for the expanded schema set and verify both `--post-processing-race` and `--post-processing-legacy` pass 100% (proving camera-switch stale-draft safety, host revision guard, legacy read-only gating, and inactive-camera Undo/Redo remain intact).
4. **Native Windows UI Verification (`--rendering-panel-0190-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui`):**
   - Open via **`Scene → Rendering & Post Processing`** and via the right-pane `Post Processing` toggle button.
   - Verify the **Scene Rendering** overview card shows the launch render path (`Forward` / `Deferred`), `Scene Environment…` button, and Planar Reflection status.
   - Verify all 7 grouped cards render with the 5 one-click `Off`/`On` switches (**SSAO**, **SSGI**, **TAA**, **Depth of Field**, **Shadow Grading**), toggling **SSAO**, **TAA**, and **SSGI** live commits 1 Undoable transaction each + updates status pills + reverts cleanly on single `Ctrl+Z`.
   - Verify `Camera.fog.color` inline swatch renders beside the text input and opens the native RGB/Hex picker committing 1 Undoable edit on `Apply`.
   - Verify **Planar Reflection** `Enable on Selected` → shows active node + `Select & Focus` → `Turn Off` commits cleanly and supports 1-step `Ctrl+Z`.
   - Verify `--menu-ui` passes for standard (`1400×860`, 78 DIP top rows) and compact (`1060×700`) layouts.
5. **Performance Gate & Docs Check:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`, `docs/editor/index.html` is updated accurately, and `git diff --check` is clean.

## Risks & Open Questions

- **Large-scene Planar Reflection scan cost (e.g., Bistro with ~1,800+ nodes):** Querying `Renderable.planarReflection` one node at a time would cause hundreds of RPC round-trips. Batching all `Renderable` node addresses into a single `document.GetProperties(addresses)` call inside `FindActivePlanarReflection` keeps opening the panel to one fast round-trip even on Bistro.
- **Uncommitted text draft vs. one-click toggle switch:** If the user has typed an uncommitted number into a field (e.g., `Camera.exposureCompensationEv`) and clicks the `SSAO` switch, the switch must refuse without committing and restore its visual check state (prompting `"Finish or cancel the other field edit first."`), preserving Spec 0144's single-draft invariant.

## Out of Scope / Future Work

- Native Screen-Space Reflections (SSR) rendering backend.
- Live runtime switching between Forward and Deferred render paths.
- Render preset export/import or per-scene rendering profiles.
