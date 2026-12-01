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

## Hardware rerun and lifetime checks

The maintainer repeated the physical sequence on `0a2a6c70`. The
[physical excerpt](s2-0a2a6c70-physical.txt) records two capture generations
with accepted poses in each, release, accepted Stop, a new pick and a
committed X-axis Gizmo move followed by Apply. The first Play/Stop pair in
this fixture was 95.5/90.4 ms and the next was 130.6/133.8 ms. These figures
are from the sphere fixture and use the 0162 Editor acknowledgement boundary.
[Native window after the physical run](s2-physical-after-stop.jpg)

In a separate clean hosted window, stopping the disposable child Runtime
while the view held input produced a disconnected session followed by input
release. The original close probe showed Alt+F4 did not reach the parent
while its child HWND held focus. The targeted fix sent that window command
to the Editor's existing Closing guard. Repeating the close test showed
input release before accepted Stop. The disposable Editor and its Runtime
then exited. The physical input routes and Runtime present mapping were
unchanged by the targeted Alt+F4 correction.

- [Disconnect](s2-0a2a6c70-disconnect.txt)
- [Close before the fix](s2-0a2a6c70-close-before.txt)
- [Close after the fix](s2-close-after.txt)

S2 passed. The storefront trial and final candidate gates are tracked
separately.
