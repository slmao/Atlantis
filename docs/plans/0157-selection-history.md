# Plan 0157 — Selection History Back and Forward

- **Spec:** [Spec 0157](../specs/0157-selection-history.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** [Spec and Plan 0157 and J1–J4 approved at `f3ed170e`](https://github.com/slmao/Atlantis/pull/477#issuecomment-7257198749), authorizing S2–S4. The maintainer merged the design as `225b49cb`.

## Objective

Restore an exact previously selected single node through Back or Forward. Verify that the ordinary selection and its parent path are restored while the current viewport camera and editing state keep their values.

## Milestones and dependencies

1. **S1 — Joint review.** Review J1–J4 and merge the approved documents before implementation.
2. **S2 — Model and controls.** Add the bounded in-memory history, wire explicit sources and lifetime resets, and add the accessible Hierarchy controls. Exercise cursor and forward-branch behavior in the UI-free model.
3. **S3 — Validated navigation.** Reuse 0156 Worker observations and row-incarnation verification to resolve the requested direction. Guard pending picks, newer intent, drafts and deferred scroll. Publish the verified selection through the existing UI and overlay path.
4. **S4 — Verify and deliver.** Collect real Windows Bistro comparisons and complete affected checks on the final candidate. Submit a reviewable implementation PR for visual review and maintainer merge.

## Files and modules expected

| Path | Scope |
| --- | --- |
| `src/editor_app/Atlantis.Editor.Model/SelectionHistory.cs` | Bounded history, entry identity and cursor traversal. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, `src/editor_app/Atlantis.Editor/MainWindow.SelectionHistory.cs`, `src/editor_app/Atlantis.Editor/MainWindow.HierarchyNavigation.cs` | Controls, explicit sources, lifetime invalidation, existing draft and reveal behavior. |
| `src/editor_app/Atlantis.Editor/EditorSession.cs` | Worker observations, occurrence verification and late-result checks. |
| `src/editor_app/tests/Atlantis.Editor.Tests/SelectionHistoryTests.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/MainWindowSelectionHistoryTests.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs` | Model and native/Worker regressions and registration. |
| `docs/specs/0157-selection-history.md`, `docs/plans/0157-selection-history.md`, `docs/specs/README.md`, `docs/images/0157-selection-history/` | Approval, navigation and original native evidence. |

## Joint decisions

| Decision | Recommendation |
| --- | --- |
| J1 — Scope and cursor | Keep 64 explicit single-node visits per Editor document. A new visit branches after Back. Empty, multi-node and automatic selections create no entries. |
| J2 — Controls and view | Place Back and Forward in Hierarchy. Reuse reveal, Inspector and overlay publication. Clear filters only for a hidden target and keep the current camera. |
| J3 — Identity and refusal | Use GUID, incarnation, Worker observation and draft guards. Follow a live node through path changes. Skip confirmed retired entries, preserve state if verification is incomplete, and clear on confirmed reopen or session loss. No new ADR. |
| J4 — Verification and authorization | Approve the Windows and targeted checks below. One approval and maintainer merge authorize S2–S4, in-scope fixes, verification and a reviewable implementation PR. |

## Verification checklist

- [ ] **History model (R1, R4).** Verify round trip, end boundaries, contiguous deduplication, repeat visits, the 64-entry limit and branching after Back. Cover empty, multi-node and programmatic selections, a cursor on a retired entry, skipping in both directions, and document resets. Save, Apply and canceled reopen preserve the history.
- [ ] **Worker and UI races (R2, R3).** Cover deletion and same-GUID replacement before UI refresh, live rename and reparent, and incomplete observations. Exercise pending navigation superseded by a newer selection or confirmed reopen, older viewport pick replies during navigation, and stale deferred scroll. Verify draft protection from pointer and keyboard, including a draft begun during validation. Refusal produces zero mutation, Apply, camera requests and cursor movement. Verify clearing filters only for a hidden destination and check existing selection and 0156 reveal.
- [ ] **Windows 100% Bistro round trip (R1–R3).** Use the [02 and 05 awning `subset_0` records and GUIDs from Plan 0156](0156-hierarchy-duplicate-name-navigation.md#bistro-target-identities). Use **1400 × 860** and **1060 × 700** logical client sizes. In each size choose one target through an ordinary Hierarchy action and the other via a native viewport click. Record the accepted pick GUID and click position. Exercise pointer and keyboard across the two profiles. Keep four original native PNGs showing the Back and Forward destinations for each size, with the selected row, Inspector parent path/GUID and viewport highlight. Compare camera pose, lens and viewport size before and after the round trip and verify the active scene camera, document revision, Undo/Redo and Apply receipt.
- [ ] **Windows boundary cases (R1–R4).** After Back, choose a third node and verify Forward is unavailable. In a disposable session, delete a node whose entry lies between two live targets and confirm the requested direction skips it. Keep the two reference awnings intact. Attempt navigation with an unsubmitted Position draft and check that text, selection and cursor are retained. Verify confirmed reopen clears history.
- [ ] **Applicable gates.** Build the affected managed Release projects, run the full Editor model suite and affected 0156 and native UI checks. Keep Khronos validation enabled during embedded Windows acceptance. Verify doc links and whitespace. Run performance applicability on the final diff and follow the established protocol for a match. Reuse previous native Runtime/image evidence when inputs are unchanged.

## Rollback and definition of done

Revert the managed history and command wiring together to restore existing selection behavior. The implementation PR includes native captures and applicable gate verdicts. Use the [Definition of Done](../process/definition-of-done.md) for maintainer review and merge.
