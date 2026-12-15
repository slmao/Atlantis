# ADR 0240: Pure `EditorOperationCoordinator` State Machine and Modular Decomposition of `MainWindow` and `EditorWorker`

- **Status:** Proposed
- **Date:** 2026-12-15
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0199](../specs/0199-editor-operation-coordinator-and-modular-panes.md) (`Draft`)
- **Related ADR(s):**
  - Preserves [ADR-0125](0125-out-of-process-editor-platform-and-uniform-client-interface.md) (`Atlantis Editor App` stays an out-of-process Avalonia client of the C# SDK over `atlantis.remote/1` with no engine internals)
  - Preserves [ADR-0127](0127-editor-application-managed-dependency-policy.md) (zero new NuGet packages; locked restore and allow-list unchanged)
  - Extends [ADR-0137](0137-csharp-model-port-held-by-vectors.md) (places `EditorOperationCoordinator` in the Avalonia-free `Atlantis.Editor.Model` library so concurrency/gating rules are headless unit-testable)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

- On `origin/main` (`f721d37d`), `Atlantis.Editor.Model` cleanly isolates 48 pure C# model files (<= 653 lines each), while the Avalonia shell and worker host have accumulated two severe maintainability bottlenecks:
  1. **Scattered lock booleans and guard drift:** `MainWindow*.cs` tracks 25+ parallel boolean/modal lock fields referenced 211+ times across hand-written conjunctions. `AllowOpenHere()` (26 checks) and `AlignmentContextAllows()` (23 checks) already disagree on which in-flight mutations block them (`_siblingMovePending`, `_alignmentBusy`, `_visibilityBusy`, `_postProcessingPending`, `_planarReflectionPending`, `_renderDocBusy`, `_importRunning`).
  2. **Monolithic host files:** `MainWindow.cs` is **8,720 lines** (13,589 lines across `MainWindow*.cs`) and `EditorSession.cs` is **7,129 lines** (31 types + ~6,800 lines of `EditorWorker`).
- Two constraints govern how we refactor safely:
  - `Atlantis.Editor` must add zero third-party packages ([ADR-0127](0127-editor-application-managed-dependency-policy.md)), and `Atlantis.Editor.Model` must remain strictly Avalonia-free ([ADR-0137](0137-csharp-model-port-held-by-vectors.md)).
  - 28+ existing suites in `Atlantis.Editor.Tests` validate UI layout, control names, and private fields/methods on `MainWindow` and `EditorWorker` via reflection; refactoring must preserve every user workflow and test contract without silently weakening coverage.

## Decision

1. **D1 — Pure Bitmask `EditorOperationCoordinator` in `Atlantis.Editor.Model`.**
   - Define `[Flags] enum EditorOperation : ulong`, `EditorOperationLease`, and `EditorOperationCoordinator` inside `Atlantis.Editor.Model` (zero Avalonia dependency, zero heap allocation on hot paths).
   - Make `EditorOperationCoordinator` the single source of truth for all editor exclusive, modal, gesture, document-mutating, and asset-pipeline operations, including atomic `ClearOnDisconnect()` and `ClearOnSceneReopen()` transitions and named gate predicates (`CanOpenSavedSceneHere`, `CanTriggerRenderDocCapture`, `CanResetWorkspace`, `CanStartSurfaceAlignment`, `IsModalOrLeaveActive`, `ActiveSceneEditRefusal`, `BlocksViewportInput`, `BlocksSceneWrites`).
   - Close existing guard-drift omissions so scene switches, surface alignment, RenderDoc captures, and workspace resets consult the same canonical masks.
   - Keep the 5 reflected lock fields tested by `Atlantis.Editor.Tests` synchronized through `MainWindow`'s single `SetOperation()` helper while removing all other duplicated lock booleans.

2. **D2 — Reusable Avalonia `UserControl` Panes & Domain Partials for `MainWindow`.**
   - Extract 6 self-contained Avalonia `UserControl` view classes under `src/editor_app/Atlantis.Editor/Panes/` (`WorkspaceChromeControl`, `ViewportCommandBarControl`, `HierarchyPaneControl`, `InspectorPaneControl`, `AssetsPaneControl`, `SavedScenesPaneControl`), preserving all control names, CSS classes, tooltips, and drag-drop contracts.
   - Decompose `MainWindow.cs` (8,720 lines) into a thin shell (`MainWindow.cs`) plus 7 domain partials (`DocumentLifecycle`, `Hierarchy`, `Inspector`, `Viewport`, `Gizmo`, `Assets`, `SavedScenes`), capping every `MainWindow*.cs` and `Panes/*.cs` file at **<= 1,500 lines**.

3. **D3 — Domain Decomposition of `EditorSession.cs` While Preserving the Single-Thread `EditorWorker` Actor.**
   - Retire the 7,129-line `EditorSession.cs` monolith in favor of `src/editor_app/Atlantis.Editor/Session/` containing `EditorSessionTypes.cs` plus 4 domain-scoped `EditorWorker` partials (`EditorWorker.cs`, `EditorWorker.Viewport.cs`, `EditorWorker.Authoring.cs`, `EditorWorker.Assets.cs`), capping every `Session/*.cs` file at **<= 1,600 lines**.
   - Retain `EditorWorker`'s single serialized worker thread and `Enqueue` actor contract — zero protocol or threading-model changes.

4. **D4 — Automated Structural Guard & Strict Managed-Only Scope.**
   - Enforce the `<= 1,500` (`MainWindow*.cs` / `Panes/*.cs`) and `<= 1,600` (`Session/*.cs`) file-size bounds and Avalonia-free `Atlantis.Editor.Model` boundary via automated unit tests in `Atlantis.Editor.Tests`.
   - Keep C++ modules, `atlantis.remote/1`, C# SDK, and NuGet packages completely untouched; defer property-level incremental Apply to a separate C++ + protocol Spec/ADR.

## Consequences

### Positive

- Eliminates 20+ redundant boolean lock fields and fixes concrete re-entrancy/guard-drift gaps between `AllowOpenHere()`, `AlignmentContextAllows()`, `CanResetWorkspace()`, and `CanTriggerRenderDocCapture()`.
- Makes all editor concurrency/modal gating rules directly unit-testable in milliseconds without launching Avalonia or `atlantis_runtime`.
- Cuts maximum file size in `Atlantis.Editor` by >80% (`8,720 → <= 1,500` lines; `7,129 → <= 1,600` lines), dramatically lowering review cost and merge conflicts for future editor features.
- Zero protocol risk, zero package-policy risk, and zero regression across all existing editor UI and GPU integration tests.

### Negative / Trade-offs

- Keeping thin private-field mirrors for the 5 reflection-inspected lock flags in `MainWindow` retains minimal transitional glue until a future test-seam cleanup migrates those tests off reflection.
- `MainWindow` remains a partial-class shell coordinating 6 pane `UserControl`s rather than a full MVVM/DataBinding rewrite, trading theoretical framework purity for zero-package simplicity and zero behavioral drift.

## Alternatives Considered

1. **Adopt an MVVM / Reactive framework (ReactiveUI or CommunityToolkit.Mvvm):** Rejected. Violates [ADR-0127](0127-editor-application-managed-dependency-policy.md)'s strict minimal-package policy and would require rewriting 28+ UI tests without solving the underlying mutual-exclusion state-machine problem any better than a pure `EditorOperationCoordinator`.
2. **Split `EditorWorker` into separate multi-threaded services with independent connections:** Rejected. `atlantis.remote/1` document tokens, apply receipts, and selection/gizmo ordering rely on a single serialized command/observation stream; splitting by domain files over the existing single actor queue delivers clean code organization with zero race-condition risk.
3. **Leave lock booleans untouched and only split files mechanically:** Rejected. Mechanical file splitting alone would scatter the 211+ lock boolean references across even more files without fixing the existing guard-drift omissions (`AllowOpenHere()`, `AlignmentContextAllows()`) or making gating rules unit-testable.
