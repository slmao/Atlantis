# Selected Bistro menu study

This directory preserves the user-selected standalone [Bistro-menu.html](Bistro-menu.html) and its original design renders. The PNGs are client-area studies. Read the implementation requirements in [Spec 0155](../../specs/0155-editor-menu-and-toolbar.md) and the native acceptance matrix in [Plan 0155](../../plans/0155-editor-menu-and-toolbar.md).

| Design client size | Closed | Open |
| --- | --- | --- |
| Standard, 1,400 × 860 | [Standard](standard.png) | [Window menu](standard-menu.png) |
| Compact, 1,060 × 700 | [Compact](compact.png) | [More](compact-menu.png) |

The study shows the selected awning and Storefront Terrace composition. The intended comparisons are the menu and button rows, populated viewport area, and Position visibility while menus are open. The Windows implementation retains the existing native title bar, pane preferences, and Inspector and Hierarchy workflows. The reference HTML illustrates menu navigation. Native focus return and popup layering are acceptance checks on the real Editor at both scaling values.

[Existing native Windows baseline and fixture readback](../0154-editor-bistro-visual-refinement/README.md)

## Windows implementation comparison

The closed pictures show Position focused. The open pictures show a native
menu with keyboard focus while the visible Position field holds the unsubmitted
vector. All rows use the same awning and Terrace camera. Each PNG retains
its original desktop pixels, including the native window border and caption.

| Windows scaling | Client size (DIP) | Closed native capture | Open native capture | Runtime drawable (physical px) |
| --- | ---: | --- | --- | ---: |
| 100% | 1,400 × 860 | [Standard](standard-96-closed.png) | [Window](standard-96-open.png) | 768 × 432 |
| 100% | 1,060 × 700 | [Compact](compact-96-closed.png) | [More](compact-96-open.png) | 544 × 306 |
| 150% | 1,400 × 860 | [Standard](standard-144-closed.png) | [Window](standard-144-open.png) | 1,152 × 648 |
| 150% | 1,060 × 700 | [Compact](compact-144-closed.png) | [More](compact-144-open.png) | 816 × 459 |

The separate 100% S2 [standard](s2-standard-overlap.png) and
[compact](s2-compact-overlap.png) images show the overlap checkpoint with
the fitted viewport. At both scales the final build also passed the native
pointer test using measured intersection coordinates. The popup action
received input and the Runtime child received zero left-button releases.
[Native measurements and checks](implementation-windows.json)

### Differences from the study

- Both global rows total 78 DIP and the transport group stays centered
  on the window. Scene camera and the View, Surface or More group
  align to the viewport's right side.
- The live panes use the existing width preferences. Their usable center
  area was 802 × 648 DIP at standard width and 569 × 488 DIP at compact
  width at 100%, with native rounding at 150%. The study's wider middle
  column and larger letterboxed view use different pane widths. The
  matched Runtime drawables fit with their full 16:9 content.
- The native menu owns keyboard focus while open. Position shows the
  draft in its readback lanes and regains the original caret and selection
  on Esc. The desktop title bar and existing Fluent direction and speed
  controls remain visible. Stock Bistro keeps unavailable commands
  visibly disabled, and Reset layout stays disabled with an active draft.
- The current Hierarchy depth and Inspector asset details stay in their
  existing layout. Very long labels still use their existing ellipsis
  and full details. Compact icon buttons retain accessible names and
  tooltips. No menu label or primary control was clipped in the
  four recorded profiles.
