# Slice 1 implementation verification

Windows Release on the RX 7900 XT and Ryzen 7 9700X. The comparison base is the merged design `3be3c54bbb0a`, the rendering changes end at `33c9be2b7217`, and the clean formal gate built `64b3faaa92a6`. The production sources, shaders, assets and performance policy are identical between the visual and formal candidates. Vulkan API 1.4.0, reported driver 2.0.416, Vulkan SDK 1.4.357.0, Slang 2026.13.1-1-g84792eb15, Bistro content pin `1da7b749ef0e3`. See [capture and scene provenance](capture-provenance.json). The only production route in this slice is Forward.

## R1 · Shader contracts

All 232 reflected SPIR-V stages in the base and candidate shader trees compare equal in reflection. The shader-only milestone has exact locked Forward/SSGI screenshots. The ordinary direct variant and the AO/SSGI normal-map wrapper both rebuild after touching the private include with identical bytes. [Reflection](shader-reflection.json) · [Incremental rebuild](shader-incremental.json) · [Channel/order reference](decode-reference.json).

The source/reference checks cover G roughness, B metallic, cutoff equality, both tangent signs, emission modulation and material/screen AO weighting. The GPU suites cover direct and IBL, normal mapping, alpha mask, Blend, emissive, the positive point-light range fixture and the directional/point multi-light golden.

## R2 · Ordered attachments

All 136 RenderGraph tests passed, including unordered resource/binding input and malformed attachment declarations. The Vulkan fixture uses distinct RGBA16F sentinels in three locations and a partial D32 fill, then samples the writes and clears downstream. Both pipeline spellings pass. The incompatible pipeline bind produces the expected application assertion and submission refusal. The format/blend refusal, headless, shadow/depth-only and regular single-target tests pass. Vulkan Validation Layers were enabled for the fixture and the windowed/independent capture routes.

## R3 · Forward pixels

| Locked view | Extent | Changed RGB8 pixels |
| --- | --- | ---: |
| 02 Scooter | 1920 × 1080 | 0 / 2,073,600 |
| 04 Bar, with four interior fills | 1920 × 1080 | 0 / 2,073,600 |
| Delivered daytime street corner | 1920 × 1061 | 0 / 2,037,120 |
| Delivered daytime terrace | 1920 × 1061 | 0 / 2,037,120 |

For 02/04, both the exact-size normal Runtime readback and the independent capture match the respective base, and the paths return the same decoded RGB8. The delivered views use the saved daytime scene and its authored camera settings. The standard image suite passed 159 cases and skipped the optional local environment sidecar missing from this host. All six content GPU image cases, eight PBR GPU cases and 67 focused Runtime CPU cases passed. The run used the existing goldens. [Full-frame comparison](locked-view-comparison.jpg) · [Pixel counts, hashes and first-difference positions](rgb8.json).

## R4 · SSGI and coexistence

| Vulkan event | 02 Scooter | 04 Bar |
| --- | ---: | ---: |
| Last opaque draw, ordered HDR/response/fallback plus D32 | 18501 | 18158 |
| Half-resolution trace | 18520 | 18177 |
| Diffuse composition | 18539 | 18196 |
| Last Blend draw | 22356 | 20733 |
| Final transform | 22371 | 20922 |

Each row matches base/candidate by raw bytes, including auxiliary alpha, signed view depth and D32. The 04 Blend continuation binds read-only D32, and the bytes remain identical to the opaque stage. An ineligible nearer synthetic occluder erased both records at 80,940 pixels. At (951, 746), D32 decreased from 0.985222 to 0.984394 while both old records became RGBA zero. The 04 bright control preserves HDR RGB (2.046875, 1.670898, 0.818848) at (1664, 220) with zero confidence in all nine taps. The current fallback is reproduced on full 02 with AO/TAA/SSGI requested, where both builds report the same SSGI descriptor allocation refusal. The first-frame HDR, AO, TAA, D32, transparent and final outputs match the explicit SSGI Off control.

A reduced fixture at the locked 02 pose keeps the lighting and material families while retaining every seventh mesh-bearing draw to fit the descriptor budget. At scheduled frame 240, AO resolve E2673, SSGI trace E3635, composition E3653, TAA E3669, transparent E4151 and final E4165 all match byte-for-byte. Full 04 also preserves current HDR and D32 at frame 240. Its already populated TAA history varies between repeated base captures. Two base runs differ by two final RGB8 pixels, and the candidate differs by two or three (one code value maximum). The difference first enters at the previous-history binding (E18215, slot 2). The exact matched-history acceptance uses the reduced 02 coexisting AO/SSGI/TAA case. [Full 04 history control](full-04-temporal.json). The selected frozen shots use no DoF. The independent 04 SSGI capture matches base at 1920 × 1080 and at the odd resize to 1919 × 1079. [Replay and attachment hashes](renderdoc.json) · [Occluder, bright tap and fallback controls](controls.json).

## R5 · Resource counts and formal Windows performance gate

The compared live Vulkan resource sets show **0 B allocation delta**. On the 1920 × 1080 non-TAA SSGI route, three full-resolution SSGI HDR images allocate 16,809,984 B each, half radiance 4,751,360 B and D32 9,240,592 B. The primary HDR has the same additional 16,809,984 B allocation in both revisions. Draw, descriptor and uniform counters match for the captured production routes. The independent 04 probe tracked live HDR and depth allocations through a screenshot and odd-size resize. Both revisions peak at 112,107,552 B with SSGI Off and 175,656,992 B with SSGI On. Both release all five independent SSGI allocations after each capture. These totals cover the instrumented HDR and D32 allocations. [Live Vulkan resource comparison](allocation-comparison.json) · [Independent capture lifetimes](allocation-lifetime.json).

The first formal gate selected the change and returned **FAIL, exit 4**. It used the committed reference profile, fixed processor 7, the original tolerance, one 60-second preheat and five conformant runs. The GPU tier is report-only.

| Gate metric | Baseline ms | Candidate ms | Delta ms | Tolerance ms |
| --- | ---: | ---: | ---: | ---: |
| Draw CPU recording | 0.9313 | 1.0436 | +0.1123 | 0.1000 |
| RenderGraph CPU zone | 1.2344 | 1.3790 | +0.1446 | 0.1000 |
| Renderer CPU zone | 1.2730 | 1.4290 | +0.1560 | 0.1000 |
| CPU active | 2.0407 | 2.1188 | +0.0781 | 0.1020 |
| GPU busy, report-only | 12.9135 | 12.6117 | −0.3018 | — |

Draw is scoped inside RenderGraph within Renderer. The triple-specific validation runs only for passes with multiple color outputs. Forward now counts outputs in its existing classification traversal, which runs before entering the per-pass recording timer. The per-bind compatibility check is still a comparison of the same two flags under neutral names. [The prior PR #514 gate](../../0174/implementation/formal.json) was already +0.0606/+0.0949/+0.0995 ms on these three metrics against the committed reference. This historical comparison does not isolate the regression in a same-session A/B. The first formal failure is preserved. The [fixed-core paired follow-up](forward-diagnostic.md) compares the pre-slice and candidate on the same machine. It found equal attachment classification, a +0.2 µs median compile delta and faster Draw recording in all five pairs. The cause of the formal regression remains unresolved. [Raw formal result](formal.json) · [Command, hashes and exit](formal-receipt.json) · [Applicability](gate-applies.json).

### Authorized formal rerun

The single authorized rerun on the RX 7900 XT used the exact uninstrumented
`64b3faaa92a6` binary, asset catalog, baseline and policy from the first
attempt. It returned **FAIL, exit 4** after one 60-second preheat and five
conformant runs on logical processor 7. Sampling ended after this result.

| CPU metric | First delta (ms) | Rerun delta (ms) | Rerun tolerance (ms) | Rerun status |
| --- | ---: | ---: | ---: | --- |
| Draw CPU recording | +0.1123 | +0.0799 | 0.1000 | Within tolerance |
| RenderGraph | +0.1446 | +0.1215 | 0.1000 | Regressed |
| Renderer | +0.1560 | +0.1355 | 0.1000 | Regressed |
| CPU active | +0.0781 | +0.0620 | 0.1020 | Within tolerance |

The two remaining failed scopes are nested. On 2026-12-08 the request owner
accepted the reported overage for PR #517. Both formal results remain as
recorded. The raw JSON blobs preserve the original stdout bytes. [Rerun raw JSON](formal-rerun.json) ·
[Rerun command, exit and hashes](formal-rerun-receipt.json) ·
[First raw JSON](formal.json) · [First receipt](formal-receipt.json).

Automated image verification is complete for the recorded matched configurations. Human visual review is pending. Raw .rdc, full-size PNGs, uncompressed attachments, build and Vulkan logs are on the reference PC under `D:/bistro-slice1-verification`. The capture paths and camera matrices are listed in the provenance receipt.
