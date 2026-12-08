# Slice 2A: Windows opaque Deferred prototype

[Spec 0177](../../specs/0177-windows-opaque-deferred-prototype.md) · [Plan 0177](../../plans/0177-windows-opaque-deferred-prototype.md) · [ADR 0222](../../adr/0222-windows-opaque-deferred-probe.md) · [Design approval #518](https://github.com/slmao/Atlantis/pull/518)

Measured source `509853e1dd41a92202e9549ba2269faade1f7e6d`. The probe is built explicitly on Windows with tests and Bistro content enabled. Its arms render the same opaque geometry, shadow producers and basic output transform. The Deferred arm replaces each eligible material's Forward pipeline during probe-private realization. It retains a persistent descriptor set per material and uses the existing device pool. Keeping a second full set of pipelines hit the existing 508-set limit on the 02 fixture. The production Runtime, Editor and headless capture use Forward.

## Reproduce

Build `atlantis_deferred_opaque_probe` in Release with `ATLANTIS_PROFILING=ON` and `ATLANTIS_PROFILING_TRACY=OFF`, from a clean configured source tree. Stage the fixed Bistro fixture catalog in the build working directory. Run `atlantis_deferred_opaque_probe --probe-forward --benchmark bistro --resolution 1920x1080` or replace the first argument with `--probe-deferred`. The evidence uses the saved 02 and 04 poses from the parent [capture receipt](../0175/captures.json), plus a duplicate of 04 with the exact Plan 0177 grid. The active cameras use 26° and 46° vertical FOV and +2.1 and +0.2 EV. The 02 sun and day environment remain active with 59 zero-intensity point slots. 04 retains its directional fill, four positive points and no environment. The stress fixture uses the same 04 camera, geometry, directional fill and exposure. Point shadow is off in the measured fixtures. Both probe arms disable Blend color, Bloom and optional screen/look effects and retain the scene's analytic fog.

[Fixture and frame provenance](captures.json) · [Full opaque frames and linear-Y differences](opaque-comparison.jpg) · [Surface comparisons](region-comparison.jpg)

## Image results

| Fixed input | D32 different pixels | Coverage different pixels | RGB8 max-channel error P99 | Pixels above 2 codes | Maximum error |
| --- | ---: | ---: | ---: | ---: | ---: |
| 02 Scooter | 0 | 0 | 2 | 1,701 | 156 at (763,702) |
| 04 Bar | 0 | 0 | 1 | 211 | 53 at (1182,209) |
| 48 active points | 0 | 0 | 1 | 368 | 67 at (1022,187) |
| 48 point-intensity zeros | 0 | 0 | 0 | 0 | 0 |

The maximum bright-region linear-Y P95 is 0.170% across the registered 02 boxes and 0.232% across the 04 boxes. In 02's shadow paving and menu boxes, dark absolute Y P95 was 0.00001584 and 0.00000656. See the [all-pixel and region statistics](parity.json) for first differences, passes, formats in the capture receipts and HDR alpha. The 02 high-error tail is compatible with a binary sun-shadow tap changing near the penumbra boundary. Its worst pixel changes from RGB (0.010, 0.013, 0.025) to (0.454, 0.421, 0.400) in linear HDR. The worst 04 pixel lies on a zero-perceptual-roughness metallic sample, where the direct BRDF is sensitive to a small change in view vector or decoded normal. These individual causes remain inferences. The shared opaque color thresholds pass, and the larger individual differences remain visible in the error images.

At stress witness (950,649), D32 was 0.989161253, the cluster index was 221, and the uploaded count and active mask each contained 48 points. The actual camera and light buffer matched between arms. For the decoded world normal and reconstructed position, minimum N·L was 0.4413 and minimum finite-range factor was 0.1593. Linear HDR RGB was (0.2720, 0.1967, 0.1372) in Forward and (0.2717, 0.1963, 0.1370) in Deferred. Both were zero at that pixel with all point intensities set to zero.

The synthetic captures exercise both equal-depth draw orders, below/at/above-cutoff masks, authored normals, emissive, direct-only, IBL, baked AO and one selected point shadow. The cutoff samples produce clear/covered/covered. The two draw orders show the two expected material winners at exactly the same D32. The class-0 clear has zero auxiliary records. The controlled normal-map sample differed from the decoded source normal by 0.040 degrees. The point shadow controls have 1,791 affected pixels in each arm above a linear max-channel delta of 0.002. With authored AO approximately 0.251, the AO-only switch removes the same IBL contribution to within the HDR output precision. The direct and emissive remainder can be recovered from the paired samples. The CPU reprojection test passes the 0.1-pixel and two-D32-ULP bounds in camera-relative coordinates. In the synthetic FP32 versus half control, matched position and illumination yield less than 0.00013 maximum linear RGB difference before the HDR store, with the three base channels within one half-float ULP. [Synthetic readbacks and arithmetic samples](synthetic-controls.json)

## Unity attribution

Unity GBuffer coverage was exported at the final matched writes E4656 (02) and E8105 (04), starting from E2075 and E3647. The selected light dispatches E9227 and E40928 write `#22830`. The later pre-Blend `#22872` samples are E11241 and E42925, before the `CombineAndUpsampleTransparent` E11272 and the first `ForwardTransparent` color draw E43005. The R11G11B10 HDR export was flipped from DX11 readback row order and decoded. Exposure multiplier `0.000385802734` is removed in the stored scene-linear values. Cross-engine light units and separately registered surface boxes limit interpretation of absolute HDR values.

The main difference in the paint already appears in the material stage. Mean linear base RGB for Unity is approximately (0.037, 0.149, 0.304), versus (0.048, 0.328, 0.672) in Atlantis on the corresponding blue panel. The wood is also darker at the Atlantis material stage. The shadowed road and white plate have more similar base colors than final appearance. The lighting input differs across engines, including the 04 capture fills, the published Unity indirect lighting and AO consumers, and the sky in 02. Their individual contribution is not measured by this same-input Atlantis A/B. Use the pre-Blend plate HDR because its Atlantis pixel values change during Blend. [Stage patch values and coordinates](attribution.json)

## Verification and gate

The production 02/04 and both delivered daylight images match the Slice 1 RGB8 baselines at every pixel. Runtime unit tests, RenderGraph tests, Windows Vulkan unit tests, and the selected headless image goldens passed. Khronos Validation Layers ran with the admitted graph and normal teardown on both Bistro views. The unsupported material, missing resolve binary and injected third-attachment allocation cases refused and exited with clean validation. The injection was built in a disposable binary and the exact clean probe executable was restored for measurement. [Production image hashes](production-parity.json) · [Refusal controls](refusals.json)

`atlantis_runtime --gate --applies` selected the candidate. The single allowed stock `--gate --json` run returned **FAIL, exit 4**. RenderGraph grew by **0.1237 ms** and Renderer grew by **0.1329 ms**, both over the 0.1000 ms tolerance. These scopes are nested. The CPU-active metric was within tolerance (+0.0434 ms), and exact work counters matched. The baseline and tolerance were unchanged. The previous comparable Slice 1 run on the same reference machine also exceeded these thresholds (+0.1215 ms and +0.1355 ms). This is context for the repeated metric pattern. Further sampling and gate disposition are separate maintainer decisions. [Raw JSON](windows-gate.json) · [Invocation receipt](windows-gate-receipt.json) · [Applicability](windows-gate-applies.json)

## Allocation and cost

The three records use 49,766,400 bytes (47.46 MiB) unpadded. `vkAllocateMemory` and image bindings give 16,809,984 bytes per image, or **50,429,952 bytes (48.09 MiB)** extra per settled 1080p view. Sampleable D32 and the Forward depth both allocate 9,240,592 bytes. The main HDR allocation is common. Deferred adds one resolve pipeline, descriptor set and sampler in these runs and replaces the material pipeline for each standard Opaque or Mask material. The Vulkan capture exposes the image allocations. Driver-managed pipeline, descriptor and sampler storage has no additional per-object size measurement. Readback resources were separate from timing. [Native image allocations](allocations.json)

All 30 measured runs completed, five alternating Forward/Deferred pairs per fixture after one 60-second Forward 02 preheat. Each measured run used logical processor 7, 120 discarded frames and 300 measured frames on the RX 7900 XT. The GPU columns are medians of each arm’s per-run P95 values in milliseconds. Each delta is the median of the within-pair P95 differences.

| Fixture | Forward opaque | Deferred records | Resolve | GPU span Forward → Deferred | Paired span Δ | Paired GPU busy Δ | Paired active CPU Δ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 02 | 6.761 | 6.467 | 0.181 | 12.556 → 12.423 | -0.141 | +0.020 | -0.143 |
| 04 | 2.080 | 1.552 | 0.207 | 3.173 → 2.849 | -0.344 | -0.179 | -0.026 |
| 48 | 5.580 | 1.516 | 0.822 | 6.609 → 3.432 | -3.184 | -2.456 | -0.032 |

**Recommendation: advance to Slice 2B design review after gate disposition.** Both Bistro views meet the visual, GPU and CPU budgets. The fixed stress layout saved **3.184 ms (48.08%)** by paired medians and every pair favored Deferred. The one-view image allocation is within 72 MiB. The prototype GPU span covers the shadow producers, opaque intervals, transitions and basic output transform. Future Blend, post-processing and the concurrent-view cost require separate evidence. [All paired run summaries and raw series locations](paired-windows.json)

Human picture review is pending. The `.rdc` originals, exports, fault logs and raw performance series are in `D:/bistro-deferred-opaque` on the reference workstation. Capture and raw timing paths are also listed in the receipts.
