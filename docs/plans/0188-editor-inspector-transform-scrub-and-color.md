# Plan 0188 — Windows Editor Inspector Transform Actions, Axis Drag-Scrubbing, and Color Swatch Picker

- **Spec:** [Spec 0188](../specs/0188-editor-inspector-transform-scrub-and-color.md)
- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-13)
- **Joint Human Review:** Approved (J1–J5 and M1–M4 authorized by maintainer on 2026-12-13 after merging [design PR #544](https://github.com/slmao/Atlantis/pull/544) at `080132eb`).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Spec 0188 R1–R4 in the managed Windows Editor App (`src/editor_app/`) and update `docs/editor/index.html`, adding the Transform card `⋯` menu (Reset / Copy / Paste in single Undo steps), `X`/`Y`/`Z` axis tag drag-scrubbing with live Runtime World preview, and inline RGB color swatch pickers for `Light.color` and `Camera.fog.color`.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0188 and Plan 0188 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer merges the design PR.
2. **M1 — UI-Free Models & Unit Tests (R1, R2, R3 model core).**
   - Extend `Inspector.cs` with `CommitTransform(LocalTransform target, string label)` emitting a single `EditPlan` containing only the changed `Transform` `SetProperty` writes (refusing `"unchanged"` / non-finite / read-only).
   - Add `TransformEditing.cs` in `Atlantis.Editor.Model` containing `TransformAxisScrub` (threshold, axis sensitivities, `Shift` 0.1× fine, `Ctrl` snap, scale safety, cancel) and `InspectorColor` (`IsColorField`, IEC 61966-2-1 linear ↔ sRGB conversion, `#RRGGBB` formatting/parsing, HDR preview clamping).
   - Add GPU-free unit tests in `Atlantis.Editor.Tests` (`TransformEditingTests.cs` *new*, registered in `Program.cs`) covering `CommitTransform` single-step Undo/Redo, `TransformAxisScrub` math, and `InspectorColor` round-trips.
3. **M2 — Worker Transform Commit & Live Local-Transform Preview (R1, R2 worker bridge).**
   - Extend `EditorSession.cs` (`EditorWorker`) with `CommitTransform(EntityGuid node, LocalTransform target, string label)` (guarded by selection and document lifetime), coalesced `PreviewLocalTransform(EntityGuid node, LocalTransform local)`, and `CancelLocalTransformPreview()` reusing `RuntimeWorldPreview` (`IWorldPreview`) for the node and up to `GizmoDragController.MaxPreviewDescendants` (256) descendants.
4. **M3 — Inspector UI: Transform `⋯` Menu, Axis Tag Scrubbing & Color Swatch Picker (R1, R2, R3 UI wiring).**
   - Add the `⋯` action menu (`Reset Transform`, `Reset Position`, `Reset Rotation`, `Reset Scale`, `Copy Transform`, `Paste Transform`) to the `Transform` card header in `MainWindow.cs`, wired to `_copiedTransform` and `EditorWorker.CommitTransform` / `CommitField`.
   - Wire `X`/`Y`/`Z` axis tag drag-scrubbing in `MainWindow.cs` (`SizeWestEast` cursor, pointer capture, `< 3 px` click fallback to `"Position, X Y Z"` `TextBox`, live preview + axis readout during drag, single `CommitField` on release, clean `Esc`/right-click/capture-loss/deactivation cancel, and `_inspectorDeferred` protection while scrubbing).
   - Add the inline 22×22 RGB color swatch and native `Flyout` picker (`R`/`G`/`B` `[0..1]` sliders, `#RRGGBB` hex input, `Apply`/`Cancel`) for `Light.color` and `Camera.fog.color` in `MainWindow.cs`.
   - Integrate open Inspector flyouts with `CloseWorkspaceMenus()` and `CurrentShortcutContext().MenuOpen`, and active scrub with `ActiveEditGesture` and `EditorShortcutCommand.Cancel`.
   - Add native Windows UI verification harness `--inspector-ergonomics-0188-ui` in `TransformEditingTests.cs`.
5. **M4 — Verification, Manual Update & Implementation PR (R4).**
   - Run full 6-test `editor_app` CTest suite under fatal Vulkan Validation Layers.
   - Run native Windows `--inspector-ergonomics-0188-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui`.
   - Update `docs/editor/index.html` (`#edit`, `#look`, and footer) for R1–R3.
   - Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}` and `git diff --check` is clean, then open the implementation PR for human review and merge.

## Joint Review Decisions

| Item | Recommendation |
|---|---|
| **J1 — Transform `⋯` menu & clipboard** | Add `⋯` menu to the `Transform` card header with `Reset Transform` (single Undo step), `Reset Position`, `Reset Rotation`, `Reset Scale`, `Copy Transform`, and `Paste Transform` (single Undo step) backed by an in-memory Editor window `LocalTransform?` clipboard. |
| **J2 — Axis drag-scrubbing vs existing TextBox** | Attach horizontal drag-scrubbing (`Shift` 0.1× fine, `Ctrl` snap, live `RuntimeWorldPreview`, 1 commit on release, `Esc`/right-click cancel) onto the 16 px `X`/`Y`/`Z` axis tags while keeping plain clicks (< 3 px) focusing the existing `"Position, X Y Z"` `TextBox` for 100% automation compatibility. |
| **J3 — Color swatch & linear/sRGB convention** | Render an inline sRGB-preview swatch (IEC 61966-2-1 transfer from linear RGB, clamped for HDR > 1.0) beside `Light.color` and `Camera.fog.color` opening a native Flyout with linear `[0..1]` `R`/`G`/`B` sliders, `#RRGGBB` sRGB hex input, and explicit `Apply` / `Cancel` (1 Undo step), keeping the raw `TextBox` intact beside it. |
| **J4 — Scrub preview safety** | Reuse `RuntimeWorldPreview` (`WorldMatrix` writes only) during active axis drags and defer Inspector rebuilds via `_inspectorDeferred` while scrubbing so pointer capture and Undo history stay clean. |
| **J5 — Verification & authorization** | Approve the Verification Checklist below and authorize M1–M4 implementation through verification and a review-ready implementation PR after design merge. |

## Files / Modules Touched (expected)

| Files | Scope |
|---|---|
| `src/editor_app/Atlantis.Editor.Model/Inspector.cs` | Add `CommitTransform(LocalTransform target, string label)` emitting one atomic `EditPlan` for changed Transform fields. |
| `src/editor_app/Atlantis.Editor.Model/TransformEditing.cs` *(new)* | Pure `TransformAxisScrub` state machine and `InspectorColor` linear↔sRGB / hex helpers. |
| `src/editor_app/Atlantis.Editor/EditorSession.cs` | Add `CommitTransform`, coalesced `PreviewLocalTransform`, and `CancelLocalTransformPreview` reusing `RuntimeWorldPreview`. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, `MainWindow.Playtest.cs` | Transform `⋯` menu + `_copiedTransform`, `X`/`Y`/`Z` axis tag scrub handlers + cancel lifecycle, inline color swatch + RGB picker Flyout, `MenuOpen` / `ActiveEditGesture` / `_inspectorDeferred` integration, and Playtest scrub cancellation. |
| `src/editor_app/tests/Atlantis.Editor.Tests/TransformEditingTests.cs` *(new)*, `Program.cs` | M1 GPU-free unit tests (`TransformEditingChecks`) and native Windows UI harness `--inspector-ergonomics-0188-ui`. |
| `docs/editor/index.html` | M4 documentation updates for Transform Reset/Copy/Paste, `X`/`Y`/`Z` drag-scrubbing, and Light/Fog RGB color pickers. |
| `docs/specs/0188-editor-inspector-transform-scrub-and-color.md`, `docs/plans/0188-editor-inspector-transform-scrub-and-color.md`, `docs/specs/README.md` | Design under review (plus updating 0187's merged PR #543 note in `docs/specs/README.md`). |

## Sequencing & Dependencies

- Spec 0186 (PR #541) and Spec 0187 (PR #543) are already merged on `main` (`4db75887`).
- M1 lands first so `CommitTransform` Undo/Redo, `TransformAxisScrub` math, and `InspectorColor` conversions are verified in GPU-free unit tests before touching UI or worker code.
- M2 (worker commit + preview) precedes M3 (UI wiring) so axis scrubbing and Transform Reset/Paste immediately exercise real coalesced previews and transactions.
- M4 runs after M1–M3 stabilize. Zero native C++ or protocol changes required.

## Verification Checklist

- [ ] **Unit tests (`ctest --test-dir build-editor -C Debug -L editor_app -LE gpu --output-on-failure`):**
  - `InspectorModel.CommitTransform` emits only changed Transform fields in one transaction, supports single-step Undo/Redo, refuses unchanged/non-finite/read-only cleanly.
  - `TransformAxisScrub` verifies drag threshold (< 3 px click vs ≥ 3 px scrub), Position/Rotation/Scale sensitivities, `Shift` 0.1× precision, `Ctrl` snap rounding, scale safety, and cancel restoration.
  - `InspectorColor` verifies `IsColorField` (`Light.color`, `Camera.fog.color`), linear ↔ sRGB IEC 61966-2-1 round-trips, `#RRGGBB`/`RRGGBB` parsing & invalid refusal, and HDR > 1.0 preview clamping.
  - `editor_app: package policy` and `editor_app: camera convention` remain green.
- [ ] **Headless & live GPU integration tests (`ctest --test-dir build-editor -C Debug -L editor_app --output-on-failure`):**
  - `editor_app: headless smoke against atlantis_runtime --listen` passes.
  - `editor_app: integration on the default scene` and `editor_app: integration on bistro` pass.
- [ ] **Native Windows UI verification (`--inspector-ergonomics-0188-ui` on `integrated_showcase_demo` and `bistro`, plus `--menu-ui`):**
  - Transform `⋯` menu Reset Transform / Reset Position / Reset Rotation / Reset Scale / Copy Transform / Paste Transform work with exact enablement and single-step `Ctrl+Z` / `Ctrl+Y`.
  - `X`/`Y`/`Z` axis tag plain click focuses `"Position, X Y Z"` `TextBox`; dragging ≥ 3 px scrubs live, cancels cleanly on `Escape`, and commits 1 Undoable edit on release (with `Shift` fine and `Ctrl` snap).
  - `Light.color` inline swatch renders beside `TextBox`, opens native RGB picker Flyout, synchronizes sliders and `#RRGGBB` hex, cancels without edit, and commits 1 Undoable edit on `Apply`.
  - `--menu-ui` passes for standard and compact layouts.
- [ ] **Image regression tests:** N/A (no rendering/shader changes).
- [ ] **Vulkan Validation Layers clean:** Fatal VVL clean across all `editor_app` GPU runs and native Windows UI checks.
- [ ] **Performance gate:** Confirm `atlantis_runtime --gate --applies` reports `{"applies":false,"matched":[]}`.
- [ ] **Documentation:** `docs/editor/index.html` updated accurately; `git diff --check` clean.

## Rollback Plan

Revert the implementation PR (including the M4 manual update). No asset, scene format, wire protocol, settings schema, or native Runtime state is altered, so rollback is cleanly reversible with zero migration impact.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond the Verification Checklist above.
