# Camera 3D look LUT — PC verification

Implementation `2db19b9b` with the baked-scene startup fix `fabd558b` follows [Spec 0172](../../../specs/0172-camera-3d-look-lut.md), [Plan 0172](../../../plans/0172-camera-3d-look-lut.md) and [ADR 0215](../../../adr/0215-display-linear-look-lut-in-output-transform.md). The [merged proposal](https://github.com/slmao/Atlantis/pull/509) records the joint authorization. The independent Bistro fixtures use the [outdoor](../atlantis-02-settings.json) and [indoor](../atlantis-04-settings.json) camera settings at 1920×1080, the [study LUTs](../locked-looks.zip) at strength 1, and fixed lighting with the bar's capture fill. Both use SSGI. The outdoor comparison retains shadow grade at 0.82, lower 0.03, upper 0.11. Indoor shadow grade is Off.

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

## Regression and output paths

- The two locked Off views matched the prior implementation's captures with AO, TAA and SSGI held fixed. The reference executable used `0ba932d0`, whose source, shaders and assets match merged main `62e06d1c`. The delivered 1920×1061 street and terrace matched their original Off captures byte for byte. [Hashes](off-regression.json)
- The real Editor picker listed the two cooked tables and excluded ordinary textures. Selecting the outdoor table, editing strength to 1, using Apply and saving produced a persisted Camera record through the shared authoring path. Reopening the saved source read back the same GUID and strength. [Editor receipt](editor-receipt.json) · [Reopen receipt](editor-reopen-receipt.json)
- Both ordinary Runtime screenshot sequences restored Off byte for byte. A headless Vulkan test exercised a channel-permutation table on both sRGB and UNORM targets with validation enabled. It checked expected channel order, alpha, and restored Off. [Screenshot hashes](ordinary-capture.json) · [Headless Vulkan log](headless-vulkan.txt)
- RenderDoc independently captured the windowed Vulkan path at its actual 1904×990 client size. Scooter draw E22466 reads `ssgi_composition` and the LUT. Bar draw E21434 reads `bloom_composite` and the LUT. Both bind a linear RGBA16F 1089×33 table whose captured bytes match the cooker output. The CPU reproduction from each draw's own HDR input, constants and table matches its GPU output within one sRGB8 code at every pixel. These windowed captures verify bindings and color math. The 1920×1080 independent captures above supply the locked composition and acceptance samples. [RenderDoc receipts](renderdoc-verification.json)
- The Asset System, Authoring, Runtime, shader and managed codec suites passed. The Editor camera convention, headless smoke and default-scene integration also passed. [Native and codec exit codes](clean-test-exits.json) · [Editor CTest log](editor-ctest.txt)

## PC performance

| Check | Result |
| --- | --- |
| Formal Windows gate on `2db19b9b` | **FAIL**, exit 4. `cpu_active_ms` went from 2.0407 to 2.1691 ms, +0.1284 ms or +6.29% against a +0.1020 ms tolerance. The output-transform recording median was 0.0016 ms in both cases. |
| Approved enabled GPU pairs | The attempt stopped at preheat with exit 1 and `UnsupportedArtifactSchema`. It produced zero timed pairs. The failure was traced to the Runtime's catalog startup schema check, corrected by `fabd558b` and exercised by baked-scene startup and the new load test. |
| Actual device-local atlas memory on RX 7900 XT | 589,824 bytes (0.5625 MiB) steady. 1,179,648 bytes (1.125 MiB) peak during a table switch in a sequence of independent captures. Off allocated zero LUT images. Independent screenshots reused the active table. |
| Upload staging | 287,496 bytes requested per table, tracked separately from the measured device-local images. The temporary staging buffer retires after upload completion. |
| Controlled realization failure | A disposable Vulkan allocation fault probe refused the atlas and emitted the fallback diagnostic. Its captured pixels matched Off byte for byte. |

[Gate verdict](windows-gate.json) · [Original command and exit receipt](windows-gate-receipt.json) · [Applicability](windows-applies.json) · [Paired preheat receipt](paired-attempts.json) · [Preheat log](paired-preheat.txt) · [Allocation and fallback receipt](allocation-receipt.json)

The formal verdict remains open for maintainer disposition. PC enable-cost sampling needs a replacement budget before rerunning the original five-pair protocol. GPU whole-frame and output-pass deltas remain unmeasured for this feature.

Human review is pending for both views.
