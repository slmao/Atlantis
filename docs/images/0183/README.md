# Windows Deferred planar reflection verification

## Picture and recapture

Main reference is `743f614b` including the approved design. The timed
implementation source is `ed2f0641`. Both terrace poses use 1920 × 1061,
EV +2.10, 0.676 radians vertical FOV, near 0.045 m and far 200 m. The
second pose moves +0.25 m along the saved camera-right axis. The geometry,
materials, exposure, daylight and environment match the delivered terrace.
The primary four-way comparisons disable other screen effects and Bloom.
[Saved world matrices and lenses](camera-poses.json) · [Cost inputs](cost-fixtures.json).

| Pose | Full frame | Right pane |
| --- | --- | --- |
| Locked | [Forward/Deferred × Off/On](locked-full.jpg) | [Right-pane crop](locked-pane.jpg) |
| +25 cm right | [Forward/Deferred × Off/On](side-full.jpg) | [Right-pane crop](side-pane.jpg) |

- Forward and Deferred reflected HDR and D32 hash identically within
  each pose. Reflection changes no output RGB outside the receiver draw
  union and no alpha at the receiver output. In each route the same-pose
  opaque inputs remain identical between Off and On. Both saved day
  poses and the shifted Forward Off image also match the delivered 0165
  decoded PNGs. [Coverage](receiver-coverage.json) · [Hashes](picture-metrics.json).
- The facade probes have matching Forward and Deferred RGB9x9 medians.
  Locked (1870,395) changes from (35,33,40) to (46,47,50). Shifted
  (1748,394) changes from (48,41,42) to (55,51,53). The awning still
  intercepts upper rays, and the curtains and furniture remain visible
  through the pane. The awning shape remains a scene difference against
  ORCA. [Probe values](pane-probes.json) · [0165 ray controls](../0165/verification.md).
- Same-pose RenderDoc events identify mirror completion and the one
  glass draw. Locked Deferred E36858 feeds E39832. Shifted Deferred
  E37005 feeds E39979. Each receiver samples fragment binding 5 and
  depth-tests against main D32 without writing it. Locked AO/TAA/SSGI
  uses E38419 resolve → E38458 GI compose → E38474 TAA → E41448
  glass. Locked AO/TAA/DoF uses E38408 resolve → E38424 TAA → E38439
  DoF → E41413 glass. Post follows Blend. [Event resources](renderdoc-events.json).

The synthetic projection witness tracked the reflected red marker in both poses. Predicted and measured X values were 206 and 205.5, and 181 and 181 pixels. [Projection measurements](analytic-projection.log).

RenderDoc files and original PNGs are under
`C:/atl183-evidence/frames/<capture>/` on the reference desktop.
The live picture evidence used the same renderer code and shader inputs
as the timed candidate. The last source change applied only to independent
screenshot preparation.

## Recovery and authoring

The existing authoring entry applied and saved `Renderable.planarReflection`.
The enabled screenshot is pixel-identical after reopening 960 × 532
Deferred. Clearing the marker restored the starting screenshot pixel for
pixel. [Authoring receipt](authoring.json).

The deterministic GPU witness moved the same pose by 25 cm with TAA active.
A 691 × 343 cold screenshot ran Deferred + reflection with zero private
history images. With a forced screenshot allocation refusal, ownership and
phase of live history still matched the no-request sequence, and the next
live viewport bytes were identical. A forced mirror depth budget refusal
released the 671,744-byte partial color allocation. Withheld receiver
bytecode and camera exit/reentry also preserved Deferred and advanced
live TAA without a reset. The mirror recovered when the budget or aperture
allowed a retry. [History and recovery](history-and-recovery.json).

Windows Vulkan validation was enabled on the native GPU witnesses, live
captures, coexistence and fault paths. RenderGraph 136/136 and the headless
planar reflection test passed. The three existing Deferred headless and
capture-isolation tests passed in separate Runtime processes. The
Renderer suite retains the prior cofactor shader source-expectation
failure, reproduced on #530 before these changes. Its other 49 cases passed.
[Native exits](native-exits.json) · [Live Vulkan receipts](validation-receipts.json).

## Allocations

Image and buffer figures are padded Vulkan allocations recorded by the
existing ledger. Driver-owned descriptor, sampler and pipeline bytes and
host readback are outside the ledger.

| Context | Mirror color + D32 + two camera buffers | Combined peak |
| --- | ---: | ---: |
| Locked, no other effects | 2.93 MiB | 75.87 MiB |
| Shifted, no other effects | 3.74 MiB | 76.68 MiB |
| Locked + filtered AO/TAA/SSGI | 2.93 MiB | 148.32 MiB |
| Shifted + filtered AO/TAA/SSGI | 3.74 MiB | 149.13 MiB |
| Locked + filtered AO/TAA/DoF | 2.93 MiB | 143.79 MiB |
| Private 691 × 343 reflection with live TAA | 0.68 MiB | 45.93 MiB |

The largest measured live peak remained under the 152 MiB joint limit
and each reflection context remained under 8 MiB. Separate fault
receipts include the deliberate budget injection and show the releases.
[Cost fixture receipts](cost-preflight.json) · [History and capture receipts](history-and-recovery.json).

## Windows performance

RX 7900 XT, 1920 × 1061, Release Vulkan, logical processor 7. The approved measurements produced 26 valid timed runs out of 27 attempts. The fourth locked AO/TAA/SSGI pair stopped on its On run when the Runtime presented no frame for 15 seconds and returned 2. The pose-shifted AO/TAA/SSGI group was unreached. The invalid run and the first 26 runs were retained.

| Group | Valid pairs | Median paired whole-frame GPU p95 increase | Mirror pass p95 | Deferred Blend p95 Off/On |
| --- | ---: | ---: | ---: | ---: |
| Locked, other effects Off | 5/5 | +1.262 ms | 1.449 ms | 0.282 / 0.296 ms |
| +25 cm, other effects Off | 5/5 | +1.376 ms | 1.922 ms | 0.296 / 0.293 ms |
| Locked, filtered AO/TAA/SSGI active | 3/5 | +1.374 ms (partial) | 2.001 ms (partial) | 0.512 / 0.475 ms (partial) |
| +25 cm, filtered AO/TAA/SSGI active | 0/5 | — | — | — |

The pass is an individually timed interval. The frame increase is the median
of whole-frame p95 differences inside the adjacent pairs. Acceptance applies
to five valid pairs per group and a 2.00 ms frame-increase ceiling. The
locked mirror added 99 draws and 565,371 triangles. The shifted mirror added
108 draws and 660,500 triangles. The pass costs are kept separate from the
paired frame delta.
[Paired raw receipts](paired-receipts.json) · [Stop record](paired-stop.json).

The formal default-Forward Windows gate reported **FAIL** with exit 4, using the existing baseline `10556ff22496`.
`cpu_active_ms` was 2.15170 against 2.04070, a +0.11100 change with tolerance 0.10204.
`zones.RenderGraph` was 1.37060 against 1.23440, a +0.13620 change with tolerance 0.10000.
`zones.Renderer` was 1.41560 against 1.27300, a +0.14260 change with tolerance 0.10000.
The RenderGraph interval is included in Renderer. These three gate metrics
are reported separately. [Official JSON](windows-gate.json) · [Exit receipt](windows-gate-receipt.json).
The first invocation could not satisfy the idle check and exited 3 before collecting samples. The second used the unchanged formal protocol. [Initial exit receipt](windows-gate-initial-receipt.json) · [Initial stderr](windows-gate-initial-stderr.log).
The complete raw measurement archive is `C:/atl183-evidence/windows-raw.tar.gz` on the reference desktop.

## Human visual review

Pending. Review parallax between poses, awning occlusion above the
arch, and interior visibility in the two right-pane comparisons.
