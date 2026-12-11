# Bistro Windows Deferred SSGI verification

[Spec 0182](../../specs/0182-windows-deferred-ssgi.md) · [Plan 0182](../../plans/0182-windows-deferred-ssgi.md) · [ADR 0229](../../adr/0229-deferred-ssgi-inputs-and-lifetime.md)

## Locked stills

[02 full frame](02-comparison.jpg) · [02 samples](02-regions.png) · [04 full frame](04-comparison.jpg) · [04 samples](04-regions.png) · [HDR statistics](image-metrics.json)

The original registered 02 scooter and 04 bar use 1920 × 1080. 04 retains
the four capture fills and its original environment-free setup. Each row
uses the same lighting, camera, materials and exposure in both arms. These
captures have AO, TAA and DoF Off. The separate IBL bar is used when AO must
be effective. [02 camera](../0171/atlantis-02-settings.json) · [04 camera and fills](../0171/atlantis-04-settings.json)

| View and sample | Forward mean Y change | Deferred mean Y change | Deferred effective coverage |
| --- | ---: | ---: | ---: |
| 02 menu face | +1.3523% | +1.3527% | 10.12% |
| 02 sunlit stone | +0.0436% | +0.0523% | 1.92% |
| 04 dark bar fascia | +1.2329% | +1.2351% | 54.16% |
| 04 fill-lit red wall | 0.0000% | 0.0000% | 0.00% |

Both Deferred receiver boxes meet the 10% 0171 coverage floor. Both protected
bright controls stay below 3% mean Y change. The Deferred raw opaque HDR and
D32 are exact across the SSGI toggle. SSGI changes zero clear/sky and zero
passthrough pixels in these two opaque buffers. The bar brightens slightly
with the original Atlantis lights. The Unity bar replaces a different IBL
fallback. [Prior reference and Forward evidence](../0171/implementation/README.md)

| Live Deferred stage | 02 SSGI On | 04 SSGI On | 04 AO + TAA + SSGI |
| --- | ---: | ---: | ---: |
| Main material records | E35135 | E22759 | E22786 |
| Opaque resolve | E35159 | E22781 | E27166 |
| SSGI trace | E35177 | E22799 | E27184 |
| SSGI composition | E35197 | E22819 | E27205 |
| TAA |  |  | E27221 |
| Blend completion | E39030 | E25372 | E30334 |

The raw RenderDoc frames and image exports remain in
`C:/atl182-evidence/production`. Maintainer image review is pending.

## Motion, masks and history

The live Deferred tracks use 16 warm-up frames followed by 24 held, 48
sliding and 24 settled frames. The 02 and 04 IBL AO/TAA runs both use active
AO and TAA. At held frame 8, 0.94% of the 02 sample and 0.00% of the 04
sample exceed four luma levels against the last-eight-frame median. Each
cut equals its cold frame by hash. [Motion statistics](motion.json)
· [02 slide](02-a1-slide.jpg) · [04 IBL slide](04-ibl-a1-slide.jpg)
· [02 held endpoint](02-a1-settled.jpg) · [04 held endpoint](04-ibl-a1-settled.jpg)

The 04 filtered-AO witness uses D32 from E27111 for AO and main D32 from
E22786 for resolve, SSGI, TAA and read-only Blend. E27184 reads raw HDR from
E27166. E27221 reads the corrected opaque HDR written by E27205. The 03
main-depth witness uses the same D32 for both AO and SSGI and feeds the
correction E32979 to TAA E32995. In the separate 1280 × 720 donor-exit
control, E132 records zero positive confidence samples, and the composed
HDR at E152 matches the exact Off HDR from E102. [Events, bindings and hashes](renderdoc.json)
· [Donor comparison receipt](donor-images.json)

## Off, persistence and isolation

- All 02/04 Deferred Off controls are RGB-exact against the main build in
  matched cold and settled phases. The initial Off investigation found
  four and one edge-pixel differences reproducible between unchanged
  baseline captures. The final shared diffuse expressions preserve the
  stripped SPIR-V of all six ordinary Deferred resolves byte-for-byte.
  In the final rerun every matched case has an exact baseline frame. The
  two delivered default Forward views and Forward compatibility captures
  are also RGB-exact. [Live hashes](off-live.json) · [Baseline repeats](off-baseline-repeat.json)
  · [SPIR-V hashes](off-resolve-spirv.json) · [Default Forward hashes](off-day-and-forward.json)
- Apply, Save, fresh reopen and restoring Off were exercised through the
  shared Editor authoring connection. The reopen and restored-Off images
  match their reference hashes. [Camera persistence](camera-persistence.json)
- Vulkan layers stayed clean in the focused Runtime and image-regression
  runs. The headless test passed 213 assertions, including releasing both
  resources on partial GI allocation failure. The capture test passed 98
  assertions, including withholding a GI pipeline, running Deferred with
  temporal history in the neutral state, recovering cold, and comparing
  the next live viewport after a successful or refused independent capture.
  Image regression passed 159 cases with one skipped. The separate Renderer
  suite has the same six cofactor shader source-text assertions failing in
  the pre-change baseline. [Vulkan and test receipts](windows-validation.json)

## Allocation results

One 1080p GI context added **21,561,344 B (20.56 MiB)**. The full AO/TAA/SSGI
filtered-depth view and resize peaked at **152,453,152 B (145.39 MiB)**.
Both fit the approved 22 MiB and 152 MiB caps. A full-size private capture
refused under the live 1080p pressure case. A smaller capture succeeded
subsequently at **43,840,720 B (41.81 MiB)** counted with the reduced live
view. The 04 1280 × 720 simultaneous live and independent capture witness
peaked at **147,216,848 B (140.40 MiB)** in the incremental capture ledger.
The 691 × 343 and 1280 × 720 host RGBA8 payloads contain 948,052 and
3,686,400 bytes respectively. The GPU figures are typed application
allocation receipts. [Live, resize and screenshot receipts](windows-validation.json)

## Windows performance

The RX 7900 XT completed all 40 valid timed runs after one discarded 60 s
preheat. The Windows Release executable used FIFO at 60 Hz, logical processor
7 and mains power. Each adjacent pair alternated order, with 120 warm-up and
300 measured frames in each process. The values below use the whole-frame
GPU span and separate medians of the per-run pass p95 values. No pass values
are added to estimate the frame interval.

| Fixture | AO/TAA | Paired GPU p95 increment | Trace p95 | Composition p95 |
| --- | --- | ---: | ---: | ---: |
| 02 scooter | Off | +0.276 ms | 0.254 ms | 0.404 ms |
| 02 scooter | On | +0.337 ms | 0.257 ms | 0.408 ms |
| 04 original bar | Off | +0.623 ms | 0.468 ms | 0.844 ms |
| 04 IBL bar | On | +0.788 ms | 0.492 ms | 0.803 ms |

All four groups meet +2.50 ms. The two 04 groups use different approved
fixtures and compare only within each group. The raw per-frame GPU series
and process logs are under `C:/atl182-evidence/paired`.
[Pair results](paired-summary.json) · [Stage medians](gpu-stage-medians.json)
· [Protocol](paired-protocol.json) · [Stop receipt](paired-stop.json)

The separate default Forward gate returned **PASS, exit 0** in one
comparable, conformant run. `cpu_active_ms` was 2.1355 ms against 2.0407 ms
(+4.65%, within +5.00%). Both experiments tested source `bc2b3844` with the
same binary. The reference baseline and policy are unchanged.
[Formal result](windows-gate.json) · [Exit receipt](windows-gate-receipt.json)

## Synthetic lighting and compatibility controls

The matte shelf adds a mean +0.000582 linear red signal to the wall. The
intervening blocker reduces it to +0.000264. On the IBL control, green and
blue decrease by 0.000816 and 0.000970, demonstrating signed fallback
replacement. Each control has unchanged pre-GI opaque HDR across the toggle.
All 35,214 isolated mirror pixels, 33,650 black-base emission pixels and
416,187 sky pixels in the protected fixture match HDR exactly.
[Control images](controlled-surfaces.jpg) · [Measurements](controlled-surfaces.json)

In the 03 filtered-depth control at pixel (8, 411), the Mask winner produces
main D32 0.99124837 at E35144. Filtered AO depth at E39213 preserves the
surface behind it at 0.99732214. SSGI E39286 binds the main D32. All eight
material-record variants have unchanged stripped SPIR-V, retaining the
published below, equal and above Mask cutoff behavior.
[Record shader hashes](record-spirv.json) · [Mask cutoff witness](../0178/mask-cutoff.json)

Switching between otherwise identical On and Off cameras under the locked
viewport override reproduces the two authoring images. Planar reflection
and SSGI + DoF independently use Forward with their specified reasons and
active SSGI during isolated capture.
[Camera switching](camera-switch.json) · [Compatibility routes](compatibility.json)
