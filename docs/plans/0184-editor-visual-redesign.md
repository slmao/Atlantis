# Plan 0184 — Windows Editor Visual Redesign

- **Spec:** [Spec 0184](../specs/0184-editor-visual-redesign.md)
- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction
- **Joint Human Review:** Approved (J1–J6 and S2–S5 authorized by maintainer on 2026-12-12 after merging [design PR #533](https://github.com/slmao/Atlantis/pull/533) at `03388845`).

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Spec 0184 R1–R8 in the managed Windows Editor App over current main, then verify natively at Windows 100% and 150%, at standard and compact sizes, against the 0155 fixture.

## Milestones / Task Breakdown

1. **S1 — Joint review.** Review the [design study](../images/0184-editor-visual-redesign/README.md) with Spec 0184 and resolve J1–J6 in one decision. Implementation starts from main after the maintainer merges this design.
2. **S2 — Frame and tokens (R1, R6).**
   - Install the R6 palette and shared styles in `EditorVisuals`, keeping their existing names where possible.
   - Extend the main window into its decorations, and build the 36 DIP title row from the existing 0155 menu bar plus the scene label and caption buttons.
   - Assign decoration roles to the drag region and the interactive elements.
   - **Native checkpoint before continuing:** at 96 and 144 DPI, standard, compact and maximized, verify move, resize, snap, the system menu, popup menus over the Runtime child, bare-Alt menu entry, and viewport picking/drop alignment. If Avalonia's decoration support cannot meet R1 without new OS calls, stop R1, record the evidence, and return the smallest decision for review. S3/S4 work on the existing frame may continue.
3. **S3 — Command bars and status (R2, R4, R7).**
   - Rebuild the toolbar: move the existing Apply/Retry control and add its emphasis rule, and add the statistics and layout routes.
   - Replace the gizmo mode/space combo boxes and Snap check box with segmented or toggle presentations bound to the same state.
   - Fold the visibility row and hint texts into the contextual strip, and add the playing frame.
   - Restyle the status bar, moving the connection line to its tooltip and Status details, and wire the failure Retry route to the same command.
4. **S4 — Hierarchy and Inspector (R3, R5).**
   - Hierarchy: header row, search plus Filters flyout and chips, drag-only drop target, and row presentation (name or **Unnamed node**, tinted glyph, guides, tooltip and help text with path, full GUID and kinds), with 0156 search paths intact.
   - Inspector: header tile, Post Processing toggle in the tab row, component cards with "⋯" menus, axis-tagged vector cells with display formatting, stacked references with icon Choose/Clear, and the Add component menu.
   - Verify the functional paths before taking final screenshots.
5. **S5 — Verification, manual and implementation PR.**
   - Run the checklist.
   - Update the Chinese manual's affected text and screenshots in `docs/editor/` to the new layout.
   - Publish the implementation PR with the native captures, the readback JSON, and notes on any accepted limitation. A maintainer merges.

## Joint review decisions

| Item | Recommendation |
| --- | --- |
| J1 — Owner direction (2026-12-12) | Approve the drawn title row (R1), Apply as the last toolbar command with the conditional accent and the retained status-bar Retry route (R2), and name-only Hierarchy rows with GUID and kinds in the tooltip and help text (R3). |
| J2 — Isolation and hints | Approve replacing the permanent visibility row with an Isolate toggle plus the contextual strip that carries **Restore all** and transient hints (R4). |
| J3 — Cards and placement | Approve component "⋯" menus holding Remove, and the Post Processing toggle in the tab row (R5). |
| J4 — Numeric display | Approve showing at most four decimals in vector cells, with the full value in the tooltip and the whole-vector draft (R5). |
| J5 — Palette | Approve the R6 tokens: the filled accent `#2D6FE6` with white text replaces the pale accent with dark text, under the R6 contrast rules. |
| J6 — Verification and authorization | Approve the checklist below, including Snap Layouts disposition if it is unavailable. One decision authorizes S2–S5, in-scope fixes and an implementation PR after the design merge. |

## Files / Modules Touched (expected)

| Files | Scope |
| --- | --- |
| `src/editor_app/Atlantis.Editor/EditorVisuals.cs` | R6 palette, shared styles, segmented/toggle/card/chip/strip styles, axis tag. |
| `src/editor_app/Atlantis.Editor/MainWindow.cs`, `MainWindow.Menus.cs` | Window decoration roles, title row, toolbar and Apply placement, status bar, Hierarchy header/search/rows, Inspector header/cards/vectors/references, viewport bar. |
| `src/editor_app/Atlantis.Editor/MainWindow.Visibility.cs`, `MainWindow.Marquee.cs`, `MainWindow.Playtest.cs`, `MainWindow.PostProcessing.cs`, `MainWindow.HierarchyNavigation.cs` | Isolate toggle and strip, marquee hint, game-view hint and frame, Post Processing toggle placement, search-result row presentation. |
| `src/editor_app/Atlantis.Editor/ViewportHost.cs`, `ViewportWindow.cs` | Only if the extended client area or the playing frame requires child placement adjustments. Same ownership. |
| `src/editor_app/Atlantis.Editor.Model/` (one row-presentation helper, e.g. beside `SceneMarkers.cs`) | Name, **Unnamed node** and tooltip/help text for Hierarchy rows, plus vector display formatting. UI-free; `DocumentTree.Label` unchanged. |
| `src/editor_app/tests/Atlantis.Editor.Tests/Program.cs`, `HierarchyTests.cs`, new `VisualRedesignTests.cs` | Row presentation and formatting vectors, command routes and enablement of the moved Apply/toggles, state preservation through reflow. |
| `docs/editor/index.html`, `docs/editor/media/` | S5 manual text and screenshot updates for the changed layout. |
| `docs/specs/0184-editor-visual-redesign.md`, `docs/plans/0184-editor-visual-redesign.md`, `docs/specs/README.md`, `docs/images/0184-editor-visual-redesign/` | Design under review. The implementation PR adds native evidence to the images directory. |

## Sequencing & Dependencies

- S2 runs first because the extended client area changes the coordinate frame of the hosted viewport; its native checkpoint gates R1 only.
- S3 and S4 depend on the S2 tokens but not on R1, so they may proceed while an R1 decision is pending.
- Manual screenshots (S5) are taken from the final candidate.
- No dependency on any open PR.

## Verification Checklist

- [ ] **R1 frame.** At 96 and 144 DPI, check standard (outer 1,402 × 892 at 100%) and compact (1,062 × 732), plus maximized on the primary and on a secondary monitor where available:
  - drag move, double-click maximize/restore, system menu (Alt+Space and right-click), edge and corner resize, Aero Snap by drag and Win+arrow, Minimize/Maximize/Close, taskbar title and Alt+Tab;
  - the 0155 menu matrix (pointer, bare Alt, arrows, Esc focus restore including a live Position draft, open menu visible over the Runtime child);
  - Snap Layouts flyout: record present, absent or N/A (Windows 10);
  - global rows at most 80 DIP.
- [ ] **R1/R8 viewport alignment.** Click-to-select, Gizmo hit, marquee and asset drop land on the same Runtime pixels as before, at both DPIs, maximized and after a DPI change with a draft active. Record client, drawable and child bounds in the readback JSON.
- [ ] **R2 Apply.** Use a disposable writable scene:
  - Apply enabled and disabled states follow the existing guard in the toolbar;
  - the accent appears only for *needs Apply* and *failed*;
  - a real failed reload shows reason, Retry and Details in the status bar and **Retry Apply** in the toolbar; both routes invoke one retry under one guard;
  - Undo, correction and retry clear the failure.
- [ ] **R3 Hierarchy.** Rows:
  - rows show names only, with **Unnamed node** styling, tinted glyphs and guides;
  - the tooltip and the automation help text contain the full path, the 32-hex GUID and the kinds;
  - duplicate `subset_0` rows are distinguishable through 0156 search paths and Reveal in tree.

  Header, filters and drop target:
  - the selection count is hidden below 220 DIP and present in the accessible text;
  - filter flyout keyboard access works; chip removal clears exactly that filter;
  - the drop target appears only during a compatible drag.

  Regression: Back/Forward, Create, Actions, virtualization, drag/reparent, hidden-selection protection, Locate selection.
- [ ] **R4 viewport bar.** Segmented controls and toggles reflect and change the same state as before, from pointer and keyboard. Check compact More membership and order (0155 R2 plus Box Select). Strip cases:
  - the strip appears and disappears with play, marquee, isolation or hidden state, and feedback;
  - **Restore all** and **Cancel** route to the existing actions;
  - the playing frame does not overlap the child.
- [ ] **R5 Inspector.**
  - Vectors: focus from each axis cell opens the whole-vector draft; paste, validation, Enter, Escape, blur and Tab; one transaction and one Undo; formatting vectors (four decimals, sign, `-0`, tooltip full value).
  - Cards: collapse/expand; Remove from the "⋯" menu under its guard.
  - References: Choose/Clear icons, Reference details copy, raw GUID where allowed, reference drop.
  - Header and actions: Post Processing toggle state and label; Add component menu adds once.
- [ ] **R6 tokens.** Measure the shipped token pairs for the R6 contrast rules. Check that the focus outline is distinct from selection, and that disabled controls look muted.
- [ ] **R7/R8.** Status bar connection tooltip and Status details carry the full connection line; Tasks & Issues and Diagnostics toggles work. Reopen with preferred widths and tab. Check that compact projection, width and DPI reflow neither rewrite preferences nor collapse selection or drafts. Smoke-test Assets and Saved Scenes.
- [ ] **Builds and checks.** Run the managed Editor build and tests (`Atlantis.Editor.Tests`), the editor app package policy check, documentation link and whitespace checks, and gate applicability on the final diff. Reuse native, Vulkan or golden evidence only if product inputs outside `src/editor_app` and `docs/` are unchanged. Record actual scope and results in the implementation PR.
- [ ] **Evidence.** Commit native screenshots without resampling (100% and 150%, standard and compact, closed and menu open, Apply failure) and the readback JSON under `docs/images/0184-editor-visual-redesign/`. Link them from its README.

## Rollback Plan

Revert the Editor App presentation changes, the helper and its tests together. No persisted setting, scene, catalog or protocol migration is involved. Workspace layout preferences remain readable by the prior build.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Plan deltas:

- Human visual review covers the matched sizes, the title-row window behaviors, the Apply failure and retry, and a focused Position draft.
- Native Windows after-evidence is required for implementation review.
