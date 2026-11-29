# Selection history on Windows

The four original desktop PNGs were taken at Windows 100% scaling.
Both profiles start from the Bistro Terrace observation with an 80-degree
vertical field of view so both awning highlights fit the same drawable. Within
each profile the viewport matrix, lens and extent stay fixed. The 05 canopy
was selected through Hierarchy. A native click independently verified by the
shared raycast selected 02. Back returns to 05 and Forward returns to 02.

| Client size | Back to awning 05 | Forward to awning 02 |
| --- | --- | --- |
| Standard, 1400 × 860 | [Native PNG](standard-back.png) | [Native PNG](standard-forward.png) |
| Compact, 1060 × 700 | [Native PNG](compact-back.png) | [Native PNG](compact-forward.png) |

Each capture shows the selected Hierarchy row, Inspector path and full GUID,
and the embedded Runtime outline. The native viewport click on 02 was at
drawable pixel (330, 95) in standard and (233, 67) in compact. Standard used
pointer Back/Forward and compact used keyboard Back/Forward. The active scene
camera, document revision, Undo/Redo and Apply receipt match their values
before the round trip.

Targeted checks use a disposable authoring session. They cover branch
truncation, a retired node and a same-GUID replacement, an existing node's
changed path, stale Worker observations and older pick replies, filters,
Position draft protection and confirmed reopen. Nothing is saved to the
Bistro source. The draft checks also refresh the Inspector while its
navigation control holds focus.

[Native readback, checks and hashes](implementation-windows.json)
