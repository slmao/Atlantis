# Spec 0199 — Editor Exclusive-Operation Coordinator and Modular `MainWindow` / `EditorWorker` Decomposition

- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-15)
- **Created:** 2026-12-15
- **Related Plan(s):** [Plan 0199](../plans/0199-editor-operation-coordinator-and-modular-panes.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0240](../adr/0240-editor-operation-coordinator-and-shell-decomposition.md) (`Proposed`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Replace `Atlantis.Editor`'s scattered boolean mutual-exclusion flags and monolithic host files (`MainWindow.cs` at 8,720 lines, `EditorSession.cs` at 7,129 lines) with a pure, UI-free **`EditorOperationCoordinator`** state machine in `Atlantis.Editor.Model`, reusable Avalonia pane `UserControl`s, and domain-scoped `MainWindow` and `EditorWorker` modules — without altering `atlantis.remote/1`, any C++ module, any NuGet package, or any user-visible editor workflow.

## Motivation / Problem Statement

Measured on `origin/main` (`f721d37d`), `Atlantis.Editor.Model` already keeps pure, Avalonia-free domain models cleanly separated across 48 compact files (largest 653 lines), whereas the Avalonia shell and worker host have grown into two hard-to-maintain monoliths:

1. **Scattered parallel mutual-exclusion boolean flags and drifting guards:**
   - Across `MainWindow*.cs`, **25+ independent `private bool` / modal-reference flags** (`_leaveInProgress`, `_leaveArmed`, `_recoveryDecision`, `_addingMesh`, `_creatingObject`, `_duplicating`, `_savingPrefab`, `_reparentPending`, `_siblingMovePending`, `_assetDropPending`, `_assetDragSourceRunning`, `_saveAsPending`, `_importPending`, `_importRunning`, `_rebuildPending`, `_rebuildRunning`, `_renderDocBusy`, `_renderDocRestarting`, `_alignmentBusy`, `_alignmentConfirming`, `_visibilityBusy`, `_postProcessingPending`, `_planarReflectionPending`, `_referenceBusy`, `_selectionHistoryPending`, `_marqueeArmed`, etc.) are referenced **211+ times** across hand-rolled conjunctions.
   - Real drift bugs already exist between duplicated guards:
     - `AllowOpenHere()` (`MainWindow.SceneSwitch.cs:74–83`) chains **26 conjuncted checks** yet omits `_siblingMovePending`, `_alignmentBusy`, `_visibilityBusy`, `_postProcessingPending`, and `_planarReflectionPending`.
     - `AlignmentContextAllows()` (`MainWindow.Alignment.cs:74–85`) chains **23 checks** yet omits `_duplicating`, `_reparentPending`, `_renderDocBusy`, and `_importRunning`.
     - `CanResetWorkspace()` (`MainWindow.cs:1954`), `CanTriggerRenderDocCapture()` (`MainWindow.RenderDoc.cs:51`), `ModalOrLeaveActive` (`MainWindow.cs:2820`), and scene-edit refusals (`MainWindow.cs:3626`) each duplicate overlapping subsets of the same lock flags.
   - Disconnect and scene-reopen cleanup paths (`MainWindow.cs:2150–2500`) must manually remember to clear every flag one by one.
2. **God-class host files:**
   - `src/editor_app/Atlantis.Editor/MainWindow.cs` is **8,720 lines** (total `MainWindow*.cs` = **13,589 lines**), interleaving UI control construction (`BuildWorkspace`, `BuildViewportCommandBar`, `BuildHierarchyFilters`, `BuildAssetsPanel`, `BuildSavedScenePanel`, `BuildInspector`, `BuildBatchInspector`), input/gizmo handling, document lifecycle, asset workflows, and saved-scene management in one file.
   - `src/editor_app/Atlantis.Editor/EditorSession.cs` is **7,129 lines**, packing 31 public/internal record/helper types and the entire ~6,800-line `EditorWorker` actor class into one file even though `EditorWorker` is already `partial`.
3. **High-value test reflection surface that must not be broken casually:**
   - `tests/Atlantis.Editor.Tests/` currently reflects into 32 private fields and 23 private methods on `MainWindow`, plus 5 private fields and `Enqueue` on `EditorWorker`, and queries Avalonia controls by visual-tree structure and names. Decomposition must preserve every existing UI workflow and test contract cleanly.

## Goals

- Introduce one UI-free, unit-tested **`EditorOperationCoordinator`** in `Atlantis.Editor.Model` as the single source of truth for all editor exclusive, modal, gesture, document-mutating, and asset-pipeline operations, eliminating duplicated hand-rolled lock conjunctions and closing existing guard omissions.
- Extract **6 reusable Avalonia pane `UserControl`s** (`WorkspaceChromeControl`, `ViewportCommandBarControl`, `HierarchyPaneControl`, `InspectorPaneControl`, `AssetsPaneControl`, `SavedScenesPaneControl`) under `src/editor_app/Atlantis.Editor/Panes/` while keeping visual appearance, styling, control names, and keyboard/drag-drop workflows byte-for-byte consistent.
- Decompose `MainWindow.cs` (8,720 lines) into a thin shell + domain-focused partials (every `MainWindow*.cs` file **<= 1,500 lines**) and decompose `EditorSession.cs` (7,129 lines) into `Session/EditorSessionTypes.cs` + 4 domain-focused `EditorWorker*.cs` files (every `Session/*.cs` file **<= 1,600 lines**), enforced by an automated file-size/structure guard test.
- Preserve 100% of existing module boundaries (`Atlantis.Editor.Model` stays Avalonia-free; zero C++ / protocol / SDK / NuGet package changes) and pass every existing headless, Avalonia UI, package-policy, and GPU integration test in `Atlantis.Editor.Tests`.

## Non-Goals

- **Incremental property-level Apply (`AuthoringSession::apply` delta updates)** — touches C++ `Atlantis Authoring`, `Atlantis Runtime`, and `atlantis.remote/1`; deferred to its own future Spec/ADR.
- **Visual redesign, new user-facing editor features, or MVVM framework adoption** (e.g., ReactiveUI, CommunityToolkit.Mvvm) — zero new NuGet packages (preserves [ADR-0127](../adr/0127-editor-application-managed-dependency-policy.md)).
- **Replacing `EditorWorker`'s single-thread actor queue** with multi-threaded concurrent RPC dispatch — keeping the single serialized `EditorWorker` queue preserves thread-safety and protocol ordering guarantees.
- **Changing C# SDK (`Atlantis.Gameplay`), C++ `Atlantis Editor`, `Atlantis Remote`, or `Atlantis MCP`.**

## Requirements

### Functional

- **R1 — Pure `EditorOperationCoordinator` in `Atlantis.Editor.Model`:**
  - Add `EditorOperationKind` (flags/typed kinds covering Session/Lifecycle, Modal/Interactive Modes, Active Gestures/Uncommitted Input, Document-Mutating Async Ops, and Asset/Diagnostic Async Ops), `EditorOperationMask`, `EditorOperationLease`, and `EditorOperationCoordinator` in `Atlantis.Editor.Model` with zero Avalonia dependencies.
  - Provide deterministic state transition APIs: `SetActive(kind, bool)`, `TryBegin(kind, blockedBy)` (returning an idempotent disposable lease or refusal), `IsActive(kind)`, `AnyActive(mask)`, `ClearOnDisconnect()`, and `ClearOnSceneReopen()`, plus an optional change callback/event for refreshing toolbar/menu enabled states.
  - Provide single-source-of-truth gate queries replacing all duplicated boolean conjunctions in `MainWindow*.cs`:
    - `CanOpenSavedSceneHere(bool sessionReady)` (closing the previously-missed `SiblingMove`, `SurfaceAlignment`, `VisibilityChange`, `PostProcessingCommit`, and `PlanarReflectionCommit` gaps),
    - `CanTriggerRenderDocCapture(bool sessionReady)`,
    - `CanResetWorkspace()`,
    - `CanStartSurfaceAlignment(bool sessionReady)`,
    - `IsModalOrLeaveActive()`,
    - `BlocksViewportInput()`,
    - `BlocksSceneWrites()`,
    - `ActiveSceneEditRefusal()` (returning exact user-facing refusal strings with deterministic priority).
  - Replace all non-reflected lock booleans in `MainWindow*.cs` with `_operations` queries/transitions; for the 5 lock booleans currently inspected via reflection by `Atlantis.Editor.Tests` (`_leaveInProgress`, `_recoveryDecision`, `_assetDropPending`, `_referenceBusy`, `_selectionHistoryPending`), route every mutation through a single `SetOperation()` helper that keeps `_operations` authoritative and mirrors those fields (or updates the specific tests cleanly without weakening assertions).

- **R2 — Reusable Avalonia Pane `UserControl`s & `MainWindow` Decomposition (`Atlantis.Editor`):**
  - Extract 6 Avalonia `UserControl` classes under `src/editor_app/Atlantis.Editor/Panes/`:
    - `WorkspaceChromeControl` (top workspace command bar & bottom status strip),
    - `ViewportCommandBarControl` (viewport command bar & context strip, including compact/wide layout),
    - `HierarchyPaneControl` (hierarchy search/filter bar, tree list, selection history, and hierarchy action strip),
    - `InspectorPaneControl` (inspector host, single/batch containers, located-material banner),
    - `AssetsPaneControl` (asset browser, filters, preview/thumbnails, import/rebuild panel),
    - `SavedScenesPaneControl` (saved scenes list, Save As / New Scene / Open Here / Build / Cleanup panel).
  - Decompose `MainWindow.cs` (8,720 lines) into a thin shell (`MainWindow.cs`) plus domain partials (`MainWindow.DocumentLifecycle.cs`, `MainWindow.Hierarchy.cs`, `MainWindow.Inspector.cs`, `MainWindow.Viewport.cs`, `MainWindow.Gizmo.cs`, `MainWindow.Assets.cs`, `MainWindow.SavedScenes.cs`), alongside the existing feature partials (`Menus`, `PostProcessing`, `RenderDoc`, `Playtest`, `SceneSwitch`, `Marquee`, `Alignment`, `Visibility`, `NamedSelections`, `SelectionHistory`, `SceneEnvironment`, `AssetThumbnails`, `HierarchyNavigation`, `RenderLooks`, `ProjectAssets`).
  - Every `MainWindow*.cs` file and every `Panes/*.cs` file must be **<= 1,500 lines** (verified by an automated test in `Atlantis.Editor.Tests`).
  - Preserve all visual classes, control names, tooltips, keyboard shortcuts, drag-and-drop targets, and existing `Atlantis.Editor.Tests` contracts.

- **R3 — `EditorSession.cs` & `EditorWorker` Domain Decomposition (`Atlantis.Editor`):**
  - Replace the 7,129-line `src/editor_app/Atlantis.Editor/EditorSession.cs` monolith with cohesive files under `src/editor_app/Atlantis.Editor/Session/`:
    - `Session/EditorSessionTypes.cs` (shared public/internal records, `EditorLog`, `RuntimeWorldPreview`, `ReparentSource`),
    - `Session/EditorWorker.cs` (core session lifecycle, worker thread & `Enqueue`, connection state, document open/save/apply/undo/redo, transport pause/step),
    - `Session/EditorWorker.Viewport.cs` (camera, raycast, marquee, gizmo/group gizmo, surface alignment, bookmarks, Bistro reference, visibility),
    - `Session/EditorWorker.Authoring.cs` (structural edits, hierarchy filtering/location, named selections, selection history, inspector/batch edits, post-processing/planar commits, scene switching, statistics),
    - `Session/EditorWorker.Assets.cs` (asset catalog, project scan, asset detail/dependents, texture write operations, import/rebuild jobs, RenderLook, RenderDoc).
  - Preserve `EditorWorker`'s single-thread serialized actor queue and all public/internal method signatures and test reflection touchpoints (`_assetDetailWork`, `_confirmedEditorCamera`, `_document`, `_gizmo`, `_selected`, `Enqueue`).
  - Every `Session/*.cs` file must be **<= 1,600 lines** (verified by the same automated structural test).

- **R4 — Boundaries, Package Policy, and Zero Regression:**
  - `Atlantis.Editor.Model` keeps zero Avalonia or external NuGet dependencies.
  - Zero changes to `Directory.Packages.props`, `allowed_packages.txt`, `packages.lock.json`, C++ modules, or `atlantis.remote/1`.
  - All existing `editor_app` CTest targets pass cleanly (`package policy`, `package policy refuses ...`, `camera convention` [full `Atlantis.Editor.Tests` suite], `headless smoke`, `integration on the default scene`, `integration on bistro`).

### Non-functional

- **Maintainability:** Reduces peak file size in `src/editor_app/Atlantis.Editor/` from **8,720 lines** (`MainWindow.cs`) and **7,129 lines** (`EditorSession.cs`) to **<= 1,500 / <= 1,600 lines**, enforced continuously by automated test.
- **Correctness & Safety:** Eliminates re-entrancy / guard-drift bugs by making `EditorOperationCoordinator` the single owner of exclusive-operation state and disconnect/reopen resets.
- **Performance:** Zero extra allocations on hot viewport pointer/frame paths (`EditorOperationCoordinator` uses a 64-bit bitmask).
- **Portability:** Pure .NET 10 / C# (Windows Editor App scope per [ADR-0125](../adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md)); Android and C++ builds remain completely untouched.

## Proposed Design

### 1. `EditorOperationCoordinator` (`Atlantis.Editor.Model/EditorOperationCoordinator.cs`)

Represent active editor operations as a `[Flags] enum EditorOperation : ulong` (up to 64 distinct operations, zero heap allocation, $O(1)$ bitwise gating):

- **Lifecycle / Session:** `ShuttingDown`, `LeaveInProgress`, `LeaveArmed`, `RecoveryDecision`, `SceneSwitch`, `RenderDocRestart`
- **Modals / Pick Modes:** `RecoveryWindow`, `LeaveDialog`, `MaterialWindow`, `ReferenceWindow`, `StaticGroupReviewWindow`, `RenderDocConfirmWindow`, `Playtest`, `SurfaceAlignment`, `AlignmentConfirm`, `BistroReferenceView`, `MarqueeArmed`
- **Active Gestures / Uncommitted Edits:** `SingleGizmo`, `GroupGizmo`, `AxisScrub`, `HierarchyDrag`, `AssetDrag`, `WorkspaceSplitterDrag`, `InspectorBlurPending`, `SceneFieldEditPending`, `BatchDraft`, `SceneInputFocused`
- **Document-Mutating Async Ops:** `AddMesh`, `CreateObject`, `Duplicate`, `SavePrefab`, `Reparent`, `SiblingMove`, `AssetDrop`, `SaveAs`, `NewScene`, `PostProcessingPending`, `PlanarReflectionPending`, `VisibilityBusy`, `ReferenceBusy`
- **Asset-Pipeline / Diagnostics:** `ImportPending`, `ImportRunning`, `RebuildPending`, `RebuildRunning`, `TextureImportWrite`, `RenderDocCapture`, `SelectionHistoryPending`

`EditorOperationCoordinator` exposes:
- `EditorOperation Active { get; }`
- `bool IsActive(EditorOperation op)` / `bool AnyActive(EditorOperation mask)`
- `void Set(EditorOperation op, bool active)` / `void Clear(EditorOperation mask)`
- `EditorOperationLease? TryBegin(EditorOperation op, EditorOperation blockedBy)`
- `void ClearOnDisconnect()` / `void ClearOnSceneReopen()` (clears the exact set of session-scoped async/gesture bits atomically while preserving window-level lifecycle bits like `ShuttingDown` or `SceneSwitch`)
- Named composite masks & gate methods (`CanOpenSavedSceneHere`, `CanTriggerRenderDocCapture`, `CanResetWorkspace`, `CanStartSurfaceAlignment`, `IsModalOrLeaveActive`, `ActiveSceneEditRefusal`, `BlocksViewportInput`, `BlocksSceneWrites`).

### 2. Avalonia Pane `UserControl`s (`Atlantis.Editor/Panes/*.cs`)

Each pane control builds and owns its own Avalonia layout subtree and exposes strongly-typed references to its interactive controls (or thin action callbacks) so `MainWindow` wires session logic cleanly without holding 250 raw `Button`/`TextBox`/`StackPanel` layout builders inline. Control `Name`s, CSS classes, styles, and `DragDrop.SetAllowDrop` flags remain identical so existing visual and UI tests continue matching the exact visual tree.

### 3. `MainWindow` & `EditorWorker` Domain Files

Split `MainWindow.cs` into `MainWindow.cs` + 7 cohesive domain partials, and split `EditorSession.cs` into `Session/EditorSessionTypes.cs` + 4 cohesive `Session/EditorWorker*.cs` partials. Because `src/editor_app/CMakeLists.txt` discovers `*.cs` recursively via `file(GLOB_RECURSE ... CONFIGURE_DEPENDS)` and `Atlantis.Editor.csproj` uses SDK-style implicit compile includes, adding `Panes/*.cs` and `Session/*.cs` requires zero manual project file lists.

## Architectural Impact

Yes — introduces `EditorOperationCoordinator` as the canonical editor modal/concurrency state contract in `Atlantis.Editor.Model`, defines the `Panes/` `UserControl` decomposition boundary inside `Atlantis.Editor`, and codifies the domain partial structure and file-size governance for `MainWindow` and `EditorWorker`. Recorded in [ADR 0240](../adr/0240-editor-operation-coordinator-and-shell-decomposition.md) (`Proposed`).

## Alternatives Considered

See [ADR 0240](../adr/0240-editor-operation-coordinator-and-shell-decomposition.md#alternatives-considered):
- Adopting a third-party MVVM framework (ReactiveUI / Prism / CommunityToolkit.Mvvm) — rejected as violating [ADR-0127](../adr/0127-editor-application-managed-dependency-policy.md)'s minimal pinned-package policy and adding unnecessary abstraction churn.
- Splitting `EditorWorker` into multiple independent threads/TCP connections — rejected because `atlantis.remote/1` session ordering and document observation depend on one serialized worker queue.
- Rewriting `MainWindow` into pure XAML + ViewModels in one step — rejected as high regression risk against 28+ existing code-behind/reflection UI tests; extracting Avalonia `UserControl` panes + pure `EditorOperationCoordinator` delivers immediate structural clarity with zero UI behavior drift.

## Testing & Verification Plan

- **Headless Model Unit Tests (`tests/Atlantis.Editor.Tests/EditorOperationCoordinatorTests.cs`):**
  - Cover every `EditorOperation` flag, `TryBegin` lease acquisition & idempotent release, mutual-exclusion conflicts, `ClearOnDisconnect()` / `ClearOnSceneReopen()` preservation vs. clearing rules, and every composite gate (`CanOpenSavedSceneHere` including the 5 previously-missed operations, `CanTriggerRenderDocCapture`, `CanResetWorkspace`, `CanStartSurfaceAlignment`, `IsModalOrLeaveActive`, `ActiveSceneEditRefusal`).
- **Automated Structural Guard Test (`tests/Atlantis.Editor.Tests/EditorArchitectureGuardTests.cs`):**
  - Verify `Atlantis.Editor.Model` has zero Avalonia references (`EditorOperationCoordinator` compiles and runs headless).
  - Verify every `MainWindow*.cs` and `Panes/*.cs` file is **<= 1,500 lines**, every `Session/*.cs` file is **<= 1,600 lines**, and legacy `EditorSession.cs` monolith is retired.
- **Full Existing `Atlantis.Editor.Tests` Suite & CTest `editor_app` Targets:**
  - `editor_app: package policy` & `editor_app: package policy refuses unpinned, unlisted and unlocked packages`
  - `editor_app: camera convention` (runs all unit + Avalonia headless/UI tests in `Atlantis.Editor.Tests`, including `VisualRedesignTests`, `HierarchyTests`, `InspectorTests`, `AssetDragDropUiTests`, `SavedSceneTests`, `SceneSwitchTests`, `PostProcessingPanelTests`, `RenderDocCaptureTests`, `MainWindowViewportMarqueeTests`, etc.)
  - `editor_app: headless smoke against atlantis_runtime --listen`
  - `editor_app: integration on the default scene`
  - `editor_app: integration on bistro`

## Risks & Open Questions

- **Reflection Coupling in `Atlantis.Editor.Tests`:** 28+ existing test files inspect private fields/methods on `MainWindow` and `EditorWorker` via reflection. Keeping those exact private field/method seams wired to `_operations` / `Panes/*Control` / `Session/EditorWorker*.cs` guarantees zero false-negative test breakage while still eliminating the monolithic files and duplicated lock logic.
- **Disconnect / Reopen Edge Semantics:** `ClearOnDisconnect()` and `ClearOnSceneReopen()` must preserve window-scoped lifecycle flags (`ShuttingDown`, `SceneSwitch`, `RenderDocRestart`) while clearing session-scoped pending operations. Covered explicitly by unit tests and `SceneSwitchTests` / `RenderDocCaptureTests`.
- **No open design questions remain** beyond joint human approval of Spec 0199, ADR 0240, and Plan 0199 (J1–J5).

## Out of Scope / Future Work

- Property-level incremental Apply (`AuthoringSession::apply` delta hot-updates for light/material/post-processing tweaks without full scene re-cook/reload).
- Gradually migrating existing `Atlantis.Editor.Tests` reflection probes onto explicit `internal` test-seam properties once pane extraction settles.
- Further splitting `InspectorTests.cs` (2,969 lines) into domain test files in a separate test-maintenance cleanup.
