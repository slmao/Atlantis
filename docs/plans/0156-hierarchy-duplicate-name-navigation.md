# Plan 0156 — Hierarchy Duplicate Name Navigation

- **Spec:** [Spec 0156](../specs/0156-hierarchy-duplicate-name-navigation.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** [Spec and Plan 0156 and J1–J4 approved at `178f6eb3`](https://github.com/slmao/Atlantis/pull/475#issuecomment-7244127417), authorizing S2–S4. The maintainer merged the design as `c5c0bad5`.

## Objective

Make duplicate name results distinguishable, then demonstrate that Reveal in tree, the Inspector path and the existing viewport highlight and focus all address the same live node.

## Milestones and dependencies

1. **S1 — Joint review.** Review J1–J4 and the UI, identity and evidence boundaries in Spec 0156. The maintainer merges the approved design before code changes.
2. **S2 — Paths and presentation.** Extend the local Hierarchy projection with duplicate context and reuse the accepted parent links in single-selection Inspector. Verify compact path presentation, keyboard access, and draft-safe updates. Keep the existing name, component, light and hidden-selection rules.
3. **S3 — Reveal and focus.** Wire the row action to Worker revalidation before publishing a single selection. Reuse the filter-clear and scroll path, Inspector and overlay publication, and existing viewport focus. Verify that stale intent is rejected across Worker processing, UI consumption, deferred scrolling and camera framing.
4. **S4 — Verify and deliver.** Run affected checks on the final candidate, capture the four native Bistro comparisons and report any remaining limitations. Submit a reviewable implementation PR for maintainer review and merge.

## Files and modules expected

| Path | Scope |
| --- | --- |
| `src/editor_app/Atlantis.Editor.Model/HierarchyFilter.cs` | Duplicate direct-match context and path/identity projection using existing row data. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, `src/editor_app/Atlantis.Editor/MainWindow.HierarchyNavigation.cs`, `src/editor_app/Atlantis.Editor/EditorVisuals.cs` | Existing row and Inspector presentation, reveal invocation and focus. Use the partial file or shared visual helpers only as needed. |
| `src/editor_app/Atlantis.Editor/EditorSession.cs` | Existing Worker observations, row-lifetime verification and focus submission checks for the reveal flow. |
| `src/editor_app/tests/Atlantis.Editor.Tests/HierarchyFilterTests.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/MainWindowHierarchyNavigationTests.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs` | Targeted model, worker and native fixture coverage and test registration. |
| `docs/specs/0156-hierarchy-duplicate-name-navigation.md`, `docs/plans/0156-hierarchy-duplicate-name-navigation.md`, `docs/specs/README.md`, `docs/images/0156-hierarchy-duplicate-name-navigation/` | Approval record, navigation and final native evidence. |

## Joint decisions

| Decision | Recommendation |
| --- | --- |
| J1 — Identity and presentation | Keep names and tree order. Expose parent context for duplicate direct name matches and copyable full path/GUID for the single selected node. |
| J2 — Interaction | Use a deliberate per-result Reveal in tree action to select and reveal one node in the full tree. Reuse Focus selection as a separate action, with the ordinary overlay and camera. |
| J3 — Stale results and boundary | Use existing GUID, incarnation, parent context and observed session/document identity. Refuse stale or unverified results without replacing the current selection or drafts. Approve the local Editor scope with no new ADR or shared API. |
| J4 — Verification and authorization | Approve the two Bistro targets, four real Windows captures and applicable checks below. One joint approval and design merge authorize S2–S4, ordinary in-scope fixes, verification and a reviewable implementation PR. |

## Verification checklist

- [ ] **Path and filtering (R1, R4).** Cover duplicate direct matches under different parents, identical rendered paths, root and unnamed ancestors, long paths, and rename/reparent refresh. Verify original names, order, matching/context counts, the unfiltered list and the full selection when the filter changes. Check compact paths and keyboard access to exact details. No extra query traffic when typing.
- [ ] **Selection, focus and race regressions (R2, R3).** Verify each successful reveal clears the filters, scrolls to the exact row, and sends exactly that GUID through the existing Inspector/overlay path. Only explicit Focus selection changes the Editor camera. Cover no Runtime bounds, an unverified active projection, draft/gesture refusal, newer selection/search/document or reveal, changed ancestors and same-GUID recreation observed by the Worker before a late result is consumed. Confirm obsolete scroll/focus work cannot affect a replacement row. Refused actions preserve current selection and filter, do not submit drafts and send no camera command. Check ordinary multiselect, Locate selection, Undo/Redo and Apply behavior are preserved.
- [ ] **Windows 100% Bistro comparisons (R1–R3).** Use the existing imported Bistro asset fixture with an attached embedded Runtime at standard **1400 × 860** and compact **1060 × 700** logical client sizes. Independently verify the fixture identities below from the generated scene or shared authoring readback before testing. Enter the same `subset_0` search for each target. Use the visible parent path rather than list position to reveal each result and explicitly invoke Focus selection. Repeat in each size, exercising pointer and keyboard across the runs. Capture four native PNGs, one per target and size, with the ordinary selected row, Inspector parent path and visible viewport highlight in one frame. Keep the initial camera, pane widths and filters comparable for the two targets within each size. Record the rendered result path, full GUID, actual client size and DPI, Worker selection/overlay target and the GUID whose bounds drove the focus. Keep a search-state capture or native readback for each size that shows how the path distinguishes the results before reveal. Verify the active scene camera, document revision, history and Apply receipt are unchanged.
- [ ] **Applicable gates.** Build the affected managed Release targets, run the complete Editor model suite and affected UI checks, verify links and whitespace, and run performance applicability on the final diff. Keep Khronos validation enabled during the embedded Windows acceptance. Reuse existing native image/Runtime results only if inputs are unchanged. Follow the repository's established gate policy and report exact revisions, configuration and any evidence gaps.

### Bistro target identities

Both leaves are named `subset_0` under `RootNode / Level / Awnings_Building_01`. The expected identity comes from the generated Bistro source, independent of list order and visual appearance.

| Remaining parent path | Leaf GUID |
| --- | --- |
| `paris_bistroawning_2 / Paris_BistroAwning_02_Fabric_mesh` | `3fe35ed7-7733-8bdf-8475-c9c83397143f` |
| `paris_bistroawning_5 / Paris_BistroAwning_05_Fabric_mesh` | `3fe35ed5-6a33-8bdf-8475-c9c8339611d9` |

## Rollback and definition of done

Revert the managed presentation and guarded reveal together to restore the existing Hierarchy flow. The PR includes the four original native captures, identity checks and applicable gate results. Use the [Definition of Done](../process/definition-of-done.md) for maintainer review and merge.
