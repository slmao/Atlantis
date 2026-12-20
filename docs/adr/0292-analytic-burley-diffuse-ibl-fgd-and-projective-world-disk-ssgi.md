# ADR 0292: Analytic Burley Diffuse IBL FGD and Projective World-Disk Deferred SSGI

- **Status:** Proposed
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Related Spec:** [Spec 0253](../specs/0253-pbr-diffuse-ibl-fgd-and-deferred-ssgi-raymarch-denoise.md)
- **Amends:** [ADR 0253](0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) (D3/D5: diffuse IBL weight & `ssgi_compose` DFG binding), [ADR 0277](0277-disney-diffuse-dominant-direction-and-smith-ggx-ibl-v3.md) (D1: indirect diffuse IBL consistency), and [ADR 0287](0287-deferred-multi-bounce-temporal-ssgi-and-ping-pong-history.md) (Deferred SSGI raymarch setup & bilateral denoise)

## Context

Post-Spec-0248 Bistro attribution (`7.3028` 5-view MAE against Unity 6.3 HDRP) isolated two physically grounded engine defects responsible for a combined `−1.6001` MAE counterfactual ceiling (`7.3010 → 5.7009`):

1. **Direct vs. indirect diffuse BRDF mismatch:** [ADR 0277](0277-disney-diffuse-dominant-direction-and-smith-ggx-ibl-v3.md) D1 upgraded direct diffuse lighting to energy-normalized Burley `DisneyDiffuse` (`1 / 1.03571`), while indirect diffuse IBL + SSGI kept [ADR 0253](0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) D3's `(1 − specAlbedo) · (1 − metallic)`. At grazing angles (`N·V ∈ [0.1, 0.3]`), `(1 − specAlbedo)` falls to `0.59–0.85` whereas integrated Burley `DisneyDiffuse` retro-reflection is `0.82–1.23`, depressing grazing indirect diffuse by `8%–40%` (`−0.3746` MAE ceiling across all 5 views).
2. **Deferred SSGI near-plane ray-kill bug and narrow `±4 px` denoiser:** Under [ADR 0287](0287-deferred-multi-bounce-temporal-ssgi-and-ping-pong-history.md), `traceScreenRayDeferred` pushed camera-facing ray endpoints (`dir.z > 0`) to the near plane (`z = −0.08`), exploding `duvLen` to `60–500` screens on off-center pixels so `tClip = maxUv / duvLen <= 0.002` killed `23%–78%` of camera-facing rays before step 1 and fell back to open-sky SH (`DeepOcc` `2.34×–2.91×` too bright). Downstream, `ssgi_compose.slang`'s `5×5` half-resolution screen grid spanned only `±4 px`, unable to filter across foreground occluders along background walls and ceilings.

## Decision

1. **Analytic 10-term pre-integrated Burley `DisneyDiffuse` IBL weight (`evaluatePbrDiffuseIblFgd`, amends ADR 0253 D3/D5 & extends ADR 0277 D1):**
   - Represent the hemisphere integral of energy-normalized Burley `DisneyDiffuse` (`1 / 1.03571`) analytically in `shaders/common/pbr_surface.slang` via a 10-term polynomial in `(NdotV, perceptualRoughness, (1 − NdotV)^5)` matching HDRP's `IntegrateGGXAndDisneyDiffuseFGD.z` LUT to `0.00033` mean error (`p99 = 0.00136`).
   - Apply `evaluatePbrDiffuseIblFgd(ndotv, roughness) * (1 - metallic)` identically in Forward (`pbr_ibl`, `pbr_ibl_normal_map`) and Deferred (`resolve`, `ssgi_compose`) to preserve Forward/Deferred IBL parity without bumping `.aenv` v3 (`RG16F` DFG LUT) to schema v4.
   - Remove the now-unused `dfgLutSampler` binding from `deferred/ssgi_compose` (`SAMPLER_COUNT 7 → 6`) and `deferred/ssgi_compose_ao` (`8 → 7`) across `ssgi_compose.slang`, `shaders/CMakeLists.txt`, `deferred_frame.cpp`, and `renderer.cpp`.
2. **Near-plane-safe projective raymarch & binary hit/miss in Deferred `ssgi_trace` (amends ADR 0287):**
   - Form `P1 = P0 + dir * min(1.0, 0.5 * (-P0.z) / max(dir.z, 1e-4))` (strictly in front of the near plane), march in exact projective `(px, 1/z)` coordinates clipped to `[0.5, W-0.5] × [0.5, H-0.5] × [1/65000, 1/0.06]` from `tStart = 1.5 / pxLen` across 64 dual-regime steps (`towardsEye`: linear `<= 128 px`; forward/lateral: full-frustum quadratic) with 4-step bisection, unclamped `max(sceneZ * 0.10, 0.02)` relative thickness, capped `coarseThickness = fineThickness + min(forwardDz * 0.6, sceneZ * 0.25)`, and binary hit/miss (`conf = 1.0` on hit, sky SH on miss only).
3. **Silhouette-guarded 24-tap world-space tangent-plane Vogel-disk denoise in Deferred `ssgi_compose` (amends ADR 0287):**
   - Replace the `5×5` screen-grid filter on `ATLANTIS_DEFERRED_SSGI` with a 24-tap IGN-rotated cubic-density Vogel disk over the receiver's view-space tangent plane (`worldRadius = dist · 0.70 / lerp(5, 50, saturate(dist / 500))`), testing each half-resolution representative pixel (`tapHalf * 2 + 1`) against the expected tangent-plane depth (`max(0.14, 0.015 · expectedZ)`) and normal (`nDot >= 0.65`), with a matching depth/normal silhouette guard on the center half-resolution tap.

## Consequences

### Positive

- Pre-Spec live 5-view Bistro verification (`P5.35`, zero scene/asset changes, `dEV = 0`) improves denoised `SSGI_vs_U` Pearson correlation on all 5 views (`V01 0.733 → 0.889`, `V02 0.681 → 0.835`, `V03 0.844 → 0.878`, `V04 0.782 → 0.915`, `V05 0.815 → 0.847`), reduces pure-engine 5-view MAE `7.3028 → 7.1360 (−0.1668)` (`V01 −0.32`, `V02 −1.07`, `V04 −0.29`, `shift1 4.3063 → 4.1433`, `0` badHDR), and keeps Deferred GPU frame time neutral (`0.5379 ms` vs `0.5324 ms` baseline on `integrated_showcase_demo`).
- Zero `.aenv` v3 schema bump or asset re-cooking, zero new SPIR-V shaders (`199 <= 200`, Android `49`), zero VRAM budget increase (`kDeferredGiBudget = 26 MiB`, `kDeferredExtendedPeakBudget = 168 MiB`), and one fewer texture fetch + descriptor binding in `deferred/ssgi_compose*`.
- Preserves strict Forward/Deferred IBL parity (`Spec 0212 #490` passes under Fatal VVL).

### Negative / Trade-offs

- Unifying Forward + Deferred diffuse IBL requires refreshing 4 committed Forward IBL image-regression goldens (`ibl_material_demo`, `integrated_showcase_demo`, `pbr_normal_map_demo`, `pbr_materials_showcase`) under [ADR 0042](0042-image-regression-testing-comparison-methodology-and-test-ownership-boundary.md).
- Deferred SSGI remains half-resolution without a Hi-Z depth pyramid (deferring Hi-Z pyramid infrastructure and full-res SSGI targets to a future milestone if needed).

## Alternatives Considered

- **Store `diffuseFGD` in a 3rd channel of the `.aenv` DFG LUT (`.aenv` schema v4, `RGBA16F`):** Rejected — doubles DFG LUT memory, forces a breaking `.aenv` v4 migration across all cooked environments, and adds a texture fetch in `ssgi_compose`, whereas the 10-term analytic polynomial is `0.00033` mean error in pure ALU.
- **Apply `evaluatePbrDiffuseIblFgd` to Deferred only to avoid refreshing 4 Forward goldens:** Rejected — breaks Forward/Deferred IBL parity (`Spec 0212 #490` contract) and forks PBR surface shading between Forward and Deferred.
- **Add a 6-mip Hi-Z min-depth pyramid + full-resolution SSGI trace targets (`+25 MiB` VRAM, `+1` shader hitting the `200/200` budget ceiling):** Deferred — CPU 7-mip Hi-Z simulation confirmed nearly identical view-mean SSGI radiance (`0.15%–2%`) to our projective 64-step march, while our zero-budget-increase shader upgrade already lifts denoised `SSGI_vs_U` correlation to `0.835–0.915`.
