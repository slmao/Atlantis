# Spec 0171 implementation evidence

Product revision `0ba932d0eb326be69d6bec588db67842bd8503ee`, built from the
merged design in [#507](https://github.com/slmao/Atlantis/pull/507). Windows
Release, MSVC 1951, AMD Radeon RX 7900 XT. The locked camera matrices, registration,
fill positions, exposure and Unity settings are in the [study](../README.md).
The independent verification harness changed only the viewport camera matrix
and optional frame readback. The formal gate used the uninstrumented product
executable and the standard scene and configuration.

## Locked frames

![02 Unity, Atlantis Off and On](02-full.jpg)

![04 Unity, Atlantis Off and On](04-full.jpg)

[02 menu and correction](02-crop.jpg) · [04 fascia and correction](04-crop.jpg)

The pre-exposure does not change between these Atlantis samples. Values use
linear HDR from the main render target and the SSGI composition colour,
before transparency, TAA, bloom and output. Readback is half-float RGB at the
registered coordinates. See [all boxes and RGB values](hdr-measurements-v4.json).

| View and sample | Mean Y Off | Mean Y On | Mean Y change | Pixel coverage over 1% of median Off Y |
| --- | ---: | ---: | ---: | ---: |
| 02 menu face | 0.00500058 | 0.00506820 | +1.352% | 10.10% |
| 02 sunlit paving | 0.249222 | 0.249330 | +0.044% | 1.39% |
| 04 dark bar fascia | 0.0581684 | 0.0588856 | +1.233% | 53.95% |
| 04 fill-lit wall | 0.0987594 | 0.0987594 | 0.000% | 0.00% |

The menu clears the coverage threshold narrowly. The fascia gains local bounce.
The current interior fixture has no ambient environment, so this is a positive
addition to its current lighting. Unity HDRP's normal On/Off change is negative
in that sample because its visible estimate replaces a different ambient
fallback. Lighting and material differences remain visible in the whole frame.

| RenderDoc stage | 02 | 04 | Result |
| --- | --- | --- | --- |
| Last captured opaque draw | E18503 | E18158 | Primary HDR and two RGBA16F records with main D32 |
| Trace | E18522 | E18177 | Current HDR, depth and donor/receiver record → half-resolution estimate and confidence |
| Diffuse composition | E18541 | E18196 | HDR plus the signed difference of current diffuse estimate and fallback, before blended draws |
| Output transform | E22371 | E20920 | Post-processing uses the composed HDR branch |

Raw [02 event and texture receipt](02-on-v4-pipeline.json) and
[04 event and texture receipt](04-on-v4-pipeline.json) identify each binding,
format and intermediate export. Captures are local to
`D:/bistro-ssgi-design/implementation/rdc/02-on-v4_frame37.rdc` and
`D:/bistro-ssgi-design/implementation/rdc/04-on-v4_frame220.rdc`.
In the [04 AO/TAA frame](04-on-ao-taa-coexist-pipeline.json), E18199 writes
the diffuse composition, E18215 reads it for TAA, and E18229 composes blends
after TAA. The capture is `04-on-ao-taa-coexist_frame218.rdc` in the same folder.

## Motion, persistence and fallback

The routes use 16 warm-up frames, 24 still, 48 slide and 24 held frames over
0.22 Unity m camera-right, scaled by each view registration. Review sequences
with sample frames 23, 47, 71, 72, 79 and 95 are available for
[02 Off](02-off-motion.jpg), [02 On](02-on-motion.jpg),
[02 On with TAA](02-on-taa-motion.jpg), [04 Off](04-off-motion.jpg),
[04 On](04-on-motion.jpg) and [04 On with TAA](04-on-taa-motion.jpg).
At held frame 8, 0.97% of 02 and 0.00% of 04 tracked pixels exceed four luma
levels against the last-eight-frame median, both below 5%. The AO/TAA-enabled
04→02 pose cut and the cold 02 pose produce identical frames in the 04 fixture.
This changes the camera matrix while the scene remains the 04 fixture.

The normal Authoring Apply/Save/reopen flow produced the same On PNG and
restored the Off PNG byte for byte on both fixtures. Off matched merged main
with AO and TAA enabled at matching capture indices, and both delivered day
views matched their previous PNG digests. [Image and cut receipts](image-receipts.json)
· [Off regression digests](off-regression.json).

In the desktop Editor, enable **Screen-Space Indirect Light** in the selected
camera's Inspector, Apply, then Save. The locked viewport override uses that
scene camera's setting. The saved and reopened Editor each exported the same
locked On PNG. [Saved property](editor-saved-property.json) ·
[Reopened property](editor-reopened-property.json).

The controlled scene shows red bounce from a lit matte shelf into the adjacent
wall. In the fixed wall box, an ineligible blocker reduced the red code-value
change from 197,382 to 87,668. The remaining signal is above the blocker. An
IBL run using the same geometry showed a reduction in green and blue. The
amplified maps show visible bands in the deliberately simple geometry. Moving
the donor out of view resulted in an identical Off/On PNG. A separate lateral
route shows the named shelf leaving the camera while a strip of the wall
stays visible. The final same-pose On and Off PNGs match byte for byte.
[Controlled surfaces](controlled-surfaces.jpg) · [sample counts](controlled-surfaces.json)
· [lateral route](donor-exit.jpg) · [projection and RGB receipt](donor-exit.json).
At that final pose, the On trace at E84 has zero positive confidence pixels.
On composition E102 matches Off opaque E78 exactly in half-float HDR across
the full frame, including the uncovered receiver strip.
[HDR comparison](donor-exit-hdr.json) ·
[Off replay](named-exit-off-v4-pipeline.json) · [On replay](named-exit-on-v4-pipeline.json).

Forced failure of the second auxiliary image allocation produced identical
Off/fallback captures at 1920×1080 and 1919×1079. The runtime kept the
On camera preference and reported its fallback. A reduced terrace fixture
with the installed planar glass receiver, a directional shadow and one
local point shadow captured SSGI both ways with AO and TAA enabled. Per-case
real Vulkan tests for loaded colour/depth and depth-write behavior passed.
The grouped GPU invocation hit a Win32 Platform shutdown assertion. The
applicable CTest entries passed in separate processes.

## Performance and residual checks

The stock product gate selected the change and ran one 60-second preheat plus
five runs on logical processor 7. It returned **FAIL**, exit **4**, against baseline
`10556ff22496` with the existing tolerance. RenderGraph increased from
1.2344 to 1.3484 ms (+0.1140 ms) and Renderer from 1.2730 to 1.3941 ms
(+0.1211 ms). The first zone is inside the second. Total active CPU stayed
within tolerance (2.0407 to 2.0923 ms), and draw and descriptor-write counts
matched. Graph compilation and pass recording have yet to be measured
separately. Draw and shadow recording rose by 0.0745 and 0.0376 ms respectively,
each below its individual 0.1 ms floor. The shared graph executor now checks
for auxiliary colour attachments even with SSGI Off. Compilation also uses a
different signature for ordinary draw calls. The verdict alone cannot
attribute the increase to either difference.
[Raw gate verdict](formal.json) · [Candidate and exit receipt](formal-receipt.json)
· [Applicability](applies.txt).

Actual successful Vulkan image allocations for one 1920×1080 active On
context add 61.44 MiB over Off, including 8.81 MiB for the resident sampled
depth. An independent capture with window resize and actual frees reached
122.88 MiB of live SSGI allocations. The difference of peak tracked image
allocations was 60.61 MiB (167.52 MiB On and 106.91 MiB Off). These are image
allocation sizes recorded at Vulkan allocation and free calls.
[Allocation and free timeline](vulkan-allocations.json)
· [Capture and failure-injection receipt](allocation-capture-receipts.json).

All five alternating pairs per view conformed to the approved Windows method.
Each state discarded 120 frames and measured 300 at 1920×1080 with AO and TAA
Off. The paired increment is the median of per-pair whole-frame GPU p95
differences. The columns below report separate medians of per-run stage p95s.

| View | Whole-frame GPU p95 increment | Opaque Off → On | Trace On | Composition incl. blends | Nested blend draws |
| --- | ---: | ---: | ---: | ---: | ---: |
| 02 scooter | −2.2502 ms | 6.8300 → 3.5622 ms | 0.2936 ms | 0.6965 ms | 0.4284 ms |
| 04 bar | +0.6252 ms | 2.2096 → 1.7826 ms | 0.4072 ms | 0.7597 ms | 0.4667 ms |

Both meet the +2.50 ms enabled budget. The enabled opaque path culls geometry
outside the view before selecting materials. Median draw count fell from
5,492 to 3,413 in 02 and from 3,751 to 3,110 in 04. The negative 02 net result
includes those saved draws. Composition already includes the nested blend
interval and the stage p95s should not be added to infer a whole-frame cost.
[Paired summary](paired-gpu-summary.json) · [raw runs and route receipts](paired-gpu-receipts.zip).
