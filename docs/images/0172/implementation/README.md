# Camera 3D look LUT — PC verification

Implementation candidate `2db19b9b` follows [Spec 0172](../../../specs/0172-camera-3d-look-lut.md), [Plan 0172](../../../plans/0172-camera-3d-look-lut.md) and [ADR 0215](../../../adr/0215-display-linear-look-lut-in-output-transform.md). The [merged proposal](https://github.com/slmao/Atlantis/pull/509) records the joint authorization. The independent Bistro fixtures use the [outdoor](../atlantis-02-settings.json) and [indoor](../atlantis-04-settings.json) camera settings at 1920×1080, the [study LUTs](../locked-looks.zip) at strength 1, and fixed lighting with the bar's capture fill. Both use SSGI. The outdoor comparison retains shadow grade at 0.82, lower 0.03, upper 0.11. Indoor shadow grade is Off.

| View | Whole image | Registered crops | Save/reopen receipts |
| --- | --- | --- | --- |
| 02, scooter | [Unity / Off / On](02-comparison.jpg) | [Six crops](02-samples.jpg) | [SHA-256](02-images.json) |
| 04, bar | [Unity / Off / On](04-comparison.jpg) | [Five crops](04-samples.jpg) | [SHA-256](04-images.json) |

| Sample | Chroma error reduction toward Unity | Mean display-linear Y change | sRGB8 channel change, p95 |
| --- | ---: | ---: | ---: |
| Blue paint | 2.50 | +0.005% | 16 |
| Shadow road | 0.08 | −0.018% | 2 |
| Registered road coverage | 0.00 | −0.001% | 0 |
| Sunlit paving | 0.00 | −0.005% | 0 |
| Menu face | 0.00 | −0.013% | 0 |
| Dark blue flank | 0.40 | −0.045% | 6 |
| Red wall | 4.22 | +0.003% | 4 |
| Bar wood | 1.23 | −0.014% | 2 |
| White plate | 0.00 | −0.001% | 0 |

The [full metrics](metrics.json) include per-state RGB, display-linear Y and Lab. The frame-wide absolute difference from the corresponding offline LUT result is zero sRGB8 codes at p95 in both views. Predicting the GPU On frame from the quantized Off frame gives one sRGB8 code at p95 in both views. The shadow coverage and the interior floor's strong Unity blue remain visible discrepancies in the comparison. They sit outside this output-stage correction.

At each locked pose the same independent Vulkan capture path produced identical On files before and after saved-scene reopen. Off, assigned LUT with zero weight, restored zero, and reopened zero also matched byte for byte.

Human review is pending for both views.
