# Spec 0170 PC implementation verification

Product code `7a744708`, final verification revision `086fae89`. Windows
Release, MSVC 1951, Radeon RX 7900 XT, Vulkan. The Windows formal gate uses the
plain product binary. The locked motion probe changes only the supplied camera
route and optional presentation readback. Its paired performance runs use the
same motion schedule in both states with readback and validation disabled. No
probe code is in the product commits.
The probe receipts embed design-base revision `bdf97d0e` with a dirty flag
because CMake configured before the implementation commit. The renderer and
shader code used for the probe matches `7a744708`. The probe executable and
shader inputs are identifiable by the [recorded SHA-256 hashes](pair-build.json).

## Images and state

[Both locked frames](locked-views.jpg) · [Tracked On/Off animation](tracks.gif)
· [Motion region crops](motion-regions.jpg) · [Exact metrics](acceptance.json)
· [Per-sample and registration data](metrics.json).

Use the [design camera matrices and schedule](../README.md). At 1920×1080,
after 16 warmup frames record 24 stationary, 48 sideways, and 24 settled.
Displacement is 0.13747 Atlantis metres along camera right, with fixed orientation,
scene, exposure and AO Off. The settling control compares to the median of the
last eight settled frames. The AO On terrace repeat uses the same route.

| Locked sample | Motion-time adjacent ΔY reduction | Rest added ΔY / 255 | Settled gradient vs Off | Eighth held frame >4 levels |
| --- | ---: | ---: | ---: | ---: |
| 02 wheel hub and rim | 28.64% | 0.150 | 115.14% | 0.71% |
| 03 railing | 35.33% | 0.862 | 104.99% | 4.16% |
| 03 awning tip | 51.93% | 0.343 | 105.46% | 1.57% |

All specified sample thresholds pass. Fine railing detail still shows the
largest initial settling residue, with 19.22% over four levels at the first
final-pose frame before falling to 4.16% on the eighth held frame. The 03→02
cut frame is byte-identical in decoded RGB to a fresh 02 start with its own
history. With the camera fixed, a separate test translated one draw by 0.15 m.
History was valid before the move, invalid on frame 12 when the draw moved and
valid on frame 13 with the draw held at its new position. [Moving draw trace](moving-draw.json).

No existing textures or scene setups were modified. The render
reuses D32, uses a cross of adjacent depths for thin foreground features and
reduces jitter amplitude to 0.22 of the centered eight-phase sequence. Small
screen displacements can retain locally color-clamped history across subpixel
coverage changes. Larger disocclusions reject history. Bounded luma detail
restoration keeps settled edge contrast.

Both locked Off captures, restoration after On, and independently reopened
capture match the merged-AO baselines. In the Windows Editor App, the Bistro
test camera starts unchecked. Checking Temporal Antialiasing, clicking Apply
and Save writes `temporal_antialiasing=1`. A new Editor process reopening that
source shows the checkbox checked. The independent authoring round trip also
verifies the cold screenshot stays deterministic. Off with AO On is
byte-identical against merged-AO main for
both locks. The two delivered daytime views are exactly restored by default
Off. Injected history allocation failure falls back to the original output
at 1920×1080 and 1919×1079. [Save/reopen hashes](stills.json) · [AO and day regression hashes](regression.json).

## Vulkan graph

The terrace AO/TAA RenderDoc capture shows E21454 camera AO depth, E21468 AO
evaluation, E21483 AO resolve, E54285 TAA resolve, E54299 the color copy at the
start of blended composition, and E58129 output transform. TAA reads main HDR,
main sampled D32, and `taa_history_1`, then writes `taa_history_0`. Blend uses
the resolved color and the main depth as a loaded read-only attachment.
[Capture path, events and formats](pipeline.json).

The four locked 96-frame runs, the separate terrace AO On run, windowed and
independent offscreen captures, odd extent, resize, injected fallback, and the
reduced AO + local shadow + planar fixture produced no Vulkan validation errors.
The expected allocation-failure warning is preserved. Native scene/authoring
and C# conformance, Editor camera defaults and headless smoke, RenderGraph,
Vulkan barrier, renderer, cut/math and GPU image tests passed. The GPU suite
passed 158 tests with one skip. The initial tests identified stale schema and
transition expectations. Those were updated and rerun, including regenerating
the C# vectors from the native codec.

## Actual device-local images

At 1920×1080 each history or composition image allocates 16,809,984 bytes.
The three images add **48.09 MiB** in a steady window. Sampled D32 replaces a
9,240,592-byte ordinary D32 with the same allocation size. Comparing equal
Off/On captures, the window plus independent capture and resize exercise peaks
at an additional **105.00 MiB** across the traced depth and HDR images. The
recorded TAA-image-only peak including both sampled depth images is 119,341,088
bytes. These are successful Vulkan `vkAllocateMemory` sizes, excluding driver
private allocations. The 1919×1079 resize retains the same alignment sizes.
The trace ends with the window still owning its current targets. Capture and
replaced resize resources appear as explicit frees. [Allocation trace summary](allocations.json).

## PC timing

The RX 7900 XT run used one 60-second preheat and five alternating pairs per
view. Each state used 120 warmup and 300 recorded frames at 1920×1080.
Bistro camera poses match within each pair, AO stays Off. The compositor
timestamp includes the copy and existing transparent draws. Pass times are
reported separately from whole-frame p95 deltas.

| View | Off p95 | On p95 | Median paired frame p95 Δ | Resolve p95 | Blend/composite p95 | 1.25 ms budget |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| Scooter | 13.152 ms | 13.292 ms | **+0.129 ms** | 0.162 ms | 0.261 ms | Pass |
| Terrace | 12.765 ms | 13.059 ms | **+0.269 ms** | 0.157 ms | 0.258 ms | Pass |

[Raw paired results](paired-summary.json) · [Pair receipts](pair-attempts.json)
· [Motion-probe and SPIR-V hashes](pair-build.json).

Formal `atlantis_runtime --gate --json` returned **PASS, exit 0**.
CPU active was 2.0407 ms baseline and 2.0868 ms candidate (+2.26%).
[Raw formal result](windows-gate.json) · [Formal receipt](windows-gate-attempt.json)
· [Applicability](gate-applies.json).

## Review

Maintainer visual review is pending. The rail's first settled frame and the
wheel and awning edges during the slide are the most useful review cases.
Raw logs, native `.rdc`, uncompressed-motion PNGs, camera routes and executable
receipts are under `D:/bistro-taa-design/implementation`.
