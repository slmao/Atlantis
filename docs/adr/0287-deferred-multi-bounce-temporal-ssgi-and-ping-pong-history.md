# ADR 0287: Deferred Multi-Bounce Temporal SSGI and Ping-Pong History Lifetime

- **Status:** Accepted
- **Acceptance:** Accepted in Design PR #654 (`02812380`)
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Related Spec:** [Spec 0246](../specs/0246-deferred-multi-bounce-temporal-ssgi.md)
- **Amends:** [ADR 0229](0229-deferred-ssgi-inputs-and-lifetime.md) (Deferred SSGI inputs, descriptor counts, `kDeferredGiBudget`, and trace history lifetime) and [ADR 0255](0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md) Decision D3 (Deferred SSGI ray marching, donor sampling, temporal accumulation, and AO coupling; Forward SSGI and GTAO remain unchanged)

## Context

Under [ADR 0229](0229-deferred-ssgi-inputs-and-lifetime.md) and [ADR 0255](0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md) D3, Deferred SSGI traces 4 unrotated rays per half-resolution texel against current-frame opaque HDR only, kills backface hits (`donorFacing <= 0.02`) to pure black `(0,0,0)` at `0.85` coverage, and omits `ao_mb` on hit irradiance in `ssgi_compose.slang`. Post-Spec-0239 Bistro attribution (`8.6233` 5-view MAE) shows these three design limits drive a `−0.526` SSGI counterfactual gap, crush `V03` (`+1.91` worse than disabling SSGI), leave `3.5×–10×` higher trace noise than Unity 6.3 HDRP, and leave crevices over-bright while open surfaces are too dark. Meanwhile, TAA (`taa_resolve.slang`) already stores `log2(viewDistance)` in `taa_history_previous.a`, enabling depth-validated multi-bounce donor lookup and receiver temporal reprojection with zero extra depth-history buffer.

## Decision

1. **Live-only ping-pong half-res SSGI history (`kDeferredGiBudget`: `22 → 26 MiB`; amends ADR 0229 D3):**
   - Replace `DeferredGiResources::trace` with `std::array<std::unique_ptr<rhi::HdrColorTarget>, 2> trace` plus per-slot `initialized[2]`, `next`, `frameIndex`, `valid`, `previousClip`, `scene`, `cameraIdentity`, and `linearSampler`.
   - Live views (`isolated == false`) allocate both half-res `RGBA16F` slots (`+4.15 MiB` raw / `26,312,704 B` total GI VRAM at 1080p `<= 26 MiB`); isolated cold captures (`isolated == true`) allocate only `trace[0]` with `historyValid = 0` and `colorHistoryValid = 0`, preserving zero capture VRAM growth and deterministic captures. `kDeferredPeakBudget` (`144 MiB`) and `kDeferredExtendedPeakBudget` (`152 MiB`) remain unchanged.
2. **Shared read-only `taa_history_previous` import and 112 B Deferred GI constants (amends ADR 0229 D1–D2):**
   - `Renderer::drawFrame` declares `taa_history_previous` once when TAA history exists and grants `ShaderRead` to both `ssgi_trace` (binding 5) and `taa_resolve`, plus `deferred_ssgi_history_previous` (binding 6) for `ssgi_trace`, binding `hdrColorTarget` as fallback when history is absent.
   - Expand `DeferredDiffuseGiConstants` from `48 B` to `112 B` (matching `TemporalResolveConstants`) to pass `previousClipFromCurrentView`, `exposureScale`, `frameIndex`, `historyValid`, and `colorHistoryValid`.
3. **HDRP-aligned bisection ray marching, multi-bounce feedback, 16-frame R2 accumulation, and AO-on-total coupling (amends ADR 0255 D3):**
   - `traceScreenRayDeferred` uses HDRP camera-pullback origin bias, smooth towards-eye UV budgeting (`lerp(0.70, 0.12, smoothstep(0.0, 0.22, dir.z))`, matching HDRP's mip-0 towards-eye budget without a discontinuity at `dir.z == 0`), forward-only `max(rayZ - prevRayZ, 0)` coarse crossing + 4-step bisection validated against exact `0.10 · hitSceneZ` thickness, behind-surface miss (`if (prevBehind) break`), and no donor-normal backface black-kill.
   - `fetchDonorRadiance` samples `previousColorHistory` when reprojected depth matches `previousColorHistory.a` (`|Δlog2(z)| < 0.14`), falling back to `sceneColor`, and clamps HSV Value at `42.0 / exposureScale` (HDRP `SSGI_CLAMP_VALUE = 7.0`).
   - `ssgi_trace.slang` rotates 4 rays/frame over 16 R2 phases, stores unbiased total `E / π` (hit + sky SH miss) in `.rgb` and sample count `1..16` in `.a`, and reprojects at exact half-texel centers (`(prevUv * extent - 0.5) * 0.5 / halfExt`) with `|Δlog2(z)| < 0.08` disocclusion rejection (`alpha <= 0.875`).
   - `ssgi_compose.slang` applies `diffuseVisInBase` (`min(matVis, ao_mb)`) consistently to total indirect diffuse while preserving direct-only (`materialClass == 1.0`) scenes and keeping Forward SSGI unchanged.

## Consequences

### Positive

- Pre-Spec live 5-view Bistro verification (`M8_final_cand`) improves **all 5/5 views** with zero regressions (`5V MAE 8.6233 → 8.1733`, `−0.4500`; `V01 −0.1607`, `V02 −0.0131`, `V03 −1.3949`, `V04 −0.4853`, `V05 −0.1963`; `shift1 5.0930`; `0` badHDR), cuts raw trace noise `5.0×–6.4×`, and boosts Unity `ssgi.raw` correlation by `+0.045` to `+0.150`.
- Reusing `taa_history_previous.a` (`log2(z)`) avoids allocating a separate history depth texture or motion-vector pass; cold captures and Forward/non-Deferred goldens stay invariant.
- Cleanly passes Fatal-VVL validation for Deferred SSGI, TAA, AO, and cold captures.

### Negative / Trade-offs

- Live Deferred SSGI adds one half-res `RGBA16F` target (`+4.15 MiB` at 1080p, `kDeferredGiBudget` `22 → 26 MiB`) and 4 bisection depth taps per hit candidate.
- Multi-bounce donor radiance relies on TAA history (`colorHistoryValid`); when TAA is disabled, Deferred SSGI gracefully falls back to single-bounce temporal accumulation (`previousGiHistory` + `sceneColor`).

## Alternatives Considered

- **Single-bounce fix without multi-bounce / temporal history (removing backface kill or enabling AO-on-total alone):** Tested in P5.32 (`S1`/`S2`); each change alone regressed opposite regions because backface black-kills and missing crevice AO partially canceled each other, while leaving `5×` higher trace noise.
- **Full-screen unbudgeted march with `abs(dzStep) * 1.25` thickness (`M1`):** Over-hit dark foreground occluders on towards-eye rays (`5V = 9.0695`, `+0.4462` regression).
- **Pure `0.10·z` thickness without bisection (`M2`) or donor-normal backface rejection (`M6`):** `M2` tunneled through solid walls (`corr` dropped `0.78 → 0.61`, `V01/V02` regressed); `M6` falsely rejected normal-mapped bricks/cobblestones (`V01 +0.33`, `V02 +0.69`), confirming HDRP's choice to omit donor-normal rejection.
- **Hi-Z depth pyramid + compute shader pass:** Deferred as heavier architectural scope (`+10 MiB` pyramid + new compute RenderGraph passes); 4-step bisection + smooth towards-eye UV budgeting already achieves `0.75–0.85` correlation with Unity's Hi-Z SSGI at zero extra passes.
