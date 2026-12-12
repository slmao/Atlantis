# Spec 0184 design study

[editor-redesign.html](editor-redesign.html) is a standalone study and needs no network access. Use its toggles to see playing, Apply failure, Hierarchy filters, isolation, box select, unsaved document and compact states. Select **Current** to view the native baseline. The PNGs are renders of the drawn client area. With the custom title row, the client area includes the title bar, so each render covers the full window apart from its 1 DIP frame. Requirements are in [Spec 0184](../../specs/0184-editor-visual-redesign.md). The native acceptance matrix is in [Plan 0184](../../plans/0184-editor-visual-redesign.md).

| Layout | Current native baseline, Windows 100% | Design render |
| --- | --- | --- |
| Standard: outer window 1,402 × 892, design 1,400 × 890 | [standard-96-closed.png](../0155-editor-menu-and-toolbar/standard-96-closed.png) | [standard.png](standard.png) |
| Standard with states: playing, filters, isolation, Apply failure, unsaved | — | [standard-states.png](standard-states.png) |
| Compact: outer window 1,062 × 732, design 1,060 × 730 | [compact-96-closed.png](../0155-editor-menu-and-toolbar/compact-96-closed.png) | [compact.png](compact.png) |
| Compact with More open and Apply failure | [compact-96-open.png](../0155-editor-menu-and-toolbar/compact-96-open.png) | [compact-more.png](compact-more.png) |

The renders keep the baseline fixture. They show the Storefront Terrace camera and the selected `subset_0` under `Paris_BistroAwning_02_Fabric_mesh`, with Inspector open and the Position vector focused at `0 0 0`. The viewport image is the Runtime-drawn 768 × 432 drawable cropped from the native standard baseline. It contains the Runtime's own outline, Gizmo and markers, and it is scaled to fit in the compact render. Some Hierarchy rows below `Awnings_Building_01`, including the unnamed row, show how labels look; they do not reproduce the fixture's exact node list. The study does not change Runtime drawable sizing.

## What to compare

- **Frame.** The native caption and the separate menu row become one drawn 36 DIP title row. The two global rows total 80 DIP, compared with 31 + 36 + 42 DIP today. At the same outer window size the panes gain about 29 DIP of height.
- **Toolbar and Apply.** Apply moves from the status bar to the right end of the toolbar. It is neutral by default. When the latest document needs Apply or the last Apply failed, it is filled with the accent color and reads **Retry Apply** after a failure. The status bar keeps the failure reason, a second route to the same Retry action, and **Details**.
- **Hierarchy.** Rows show the node name only. The GUID prefix and component-kind text move to the row tooltip and accessible help text, and the type glyph carries the kind. Search and filters use one row. Filters open from the funnel button and appear as removable chips while active.
- **Viewport commands.** Move, Rotate and Scale, and World and Local, become segmented controls. Snap, Focus, Box Select and Isolate are toggles. Hints appear in a contextual strip only while they apply: game view, box select, and isolation or hidden state with **Restore all**.
- **Inspector.** Components are cards. Vector cells carry X/Y/Z color tags in equal lanes, and the whole-vector draft spans all three. Reference labels sit above a full-width value with Choose and Clear. Post Processing moves to the tab row.
- **Tokens.** Neutral charcoal surfaces use a filled accent `#2D6FE6` with white text (4.6:1 contrast). See Spec 0184 R6.

## References

[Spec 0154 visual baseline](../0154-editor-bistro-visual-refinement/README.md) · [Spec 0155 menu study and native captures](../0155-editor-menu-and-toolbar/README.md)
