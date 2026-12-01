# Spec 0162 Windows evidence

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

## Windows 100% storefront trials

The Windows Release Editor at `d84a21ec` used the registered 0161 textured
storefront (`ac6c0081-6c3b-808f-a442-61ee4be533e1`) in the hand-authored
`pbr_normal_map_demo` scene. The selected storefront root was
`baf55bf9-acf3-43d0-b29c-82c879a6432d`. Both plays used the explicitly selected
Camera `74095598-04c8-4454-9f07-2a36be6af65a`, distinct from the edit view.

| Trial | Apply generation / document revision | Play | Stop | Native screenshots |
| --- | --- | ---: | ---: | --- |
| 1 | 1 / 2 | 133.4 ms | 100.2 ms | [Edit before](s3-before-first-play.jpg), [spawn](s3-first-spawn.jpg), [moved view](s3-first-game.jpg), [edit restored](s3-first-stop.jpg) |
| 2 | 2 / 3 | 133.9 ms | 134.8 ms | [Edit before](s3-before-second-play.jpg), [spawn](s3-second-spawn.jpg), [moved view](s3-second-game.jpg), [edit restored](s3-second-stop.jpg) |

Play time runs from the Editor accepting the action to its observation of
the first accepted, matching Game presentation. Stop time additionally
includes revalidating the edit context and restoring edit input. These
are Editor monotonic observations with receipt and scheduling time included.
The two timed storefront trials show accepted look input and different camera
poses. Sustained physical WASD was exercised in S2 and independently verified
with the storefront in the follow-up below.

Both Stops restored the edit camera, selection, Gizmo and focused Name draft.
The document stayed dirty and the authored source hash did not change. Between
plays the X Gizmo moved the storefront to `2.0419936`; Apply reached generation
2 before the second Play. The camera start was the same and the storefront
appeared at the new position. After the second Stop, one Undo put the
storefront back and one Redo restored the new position. [Undo](s3-undo-after-stop.jpg)
and [Redo](s3-redo-after-stop.jpg) show both results.

The second client observed no owner details and received `Busy` when it
attempted to acquire the same view. Its regular capture did not change when
the game camera moved. The second trial's before, during and after captures,
including their view and projection matrices, matched. In the first trial the
after capture was taken after the Name draft was cancelled explicitly, which
changed the ordinary viewport height from 630 to 646. The view matrix,
active Camera, authoring state and Apply witness still matched.
[Peer receipts and frame reports](s3-peer.json)

In a separate pass the ball and floor were hidden by local storefront
isolation, visible in Game, and hidden again after Stop.
[Isolated edit](s3-isolation-before.jpg), [Game](s3-isolation-game.jpg),
[restored isolation](s3-isolation-stop.jpg)

A second client then changed storefront X to 3 during Play with an unsubmitted
Name draft. The Editor exited Play, retained the applied projection at
generation 4 while document revision advanced to 6, displayed the committed
name and did not restore the stale draft. [External write](s3-external-write.json),
[Editor result](s3-external-draft.jpg), [Editor log excerpt](s3-storefront-editor.txt)

The subsequent `960f7c6a` product change explicitly initializes the already
zero-initialized Busy response fields to satisfy Clang warnings-as-errors.
It leaves the Windows input, pose, document and presentation paths unchanged.

### Physical storefront movement on Windows 100%

Using the Windows Runtime built at `960f7c6a` and the same Editor build, the
maintainer captured the native viewport and held W+D to walk toward the
storefront on Apply generation 1, document revision 2. Esc released capture and
left Game at the nearer, laterally shifted viewpoint. Stop restored the edit
camera, sphere selection and Gizmo. This follow-up was separate from the two
timed storefront trials above.

[Start](s3-storefront-walk-before.jpg) · [After movement and Esc](s3-storefront-walk-after.jpg)
· [After Stop](s3-storefront-walk-stop.jpg) · [Editor log](s3-storefront-walk-editor.txt)
· [Document and projection readback](s3-storefront-walk-state.json)

After Stop, the ordinary client reported the playtest lease idle, the same
active Camera, and the same Apply receipt and generation. The document stayed
dirty at revision 2 with saved revision 1. Its source SHA-256 stayed
`1a87b4fceae6fbcb1afad2de0cdde961733a82e44e1b33409067881135efa61f`.

## Final candidate checks

The Windows Release native build at `960f7c6a` passed Runtime CPU (448 cases),
Runtime GPU (83 cases, including the embedded child and reload), Vulkan GPU
(35 passed, one profiling-only case skipped in the non-profiling build), and
headless and Bistro content image checks (160 passed, one local provenance
sidecar case skipped). The first direct launches used the wrong working
directory for relative shader and asset fixtures. The registered CTest
launches passed. Frame execution and minimal renderer demos both built against
the new presentation signature. Android arm64 Debug built and packaged after
separating the Windows CMake generation from Gradle's input snapshot.

The unaffected managed and transport inputs retained the verified Windows
Release results: Editor 998, C# SDK codec 1010 and session 36, MCP 2826,
Remote 92 cases and CLI 61 cases. The Runtime CPU suite includes both
out-of-date transition cases, covering the skipped acquire and wrong/stale
present witnesses before the first accepted matching frame.

The Bistro performance gate used the clean `960f7c6a` Release Runtime at
1920 × 1080 with profiling on, Tracy off and the original input pin. An
[initial idle admission refusal](s4-performance-admission.txt) produced no
sample. After the disposable test Editors exited, one conformant run executed
60 seconds of preheat and five runs on logical processor 7. The
[original formal verdict](s4-bistro-performance.json) is **pass**.
CPU active time was 2.0459 ms vs 2.0407 ms (+0.25%) with the existing 5% limit.
