# Windows Deferred AO verification

This is the archive for the original measured candidate. The subsequent [R3 precision correction](r3-precision.md) records the protected-term resolution and the current verification state.

Code candidate `bdb44a018beb3e62116be1d646a52cb7a77d1714` against merged `80b0a8b6eeda6908efd1764dfc7880781eb2a066`. Windows Release Vulkan on the RX 7900 XT. [Spec 0179](../../specs/0179-windows-deferred-ambient-occlusion.md) · [Plan 0179](../../plans/0179-windows-deferred-ambient-occlusion.md) · [ADR 0226](../../adr/0226-deferred-ambient-occlusion-depth-and-composition.md).

## Locked images and depth

![03 terrace four-arm comparison, planter and protected paving](03-comparison.jpg)

![04 bar four-arm comparison, stool foot and protected floor](04-comparison.jpg)

Both 1920×1080 views actually rendered Deferred with AO active and used the filtered depth, with all four bar fills, warehouse IBL and no static contact patches in 04. The mean linear HDR drop follows the approved primary and control regions. Track exposure, camera, source and material settings through the frozen 0168 fixtures and 0179 plan. [Frame and binding receipts](image-results.json) · [Fixture settings](../0168/implementation-verification.md).

| View and region | Forward Y drop | Deferred Y drop |
| --- | ---: | ---: |
| 03 planter base | 25.1796% | 25.1769% |
| 03 sunlit paving | 0.0000% | −0.00002% |
| 04 center stool foot | 4.2401% | 4.2378% |
| 04 open floor | 0.0000% | 0.0000% |

| AO On | Main D32 stage | AO depth | AO visibility | Opaque linear HDR | Composed HDR before Bloom | Final output |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 03 Forward | E50295 | E17482 | E17511 | E50295 | E54113 | E54128 |
| 03 Deferred | E35128 | E39197 | E39226 | E39252 | E43085 | E43100 |
| 04 Forward | E34336 | E12292 | E12321 | E34336 | E37434 | E37623 |
| 04 Deferred | E22770 | E27095 | E27124 | E27150 | E30263 | E30452 |

Both path pairs have bit-identical filtered D32 and full-resolution visibility. Authoritative Deferred D32 is bit-identical between On and Off. A 03 covered Mask witness at `(9, 619)` has class `4`, main D32 `0.99125385` and opaque-only D32 `0.99732584`, leaving the farther opaque caster available to AO. Deferred resolve samples the full-resolution visibility. In the reduced 03 control, the graph did not run `ao_camera_depth`. E32884 reads `deferred_depth` directly. The full D32 and AO visibility are bit-identical to the Forward opaque-only depth and visibility at the same pose.

Both explicit Off paths match their current pre-change controls for final RGB8, opaque HDR half values and authoritative D32. Forward AO On also matches the pre-change frames exactly. Both delivered 1920×1061 daytime views match the pre-change default Forward outputs pixel for pixel. The 04 direct-only control gives identical Deferred RGB8 with or without the flag, and the headless no-receiver test records no AO visibility allocation. Raw frames and pixel exports remain under `C:/atl179-evidence/<view>-<route>-<state>/frame.rdc`, with `-base` for the applicable reference arms.

The reduced view also matches legacy AO depth and visibility bit for bit after a 25 cm camera-local side shift. The selected point-shadow control binds nine sampled images at E33410, including both `point-shadow-atlas` and `ao_visibility`. The synthetic 720p Blend continuation at E212 has depth writes disabled.

### Remaining HDR acceptance gap

The synthetic Mask control matched exactly across all 35,094 covered pixels. In the same fixture the synthetic mirror differs at 17 of 35,214 HDR pixels and the black-base emissive witness differs at 2 of 33,650. Their protected pixels produced identical RGB8. Sky differences reached one RGB8 code. The 04 natural mirror sample also differs at 41 pixels. Its largest linear-HDR difference is a saturated highlight at `(1573,189)`, with the red channel `19168 → 15688` and RGB8 `[255,255,254]` in both captures. Across the full 04 mirror witness the maximum RGB8 change is two codes. The GBuffer RGB values, authoritative D32 and stored emission match between On and Off. All common 04 resolve image and uniform hashes also match. The difference appears in the lighting resolve variant, with the exact arithmetic instruction still unconfirmed. Record these residuals as an open R3 exact-HDR criterion. The locked contact/protection and Off results remain separate passing checks. [Protected term comparison](native-results.json) · [Resolve input hashes](resolve-inputs.json).

## Fallback and independent capture

At 1280×720, withholding the AO resolve fragment before an isolated capture triggered `ao-variant`, preserved the live Deferred route and produced an RGB8-exact explicit Forward+AO match. With the variant withheld, a live resize exercised whole-view Forward fallback with the same exact Forward+AO pixels. Restoring the variant and resizing recovered the original Deferred screenshot exactly. At 1080p, normal independent capture hit the combined cap, retained the live Deferred+AO route, and selected Forward with neutral AO after the AO scratch also reached the cap. A capture requested with an overlay at this size returned `CaptureFailed` without creating a PNG or changing the live route. The next admitted 720p screenshot was exact. These checks use actual factory/preflight outcomes and the existing diagnostic log. [Native validation receipt](native-results.json).

The camera's AO field was edited through the shared Editor authoring endpoint. Apply, save and reopen reproduced the enabled image. Applying Off and reopening the saved Off scene both restored the original decoded pixels.

## Allocation evidence

At 1080p the two filtered views add 20,791,312 bytes (19.83 MiB) of counted AO images over Deferred Off. Main depth reuse adds 11,550,720 bytes (11.02 MiB). With Blend, the corresponding steady combined additions are 83.95 and 75.14 MiB against matching Forward, using the actual padded Vulkan requirements and the ordinary D32 baseline. The 720p live-plus-Deferred screenshot reached 111,532,496 bytes (106.37 MiB). The 1080p budget-limited Forward screenshot peaked at 148,489,408 bytes (141.61 MiB), below the 144 MiB limit. These values are application-managed allocations. Driver-private allocation sizes are unmeasured. [Native receipts](native-results.json).

## GPU performance and formal gate

Completed the approved 50 timed runs and one discarded 60-second preheat under the checked quiet-window and core-7 protocol. Each timed run used 120 warmup and 300 measured frames on Windows Release Vulkan at 1920×1080, FIFO 60 Hz. All three Deferred increments passed. Values below are in milliseconds. Mode columns are medians of individual whole-frame GPU P95. The increment is the median of the paired P95 differences. The Deferred resolve and AO pass scopes are distinct timings. [Per-block results](paired-blocks.json) · [Paired deltas](paired-summary.json) · [Sampling protocol receipt](paired-protocol.json).

| View | Forward Off | Forward On | Deferred Off | Deferred On | Paired Deferred increment | Budget |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 03 filtered | 12.415 | 14.699 | 12.319 | 14.665 | +2.331 | 3.10 |
| 04 filtered | 3.858 | 4.706 | 3.317 | 4.163 | +0.839 | 1.75 |
| Reduced 03, main depth | — | — | 10.706 | 10.784 | +0.079 | 0.90 |

| Deferred AO On pass P95 | 03 filtered | 04 filtered | Reduced 03, main depth |
| --- | ---: | ---: | ---: |
| OpaqueRecords | 6.487 | 1.574 | 5.374 |
| AO depth | 2.307 | 0.449 | — |
| AO evaluate | 0.269 | 0.148 | 0.131 |
| AO resolve | 0.214 | 0.373 | 0.231 |
| Deferred lighting resolve | 0.293 | 0.487 | 0.266 |

Formal `atlantis_runtime --gate --json` on the default route passed with exit `0` in one conformant invocation. CPU active moved from 2.0407 to 2.0667 ms, inside the 0.1020 ms tolerance, and no metric regressed. The historic 0178 FAIL and exit `4` remain archived. Raw per-frame measurements are under `C:/atl179-evidence/pairs`. [Formal JSON](windows-gate.json) · [Gate receipt](windows-gate-receipt.json) · [0178 disposition](../0178/windows-fallback.md#maintainer-decisions-and-deferred--ao).

## Focused tests and review

Runtime headless Deferred passed 110 assertions. The RenderGraph suite passed 136 cases, authoring 55, CPU image regression 53 and Vulkan CPU 120. GPU image regression passed 159 cases with one configured skip. Vulkan three-color and allocation-limit cases passed 117 and 11 assertions. Windowed, capture and headless verification loaded Vulkan Validation Layers without reported warnings or errors. The Renderer CPU suite has one existing source-text test with six failing assertions. Its four source inputs and the test are unchanged from the base. The test searches the original inline PBR arithmetic now shared in the common shader. The protected-term precision check followed timing and remains open. The recorded timings apply to this candidate, whose exact-HDR acceptance remains incomplete. Human visual review is pending in [PR #524](https://github.com/slmao/Atlantis/pull/524).
