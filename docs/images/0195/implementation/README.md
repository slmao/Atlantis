# Bistro Unity · Deferred SSGI continuation trial

[Spec 0195](../../../specs/0195-deferred-ssgi-trace-reach.md) · [Plan 0195](../../../plans/0195-deferred-ssgi-trace-reach.md) · [ADR 0236](../../../adr/0236-deferred-ssgi-trace-reach.md) · [Frozen views](../README.md) · [Measurements and hashes](results.json)

**Stop at Plan 0195 step 3.** Neither setting meets both R4 indoor targets.
Keep the existing 1.5 m trace. The product shaders, tests and goldens remain
unchanged. The maintainer authorized the trial in the implementation
conversation on 2026-12-14 after [design PR #557](https://github.com/slmao/Atlantis/pull/557)
merged at `ebfdfe41164b159447535e36060e3ae2f7d41bc8`.

![SSGI response on the red wall and the dining room ceiling](comparison.jpg)

## Static image decision

Each percentage is 100 × (sum of linear HDR luminance On / sum Off − 1)
on the same masked surface within each engine. Coverage counts matched
pixels where the absolute luminance change exceeds 1% of the area's Off
median. Use [the frozen boxes, cameras and masks](../study.json).
The study digest uses the Git blob bytes.
A gain is a reduction in the absolute distance to Unity's signed response.
All gains below are percentage points.

| View and area | Unity | Base | One direction | Two directions |
| --- | ---: | ---: | ---: | ---: |
| 04 red wall | −11.656% | 0.000% | −4.943% | −7.276% |
| 05 ceiling | −19.158% | −0.088% | −0.135% | −0.206% |
| 02 menu | −2.228% | +3.430% | +3.430% | +3.430% |
| 03 awning | −8.383% | +0.014% | −0.016% | −0.017% |
| 04 wood | −12.309% | −9.101% | −9.101% | −9.101% |
| 05 corner | −27.715% | −2.112% | −2.174% | −2.178% |

| Area | Directions | Gap gain / minimum | Coverage before → after | Coverage gain / minimum | R4 area |
| --- | ---: | ---: | ---: | ---: | --- |
| 04 wall | 1 | 4.943 / 1.000 | 0.000% → 98.440% | 98.440 / 5.000 | Pass |
| 04 wall | 2 | 7.276 / 1.000 | 0.000% → 99.909% | 99.909 / 5.000 | Pass |
| 05 ceiling | 1 | 0.047 / 0.500 | 1.915% → 2.526% | 0.610 / 5.000 | Fail |
| 05 ceiling | 2 | 0.118 / 0.500 | 1.915% → 4.461% | 2.546 / 5.000 | Fail |

All four named control areas stayed within the 0.25 point allowance.
A grid is visible in the wall response with one direction. The second
direction reduces it. Other surfaces can also change substantially. The
04 matched `lit` area went from 0% to −7.40% with two directions. This
area is distinct from the original 0171/0182 bright-control fixtures.

## Where the rays went

The trial kept all four near rays. Only receivers with no positive near
weight could continue eligible rays in phase order. Each continuation used
eight equally spaced probes after 1.5 m up to 6 m, with four bisections
at the first sampled crossing. Failed crossings stopped the ray. Distant
confidence used negative trace alpha and the original nine-tap filter
gave any stored positive sample priority before rejection.

| Half-resolution rays, two directions | 04 wall | 05 ceiling |
| --- | ---: | ---: |
| Started | 6,642 | 26,911 |
| Camera or screen exit on the forward march | 151 | 6,629 |
| Clear depth on the forward march | 0 | 6,594 |
| No crossing by 6 m | 919 | 1,132 |
| Invalid refinement | 0 | 136 |
| Bracket exceeded thickness | 2,464 | 10,906 |
| Depth step, distance, plane or facing rejection | 83 | 493 |
| Zero weight | 0 | 3 |
| Positive weight | 3,025 | 1,018 |

Only 3.78% of continued ceiling rays reached positive weight. The wall
reached 45.54%. A thickness rejection cannot establish occlusion. The
ceiling had 1,015 half-resolution locations with stored distant confidence.
Reconstruction changed 14,806 full-resolution RGB pixels inside that box.
Only 4.461% of the matched area exceeded the coverage threshold with GI on.
A tiny change and a useful response count differently.

The source bounds per half-resolution receiver are 48 near traversal
loads plus 8 or 16 forward probes and 4 or 8 refinement probes, for 60 or
72 total. Depth normals add up to four neighbour reads per evaluation.
There is one receiver evaluation and up to four near and one or two new
donor evaluations, at most 24 or 28 neighbour reads. These bounds exclude
receiver eligibility and composition. They are independent of GPU timing.

## Reproduction and safeguards

1. Build Release x64 on Windows with MSVC 19.51 and Vulkan SDK 1.4.357.0.
   The host has an RX 7900 XT with driver 32.0.32029.2010. RenderDoc reported
   AMD. Validate the trace and both Deferred composition variants with
   `spirv-val --target-env vulkan1.0`. Forward trace and composition matched
   the base byte for byte. Run `atlantis_runtime_gpu_tests.exe "[reach]"`
   with a live viewport on each local trial before evaluating the four views.
2. Use the existing P2.2 H02/H03 and P5.2 ZTestWarm04/05 Vulkan captures,
   1920 × 1080, AO on, TAA and DoF off. These are frozen GPU replays.
   Both original GI modules matched the freshly compiled merged base.
   Replay base, then the one-direction trial and the two-direction trial.
   Substitute only trace and AO-aware composition. For each frame match the
   scene digest, D32, shading, payload, surface, AO and pre-GI HDR. The
   pre-GI RGB matched the separate real GI Off frame. Use Unity only as the
   reference. Remove replacements and recheck the original buffers.
3. Compare raw half-float RGB bits for all full-resolution pixels with a
   positive base alpha anywhere in the cross, and verify fallback with no
   support. Each trial preserved all 3,282,540 protected pixels across four
   views, every positive near record and all unsupported pixels. The
   `mixed` count in [results.json](results.json) includes pixels with both
   confidence signs in the footprint.
4. Count per-direction outcomes in separate diagnostic replays. The final
   diagnostic alpha matched measured trace alpha in all eight comparisons.
   Two detailed breakdowns agreed. An earlier coarse diagnostic gave a
   different reason for one rejected ray at half pixel (371,176) in 04
   with one direction, outside the reported boxes. The decision, coverage
   and positive-weight classifications were unchanged.
5. The 641 × 401 GPU fixture passed 190 assertions per setting with fatal
   Vulkan validation enabled. A matte floor affected a wall beyond the near
   limit. An intervening metal plane or out-of-range floor left the sampled
   strip unchanged. Toggling Off restored the viewport. Separate analytic
   depth probes exercised near, distant, off-range, clear and blocked rays.
   The near-hit controls were sensitive to angle and depth quantization.
   Initial 20 m and 9 m receiver poses missed the near sample. A closer
   grazing pose produced near hits. An analytic depth step only models
   already-written Mask depth.

The first 04 replay checks observed single-pixel input drift. Read all GI
inputs and outputs at the composition event together and require matching
hashes before comparing. Excluded attempts included (494,404) and
(1792,80), outside the target wall. The test harness also encountered two
access violations during hidden-window and verbose readback attempts and
a helper escaping error. The final run required a live target and compared
the restored buffer as a boolean. Catch2 emitted an SEH filter cleanup
message at exit. Both completed runs returned 0 with no Vulkan validation
warning or error. Original logs, binaries, patches and raw buffers stay
with the local captures.

## Stop and rollback

Neither setting advanced to step 4. There was no preheat, no timed run
and no formal performance verdict. The rejected shader diff would select
the Windows gate. The evidence-only diff does not. Delivery TAA MAE,
motion, complete exclusion and original receiver fixtures, resource and
capture recovery, full native, headless and golden suites and human
visual approval remain unevaluated for these trials. After restoring the
product, the Release build succeeded and all five rebuilt GI fragment
binaries matched the merged base.

Amazon Lumberyard Bistro · BistroInterior_Wine and BistroExterior ·
[NVIDIA ORCA](https://developer.nvidia.com/orca/amazon-lumberyard-bistro) ·
[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
Scene conversion, rendering and luminance analysis.
