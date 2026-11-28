# Bistro main-window visual refinement

These are paired 100% views. The left column shows the Windows Editor
built from main at 6d5c3df0. The right column shows the proposed visual
treatment using the same captured scene region at its original pixel size.
The right-column images are design studies. Actual after captures appear below.

| Window | Current Editor at 96 DPI | Design study |
| --- | --- | --- |
| Standard, 1,400 × 860 client | [![Current standard Editor](standard-before.jpg)](standard-before.jpg) | [![Standard design](standard-design.png)](standard-design.png) |
| Compact, 1,060 × 700 client | [![Current compact Editor](compact-before.jpg)](compact-before.jpg) | [![Compact design](compact-design.png)](compact-design.png) |

The outer native captures are 1,402 × 892 and 1,062 × 732. Both show node
3fe35ed7-7733-8bdf-8475-c9c83397143f, the fabric renderable under
Paris_BistroAwning_02_Fabric_mesh, with Inspector selected and the
Position vector focused at 0 0 0. The Storefront Terrace camera uses
eye (−5, 1.5, 16), forward (−0.873415, 0.018716032, −0.48661688),
vertical FOV 1.0472 rad and clips 0.1/200. The fixed drawable is
768 × 432 in the standard pair and 544 × 306 in the compact pair.
The crop preserves the rendered scene, outline, Gizmo, and existing
viewport guides in each pair. Widths and panel states match within
each pair. [Baseline geometry and camera](baseline.json) records the
setup. The stock imported Bistro scene is used for the visual
fixture. A separate disposable editable copy is planned for Save/Apply
behavior checks.

## Implementation captures

The Windows build uses the same selected awning GUID, Terrace camera and
focused Position field in all four captures. The 100% pairs match the original
client and drawable sizes. The 150% captures preserve the logical client size
and drawable aspect. Click the images for the original Windows pixels.

| Layout | Before, Windows 100% | After, Windows 100% | After, Windows 150% |
| --- | --- | --- | --- |
| Standard | [1,402 × 892](standard-before.jpg) | [1,402 × 892](standard-after-96.png) | [2,102 × 1,336](standard-after-144.png) |
| Compact | [1,062 × 732](compact-before.jpg) | [1,062 × 732](compact-after-96.png) | [1,592 × 1,096](compact-after-144.png) |

[Native DPI, viewport, selection and focus readbacks](implementation-windows.json)
include the transition from 96 to 144 DPI in the same window with a focused
and unsubmitted Position vector.

The same build showed a real failed reload beside its enabled Retry Apply
action at [96 DPI](apply-failed-96.png) and [144 DPI](apply-failed-144.png).
Undo restored the binding while the prior projection stayed active. The
explicit retry applied the corrected document and cleared the failure.

## What to compare

- The viewport command area takes one consistent row at both reference
  sizes. Save/Undo/Redo, transport, and viewport commands have their
  own anchors. Running/Pause, the active Move tool, muted disabled
  actions, and Position focus each have a visible cue.
- Branch arrows, node glyphs and names share a row grid. Selection
  remains visible while editing the Position vector. The current node
  name and immediate parent context distinguish this imported subset
  without substituting a new authored name.
- Inspector values use equal X/Y/Z lanes at rest. The existing
  full-vector input takes that span while editing. Catalog labels
  stay readable when Choose/Clear move below at compact width.
- A genuine Apply failure will retain its full diagnostic. The
  design detail illustrates the shorter reason beside its existing
  explicit action. [Apply failure detail](apply-error-detail.png)
- Reference details keep the authoritative source and GUID with clear
  copy actions. [Expanded reference details](reference-details.png)

## Compact command access

| Area | Direct access | Compact placement |
| --- | --- | --- |
| Global toolbar | Save, Undo, Redo, Play, Pause, Step | Workspace menu contains Scene statistics and Reset Workspace Layout |
| Viewport | Move/Rotate/Scale, World/Local, Snap, Focus selection, Scene camera | More contains Direction, Navigation speed, Guides, Bistro views, View Bookmarks, Align surfaces, Locate Material and Locate Glass. Focus selection uses a labeled glyph. The existing visibility controls stay below the command row. |
| Hierarchy | Search, component/light filters, Locate selection, Create, Actions, Scene files | Clear filters uses a labeled glyph. Row labels truncate with accessible full text. |
| Inspector | Selected name, groups, Position/Rotation/Scale, Mesh/Material, Choose/Clear, Reference details | Reference actions wrap below the value; the three workspace tabs and splitter preference stay available. |

## References

Atlantis supplies the palette, glyph vocabulary and scene baseline.
Unity informs command grouping and the order from selection to component
properties. The design uses Atlantis resources and installed Segoe UI.
[Atlantis Bistro baseline](../editor_bistro.png) · [Unity Toolbar](https://docs.unity3d.com/6000.0/Documentation/Manual/Toolbar.html) · [Unity Inspector](https://docs.unity3d.com/6000.0/Documentation/Manual/UsingTheInspector.html)
