# Spec 0184 — Windows Editor Visual Redesign

- **Status:** Approved
- **Author:** Antigravity, at the maintainer's direction (2026-12-12)
- **Created:** 2026-12-12
- **Related Plan:** [Plan 0184](../plans/0184-editor-visual-redesign.md)
- **Approval:** Maintainer joint approval of J1–J6 and S2–S5 (2026-12-12); [design PR #533](https://github.com/slmao/Atlantis/pull/533) merged to `main` as `03388845`.
- **Related ADR:** None. See Architectural Impact.
- **Design study:** [Editor redesign study and renders](../images/0184-editor-visual-redesign/README.md)
- **Baseline:** `99254053` (main). The current workspace follows [0154](0154-editor-bistro-visual-refinement.md), [0155](0155-editor-menu-and-toolbar.md) and [0156](0156-hierarchy-duplicate-name-navigation.md); native captures are in [0155's images](../images/0155-editor-menu-and-toolbar/README.md).
- **Owner direction (2026-12-12, chat):** adopt the custom title bar, move Apply to the toolbar, and remove the GUID suffix from Hierarchy rows. These are recorded as J1 in Plan 0184 and are still subject to the joint approval.

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Give the managed Windows Editor a calmer and denser look while leaving every workflow intact:

- one drawn title row that holds the menus, in place of the native caption plus a separate menu row;
- a toolbar that ends with Apply;
- Hierarchy rows labelled by node name;
- segmented viewport tools, with hints shown only while they apply;
- Inspector components shown as cards with axis-tagged vector cells;
- a short status bar;
- a refreshed dark palette that meets WCAG AA contrast.

## Motivation

After 0154/0155 the Editor still uses four permanent rows above the viewport (native caption, menu, toolbar, viewport tools). A visibility row is often shown as well. On the reference 1,402 × 892 window that is 109 DIP of global chrome.

- **Hierarchy.** Seven control rows come before the first node. Each row reads `name · d96fb671 · Transform Renderable`, so names truncate at the default width while the GUID fragment and kind text repeat what the glyph and Node details already show.
- **Apply.** The command sits in the lower-right corner next to developer-oriented connection text (`Runtime pid …, port …, child 0x…`).
- **Styling.** Combo boxes, check boxes and filled buttons carry the same visual weight for unlike controls. Disabled buttons look raised, and long transform values wrap.

## Goals and non-goals

- Make the scene and the selected object the visual focus. Shorten the reading path from selection to properties to Apply, and make state (playing, failed, filtered, isolated, unsaved) clear from text or glyph as well as color.
- Retain every command, guard, shortcut, automation name, the authoring and Apply contract, the undo history, drafts, pane preferences, native child viewport ownership, and the menu, popup and focus behavior of 0155.
- Non-goals:
  - new editor capabilities or new actions, apart from the extra routes listed below;
  - changes to the shared client, wire, SDKs, Runtime or rendering;
  - Runtime drawable sizing;
  - settings schema changes;
  - new packages, fonts or redistributed assets;
  - secondary windows (pickers, Render Looks, Material editor) beyond inheriting the palette;
  - light theme or theme switching.

## Requirements

### R1 — Drawn title row

Extend the main window's client area into the title bar with the pinned Avalonia 12.1.4 window-decoration support. Draw one 36 DIP title row containing:

- the Atlantis mark;
- the five 0155 menus;
- a centered scene label from the existing Editor scene context, truncating with the full name accessible, plus an unsaved-change dot that mirrors the existing document state;
- Minimize, Maximize/Restore and Close.

**Window behavior.** The empty title area acts as the drag region. It must support move, double-click maximize/restore, the system menu (Alt+Space and right-click), edge and corner resize, Aero Snap by drag and Win+arrow, and maximize to the monitor work area without clipped content. Interactive elements in the row receive input as ordinary controls. The window `Title` string remains set for the taskbar, Alt+Tab and automation.

**Menus.** The 0155 menus keep their items, routing, state reflection, bare-Alt entry, keyboard navigation, platform popups over the hosted Runtime, and focus restoration (0155 R1, R3, R4). This requirement supersedes only 0155 R1's "Keep the current native caption" clause and the 78 DIP figure in 0155 R2. The two global rows (title row and toolbar) total no more than 80 DIP.

**Hosted viewport.** The Runtime child window, its physical-coordinate conversion, picking and drop alignment stay correct with the extended client area, including when maximized, after a DPI change, and on a secondary monitor.

### R2 — Toolbar and Apply

- **Left:** Save, Undo and Redo.
- **Center:** Play, Pause and Step as one bounded group, centered on the client width, with the existing transport state beside it as a status pill.
- **Right:** Scene statistics and Reset workspace layout as additional routes to their existing commands and guards. Apply comes last.

**Apply.** Apply moves from the status bar to the toolbar. It remains the existing Apply/Retry command, with the same enablement, guard, automation name and click semantics. Its label stays **Apply**, or **Retry Apply** after a failure. It uses the filled accent treatment only while enabled and the existing state is *needs Apply* or *failed*; otherwise it is neutral, and muted when disabled. It shows no count and adds no shortcut.

**Status bar on failure.** It keeps the 0154 R4 presentation: a labeled error, a concise reason, an adjacent **Retry Apply** (a second route to the same command and guard) and **Details** (Status details). Running, paused, playing and disconnected states keep their existing sources.

### R3 — Hierarchy

**Header.** A single header row holds:

- the title;
- the selection count, hidden when the pane is narrower than 220 DIP but kept in the header's accessible text;
- Back and Forward (0157);
- Create (the existing preset menu);
- Actions (the existing actions menu).

**Search and filters.** One search row (0113 name search) ends with a Filters button. Its flyout holds the component filter, the light filter, **Locate selection** and **Clear filters**, with existing semantics. While any filter is active, the button shows an indicator and removable chips appear under the search row. The "Drop mesh to add at scene root" target appears only during a compatible drag and keeps its existing drop behavior.

**Rows.** The visible label is the node name. An unnamed node shows **Unnamed node** in secondary italic text. Rows do not show the GUID prefix or component-kind text. The existing type glyph (folder, mesh, camera, light), tinted by type, carries the kind. The row tooltip and accessible help text expose the full root-to-node path, the full node GUID and the component kinds. Keep the following unchanged:

- 0156 duplicate-match parent paths and **Reveal in tree**;
- 0154 R2 grid, 26 DIP rows, 12 DIP indentation with the visible cap, and selection/focus treatments;
- virtualization, drag/reparent, hidden-selection rules and search.

Add 1 DIP indentation guides. `DocumentTree.Label` and its other uses (status lines, material-use lists, raycast feedback) are unchanged. Only the Hierarchy row presentation changes. This revises the row-label presentation described by Specs 0068, 0069 and 0113. The GUID remains presentation-only and never a lookup key (0156 R1).

### R4 — Viewport command bar and contextual strip

**Controls.**

- **Move/Rotate/Scale:** a segmented control. The active tool is filled with the accent and labeled at standard width; it is glyph-only with names and tooltips at compact width.
- **World/Local:** a second segmented control.
- **Snap, Focus selection, Box Select and Isolate selection:** toggles or buttons over their existing actions.
- **Scene camera, View and Surface:** kept as today.

Keep the 0155 R2 membership, thresholds and **More** at compact width; Box Select stays in More, as today. Remove the "Viewport" caption from the bar. The pressed state of a toggle reflects the same source as its current control.

**Contextual strip.** A single 30 DIP strip above the viewport replaces the always-present visibility row and the loose hint text. It is present only while it applies, and it never overlaps the hosted Runtime:

- game-view capture hint while playing;
- marquee hint, with Cancel, while Box Select is armed;
- isolation or temporary hidden state, with **Restore all**;
- existing navigation and guide feedback text.

**Playing indicator.** While playing, a 2 DIP success-colored frame is drawn around the viewport host. It is drawn by the managed host around the child and adds no overlay on the child.

### R5 — Inspector

**Header and placement.**

- **Header:** a type-glyph tile, the authoritative node name as heading, and the 0156 parent-path subtitle. **Node details** becomes a one-line disclosure with the full GUID, path and copy actions, as today.
- **Post Processing:** moves to an icon toggle at the right of the workspace tab row, with the same state, label/automation (`Post Processing` / `Selection Inspector`) and guards.

**Component cards.** Each component is a card with a collapse chevron, glyph, title and a "⋯" menu. **Remove** and any existing per-component actions move into that menu with their existing guards.

**Vector rows.** Show equal X/Y/Z lanes. Each cell has an axis tag: the letter plus a 2 DIP bar in the axis color (X `#E5534B`, Y `#5CBA62`, Z `#4C8BF5`). Values display with at most four decimal places, keeping sign and `-0`. The full value is shown in the cell tooltip and in the whole-vector draft. The draft, parsing, paste, Enter/Escape/blur/Tab handling, single commit and single history record are unchanged (0154 R3).

**References.** Mesh, Material and texture-slot references show their label above a full-width value with the resolved catalog label. Choose and Clear are icon buttons with names and tooltips, under existing eligibility. Keep **Reference details** with copy actions, raw-GUID editing where allowed, and drop targets. No new reference action is added.

**Add component.** A full-width button opens the existing component list. Choosing an entry performs the existing add with its guard.

### R6 — Palette, type and states

Replace the `EditorVisuals` palette with these tokens:

| Token | Value |
| --- | --- |
| Canvas | `#111113` |
| Pane | `#19191C` |
| Header | `#1F1F23` |
| Raised | `#26262B` |
| Raised hover | `#2F2F35` |
| Inset | `#131316` |
| Line | `#2A2A30` |
| Line strong | `#383840` |
| Ink | `#ECEDF0` |
| Muted | `#B3B5BC` |
| Subtle | `#8E9099` |
| Accent fill | `#2D6FE6` |
| Accent hover | `#2563D9` |
| Accent text | `#9DC3FF` |
| Selected row | accent at 20% plus a 2 DIP leading bar |
| Success | `#3DBE7E` |
| Warning | `#E9A93A` |
| Error | `#EF5D58` |

Contrast rules:

- Text, including on filled accent controls, meets 4.5:1 against its surface.
- Focus indicators and essential non-text cues meet 3:1.
- Selection fill and keyboard-focus outline remain distinct.
- Color is always paired with text or a glyph.

Typography and shape: installed Segoe UI only, with body 13, secondary 12 and section headers 11 (uppercase with letter spacing). Use the 16 DIP / 1.5 DIP glyph vocabulary, a 28 DIP minimum interactive height in toolbars (26 DIP in rows and fields), and radii of 5 DIP for controls and 7 DIP for cards. Secondary windows inherit the palette through the shared resources without layout changes.

### R7 — Status bar

From left to right:

1. A connection indicator derived from the existing connection state. The existing connection line moves in full to its tooltip and Status details.
2. The existing document state (for example, *Document matches source* or *Unsaved changes*).
3. The Apply result, or the R2 failure presentation.
4. On the right, **Tasks & Issues** and **Diagnostics** toggles. These are glyph-only, with names, at compact width.

Status details, the Tasks & Issues panel and the Diagnostics panel keep their content and behavior.

### R8 — Preservation, layout and DPI

Keep:

- 0127 pane preferences and compact projection;
- the 0154 R5 reflow rules (no rewriting saved widths or tab, collapsing selection or committing drafts on width or DPI change);
- 0155 R3/R4 popup and draft safety;
- all keyboard shortcuts, text-input precedence and automation names.

Check standard and compact layouts at Windows 100% and 150% at the baseline outer window sizes. Include a focused Position draft, an open menu over the Runtime, an Apply failure, a maximized window and a DPI change.

## Proposed design

The [design study](../images/0184-editor-visual-redesign/README.md) is the visual reference. It shows the standard and compact layouts at the baseline fixture, a state composite, and compact More with an Apply failure. The study's colors, glyphs and spacing are normative only through R6. Its Hierarchy rows below the fixture path illustrate labels.

## Architectural Impact

None. This is presentation inside the managed Windows Editor App (Spec 0064, ADR-0127):

- It uses window-decoration APIs already present in the pinned Avalonia 12.1.4 packages and adds no package, font or OS call. If Windows 11 Snap Layouts on the maximize button require OS hit-testing beyond Avalonia's support, that is recorded as a limitation (see Risks), not worked around.
- The native parent/child arrangement, input forwarding, process ownership, shared client contracts and settings formats are unchanged.
- The UI-free model gains at most a row-presentation helper, with no change to `DocumentTree.Label`.

No ADR is required.

## Alternatives considered

- **Keep the native caption and restyle only.** This retains 31 DIP of permanent chrome and was rejected by the owner (J1).
- **Win32 non-client drawing (`WM_NCCALCSIZE` / `WM_NCHITTEST`) in the Editor.** This adds OS integration that Avalonia already provides.
- **A floating tool palette over the viewport.** This competes with the hosted HWND's z-order (0154/0155 rationale).
- **An Apply count badge.** The Editor has no count of unapplied edits; edits apply per commit, so a count would invent state.
- **Moving GUIDs to a column.** This keeps the clutter at narrow widths; the tooltip and Node details already carry the full GUID.

## Testing & Verification Plan

[Plan 0184](../plans/0184-editor-visual-redesign.md) maps R1–R8 to:

- native Windows captures at 100% and 150%, at standard and compact sizes, with the baseline fixture;
- title-bar window-behavior checks;
- Apply routes and guards;
- Hierarchy label and accessibility checks;
- vector and reference regression;
- managed Editor tests, documentation link and whitespace checks, and gate applicability.

Managed tests cannot establish HWND overlap, caption hit-testing or native focus; those remain native checks.

## Risks & Open Questions

- **Snap Layouts.** Avalonia-drawn caption buttons may not show the Windows 11 Snap Layouts flyout. Drag-snap and Win+arrow are required; the flyout is verified, and if absent it is reported as a known limitation for owner disposition.
- **Maximized window and hosted child.** A maximized extended-client window has a frame overhang. Child-viewport placement and picking must be re-verified when maximized and after DPI changes.
- **Duplicate names.** Without GUID fragments, identical names under one parent look the same. Indentation, parent context, tooltips, Node details and 0156 search paths remain the means to tell them apart.
- **Pending rulings.** J2–J5 in Plan 0184 (isolation strip, card menus and Post Processing placement, numeric display, palette) are proposals awaiting owner ruling.

## Out of scope / Future work

- Light theme or a user theme setting.
- Restyling secondary windows' layouts.
- Hierarchy columns.
- Gizmo-mode keyboard shortcuts.
- Runtime viewport resizing to fill the pane.
