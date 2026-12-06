# Bistro camera LUT study

## Unity binding and one-variable control

Unity 6000.3.30f1, HDRP package `eb479e583536`, DX11, 1920×1080. The original
captures come from `D:/BistroUnity/Logs/RenderDoc/Bistro-DX11-NoDOF`. Both retain
the original physical lens and disabled depth of field. [Reference camera and
fill settings](capture-settings.json) are from `Camera-Positions.csv` and the
existing four interior fill lights. The measured camera exposure multiplier
is 0.0003858027339 (fixed 11.07681465 EV), and UberPost post exposure is 1.0.

| View | UberPost dispatch | Actual read and write bindings | Final camera blit |
| --- | ---: | --- | ---: |
| 02 Vespa | E11654 | t0 R11G11B10_FLOAT current HDR, t4 `GradingAndTonemappingLUT` RGBA16F 32³, u0 R11G11B10_FLOAT | E11700 |
| 04 bar | E46315 | Same formats, slots and byte-identical LUT | E46361 |

Original t4 is cached from earlier renders. Capturing a grading change on the
last render recorded `ColorGradingLUTBuilder` E11609. The original and neutral
runs dispatch the same compiled ACES variant and write the bound 32³ image.
The profile selects ACES with `useFullACES` false. The authored LUT contains
the grade and ACES mapping. Neutral changes contrast 30→0, saturation 20→0,
temperature −14→0 and lift/gain to identity. The LUT domain is Unity's LogC
encoding of exposed scene-linear RGB, and its SDR values are display-linear.
The final blit writes an `R8G8B8A8_SRGB` view. UberPost has already applied the
tone curve through the combined LUT. Unity HDRP source files are
`Runtime/PostProcessing/Shaders/UberPost.compute` and `LutBuilder3D.compute` in
the recorded project package cache.

The same-frame offline control reconstructs vignette and chromatic aberration
from the original shader bindings, then substitutes the captured neutral LUT
at the **same** LogC coordinates. Bloom is disabled in both original UberPost
dispatches. Reconstructed original differs from actual UberPost by 0.37 and
0.24 average sRGB8-equivalent channel codes in 02 and 04. Over 97% of linear
HDR output components are within one packed storage ULP. The first full-frame
panel uses this same-input pair at the UberPost stage. Fresh Unity captures
with TAA disabled in both variants are separate corroboration. Their authored
LUT is byte-identical to the original captures, and their camera HDR can vary
slightly between frames. [GPU events and resource digests](renderdoc-receipts.json)
· [CPU reconstruction comparison](unity-cpu-validation.json).

The measurements below use ΔE76 of the clipped display-referred sample medians
and linear Rec.709 mean Y. `Δab` in the raw stats is chromatic distance without
the CIELAB lightness component. Distinct rectangles for matched materials are
explicit in `roi.json`. The registered road sample keeps the same coordinates
to expose the shadow-coverage difference. [Boxes](roi.json) · [all sample data](roi-metrics.json).

| View / sample | Unity neutral→authored ΔE76 | Unity neutral→authored Y | Atlantis A / B / C ΔE76 |
| --- | ---: | ---: | ---: |
| 02 blue paint | 19.08 | 0.1722 → 0.1306 | 4.21 / 4.21 / **1.94** |
| 02 shadow road, matched shade | 17.63 | 0.1246 → 0.0882 | 23.45 / 18.64 / **18.19** |
| 02 sunlit stone | 3.61 | 0.7940 → 0.8462 | 14.31 / 14.31 / 14.31 |
| 04 red wall | 8.61 | 0.1240 → 0.0853 | 6.62 / 8.84 / **3.45** |
| 04 wood bar | 12.29 | 0.0507 → 0.0313 | 10.45 / 14.60 / 10.00 |
| 04 white foreground plate | 17.84 | 0.3206 → 0.2779 | 46.27 / 46.27 / 46.27 |

## Atlantis offline test

Read the precise RGBA16F resource bound at the actual output event in the
Windows Vulkan captures. Product revision `0ba932d0` is the rendering input to
merged main `8e530b52`. E22371 in 02 reads `ssgi_composition`, exposure +2.1 EV.
E20920 in 04 reads `bloom_composite`, exposure +0.2 EV. Reproducing Reinhard
and the sRGB transfer from those inputs differs from captured BGRA8 by at most
one code per channel, with mean errors of 0.024 and 0.031 codes. The two source
captures, settings and stage-specific receipts make this an output-only test.
Poses, scene registration and four fills are in [02 settings](atlantis-02-settings.json)
and [04 settings](atlantis-04-settings.json).

- **A** uses the recorded exposure, Reinhard and transfer.
- **B** uses the merged shadow-grade formula at strength 0.82, lower 0.030
  and upper 0.110 in display-linear Y. This is a control on both fixtures.
- **C** applies the scene's bounded display-linear 33³ look before sRGB, after
  B for exterior and after A for interior. Blue hue and chroma receive a small
  push for 02. For 04, the wall gains red chroma while warm near-neutrals shift
  slightly toward neutral. Both transforms preserve Y and limit the correction
  near gamut boundaries. No position, mask or object ID is an input. The 0.65
  and 0.90 table bakes were both tried. The visual pair uses the smaller 0.65
  bake. Set camera strength to **1.0** with the published tables since their
  adjustments are already scaled. [Candidate `.cube` tables](locked-looks.zip)
  · [atlas/trilinear verification](lut-checks.json) · [selection rules](test-criteria.txt).

![02 panorama](02-grade-comparison.jpg)

![04 panorama](04-grade-comparison.jpg)

[02 local crops](02-crops.jpg) · [04 local crops](04-crops.jpg).

The blue paint's chromatic error falls by 2.46 versus A/B and the wall's by
3.56 versus A. Compared with each C input, ROI mean Y changes by under 0.01%,
and the paving and plate controls have zero sRGB8 change at p95. The blue
flank is a visible trade-off with the paired exterior shadow grade. In its
test box A/B/C ΔE76 is 6.68/11.07/11.18. Around matching blue hues the LUT
inherits the existing shadow grade's crosstalk. The median wood shade moves
toward the reference, but its total color error remains predominantly a
lightness difference.

At the registered exterior road coordinates the HDR ratio to the selected
sunlit stone is 0.10 in Unity and 0.86 in Atlantis. It already differs before
grading. In the matched shaded patches the display Y still reads about 0.0882
versus 0.0392 after the LUT. The plates are also already different before the
look, with median HDR B/G of 1.59 versus 0.79. The 04 floor and bowl material
and bar brightness differences survive. Raw HDR intensities from the two
engines have different exposure units. These relative HDR ratios, controlled
output deltas and registered geometry provide separate evidence of the causes.
[HDR sample values](stage-attribution.json).

Source `.rdc` and raw exports are stored locally under `D:/bistro-lut-study/`,
`D:/BistroUnity/Logs/RenderDoc/Bistro-DX11-NoDOF/` and
`D:/bistro-ssgi-design/implementation/rdc/`. The archived LUTs are synthetic
Atlantis looks generated for this study. Timings and actual device allocations
are still pending implementation. The figures in Spec 0172 are budgets.
