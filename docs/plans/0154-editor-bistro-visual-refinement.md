# Plan 0154 — Windows Editor Bistro Visual Refinement

- **Spec:** [Spec 0154](../specs/0154-editor-bistro-visual-refinement.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** [J1–J4 and S2–S4 approved at 4ff88725](https://github.com/slmao/Atlantis/pull/471#issuecomment-7241930942). The maintainer merged the design at `48875da6`.

## Objective

Refine the Windows Editor main-window layout and styling over the existing three-pane workspace, then verify at two native scaling values with matched Bistro comparisons.

## Milestones and dependencies

1. S1 — Review the matched 100% baseline, standard and compact studies, plus Apply-error detail. Resolve J1–J4 as one human decision. Start implementation from current main after the jointly approved design PR is merged by a maintainer.
2. S2 — Apply scoped main-window resources and glyphs. Arrange document, transport and viewport groups. Reflow auxiliary commands by measured available width, using their existing command guards, automation names and shortcuts.
3. S3 — Align Hierarchy rows and preserve selection and virtualization. Refine Inspector heading, component/property alignment, vector focus and reference details. Place Apply failure reason and existing retry together using the settled state. Verify functional paths before collecting final screenshots.
4. S4 — Run the verification checklist and publish an implementation PR with the four native Windows after screenshots, matching before evidence, screenshots of failure/retry and notes on observed changes. A maintainer performs final merge.

## Expected files and modules

| Files | Scope |
|---|---|
| src/editor_app/Atlantis.Editor/MainWindow.cs, EditorVisuals.cs | Main workspace composition, scoped resources, tool grouping, Hierarchy and Inspector appearance, reference details and Apply presentation. |
| src/editor_app/Atlantis.Editor/BistroReferenceWindow.cs | Placement of existing viewport/Bistro commands only, if necessary for overflow. |
| src/editor_app/tests/Atlantis.Editor.Tests/Program.cs, MainWindowVisualRefinementTests.cs | Register and verify responsive groups, existing command routes and state preservation through main-window layout changes. |
| docs/specs/0154-editor-bistro-visual-refinement.md, docs/plans/0154-editor-bistro-visual-refinement.md, docs/specs/README.md, docs/images/0154-editor-bistro-visual-refinement/ | Joint proposal, approved design and visual review navigation. Implementation PR holds actual verification evidence. |

## Joint review decisions

| Item | Recommendation |
|---|---|
| J1 — Toolbar and density | Approve the existing three-pane silhouette, the separated document and centered transport groups, directly accessible core viewport controls, and adaptive auxiliary overflow. |
| J2 — Hierarchy | Approve the fixed glyph grid, indentation and clear selection/focus cues with current search, drop and list behavior. |
| J3 — Inspector and status | Approve equal axis lanes with the existing whole-vector edit, readable reference labels and details/copy, and adjacent Apply reason/retry. |
| J4 — Verification and authorization | Approve real Windows 100% and 150% checks at standard and compact widths. One joint decision authorizes S2–S4, in-scope fixes and an implementation PR after design merge. |

## Verification checklist

- [ ] R1/R5 Windows visual comparison. At 100% use the captured standard and compact client sizes, same selected Bistro awning GUID and Terrace camera. Record physical DPI, client and drawable size, hierarchy scroll/selection, Inspector tab, field focus, and projection. Compare the 100% before and after views at the same sizes. At 150%, verify both logical layouts at real Windows 144 DPI on a display that fits the window. Record native screenshots without resampling and include focus, hover, active and disabled details.
- [ ] R1/R2 Keyboard and compact behavior. Verify every essential control is visible and reachable at the supported minimum, auxiliary commands remain reachable via overflow, transport stays centered, mouse/keyboard routes and guards agree, and menu dismissal restores focus. Verify search, collapse/expand, selected row visibility, hidden selection protection, long text, and existing drag/reparent/order affordances.
- [ ] R3 Field and references. Verify focus from each axis lane, whole-vector paste/validation, Enter and Escape, blur and Tab, a single transaction/Undo, mixed values, and focus after refresh. Test long-name truncation, late catalog labels, Choose/Clear, reference drop, Reference details, full-value copy and raw GUID where allowed.
- [ ] R4 Apply failure. On a disposable writable scene exercise the existing accepted-execution/failed-reload case. Capture full reason with adjacent retry, confirm history and editable document remain usable, then correct and explicitly retry. Verify success, pending, disabled/unknown and connection status follow their existing guards.
- [ ] R5 Layout and viewport. Reopen with preferred widths and chosen tab, exercise tighter dimensions and real DPI switch while a draft or toolbar focus is active, and verify that temporary reflow preserves preferences, selection and draft. Verify click-to-select, Gizmo hit and asset-drop alignment at both DPI values. Smoke-test Assets and Saved Scenes availability.
- [ ] Run affected managed build, Editor model/UI tests, documentation links and whitespace checks. Run gate applicability on the final diff. Reuse applicable native/Vulkan/golden evidence only if product inputs are unchanged. The ordinary embedded Windows acceptance run keeps validation enabled where applicable. Record actual scope and results in the implementation PR.

## Rollback

Revert the scoped main-window layout/resources and verification adjustments together. No persisted setting or scene artifact migration is required.

## Definition of Done

See [Definition of Done](../process/definition-of-done.md). Human visual review covers the matched sizes, keyboard focus and the failure/retry state, with actual Windows after evidence required for implementation review.
