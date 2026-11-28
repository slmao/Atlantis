# Plan 0155 — Windows Editor Menu and Toolbar

- **Spec:** [Spec 0155](../specs/0155-editor-menu-and-toolbar.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** [Spec and Plan 0155, J1–J4 and S2–S4 approved at 68468fb3](https://github.com/slmao/Atlantis/pull/473#issuecomment-7243183163). The maintainer merged the design at `f2c0402b`.

## Objective

Implement the selected Bistro menu and toolbar layout. Demonstrate menu reachability, native viewport overlap and canceled-menu draft preservation in real Windows Editor windows.

## Milestones and dependencies

1. **S1 — Joint review.** Approve the menu map, popup and focus rules, and evidence matrix against the [selected design](../images/0155-editor-menu-and-toolbar/README.md). Implementation starts from current main after joint approval and maintainer merge.
2. **S2 — Native overlap checkpoint.** In the pinned Avalonia Editor, connect a main menu and compact More to the window's popup route. On Windows 100% show both above the running embedded Bistro viewport. Click a visible popup item above the child, use keyboard navigation and Esc from Position, and confirm correct focus, draft retention and no click-through on menu items. Use the ordinary fitted drawable for the overlap proof if fixed-size framing keeps a popup outside the child. Record the intersecting native bounds and evidence before filling out the command map. If it requires a Runtime input, HWND ownership or dependency change, stop dependent implementation and return that decision to joint review.
3. **S3 — Complete command surfaces.** Bind menu actions to the current control state and callbacks, group transport and viewport buttons, and connect keyboard routes and focus retirement to the current draft, document and layout lifetimes. Test approved geometry, guard parity and stale activation.
4. **S4 — Verify and deliver.** Run the focused and existing checks below. Collect native comparison evidence from the final build, list material differences from the study, and submit the implementation PR for maintainer review.

## Expected files

| Path | Scope |
| --- | --- |
| `src/editor_app/Atlantis.Editor/MainWindow.cs` | Main layout, viewport tools, existing command callbacks and focus/blur integration. |
| `src/editor_app/Atlantis.Editor/MainWindow.Menus.cs`, `src/editor_app/Atlantis.Editor/EditorVisuals.cs` | Private menu composition, popup placement and lifecycle, scoped presentation and accessible command labels. |
| `src/editor_app/Atlantis.Editor/BistroReferenceWindow.cs`, `src/editor_app/Atlantis.Editor/ViewBookmarkWindow.cs` | Only if needed to reuse the existing Bistro view or bookmark entry points from a menu. |
| `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/MainWindowMenuTests.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/MainWindowVisualRefinementTests.cs` | Register targeted tests and keep 0154's affected layout/input checks on the current command surfaces. |
| `docs/specs/`, `docs/plans/`, `docs/specs/README.md`, `docs/images/0155-editor-menu-and-toolbar/` | Only the 0155 proposal, navigation row, selected design and verification evidence. |

## Joint decisions

| Decision | Recommendation |
| --- | --- |
| J1 — Placement and scope | Adopt the five menus, left document actions, centered transport and compact More from the selected study. Keep the existing pane layout and unrelated controls. |
| J2 — Command routing | Use the R1/R2 map and existing command guards. Let New scene and Save As reveal and focus the current forms. Leave saved-scene access in its current trust boundary. |
| J3 — Native popup and focus | Use Editor-owned Avalonia platform popups and preserve the live pre-menu field, text and selection on Esc. Make the native overlap checkpoint mandatory. |
| J4 — Evidence and execution | Approve the four native profiles and the focused checks. A single approval authorizes S2–S4, fixes within this scope, verification and a reviewable PR after the maintainer merges the design. |

## Verification checklist

- [ ] **R1/R2 menu and toolbar.** Check menu titles, order, visible primary controls, grouped secondary routes, button baselines, readable labels and centered transport. At matching sizes compare against closed and open studies. Record combined top-row height and every intentional physical or text-layout difference. Verify long labels can be recovered and no command becomes unreachable at the compact size or existing minimum.
- [ ] **R1/R4 command parity.** Verify one invocation per pointer or keyboard activation, including Undo/Redo, Save, a guarded scene action, the scene-file form entries, view choices, the authorized Saved Scenes tab and Reset layout. Verify disabled/checked states and blocked actions during an active draft or disconnected/unauthorized session as applicable. Cover existing shortcuts, text editing precedence and bare Alt without breaking OS key combinations.
- [ ] **R3/R4 actual popup.** At each scale open a main menu with the mouse and with the keyboard. Test arrow navigation, activation, outside dismissal and Esc, including a nested choice. In compact mode show More fully above the hosted viewport while Position remains unobscured. Click a menu row whose screen location intersects the native child and verify it reaches the menu without an unintended pick or Gizmo gesture. Check a normal viewport click after dismissal. Reflow or change Windows scaling while a menu is open and validate equivalent focus recovery.
- [ ] **R4 draft proof.** Use an uncommitted Position vector on a disposable editable equivalent when a write-capable check is needed. For menu open, movement and Esc, compare draft text and caret/selection, selected node, authoring revision, Undo/Redo state and Apply receipt before and after. Verify Esc is consumed by the menu and a later field Esc retains its existing meaning. Include a document refresh/replacement case where the original target is no longer current.
- [ ] **Four native comparisons.** Use real Windows at 96 DPI (100%) and 144 DPI (150%), each at **1,400 × 860** and **1,060 × 700** logical client pixels. Capture each closed/focused state and an open main menu at standard width or More at compact width. Use the same Bistro awning GUID, Terrace pose, Inspector tab and Position focus target documented in [0154's native evidence](../images/0154-editor-bistro-visual-refinement/implementation-windows.json). During menu navigation, record the focus origin and destination alongside the native view. Use the same pane preferences for before/after. Record logical and physical bounds, actual renderable/usable viewport extent and aspect, and confirm the matched 16:9 drawable fits without cropping. Expect the 0154 reference sizes of 768 × 432 and 544 × 306 physical pixels at 96 DPI, scaled to 1,152 × 648 and 816 × 459 at 144 DPI. Preserve the original native PNGs without resampling.
- [ ] **Repository gates.** Build the affected managed project, run the full Editor model suite and affected UI/regression tests, inspect links and whitespace, and run performance applicability on the final diff. Keep Vulkan validation enabled in the embedded acceptance. Reuse prior Runtime/image evidence only where relevant inputs are identical. Record the exact candidate, fixture and results in the implementation PR.

## Rollback and completion

Revert the menu and scoped styling changes together to restore the 0154 surfaces. The implementation PR includes the four native profiles, design comparison, command/focus results and applicable gates. Maintainers perform visual review and final merge. See [Definition of Done](../process/definition-of-done.md).
