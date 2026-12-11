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
