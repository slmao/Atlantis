# Hierarchy duplicate name navigation on Windows

The final Release Editor used the embedded Bistro Runtime at Windows 100%
(96 DPI). Each comparison started from the existing Street Corner observation.
The original physical-pixel PNG shows the selected Hierarchy row, the unchanged
`subset_0` name, the full Inspector parent path/GUID and the highlighted mesh
after explicit **Focus selection**. The two awnings use different geometry and
have different GUIDs. Both retained their source names.

| Client size | Awning 02 | Awning 05 |
| --- | --- | --- |
| Standard, 1400 × 860 | [Native PNG](standard-02.png) | [Native PNG](standard-05.png) |
| Compact, 1060 × 700 | [Native PNG](compact-02.png) | [Native PNG](compact-05.png) |

Native readback before reveal identified both results using their parent path
and verified the full path and GUID in the row details. Mouse invocation was
used for 02 and keyboard invocation for 05 in both sizes. The tests verified
that only explicit framing changes the Editor view, while the authoring
revision, active camera, Apply receipt and Undo/Redo state were preserved.

A separate late-result test held UI consumption after the Worker verified a
result. A second client renamed an ancestor and the Worker observed the change
before the original reply reached the UI. The Editor requested a refresh and
kept the previous selection, current search and view. The fixture name was
restored. Another check blocked reveal with an active Position draft, and
confirmed that a revision absent from the active Runtime projection cannot
change the confirmed camera via the reveal flow.

The initial capture attempt used Terrace; from that direction, focusing awning
05 made the surrounding street too dark to read. Both final targets used the
same Street Corner starting observation. The inherited focus calculation and
the scene's lighting were unchanged.

[Raw Windows readback, checks and hashes](implementation-windows.json)
