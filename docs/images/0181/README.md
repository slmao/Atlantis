# Bistro Deferred depth-of-field verification

The Windows candidate extends the 0173 gather to Deferred. The approved design is [Spec 0181](../../specs/0181-windows-deferred-depth-of-field.md), [Plan 0181](../../plans/0181-windows-deferred-depth-of-field.md) and [ADR 0228](../../adr/0228-deferred-depth-of-field-composition-and-budget.md). Manual image review is pending.

## Locked scooter close-up

[Full frames](close-up.jpg) · [Sample crops](sample-regions.png) · [Linear-HDR measurements](picture-metrics.json)

The comparison uses the [original 691 × 343 camera](../0173/settings.json) with a 19.2647° vertical FOV, +2.25 EV, 6.0 m focus, 0.15 m⁻¹ transition and 1.32 px radius. The four Atlantis arms use the same authored Blend fixtures. AO, TAA, Bloom, shadow grade and LUT are Off for this comparison. The Unity visual target is `D:/BistroUnity/Logs/RenderDoc/Bistro-GameView-DX11.rdc`. The HDR witness compares Unity E36441 and E36621 at the same pre-exposure.

| Route | Far door and arch, edge / mean Y | Far wall, edge / mean Y | Paint highlight and in-focus handlebar |
| --- | ---: | ---: | --- |
| Unity recorded DX11 | −23.29% / −0.45% | −19.53% / −0.60% | Reference |
| Atlantis Vulkan Forward | −18.97% / −0.10% | −23.15% / +0.02% | 49 and 1,590 pixels exact |
| Atlantis Vulkan Deferred | −18.95% / −0.10% | −23.13% / +0.02% | 49 and 1,590 pixels exact |

The two Atlantis rows compare HDR immediately before and after opaque DoF. In each route the DoF Off opaque HDR and the DoF On input match exactly, as does D32. Sky RGB is unchanged through the gather. The Unity doorway remains softer and a thin sharp fringe persists at the focus-depth discontinuity. Transparent edges are composited after the gather.

| Vulkan frame | Opaque HDR | Gather | Blend completion | Output |
| --- | ---: | ---: | ---: | ---: |
| Forward Off | E43541 |  | E47359 | E47374 |
| Forward On | E43544 | E43561 | E47391 | E47405 |
| Deferred Off | E35135 |  | E38968 | E38983 |
| Deferred On | E35137 | E35152 | E38985 | E39000 |

The raw `.rdc` files, replay outputs and Vulkan logs are under `C:/atl181-evidence/production`. The four arms are in the `close-forward-d0`, `close-forward-d1`, `close-deferred-d0` and `close-deferred-d1` directories.

## AO, TAA and motion

The [96-frame animation](motion.webp) uses 24 held, 48 sliding and 24 settled frames after 16 warmup frames. Both sequences run Deferred with AO, TAA and Bloom active. The matched camera moves 0.15 m to camera right. [Hold](motion-held.jpg) · [Slide](motion-0.15-m-slide.jpg) · [Settled](motion-settled.jpg) · [Display sample deltas](motion-samples.json)

At matched track frame 50, `DeferredResolve` E36607 feeds `taa_resolve` E36623, whose history `#7368` feeds DoF E36638. DoF samples the main D32 from `OpaqueRecords` E35139. Filtered AO uses a separate D32 from E36552. At Mask pixel (572,188), main depth is 0.98364627 and the filtered buffer retains 0.99085122 behind it. `DeferredBlend` uses the main D32 read-only and writes the continuation consumed at Bloom E40486. In the reduced main-depth AO control, AO, TAA and DoF all sample the GBuffer depth. [Exact bindings and hashes](renderdoc.json)

The two independently warmed matched-frame captures have identical opaque HDR, main D32, filtered D32 and AO visibility. The prior TAA history differs by one half-precision step in two pixels. The current history differs in three channels of those same two pixels, by at most 0.0000038147. In each capture, the current history hash at the TAA output matches its hash after DoF, Blend, Bloom and output. This identifies the incoming history as the first observed difference and isolates the DoF gather from history writes. The paired viewport test separately verifies exact next-frame output across successful and refused captures.

The background softens through the slide and stays soft after settling. The 7×7 paint highlight is pixel-exact in the required TAA-Off HDR check. With TAA and Bloom active, the sampled paint-core region changes by at most 2 RGB8 codes in the held and sliding witnesses. The settled witness reaches 15 codes in one channel near the highlight; attribution inside the later chain remains open. The sharp fringe at the handlebar depth discontinuity remains visible in the large crops.

## Off, authoring and Vulkan

- All five 1920 × 1080 NoDOF views match the baseline decoded RGB in actual live Deferred. Explicit Forward and full-size screenshots routed through the budgeted Forward fallback also match per fixture. The delivered day corner and terrace match in default Forward. [Live Deferred hashes](off-live.json) · [Delivered day hashes](off-delivered-day.json)
- The normal shared Editor authoring protocol applies and saves the existing fields. The 6.25 m focus edit yields the same decoded image after reopening in a fresh process. Absent DoF, explicit Off, zero radius and restored Off match pixel-for-pixel. SSGI and planar requests retain their existing Forward reasons and DoF output. Their private DoF allocations remain charged. [Authoring receipts](authoring.json) · [Compatibility receipts](compatibility.json)
- The focused Runtime cases cover headless no-Blend, a withheld gather pipeline after shared attachment preparation, withdrawal of Deferred writers on rollback, sampled-depth handoff, cold Deferred reentry, and independent screenshot isolation. The 691 × 343 successful screenshot and forced refusal leave the following live viewport exact. Testing used `VK_LAYER_KHRONOS_validation` on the RX 7900 XT, including the 1080p view, odd resize, retry and shutdown. The image suite passed 159 cases and skipped one. The separate Renderer source-check failure reproduces with six identical unrelated cofactor shader-text assertions on the baseline. [Logs and exit evidence](windows-validation.json)

## Allocations

The sole 1080p DoF image uses **16,809,984 B (16.03 MiB)** against the 17 MiB cap. The all-on live and resize peak was **147,701,792 B (140.86 MiB)** against the 144 MiB cap. A 1080p independent request refused on the capture budget at the recorded 142,865,584 B incremental peak while the live Deferred view stayed admitted. A later 691 × 343 request succeeded at 42,628,304 B on the resized pressure fixture. The successful 960 × 540 main-depth witness peaked at 75,871,408 B under the incremental capture ledger. The host RGBA8 payload is 948,052 B at 691 × 343 and 2,073,600 B at 960 × 540. These are app-managed factory receipts and logical host payload sizes. [Memory and Vulkan receipts](windows-validation.json)

## Windows performance

RX 7900 XT, Release Vulkan GPU timestamps, FIFO at 60 Hz, logical processor 7 and mains power. Candidate `9ae3931c2bf2`. One discarded 60 s preheat followed by all 20 approved runs. Each of the five pairs per condition alternated the On/Off order, discarded 120 frames and measured 300. Every scored run reported Deferred and the requested effects. The only authored difference within a pair is the lens mode. The full interval spans first GPU scene work through shared output. Pass values are the medians of per-run GPU p95 values and aren't added to the whole-frame interval.

| 1080p Deferred condition | Off / On frame GPU p95, ms | Paired p95 delta, ms | DoF gather, ms | Blend Off / On, ms | HDR copy Off / On, ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| AO and TAA Off | 12.493 / 12.533 | **+0.010** | 0.186 | 0.241 / 0.204 | 0.036 / 0.037 |
| AO and TAA On | 14.324 / 14.458 | **+0.150** | 0.143 | 0.207 / 0.187 | 0.032 / 0.025 |

Both conditions pass the 1.25 ms paired budget. The five full-frame differences in each condition, per-pass results including AO, TAA and opaque lighting, and the protocol are archived here. Raw per-frame GPU series and process logs are retained at `C:/atl181-evidence/paired`. [Paired results](paired-summary.json) · [Run receipts](paired-receipts.json) · [Protocol](paired-protocol.json) · [Stop](paired-stop.json)

The separate applicable default Forward `atlantis_runtime --gate --json` completed a protocol-conformant run and returned **FAIL, exit 4**. The only regressed metric was `cpu_active_ms`, 2.0407 → 2.1492 ms (+5.32%). The tolerance was +0.102035 ms (+5.00%); the run exceeded it by 0.006465 ms. The checked-in reference baseline and tolerances stayed in place. The result is recorded against the same executable and code commit as the paired samples. No additional timing runs were taken. [Applicability](windows-gate-applies.json) · [Raw result](windows-gate.json) · [Process receipt](windows-gate-receipt.json)

The supplemental close-up Off checks match the main baseline decoded RGB in both routes. The Deferred D32, opaque HDR and pre-output HDR also match exactly. The active-camera control switches off and back on while retaining the same viewport pose, reproducing both hashes. [Close-up Off evidence](close-off-regression.json) · [Camera switch evidence](authoring-camera-switch.json)
