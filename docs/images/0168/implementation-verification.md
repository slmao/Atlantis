# Spec 0168 · Windows PC verification

Render candidate `d588c51d455eda11589ac72f7c176061172ba69c`, Release Vulkan,
AMD Radeon RX 7900 XT, Ryzen 7 9700X, Vulkan 1.4.359, driver 2.0.416,
FIFO 60 Hz. Windows-only verification. [AO design](../../specs/0168-screen-space-ambient-occlusion.md)
and [RenderGraph correction](../../specs/0169-sampleable-color-render-graph-targets.md).

## Locked images

- [1920×1080 AO Off and On views](locked-views.jpg)
- [Contact crops, AO visibility and HDR values](contact-regions.jpg)
- [Both delivered daytime cameras with default Off](off-day-regression.jpg)
- [Exact primary and secondary sample values](locked-regions-hdr.json)

The 03 daylight fixture uses the existing authored environment. The 04
fixture from #502 opens through the Bistro alias with no indirect lighting.
Original 04 On and Off match bit for bit. This is the direct-only control.
The 04 AO validation and timing fixture uses the same pose, materials,
exposure and all four capture fills, and adds one fixed existing warehouse
IBL to both states. Its contact decals stay absent. Studio IBL was also
sampled on the way to the final fixture, where the center stool HDR change was
−0.26%. The authoring change does not update the shipped environment.

| View and sample | Off HDR Y | On HDR Y | Change |
| --- | ---: | ---: | ---: |
| 03 planter contact, primary | 0.01148 | 0.00859 | −25.18% |
| 03 sunlit paving | 0.25794 | 0.25794 | 0.00% |
| 04 center stool contact, primary | 0.27929 | 0.26745 | −4.24% |
| 04 open floor | 0.31631 | 0.31631 | 0.00% |

Samples use mean linear Rec.709 Y in the R16G16B16A16_FLOAT main draw output,
before bloom and output transform. The 03 enabled events are E23066 camera
depth, E23080 evaluate, E23095 resolve, and E59697 last main draw. The 04 events
are E14868, E14882, E14897 and E40010 respectively. Off renders declare none
of these AO passes. The 04 On screenshot gains modest floor contact under the
leg. RenderDoc shows neutral visibility in both protection regions.

Save/reopen reproduces enabled output per camera. A second camera in the same
scene keeps its own Off value. Resetting and reopening Off matches each
fixture's corresponding Off output pixel for pixel. Both delivered 1920×1061
day views match the previously accepted outputs from #500 byte for byte.
The point-shadow sampler limit handling follows the maintainer's instruction
to preserve point shadow and omit AO for that combination.

## Vulkan and allocation checks

The windowed and independent offscreen paths produced the locked images with
Vulkan Validation Layers enabled. Normal headless GPU golden tests passed
158 cases with one skipped, after rerunning from the expected executable
working directory. The image CPU suite passed 53 cases and RenderGraph
passed 133 cases. The authoring and managed schema checks from the first
implementation commit cover the default camera, invalid enum and saved
data. The locked fixture saves, applies and reopens through the shared
Editor authoring endpoint.

[Allocation trace summary](device-local-allocations.json)
records the actual sizes passed to successful Vulkan device-local
`vkAllocateMemory` calls, summed from allocation and free events in a
temporary verification build of the same renderer code. Timing used the
unmodified production executable, which was restored and hash-checked.
Driver-private heaps are outside these image allocation totals.

| State | Device-local AO allocation |
| --- | ---: |
| Off | 0 B |
| Single 1920×1080 context, 17.80 MiB pixel payload | 20,791,312 B · **19.83 MiB** |
| Window plus independent 1920×1080 offscreen capture | 41,582,624 B · **39.66 MiB** |
| 1919×1079 resize and same-size independent capture peak | 41,582,624 B · **39.66 MiB** |

Each 1080p context allocates 9,240,592 B for D32, 2,637,824 B for the
half-size visibility target and 8,912,896 B for the full-size target.
The odd extent uses the same aligned allocation sizes. Injecting failure
for the camera depth allocation restores the normal Off image byte for
byte in both fixtures while the saved setting remains On. Two transient
color allocations in the failure probe are freed by fallback.

The isolated terrace coexistence fixture rendered distinct AO Off and On
frames while directional shadows, an active point-shadow atlas and the real
planar pane were live. Its validation stderr is empty. The larger untrimmed
planar fixture returned the fallback warning and restored the Off image. The
resource or pipeline cause of that broader fallback has not been isolated.
The current viewport, capture and fixture logs are in
`D:/bistro-ao-design/implementation/coexistence-isolated` and
`D:/bistro-ao-design/implementation/coexistence-rerun`.

## GPU time

Each PC AO view has five alternating Off/On pairs. Each state used 120 warmup
frames and 300 measured frames. The run used one 60-second preheat. Pass time
is the median of the On pass p95 values over the five pairs. Whole-frame
deltas come from paired GPU frame p95 measurements.

| View | Off p95 median | On p95 median | Median paired delta | Depth | Evaluate | Resolve | ≤2.00 ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 03 terrace | 12.681 ms | 17.919 ms | **+5.235 ms** | 5.067 ms | 0.173 ms | 0.212 ms | Fail |
| 04 bar | 4.097 ms | 5.491 ms | **+1.394 ms** | 0.784 ms | 0.137 ms | 0.361 ms | Pass |

The terrace prepass rasterizes 2,411 opaque items in the captured view.
The bar prepass rasterizes 1,723. The added camera depth pass dominates the
outdoor cost. A conservative AO camera-frustum rejection using the existing
bounds is a candidate for focused measurement. Keep the paired samples and
run another budget only after authorization.

## Formal Windows performance gate

[Raw verdict](windows-gate.json) · [Candidate receipt](windows-gate-attempt.json)
· [Applicability](gate-applies.json) · [Per-pair GPU results](paired-summary.json)

**FAIL, exit 4.** The original policy and baseline selected the change and
the run was comparable and conformant. The baseline revision is
`10556ff22496`. The gate ran its 60-second preheat and five pinned runs.
`cpu_active_ms` increased from 2.0407 to 2.1453 ms, +5.13% against 5.00%.
That is 0.002565 ms beyond its tolerance. Other deciding metrics passed.
The draw recording interval is inside RenderGraph, which is inside Renderer.
Their increases are overlapping observations. No specific Off-path cause
has been isolated from the formal measurements.

## Evidence locations

On the reference workstation, `D:/bistro-ao-design/implementation/candidate-visual`
contains the actual PNGs, open/apply/save receipts and per-view SHA-256.
`D:/bistro-ao-design/implementation/candidate-rdc` contains the On RenderDoc
frames, resource/event indices and raw HDR and visibility buffers. The matching
Off RenderDoc raw buffers come from `implementation/rdc-warehouse`; the
final candidate Off PNGs are identical and only the optional strength
changed after that capture. `D:/bistro-ao-design/atl-locked-rois.json` records
the pixel sample boxes. The root's `03-settings.json` and `04-settings.json`
hold the view matrices and four indoor fill parameters. Raw GPU series are
in `D:/bistro-ao-design/implementation/measurements/pairs`.

Human visual review is pending. The two failed performance conditions keep
the PR in draft.
