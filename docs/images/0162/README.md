# Spec 0162 S2 Windows evidence

## Physical input on 1c0efcf4

The maintainer completed a physical run in the hosted
`integrated_showcase_demo` Editor. The Runtime was paused with revision 1
applied at generation 1. The [Editor excerpt](s2-1c0efcf4-editor-excerpt.txt)
records accepted Play at 116.8 ms, one input capture and release, and accepted
Stop at 128.9 ms. The timestamps include the Editor's receipt of the
presentation marker. The post-Stop view showed the original selected ball and
its Gizmo. The same run does not independently record recapture, held-key
focus loss or a fresh post-Stop edit before the diagnostic steps below.

## Targeted diagnostic on the same window

With injected desktop input, a different ball was picked after Stop and its X
Gizmo moved from -1.3 to -0.601661. The history gained a move and the paused
Runtime reported the new document revision awaiting projection.
[Post-Stop Gizmo screenshot](s2-post-stop-gizmo-probe.jpg)

A second diagnostic Play exposed a jump when accepting an off-center click.
The WndProc could replay a stale mouse move after the cursor was centered. The
toolbar also still rendered its original Play template during Game mode.
[Original diagnostic screenshot](s2-capture-jump-before.jpg)

The fix samples the current native cursor and fences queued poses to the
capture that produced them. It uses a readable Stop label and enables Play
when a running owned Runtime connects. Repeating the off-center click on the
corrected capture path left the composition steady and showed the Stop
label. The screenshot came from the targeted Windows probe using the capture
and label fix. The final candidate additionally includes the running-Runtime
enablement.
[Corrected diagnostic screenshot](s2-capture-stable-after.jpg)

## Remaining S2 evidence

Repeat the affected interactions with physical input on the corrected
candidate, including focus loss while a movement key is held and Stop
followed by fresh picking and Gizmo. The diagnostic probes are separate from
the physical gate. The two textured-storefront plays and final gates follow
S2.
