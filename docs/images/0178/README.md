# Windows Deferred frame integration (Slice 2B)

## Reproduction

Use the Release Windows/Vulkan Runtime. Start a scene with `atlantis_runtime --scene bistro --render-path deferred`. For the hosted viewport use `Atlantis.Editor --runtime <atlantis_runtime.exe> --scene bistro --render-path deferred`. The log records requested and effective route per view. Use the Runtime's ordinary frame capture for a second, independently admitted view. See [Spec 0178](../../specs/0178-windows-deferred-frame-integration.md) and [Plan 0178](../../plans/0178-windows-deferred-frame-integration.md).

The capture and timing inputs are the frozen recipes from [Slice 2A](../0177/README.md), with authored Blend and Bloom available to the production path. 02 uses 1920×1080, 26° vertical, near/far 0.045/200 m, +2.1 EV, daytime sky and sun and 59 zero-intensity point slots. 04 uses 1920×1080, 46° vertical, near/far 0.05/100 m, +0.2 EV, four capture fills and authored Bloom strength/threshold 0.065/1.86. The stress fixture uses 04 with the approved 48-light grid and selected point shadow off. Camera matrices and fixture hashes appear in [the capture receipts](captures.json).

## Picture comparison

![Forward, Deferred, and opaque HDR differences](comparison.jpg)

Left is final Forward, middle is final Deferred, right is the pre-Blend linear luminance absolute difference on a log scale. Frame rows are 02, 04 and 48. [Worst-pixel crops](outliers.png) show local differences at original pixel scale enlarged with nearest-neighbour sampling.

| View | D32 and coverage | RGB8 max-channel P99 | Worst pixel | HDR sample limits |
| --- | --- | ---: | --- | --- |
| 02 | 0 D32 differences, 0 coverage differences | 2 | 156 codes at (763, 702) | Max ROI bright median 0.076%, bright P95 0.170%, dark P95 0.000016 |
| 04 | 0 D32 differences, 0 coverage differences | 1 | 53 codes at (1182, 209) | Max ROI bright median 0.154%, bright P95 0.232%, dark P95 0.000000 |
| 48 | 0 D32 differences, 0 coverage differences | 1 | 67 codes at (1022, 187) | Max ROI bright median 0.122%, bright P95 0.202%, dark P95 0.000045 |

The side-by-side images and [quantitative parity](parity.json) use Windows RenderDoc Vulkan events. The 04 events include Forward pre-Blend E24544, post-Blend E27082, final E27271 and Deferred records E22747, resolve E22769, post-Blend E25322 and final E25511. The three RGBA16F records and D32 are available at the record event. HDR after Blend feeds the common Bloom chain in the 04 and 48 fixtures. The 48-light witness at (950, 649) reads all 48 positive point slots, whose mask is `0xffffffffffff`. The paired zero-intensity control retains depth at the witness and clears the contributing point mask.

Decoded RGB matched byte for byte against prior-production captures on 02, 04, delivered street and delivered terrace. At 1080p the standalone screenshot from a running Deferred session fell back to Forward because of peak allocation limits on both 02 and 04. Both fallback PNGs matched explicit Forward exactly, and the live view stayed Deferred. At 1280×720 both independent captures admitted Deferred and recovered exactly after a resize to 1920×1082 and back. [Regression receipts](forward-and-capture-regression.json) contain decoded RGB SHA-256 digests and actual route logs.

Windows Release build and Editor locked restore completed. Runtime unit (457), RenderGraph unit (136), Vulkan unit (120), focused Vulkan GPU (11) and golden/cutout/local-shadow image tests (15) passed. Vulkan Validation Layers loaded for ordinary screenshots, budget and extent fallback, and teardown. The reviewed logs contain zero VUIDs or validation errors. The three-color production package is guarded by the Windows build condition. Android verification is outside this implementation’s PC scope.

A withheld writer exercised stock Forward restoration before recording. Its screenshot was RGB8-exact against explicit Forward. [Missing writer](forced-writer-fallback.json).

The product Editor launched a hosted child with the selected option, and the live child admitted Deferred. [Hosted child receipt](editor-hosted.json).

At 1280×720 the camera moved by 0, 0.125, 0.250 and 0 m in camera-local +X. 02: P99 [2.0, 2.0, 2.0, 2.0], exact return {'forward': True, 'deferred': True}; 04: P99 [1.0, 1.0, 1.0, 1.0], exact return {'forward': True, 'deferred': True}. [Motion](camera-motion.json).

Scene effect requests tested against explicit Forward: ao (exact RGB8: True), ssgi (exact RGB8: True), taa (exact RGB8: True), dof (exact RGB8: True), ao-taa (exact RGB8: True). [Effect receipts](effect-fallbacks.json).

In the 720p 04 checks, fog, shadow grade, LUT and all three together with the authored Bloom kept Deferred admitted. Each final image has RGB8 maximum-channel P99 of 1 versus the matching Forward arm. The active terrace planar receiver switched the entire view to Forward. Its fallback screenshot is RGB8-exact against Forward with the same receiver. The On/Off control changes 139,421 pixels, and the Vulkan log records the actual viewport and capture reflection attachments. [Post and planar controls](post-and-planar.json).

The stock material showcase exercises the existing clearcoat, sheen and anisotropic families at RGB8 P99 1 and maximum 5. The stock transparency scene has two differently colored Blend surfaces at different depths. It has P99 0 and maximum 1. The synthetic geometry tie and equal-distance Blend permutations remain separate checks. [Stock fixture receipts](stock-controls.json).
## Windows performance and allocation

| View | Forward GPU span P95 | Deferred GPU span P95 | Paired GPU delta | Paired GPU busy delta | Paired CPU-active delta |
| --- | ---: | ---: | ---: | ---: | ---: |
| 02 | 12.771 ms | 12.469 ms | -0.246 ms | -0.077 ms | -0.151 ms |
| 04 | 3.805 ms | 3.507 ms | -0.291 ms | -0.085 ms | -0.025 ms |
| 48 | 7.413 ms | 4.045 ms | -3.368 ms | -2.562 ms | -0.017 ms |

Completed 30 of 30 runs. The stress median percentage saving was 45.43%. All five stress pairs favored Deferred: True. Approved per-view budget: 02 PASS, 04 PASS, 48 PASS. The paired column uses the median of within-pair deltas. Arm columns show the median of each arm’s run P95. Whole GPU span includes the shared shadows, Blend, common output and intervening gaps. GPU scopes below are separate P95 observations in ms.

| View | Forward draw | Deferred records | Deferred resolve | Deferred copy + Blend | Bloom F / D | Output F / D | Shadow F / D |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 02 | 6.843 | 6.357 | 0.155 | 0.233 | — / — | 0.058 / 0.055 | 6.037 / 6.042 |
| 04 | 2.351 | 1.591 | 0.197 | 0.323 | 0.471 / 0.481 | 0.115 / 0.114 | 1.278 / 1.411 |
| 48 | 6.004 | 1.460 | 0.811 | 1.208 | 0.658 / 0.660 | 0.101 / 0.100 | 1.163 / 1.118 |

[Per-run P95](paired-windows.json), [protocol](paired-windows-protocol.json) and [raw file index](paired-windows-raw-index.json).

The app-managed live ledger increased by 67,239,936 bytes (64.125 MiB) at 1080p for each measured fixture. The two D32 allocations each requested 9,240,592 bytes and steady-state ownership is exclusive. The four extra HDR images requested 16,809,984 bytes each. The maximum recorded independent screenshot peak was 148,124,848 bytes (141.26 MiB) on 02; 04 peaked at 144,508,080 bytes (137.81 MiB). The 720p live-plus-Deferred capture consumed 79,901,872 bytes (76.20 MiB) on 02 and 93,346,224 bytes (89.02 MiB) on 04. The additional peak accounts include the partial reservation before 1080p fallback. The live opaque descriptor set counts were 239 for 02 and 76 for 04/48, with one writer pipeline per distinct live opaque material. Each live layout with Blend has one resolve pipeline, one copy pipeline and one Deferred sampler. Driver-private allocation sizes are unavailable. See [allocation and capture receipts](forward-and-capture-regression.json).

The independent default Forward Windows gate returned **FAIL**, exit 4, after its committed protocol. Preserved the same reference baseline and tolerance. Failed metrics: cpu_active_ms 2.0407 → 2.2356 ms (allowed +0.1020 ms), passes.draw.cpu_record_ms 0.9313 → 1.0408 ms (allowed +0.1000 ms), zones.RenderGraph 1.2344 → 1.3810 ms (allowed +0.1000 ms), zones.Renderer 1.2730 → 1.4191 ms (allowed +0.1000 ms). CPU scopes can nest and their deltas are reported separately. [Raw gate JSON](windows-gate.json) and [invocation receipt](windows-gate-receipt.json).

## Review

The user confirmed the published 02, 04 and 48-light image comparisons on December 10, 2026. The implementation PR records the human image review as passed. The project owner accepted the archived Windows formal gate overage for [#522](https://github.com/slmao/Atlantis/pull/522). The formal verdict remains FAIL, exit 4.

## Continued Windows verification

The [post-merge Windows fallback follow-up](windows-fallback.md) closes the sampled-depth capability, attachment-limit, partial material replacement and independent screenshot failure cases with Vulkan and live-frame evidence.

The Runtime GPU harness initializes the approved Bootstrap configuration without a Platform session, renders the same fallback-material geometry with Forward and Deferred on an offscreen target, and reads back RGB. The 320×180 check passed 78 assertions with Vulkan Validation Layers. It covers the admitted view, a missing resolve variant that reproduces the Forward bytes, and TAA history invalidation and material restoration on return to Forward. Its first run found a test-owned RenderTarget lifetime error. The fixture now keeps the target local and releases it before Device teardown. [Headless receipts](headless-supplement.json).

In the 04 authoring fixture at 1280×720, minimize did not create another admitted view. Changing TAA in the active camera switched the effective path from Deferred to Forward and back. The Off image returned byte-for-byte. The TAA setting and its screenshot survived saving and reopening, then turning TAA Off reproduced the original again. [History and reopen receipt](history-and-reopen.json).

The Windows Editor's **Open Here** kept the same top-level Editor window, launched a fresh child Runtime for the saved scene from its verified build, and passed `--render-path deferred`. Both the initial and replacement children admitted Deferred with Vulkan Validation Layers loaded and no validation errors. The switch used the retained build without running CMake again. [Editor switch receipt](editor-switch.json).

The two-color Blend fixture puts the two surfaces at the same distance with alpha 0.70 and 0.45. Reversing order changes the shared witness from RGB8 (55, 64, 85) to (63, 93, 72); an opaque foreground object changes it to (173, 132, 132). Forward and Deferred agree at all three witnesses. [Equal-distance order and occlusion](blend-order.json).

The depth ownership fixture places standard PBR and each passthrough family in each nearer position and at equal depth, in both submission orders. Clearcoat, sheen, anisotropy, lit, unlit and fallback agree at all 36 center witnesses. The maximum delta in the surrounding 5×5 areas is one RGB8 code. The separate Mask captures show matching D32 across the frame. Alpha 0.25 leaves clear depth and class 0, while alpha 0.50 and 0.75 write identical covered depth and class 1. [Depth ownership](material-order.json) · [Mask cutoff events and buffers](mask-cutoff.json).

The follow-up work changes tests and evidence only. The shipped Runtime, shaders and gate policy inputs used for the 30 paired timings and the formal gate remain the same. Slice 2A's prior formal run reported 2.0841 ms CPU active, 1.3581 ms in RenderGraph and 1.4059 ms in Renderer against the same archived baseline. The 2B readings are 2.2356, 1.3810 and 1.4191 ms. RenderGraph and Renderer are nested scopes. Static inspection confirms the default launch does not enter Deferred view preparation or material exchange. The measurements do not isolate the additional CPU work to a single scope or change. [Slice 2A raw gate](../0177/windows-gate.json) · [Slice 2B raw gate](windows-gate.json).

Raw Windows evidence is under `D:/bistro-deferred-frame`. The six principal `.rdc` paths and stage descriptors are in [captures.json](captures.json). Candidate builds and binaries are in `D:/a178b`.
