# Bistro Unity · Trace reach study

[Spec 0195](../../specs/0195-deferred-ssgi-trace-reach.md) · [Plan 0195](../../plans/0195-deferred-ssgi-trace-reach.md) · [Numbers, events and hashes](study.json)

The study tests why the current SSGI response differs. The global changes
below are disposable RenderDoc replay controls. No result here measures the
proposed selective continuation or its cost.

![Unity views and matched-area changes when SSGI is enabled](comparison.jpg)

## Fixtures and measurement

Use 1920 × 1080 frames with AO enabled, camera TAA and DoF disabled. Unity
HDRP DX11 uses the P2.2 UA and UH pairs from BistroExterior and
BistroInterior_Wine with the captured four indoor fills. Each Unity arm
uses frame 96. Atlantis Vulkan uses P2.2 H02/H03 and P5.2 ZTestWarm04/05
with real SSGI Off partners. Exterior Atlantis captures predate 60d319a5.
Both GI fragment binaries matched the fresh 60d319a5 compilation byte
for byte on all four views. In each pair the Atlantis pre-GI HDR was
identical to Off. Use a fresh matched base for implementation.

| View | Unity reprojection / last filter / lighting | Atlantis trace / compose | Frozen mask |
| --- | --- | --- | --- |
| 02 scooter | 8864 / 9000 / 10792 | 25951 / 25972 | [1,642,816](02-mask.png) |
| 03 terrace | 7910 / 8046 / 9838 | 25475 / 25496 | [1,650,485](03-mask.png) |
| 04 bar | 40815 / 40951 / 42743 | 24335 / 24356 | [1,778,759](04-mask.png) |
| 05 dining | 25825 / 25961 / 27753 | 24335 / 24356 | [1,672,397](05-mask.png) |

White pixels in each top-left-origin mask select stable, depth- and
normal-matched non-emitting IBL surfaces. For the mask SHA-256, decode to
one byte per pixel, white = 1, black = 0, row major. Intersect with the
half-open box in the JSON. Compare scene-linear RGB before TAA and Blend.
Use Y = 0.2126 R + 0.7152 G + 0.0722 B. Each percentage is
100 × (sum Y On / sum Y Off − 1) within that engine and area. Effective
coverage counts pixels where |Y On − Y Off| exceeds 1% of the area's Off
median Y. This measures visible change in HDR, not ray hits. For delivery
MAE, compare the full decoded RGB8 image to the original Unity NoDOF PNG,
using the P5.2 cameras with TAA active, frame 63 for 04 and 62 for 05.
The local scenes and RDCs remain outside Git.

## Observations

| Area · JSON key | Unity | Atlantis | All rays 3 m / 24 steps | All rays 6 m / 48 steps |
| --- | ---: | ---: | ---: | ---: |
| 04 red wall · wall | −11.66% | 0.00% | −0.06% | −2.95% |
| 05 ceiling · ceiling | −19.16% | −0.09% | −0.19% | −0.65% |
| 04 bar wood · wood | −12.31% | −9.10% | −12.57% | −13.74% |
| 05 wall corner · corner | −27.71% | −2.11% | −2.79% | −3.28% |
| 02 menu · menu | −2.23% | +3.43% | +5.60% | +9.52% |
| 03 shaded facade · awning | −8.38% | +0.01% | +0.12% | +0.37% |

**Unity.** Zero the reproject dispatch's previous colour sample, reflection
atlas sample and ambient SH evaluation separately. The atlas change left
reprojection, filtered indirect and final deferred HDR byte-identical.
Removing all three contributions yielded zero current reprojection RGB.
Across the full matched indoor regions, ambient SH accounted for 96.05%
and 95.58% of that unfiltered luminance. These percentages do not describe
the final frame. Dimmer accepted screen samples still replace some of the
bright fallback.

With the captured denoiser histories held fixed, zeroing current input
reduced the final filtered signal by only about 0.5%. There are two
temporal stages. In a separate control, invalidating both GI denoiser
history reads by clearing their samples including history count gave
−11.30% and −18.87% at the wall and ceiling. Forcing fallback for all
reprojections in the same control gave −1.37% and −1.58%. These are
single-frame interventions. The screen-hit colour source still uses
previous camera colour. No conclusion about moving-frame stability follows.

**Atlantis.** Diagnostic trace outputs recorded one first termination per
ray. Count four directions at each matched odd-coordinate receiver in a
2 × 2 block. On the wall, 98.75% of 13,284 directions exhausted the range.
On the ceiling, 87.04% of 55,968 did so. In full resolution 99.94% and
83.16% respectively had zero positive trace samples across all nine taps.
At the 05 corner, 53.20% passed reconstruction and 12.89% of the area
reached the correction limit. Removing that limit moved the corner to
−3.00% and left wall and ceiling nearly unchanged.

The global distance controls also move sample locations and change distance
falloff. Reverting just the 6 m / 48-step falloff to the old 1.5 m support
gave 0.00% on the wall and −0.12% on the ceiling. At 6 m / 48 steps 82.3%
and 73.9% of directions respectively stopped at the thickness test. A
failed crossing can be a foreground edge. Never count that event alone as
valid occlusion. Baseline buffers were verified again after removing each
group of replay replacements.

The optional distance estimates in the JSON use stable depth neighborhoods
at both ends, reconstructed from quantized Unity hit coordinates and scaled
into Atlantis scene units. They exclude many silhouettes and use different
ray directions from Atlantis. They cannot establish a true ray length
distribution or predict an implementation pass.

Amazon Lumberyard Bistro · BistroInterior_Wine and BistroExterior ·
[NVIDIA ORCA](https://developer.nvidia.com/orca/amazon-lumberyard-bistro) ·
[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
Scene conversion, rendering, labelled crops and luminance comparisons.
