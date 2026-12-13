# Plan 0190 — Windows Editor Scene Rendering & Post Processing Settings Panel

- **Spec:** [Spec 0190](../specs/0190-editor-rendering-and-post-processing-panel.md)
- **Status:** Approved (Design [PR #548](https://github.com/slmao/Atlantis/pull/548) merged as `1a15e09e`)
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Joint Human Review:** Approved (J1–J5, Design [PR #548](https://github.com/slmao/Atlantis/pull/548) merged as `1a15e09e`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Spec 0190 R1–R5 in the managed Windows Editor App (`src/editor_app/`) and update `docs/editor/index.html`, upgrading the Post Processing panel into a complete **Scene Rendering & Post Processing** panel covering SSAO, SSGI, TAA, Far Depth of Field, Exposure, Shadow Grading, Height Fog (with inline RGB picker), Bloom, 3D Look LUT, launch Render Path indicator, Scene Environment shortcut, and Planar Reflection surface locator/toggle.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0190 and Plan 0190 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer merges the design PR.
2. **M1 — UI-Free Model Expansion & Unit Tests (R1).**
   - Extend `PostProcessingPanel.cs` with all 21 Camera rendering/post-processing schema leaves across 7 ordered groups (`Rendering Effects`, `Depth of Field`, `Exposure`, `Shadow Grading`, `Fog`, `Bloom`, `Color Grading (3D LUT)`), `GroupOrder`, `IsSwitchField`, `DisplayLabel`, `PlanarReflectionSummary`, single-batch `FindActivePlanarReflection`, and optional-field support in `PostProcessingDraft.CanSubmit`.
   - Extend `PostProcessingChecks` in `PostProcessingPanelTests.cs` to cover the 7 groups, 5 switches, optional LUT draft submission, and `FindActivePlanarReflection` while keeping the 8 original Spec 0144 path group counts and lens exclusions verified.
3. **M2 — Worker Planar Reflection Scan, Optional LUT Commit & Guarded Reflection Toggle (R1, R3 worker bridge).**
   - Update `ReadPostProcessing` in `EditorSession.cs` to attach `PlanarReflectionSummary` via `PostProcessingPanel.FindActivePlanarReflection`.
   - Allow optional `PropertyValue.Absent` before/after values in `CommitPostProcessing` so setting/clearing `Camera.lookLutAsset` records accurate Undo/Redo transitions.
   - Add guarded `CommitPlanarReflection(PostProcessingView view, EntityGuid targetNode, bool enable, Action<BatchReplayResult> completed)` reusing `SettlePropertyBatch` + `RequireDocumentRevision` + `EditTransaction` + `ApplyVerifiedEdit`, refreshing `_postProcessingView` on completion.
4. **M3 — Rendering & Post Processing UI Upgrade, Menu Entry & Live UI Harness (R2, R3, R4).**
   - Update `MainWindow.PostProcessing.cs` to render:
     - Top **Scene Rendering** overview card (read-only `Forward` / `Deferred` render path badge, `Scene Environment…` button, and Planar Reflection status with `Select & Focus` / `Turn Off` / `Enable on Selected`).
     - Cards ordered by `PostProcessingPanel.GroupOrder` with active-state status pills (`N/3 On`, `On`/`Off`).
     - One-click `Off`/`On` switches for SSAO, SSGI, TAA, Depth of Field, and Shadow Grading routed through guarded `CommitPostProcessing` (respecting active-draft and read-only guards).
     - Inline sRGB color swatch + native RGB/Hex picker Flyout beside `Camera.fog.color` (reusing Spec 0188 `InspectorColor` and `CloseWorkspaceMenus()`/`MenuOpen`).
     - `Choose…` (`.cube` catalog LUT chooser) and `Clear` controls for `Camera.lookLutAsset`.
   - Add **`Scene → Rendering & Post Processing`** in `MainWindow.Menus.cs` and update `_postProcessingMode` tooltip while preserving `AutomationProperties.Name == "Post Processing"` when closed.
   - Update `RunPostProcessingRace` expected field count in `PostProcessingPanelTests.cs` and add native Windows UI harness `--rendering-panel-0190-ui`.
5. **M4 — Verification, Manual Update & Implementation PR (R5).**
   - Run full 6-test `editor_app` CTest suite under fatal Vulkan Validation Layers.
   - Run `--post-processing-race`, `--post-processing-legacy`, `--rendering-panel-0190-ui` (on `integrated_showcase_demo` and `bistro`), and `--menu-ui`.
   - Update `docs/editor/index.html` (`#tour`, `#look`, and footer baseline).
   - Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}` and `git diff --check` is clean, then open the implementation PR for human review and merge.

## Joint Review Decisions

| Item | Recommendation |
|---|---|
| **J1 — Panel placement & discoverability** | Upgrade the existing Inspector-pane `Post Processing` panel into **Rendering & Post Processing** and add **`Scene → Rendering & Post Processing`** in the main menu (no 4th right-pane tab, keeping `WorkspaceLayout` and `VisualRedesignTests`'s `"Post Processing"` button name intact). |
| **J2 — Complete 21-field Camera coverage & card order** | Classify all 21 active-camera rendering/post-processing schema leaves into 7 ordered cards (`Rendering Effects`, `Depth of Field`, `Exposure`, `Shadow Grading`, `Fog`, `Bloom`, `Color Grading (3D LUT)`), keeping lens fields (`fovYRadians`, `nearZ`, `farZ`) excluded and omitting fields absent from older Runtime schemas. |
| **J3 — One-click switches, Fog swatch & LUT picker** | Render the 5 `Off`/`On` switches (`SSAO`, `SSGI`, `TAA`, `Depth of Field`, `Shadow Grading`) as immediate guarded toggles, add the Spec 0188 inline RGB swatch/picker beside `Camera.fog.color`, and add `Choose…` / `Clear` for optional `Camera.lookLutAsset` — all committing through Spec 0144's revision-guarded `CommitPostProcessing` + 1-step Undo/Redo while preserving existing text-draft & stale-input guards. |
| **J4 — Scene Rendering context card (Render Path, Environment, Planar Reflection)** | Show read-only launch Render Path (`Forward` / `Deferred`, noting reflections use IBL + single-pane Planar Reflection and SSR is not implemented), a direct `Scene Environment…` button, and a single-batch-scanned **Planar Reflection** locator (`Select & Focus`, `Turn Off`, or `Enable on Selected`). |
| **J5 — Verification & authorization** | Approve the Verification Checklist below (including updating `PostProcessingPanelTests.cs` for the expanded field count and running `--post-processing-race` + `--post-processing-legacy` + `--rendering-panel-0190-ui`) and authorize M1–M4 implementation through a review-ready PR after design merge. |

## Files / Modules Touched (expected)

| Files | Scope |
|---|---|
| `src/editor_app/Atlantis.Editor.Model/PostProcessingPanel.cs` | Expand `GroupOf` to all 21 Camera rendering/post-processing paths, add `GroupOrder`, `IsSwitchField`, `DisplayLabel`, `PlanarReflectionSummary`, batched `FindActivePlanarReflection`, and optional-field `CanSubmit`. |
| `src/editor_app/Atlantis.Editor/EditorSession.cs` | Populate `PlanarReflection` in `ReadPostProcessing`, support optional `PropertyValue.Absent` in `CommitPostProcessing`, and add guarded `CommitPlanarReflection`. |
| `src/editor_app/Atlantis.Editor/MainWindow.PostProcessing.cs`, `MainWindow.Menus.cs` | Top **Scene Rendering** overview card, 7 ordered cards with status pills, one-click `Off`/`On` switches, inline Fog color swatch/picker, 3D Look LUT `Choose…`/`Clear`, and **`Scene → Rendering & Post Processing`** menu item. |
| `src/editor_app/tests/Atlantis.Editor.Tests/PostProcessingPanelTests.cs`, `Program.cs` | Extended M1 `PostProcessingChecks`, updated `--post-processing-race` field count, and new native UI harness `--rendering-panel-0190-ui`. |
| `docs/editor/index.html` | M4 manual updates for Rendering & Post Processing panel, SSAO/SSGI/TAA/DoF/Shadow Grading toggles, Fog color picker, 3D LUT, and Planar Reflection locator. |
| `docs/specs/0190-editor-rendering-and-post-processing-panel.md`, `docs/plans/0190-editor-rendering-and-post-processing-panel.md`, `docs/specs/README.md` | Design under review (plus updating 0189's merged PR #547 note in `docs/specs/README.md`). |

## Sequencing & Dependencies

- Spec 0188 (PR #545, providing `InspectorColor`) and Spec 0189 (PR #547) are already merged on `main` (`17b4272e`).
- M1 lands first so field classification, ordering, switch detection, optional-draft eligibility, and batched `FindActivePlanarReflection` are verified in GPU-free unit tests before touching worker or UI code.
- M2 (worker Planar Reflection scan + guarded commits) precedes M3 (UI cards, switches, swatch, LUT chooser, menu, and live UI verification).
- M4 runs after M1–M3 stabilize. Zero native C++ or protocol changes required.

## Verification Checklist

- [ ] **Unit tests (`ctest --test-dir build-editor -C Debug -L editor_app -LE gpu --output-on-failure`):**
  - `PostProcessingChecks` verifies all 21 paths across 7 ordered groups, original 8-path `[1, 5, 2]` group counts, lens exclusion, 5 `Off`/`On` switches, optional `Camera.lookLutAsset` `CanSubmit`, and `FindActivePlanarReflection`.
  - `editor_app: package policy` and `editor_app: camera convention` remain green.
- [ ] **Headless & live GPU integration tests (`ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`):**
  - All 6 tests (`package policy`, `package policy refuses ...`, `camera convention`, `headless smoke`, `integration on the default scene`, `integration on bistro`) pass.
- [ ] **Post Processing race & legacy harnesses (`--post-processing-race` and `--post-processing-legacy`):**
  - Both pass 100%, verifying camera-switch stale-draft isolation, host document-revision guard, legacy read-only gating, and inactive-camera Undo/Redo.
- [ ] **Native Windows UI verification (`--rendering-panel-0190-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui`):**
  - `Scene → Rendering & Post Processing` opens the panel; Scene Rendering overview displays Render Path, `Scene Environment…`, and Planar Reflection status.
  - One-click **SSAO**, **SSGI**, **TAA**, **Depth of Field**, and **Shadow Grading** switches commit in 1 Undoable step each, update active status pills, respect uncommitted text drafts, and revert cleanly on `Ctrl+Z`.
  - `Camera.fog.color` inline swatch opens RGB/Hex picker and commits 1 Undoable edit on `Apply`.
  - Planar Reflection `Enable on Selected` / `Select & Focus` / `Turn Off` commit cleanly and undo in 1 step.
  - `--menu-ui` passes for standard (`1400×860`, 78 DIP top rows) and compact (`1060×700`) layouts.
- [ ] **Image regression tests:** N/A (no rendering/shader changes).
- [ ] **Vulkan Validation Layers clean:** Fatal VVL clean across all `editor_app` GPU runs and native Windows UI checks.
- [ ] **Performance gate:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`.
- [ ] **Documentation:** `docs/editor/index.html` updated accurately; `git diff --check` clean.

## Rollback Plan

Revert the implementation PR (including the M4 manual update). No asset, scene format, wire protocol, workspace settings schema, or native Runtime state is altered, so rollback is cleanly reversible with zero migration impact.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond the Verification Checklist above.
