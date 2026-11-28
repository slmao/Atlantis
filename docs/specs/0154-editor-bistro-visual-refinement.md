# Spec 0154 — Windows Editor Bistro Visual Refinement

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-11-28
- **Approval:** [Maintainer joint approval of 4ff88725](https://github.com/slmao/Atlantis/pull/471#issuecomment-7241930942), 2026-11-29 (Asia/Singapore).
- **Related Plan:** [Plan 0154](../plans/0154-editor-bistro-visual-refinement.md)
- **Related ADR:** None. See Architectural Impact.
- **Visual baseline:** [Editor Bistro](../images/editor_bistro.png) and [matched Windows captures and design studies](../images/0154-editor-bistro-visual-refinement/README.md).

## Summary

Make the Bistro scene the main visual focus of the Windows workspace. Keep the selected node, the field receiving input and the next useful action easy to identify at standard and compact widths. Extend the visual vocabulary from [0093](0093-editor-visual-layout.md) and retain the three-pane sizing and preference contract from [0127](0127-editor-workspace-layout.md).

## Motivation

The main toolbar already centers transport, yet utility commands compete with document actions. Viewport tools wrap as one long ribbon. In Hierarchy the search, arrows, icons and names use different anchors. The Inspector has component groups and axis headings, but the small selection heading and separate reference controls slow scanning. Apply feedback can spread across the bottom bar and Status details when space is tight.

## Goals and non-goals

- Improve reading order, command grouping, Tree alignment and Inspector scanability in the main Windows window.
- Retain current scene and Runtime controls, asset picker/drop actions, input shortcuts, validation, write authority, Undo/Redo and view behavior.
- Keep current Assets and Saved Scenes content, all chooser and creation workflows, the authoring contract, and persisted workspace layout model within their existing scope.

## Requirements

### R1 — Document, transport and viewport tools

Keep Save, Undo and Redo at the left. Give Play, Pause and Step a separately bounded group centered on the client width; it must stay centered as the side groups change width. Group layout reset and scene statistics as utility actions on the right. Show the actual running or paused state beside the transport actions. Mark the active transform tool with blue fill and a textual label. Give enabled, hover, disabled and keyboard-focus states distinct treatments. Use the existing local glyph vocabulary at a consistent 16 DIP glyph size and 1.5 DIP line weight, with at least a 28 DIP interactive height and existing automation names.

Place Move/Rotate/Scale, World/Local, Snap and Focus directly above the viewport. Keep Scene camera visible. Keep direction, navigation speed, Guides, Bistro views, View Bookmarks, Align surfaces, Locate Material and Locate Glass available through the same guarded actions. At standard width use the Direction, View and Surface affordances. At narrower toolbar widths fold them into one keyboard-accessible More menu in their existing group order. Save, Undo, Redo, transport, active transform, space, Snap, Focus and Scene camera stay directly accessible; they keep the same enabled state. Use width-responsive layout and a second lean row at the minimum if the essential controls cannot fit horizontally. Overflow must close and restore meaningful focus on resize, selection changes and dismissal.

### R2 — Hierarchy

Use the search field, filters, branch arrow, node glyph and labels on a common left grid. Reserve the arrow column for leaf rows too. Show hierarchy with 12 DIP indentation steps and 26 DIP target rows at both widths. Cap only the visible indentation if needed to preserve the name lane on deep nodes; the structural depth, drop intent and full path remain available. Show the selected row with a blue fill and leading edge, including when focus moves to Inspector. Distinguish a keyboard focus outline from selection. Truncate long labels to one line with full text available on demand and to assistive technology. Keep search filters, hidden selection rules, item virtualization, drag positions and Locate selection behavior.

### R3 — Inspector and binding details

Start with the selected node's authoritative display name and component context. Place Name and each component in a labeled group with aligned property/value columns. Use a fixed label lane and equal X/Y/Z value cells at rest, with consistent axis headings. On editing, the existing whole-vector draft occupies the same three-cell span and visibly focuses the row. Preserve ordered vector parsing, whole-vector paste, keyboard and blur handling, validation, one commit and one history record. The design uses the Position row to show this focus state.

For Mesh and Material, prefer the resolved catalog label. Keep the current fallback and loading/absent semantics. On narrow panels let reference actions move below the name when needed. Preserve Choose, Clear, eligible raw GUID editing, drag targets, and full source path and GUID via Reference details. Add explicit Copy path and Copy GUID actions to the existing details so the full values are reachable by keyboard with no change to asset identity or edit state. Wide and compact presentation applies to standard selection; mixed values and multi-selection remain on their current shared editor path.

### R4 — Color, feedback and motion

Use Avalonia Fluent Dark and installed Segoe UI, with neutral charcoal surfaces and low-contrast default input wells. Reserve blue emphasis for selected tools/rows and keyboard focus. Use concise textual/icon cues as well as color. Present the current Apply error reason and the existing retry/apply action together in the status bar; wrap as a unit at compact width and keep the full diagnostic available via Status details. Preserve the separate document, edit and Runtime states. Label shown errors as errors and keep retry disabled where the current guard refuses it. Keep the viewport as one uninterrupted image region, avoiding coverage by overflow menus outside their transient open state or by added persistent chrome.

### R5 — Settings and device behavior

Use the existing splitter sizes, compact projection and tab preferences. Width or DPI reflow must not rewrite saved widths or tab choice, collapse selection, commit an active field unexpectedly, or move the display and picking coordinates out of alignment. Preserve native child viewport ownership and physical coordinate conversion. Standard and compact states, including a focused vector and Apply failure, must be checked at Windows 100% and 150%.

## Proposed design

The linked studies use matched native baseline windows, the same Bistro object and fixed terrace observation. Read the image pairs and the separate Apply-error detail together. Thresholds follow the actual viewport toolbar/right-pane width, not the physical screen width. The studies show one selected object with Inspector open, while validation covers the existing Assets and Saved Scenes tabs for regressions.

## Architectural Impact

None. The proposed work is presentation inside the managed Windows Editor. It reuses Fluent, Segoe UI, existing repository glyphs, layout state, authoring/Apply commands and asset metadata. It introduces no public interface, dependency, font redistribution, wire, renderer or settings schema change.

## Alternatives Considered

An overlay tool palette would overlap the viewport and alter existing input affordances. Independent scalar Transform writes would change the vector draft and Undo semantics. The proposed design uses a fixed toolbar above the existing viewport and the established whole-vector draft.

## Testing & Verification Plan

[Plan 0154](../plans/0154-editor-bistro-visual-refinement.md) maps before/after native evidence, compact overflow and keyboard reachability, all existing workflow guards, DPI and affected gates to R1–R5. The design PR carries 100% baseline screenshots and labeled design images. Final after screenshots come from the built Editor after joint approval.

## Risks & Open Questions

Compact overflow must preserve command ordering and focus, especially when shrinking a focused toolbar. Whole-vector editing must keep focus and drafts during visual reflow. Confirm the compact menu members and reference-detail affordances at joint review.
