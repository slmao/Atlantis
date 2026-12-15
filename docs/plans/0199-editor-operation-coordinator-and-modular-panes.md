# Plan 0199 — Editor Exclusive-Operation Coordinator and Modular `MainWindow` / `EditorWorker` Decomposition

- **Spec:** [Spec 0199](../specs/0199-editor-operation-coordinator-and-modular-panes.md)
- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-15)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0199](../specs/0199-editor-operation-coordinator-and-modular-panes.md) R1–R4 and [ADR 0240](../adr/0240-editor-operation-coordinator-and-shell-decomposition.md) D1–D4 across four ordered milestones: build and unit-test `EditorOperationCoordinator` in `Atlantis.Editor.Model`; decompose `EditorSession.cs` (7,129 lines) into `Session/` domain files; extract 6 Avalonia pane `UserControl`s under `Panes/` and split `MainWindow.cs` (8,720 lines) into bounded domain partials wired through `EditorOperationCoordinator`; and verify full package-policy, headless, UI, structural-guard, and GPU integration suites.

## Joint Review Decisions (J1–J5)

- **J1 — Pure `EditorOperationCoordinator` in `Atlantis.Editor.Model` (R1, ADR 0240 D1):** Add `[Flags] enum EditorOperation : ulong`, `EditorOperationLease`, and `EditorOperationCoordinator` in `Atlantis.Editor.Model` (zero Avalonia dependency), owning all exclusive/modal/gesture/document/asset operation states, atomic `ClearOnDisconnect()` / `ClearOnSceneReopen()`, and canonical gate queries (`CanOpenSavedSceneHere`, `CanTriggerRenderDocCapture`, `CanResetWorkspace`, `CanStartSurfaceAlignment`, `IsModalOrLeaveActive`, `ActiveSceneEditRefusal`, `BlocksViewportInput`, `BlocksSceneWrites`).
- **J2 — Replace Scattered Lock Conjunctions While Preserving Test Reflection Seams (R1, ADR 0240 D1):** Route all `MainWindow*.cs` lock guards and cleanup transitions through `_operations`; eliminate redundant private lock booleans while keeping the 5 reflection-inspected fields (`_leaveInProgress`, `_recoveryDecision`, `_assetDropPending`, `_referenceBusy`, `_selectionHistoryPending`) mirrored via one `SetOperation()` helper so existing `Atlantis.Editor.Tests` stay 100% green without weakened assertions.
- **J3 — Extract 6 Avalonia Pane `UserControl`s & Split `MainWindow.cs` (R2, ADR 0240 D2):** Create `Panes/{WorkspaceChromeControl,ViewportCommandBarControl,HierarchyPaneControl,InspectorPaneControl,AssetsPaneControl,SavedScenesPaneControl}.cs` and split `MainWindow.cs` into `MainWindow.cs` + 7 domain partials (`DocumentLifecycle`, `Hierarchy`, `Inspector`, `Viewport`, `Gizmo`, `Assets`, `SavedScenes`), capping every `MainWindow*.cs` and `Panes/*.cs` file at **<= 1,500 lines**.
- **J4 — Decompose `EditorSession.cs` Into `Session/` Over the Single `EditorWorker` Actor (R3, ADR 0240 D3):** Replace `EditorSession.cs` with `Session/{EditorSessionTypes,EditorWorker,EditorWorker.Viewport,EditorWorker.Authoring,EditorWorker.Assets}.cs` (every file **<= 1,600 lines**), preserving the single-threaded serialized actor queue and all public/internal APIs.
- **J5 — Automated Structural Guard & Zero C++/Protocol/Package Impact (R4, ADR 0240 D4):** Add `EditorOperationCoordinatorTests.cs` and `EditorArchitectureGuardTests.cs`; verify zero changes outside `src/editor_app/`, zero NuGet changes, and 100% passing CTest `editor_app` targets (policy + headless/UI + smoke + default-scene & Bistro GPU integration).

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.**
   - Review Spec 0199, ADR 0240, and Plan 0199 together and resolve J1–J5 in one decision. Implementation begins from `main` after ADR 0240 is `Accepted` and the design PR is merged.

2. **M1 — `EditorOperationCoordinator` in `Atlantis.Editor.Model` + Headless Unit Tests (R1, R4; ADR 0240 D1).**
   - Create `src/editor_app/Atlantis.Editor.Model/EditorOperationCoordinator.cs` implementing `EditorOperation`, `EditorOperationLease`, and `EditorOperationCoordinator` (including canonical masks, `TryBegin`, `Set`, `Clear`, `ClearOnDisconnect`, `ClearOnSceneReopen`, and all named gate predicates).
   - Create `src/editor_app/tests/Atlantis.Editor.Tests/EditorOperationCoordinatorTests.cs` and wire it into `tests/Atlantis.Editor.Tests/Program.cs` to verify every operation flag, lease lifecycle, guard predicate (including the 5 previously-missed operations in `CanOpenSavedSceneHere`), and disconnect/reopen reset semantics.

3. **M2 — `EditorSession.cs` Decomposition Into `Session/` (R3; ADR 0240 D3).**
   - Split `src/editor_app/Atlantis.Editor/EditorSession.cs` into:
     - `src/editor_app/Atlantis.Editor/Session/EditorSessionTypes.cs`
     - `src/editor_app/Atlantis.Editor/Session/EditorWorker.cs`
     - `src/editor_app/Atlantis.Editor/Session/EditorWorker.Viewport.cs`
     - `src/editor_app/Atlantis.Editor/Session/EditorWorker.Authoring.cs`
     - `src/editor_app/Atlantis.Editor/Session/EditorWorker.Assets.cs`
   - Remove the retired monolithic `src/editor_app/Atlantis.Editor/EditorSession.cs` and verify `dotnet build` + headless `Atlantis.Editor.Tests`.

4. **M3 — Extract 6 Avalonia Pane `UserControl`s, Split `MainWindow.cs`, and Wire `EditorOperationCoordinator` (R1, R2; ADR 0240 D1, D2).**
   - Create the 6 Avalonia `UserControl` panes under `src/editor_app/Atlantis.Editor/Panes/`:
     - `WorkspaceChromeControl.cs`
     - `ViewportCommandBarControl.cs`
     - `HierarchyPaneControl.cs`
     - `InspectorPaneControl.cs`
     - `AssetsPaneControl.cs`
     - `SavedScenesPaneControl.cs`
   - Split `src/editor_app/Atlantis.Editor/MainWindow.cs` into thin `MainWindow.cs` + 7 domain partials:
     - `MainWindow.DocumentLifecycle.cs`
     - `MainWindow.Hierarchy.cs`
     - `MainWindow.Inspector.cs`
     - `MainWindow.Viewport.cs`
     - `MainWindow.Gizmo.cs`
     - `MainWindow.Assets.cs`
     - `MainWindow.SavedScenes.cs`
   - Wire `MainWindow` and all feature partials (`SceneSwitch`, `Alignment`, `RenderDoc`, `Playtest`, `Marquee`, `Visibility`, `PostProcessing`, `SelectionHistory`, `Menus`, etc.) onto `_operations` (`EditorOperationCoordinator`), replacing duplicated multi-boolean guards and disconnect/reopen reset sequences.
   - Verify every `MainWindow*.cs` and `Panes/*.cs` file is **<= 1,500 lines** and every `Session/*.cs` file is **<= 1,600 lines**.

5. **M4 — Structural Guard Tests & Full `editor_app` Verification Matrix (R4; ADR 0240 D4).**
   - Add `src/editor_app/tests/Atlantis.Editor.Tests/EditorArchitectureGuardTests.cs` (wired in `Program.cs`) verifying line-count ceilings, retired `EditorSession.cs`, and Avalonia-free `Atlantis.Editor.Model`.
   - Build `atlantis_editor_model`, `atlantis_editor_app`, and `atlantis_editor_app_tests` cleanly with zero warnings.
   - Run all `editor_app` CTest targets:
     - `editor_app: package policy`
     - `editor_app: package policy refuses unpinned, unlisted and unlocked packages`
     - `editor_app: camera convention` (full `Atlantis.Editor.Tests` unit + Avalonia UI suite)
     - `editor_app: headless smoke against atlantis_runtime --listen`
     - `editor_app: integration on the default scene`
     - `editor_app: integration on bistro`

## Files / Modules Touched (expected)

- **Atlantis.Editor.Model (`src/editor_app/Atlantis.Editor.Model/`):**
  - `EditorOperationCoordinator.cs` (new)
- **Atlantis.Editor (`src/editor_app/Atlantis.Editor/`):**
  - `EditorSession.cs` (removed — replaced by `Session/*.cs`)
  - `Session/EditorSessionTypes.cs` (new)
  - `Session/EditorWorker.cs` (new)
  - `Session/EditorWorker.Viewport.cs` (new)
  - `Session/EditorWorker.Authoring.cs` (new)
  - `Session/EditorWorker.Assets.cs` (new)
  - `Panes/WorkspaceChromeControl.cs` (new)
  - `Panes/ViewportCommandBarControl.cs` (new)
  - `Panes/HierarchyPaneControl.cs` (new)
  - `Panes/InspectorPaneControl.cs` (new)
  - `Panes/AssetsPaneControl.cs` (new)
  - `Panes/SavedScenesPaneControl.cs` (new)
  - `MainWindow.cs` (slimmed shell)
  - `MainWindow.DocumentLifecycle.cs` (new)
  - `MainWindow.Hierarchy.cs` (new)
  - `MainWindow.Inspector.cs` (new)
  - `MainWindow.Viewport.cs` (new)
  - `MainWindow.Gizmo.cs` (new)
  - `MainWindow.Assets.cs` (new)
  - `MainWindow.SavedScenes.cs` (new)
  - Existing feature partials wired to `_operations`: `MainWindow.Alignment.cs`, `MainWindow.Marquee.cs`, `MainWindow.Menus.cs`, `MainWindow.Playtest.cs`, `MainWindow.PostProcessing.cs`, `MainWindow.ProjectAssets.cs`, `MainWindow.RenderDoc.cs`, `MainWindow.SceneSwitch.cs`, `MainWindow.SelectionHistory.cs`, `MainWindow.Visibility.cs`
- **Tests (`src/editor_app/tests/Atlantis.Editor.Tests/`):**
  - `EditorOperationCoordinatorTests.cs` (new)
  - `EditorArchitectureGuardTests.cs` (new)
  - `Program.cs` (register new test suites)

## Sequencing & Dependencies

1. **M0** (Joint Review & merge) gates all code changes.
2. **M1** (`EditorOperationCoordinator` + unit tests) lands first so M3 has the tested coordinator contract ready.
3. **M2** (`EditorSession.cs → Session/*.cs`) lands before M3 so `EditorWorker` boundaries are settled and verified independently before decomposing `MainWindow.cs`.
4. **M3** (6 `Panes/*Control` + `MainWindow` split + `_operations` wiring) builds cleanly on M1 and M2.
5. **M4** runs structural guards and the complete `editor_app` test matrix (policy, unit, Avalonia UI, headless smoke, default-scene & Bistro GPU integration).

## Verification Checklist

- [ ] **Model unit tests (R1):** `EditorOperationCoordinatorTests.cs` passes headless (all operation flags, leases, composite gates including newly closed drift gaps, `ClearOnDisconnect`, `ClearOnSceneReopen`).
- [ ] **Structural guard tests (R2, R3, R4):** `EditorArchitectureGuardTests.cs` passes (`MainWindow*.cs` and `Panes/*.cs` <= 1,500 lines; `Session/*.cs` <= 1,600 lines; `EditorSession.cs` absent; `Atlantis.Editor.Model` Avalonia-free).
- [ ] **Package policy tests (R4):** `editor_app: package policy` and negative policy tests pass with zero NuGet changes.
- [ ] **Full Editor UI & model suite (R1–R4):** `editor_app: camera convention` (full `Atlantis.Editor.Tests`) passes 100%.
- [ ] **GPU & Runtime integration tests (R4):** `editor_app: headless smoke against atlantis_runtime --listen`, `editor_app: integration on the default scene`, and `editor_app: integration on bistro` all pass cleanly under Fatal VVL.
- [ ] **C++ / Performance gate:** N/A (strictly managed `src/editor_app/` refactoring; `atlantis_runtime --gate --applies` does not select managed-only editor changes).

## Rollback Plan

Revert the single implementation PR. Because no C++ code, wire protocol, asset schema, or NuGet lockfile is changed, a single git revert cleanly restores the prior `MainWindow.cs` and `EditorSession.cs` layout with zero migration cost.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Deltas specific to this plan: C++ rebuild and Bistro `--gate` are N/A because all changes are strictly inside managed `src/editor_app/`; all `editor_app` CTest targets (including the two GPU runtime integration suites) are mandatory.
