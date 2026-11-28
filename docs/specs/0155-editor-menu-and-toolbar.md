# Spec 0155 — Windows Editor Menu and Toolbar

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-11-29
- **Approval:** [Maintainer joint approval of 68468fb3](https://github.com/slmao/Atlantis/pull/473#issuecomment-7243183163), 2026-11-29 (Asia/Singapore).
- **Related Plan:** [Plan 0155](../plans/0155-editor-menu-and-toolbar.md)
- **Related ADR:** None. See Architectural Impact.
- **Selected design:** [Bistro menu study](../images/0155-editor-menu-and-toolbar/README.md)
- **Baseline:** `2fea4826`, the maintainer merge of [implementation PR #472](https://github.com/slmao/Atlantis/pull/472) for [Spec 0154](0154-editor-bistro-visual-refinement.md).

## Summary

Add a five-menu row to the Windows Editor and refine the existing button rows around the selected Bistro study. Commands remain discoverable while the viewport and the active Inspector field remain visible, including when a menu is open over the embedded Runtime.

## Motivation and scope

Spec 0154 already groups document commands, centers transport, and reflows secondary viewport actions into More. Scene and window commands are currently spread across disclosure panels, status buttons and the Workspace flyout. Give these actions a predictable menu location and keep frequent controls visible at both reference widths.

The scope is the in-client menu and command layout, keyboard and menu focus, and routing to existing actions. Retain the Windows title bar, the three resizable panes, their preferences, view state, scene editing, and the current flows for writing, Build/Open, Apply and undo. Hierarchy and Inspector content outside these rows continue to follow 0154. Scene or project label artwork, row examples and simplified controls in the study are visual context.

## Requirements

### R1 — Main menus and buttons

Show **File / Edit / Scene / View / Window**, in order. In the separate button row place Save and Undo/Redo at the left, center Play/Pause/Step relative to the full client width, and show the existing transport state on the right. Use the study's compact glyphs with accessible names and tooltips. Readable labels take priority for menu entries and Save. A scene label, if populated from existing Editor context, may truncate with the full name accessible. Keep the current native caption and fonts.

| Menu | Existing destination or action |
| --- | --- |
| File | New scene opens Scene files and focuses the existing new-scene form. Saved Scenes selects the authorized existing tab. Save uses the existing save flow. Save As… opens Scene files and focuses the existing copy-name form. |
| Edit | Undo, Redo. |
| Scene | Create node opens the existing guarded preset menu. Scene files opens the existing disclosure. Scene statistics uses the existing command. |
| View | Focus selection, Scene camera, View direction, View Bookmarks, and Viewport guides. For choices, expose the existing options, checked state and prerequisites. |
| Window | Focus Hierarchy, show Inspector, Assets or Saved Scenes, toggle Tasks & Issues or Diagnostics, and reset workspace layout through its existing guard. |

A menu is another route to the named action. Reflect effective enabled and checked states from the same source as the current surface and recheck at activation. Menus that lead to forms only reveal or focus the forms. Choosing a tab follows the existing explicit tab-selection and persistence policy, with the existing authorization and draft protections. Do not synthesize a click on a detached control or maintain a second implementation of any Save, Undo, authorization, or Runtime action. Keep existing shortcuts and text-input precedence, including Ctrl+Z/Y, Ctrl+Shift+Z and Ctrl+Shift+R. Advertise a shortcut only where it is implemented.

### R2 — Viewport reflow

Keep Move/Rotate/Scale, World/Local, Snap, Focus selection and Scene camera directly reachable. At standard width group the secondary controls under viewport View and Surface. At compact width use a single More menu with the study's View direction, Viewport guides, Navigation speed, Bistro views and View Bookmarks, followed by Align surfaces, Locate Material and Locate Glass. Retain control values, targets, enablement and option sets. Use measured available viewport width so remembered pane sizes and DPI reflow stay usable. Compact icons retain names and tooltips. Keep the two global rows near the study's combined 78 DIP at both acceptance sizes. Reserve no permanent viewport space for open menus.

### R3 — Windows popup placement and input

Use existing Avalonia controls with an Editor-owned platform popup for menus that can overlap the hosted Runtime. Use the current native parent/child arrangement and avoid app-wide popup setting changes. Opening a menu must not hide, detach, resize or pause the Runtime child. Above the HWND overlap, menu rows must be visible and receive pointer input. In compact mode anchor More toward the viewport and constrain it to available client/work area so the active Position input remains fully visible. Menu positioning and dismissal must work at 96 and 144 DPI.

Support pointer activation, keyboard access via Tab and Enter/Space or Down, and the study's bare Alt entry into the main menu. Left/Right moves among main menus, Up/Down moves among available items, Enter activates a single item, and Esc dismisses the current menu level. Leave Windows key combinations and existing Editor shortcuts effective in their current context. On final Esc, restore the live pre-menu focus, including the same Position field if it initiated the menu excursion. If the focus source is unavailable, prefer the still-visible invoking control, then the nearest visible command group. A click intentionally moving focus elsewhere follows the normal target behavior.

### R4 — Draft and session safety

Capture focus and protect draft text before either pointer or keyboard transfers focus to a menu. Browsing, opening a submenu and canceling leave the active draft, value selection/caret, scene selection, document revision, undo history and Apply state intact. Reserve Esc for menu dismissal while the menu owns it, then restore the ordinary field and gesture routes. Do not transfer an expired draft to a replacement field or document. An explicit action uses its existing edit and lifecycle semantics. Opening a confirmation or dialog follows the destination's normal focus rules. Dismiss or reanchor an open menu on resize or DPI change without stranding focus or applying an edit. Dismiss transient menus with the Editor on deactivation or close.

## Proposed design

Use the command layout in the selected study, the existing Fluent resources and the local glyph vocabulary. Keep document and transport buttons wired to the same actions the menu exposes. Existing input controls inside a viewport menu may retain their own nested choices. Keep menu selection and cancellation local to the managed window. For a native z-order requirement, ordinary panel stacking alone cannot place controls over the embedded HWND. The pinned Avalonia 12.1.4 Win32 implementation can create a platform-backed popup. The supported condition is a visible and interactive overlap on the real desktop. [Avalonia Windows host guidance](https://docs.avaloniaui.net/docs/platform-specific-guides/windows) · [Pinned Win32 popup implementation](https://github.com/AvaloniaUI/Avalonia/blob/12.1.4/src/Windows/Avalonia.Win32/WindowImpl.cs)

## Architectural impact

None. The presentation and focus handling are private to the Windows Avalonia Editor. Retain the existing native parent and Runtime child, input forwarding, process ownership, dependencies, settings format and shared client contracts. Changes to those boundaries require separate review.

## Alternatives considered

An in-window overlay competes with the native child for z-order. A Win32 application menu would change title-bar appearance and create a second input integration. The existing Avalonia platform popup provides a route consistent with the selected layout and the current host contract.

## Verification and open risk

[Plan 0155](../plans/0155-editor-menu-and-toolbar.md) defines the native overlap checkpoint, command and focus regressions, and four reference captures. A managed control test cannot establish HWND overlap or native focus. If the scoped popup cannot satisfy that checkpoint, record the evidence and return the smallest required boundary decision for review.
