# ADR 0277: Burley Disney Diffuse, `N·V`-Aware Dominant Direction, and `.aenv` v3 Smith-Joint GGX Prefiltering

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** Accepted in PR #644 (`003aee68`)
- **Related Spec:** [Spec 0236](../specs/0236-disney-diffuse-and-smith-ggx-ibl-v3.md)
- **Amends:** [ADR 0253](0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) Decisions D1, D2, and D3 (direct diffuse BRDF, `.aenv` specular cubemap prefiltering & schema `2 → 3`, specular dominant direction, and specular mip curve; DFG integration, multi-scatter compensation, `kD` diffuse IBL energy conservation, Lagarde specular AO, and Deferred SSGI DFG binding remain unchanged)

## Context

[ADR 0253](0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) unified direct specular visibility and `.aenv` v2 DFG integration around height-correlated Smith-GGX, but explicitly kept:
1. Direct diffuse as `(1 - F) * (1 - metallic) * diffuseColor / kPi` (retaining a legacy double-`(1 - metallic)` multiplication because all callers already pre-multiply `diffuseColor = baseColor * (1 - metallic)`),
2. Offline cubemap prefiltering as Karis `N·L`-weighted equirectangular sampling on linear `mip / (mipCount - 1)` roughness spacing without Prefiltered Importance Sampling (PIS), and
3. `N·V`-independent specular dominant direction.

P5.31 diagnostics against Unity 6.3 HDRP (post-Spec-0234 `48d1c39e`, Bistro 5-view MAE `9.1118`) showed that Karis `N·L` suppresses warm horizon tail energy by `2×–5×` relative to Smith-Joint `G`, leaving `.aenv` v2 `+Y` specular mip 4 `−38%` too low in red (`R/B = 0.342` vs Unity `0.440` on identical `mip 0`), while Lambertian `(1 - F)` darkens grazing rough masonry. Live matched `.aenv` v3 + `DisneyDiffuse` + `N·V`-aware dominant direction improves all 5 Bistro views (`9.1118 → 8.8106`, `−0.3012`, `0` badHDR).

## Decision

1. **Energy-normalized Burley `DisneyDiffuse` without duplicate `(1 - metallic)` (amends ADR 0253 D1):** Replace `evaluatePbrDirectSplit`'s direct diffuse term in `shaders/common/pbr_surface.slang` with Burley's roughness-coupled diffuse normalized by `1 / 1.03571` (`fd90 = 0.5 + r * (1 + LdotV)`, `lightScatter * viewScatter / (1.03571 * kPi) * diffuseColor`), clamping all Schlick bases `1 - cos` to `[0, 1]`. Direct specular GGX visibility and Turquin multi-scatter compensation stay unchanged.
2. **`.aenv` v3 Smith-Joint `G` + cubemap-pyramid PIS + non-linear mip spacing (amends ADR 0253 D2):** Advance `kEnvironmentArtifactSchemaVersion` `2 → 3` (keeping the 60-byte binary header, `256` face size, `9` mips, `128×128` DFG, `1024` Hammersley samples, SH9, and DFG LUT unchanged; rejecting v1/v2 with `UnsupportedSchemaVersion`). In `environment_processing.cpp`, sample `mip 0` from the equirectangular HDR into a box-downsampled cubemap mip pyramid, map each mip `m = mip / (mipCount - 1)` through `MipmapLevelToPerceptualRoughness(m) = clamp((1.7 - sqrt(max(0, 2.89 - 2.8 * m))) / 1.4, 0, 1)`, and weight each sample by exact height-correlated Smith-Joint `G` (`0.5 * NdotL / (NdotL + sqrt(a2 + (1 - a2) * NdotL^2))`) sampled at PIS mip `clamp(0.5 * log2(invOmegaP / (sampleCount * 0.25 * D_GGX)) + alpha, 0, maxMip)`.
3. **`N·V`-aware dominant direction & matched inverse mip curve across all IBL shaders (amends ADR 0253 D3):** Update `evaluatePbrSpecularDominantDirection` in `pbr_surface.slang` to Frostbite/HDRP's `N·V`-aware form (`(sqrt(1 - r^2) + r^2) * clamp(a^2 + a * NdotV^2, 0, 1)` where `a = 1 - r^2`) and evaluate specular IBL mip via exact inverse `r * (1.7 - 0.7 * r) * maxMip` across `resolve.slang`, `pbr_ibl*.slang`, and specialized `pbr_{clearcoat,sheen,anisotropic}_ibl*.slang`. Retain `kD = max(1 - specAlbedo, 0) * (1 - metallic)` so white-furnace energy conservation (`1.000`) stays exact.

## Consequences

### Positive

- Fixes the partial-metallic double-`(1 - metallic)` defect, eliminates grazing rough-surface diffuse darkening, and aligns rough specular IBL chroma within `1%` of reference Smith-Joint `G` convolution (`+Y R/B = 0.435` vs `0.440`).
- Non-linear mip spacing gives glossy/medium roughnesses (`r ∈ [0, 0.5]`) finer mip resolution (`0..5.4` vs `0..4.0`) with an exact analytic cooker↔shader inverse.
- Cubemap-pyramid PIS removes `atan2`/`acos` from the 1024-sample prefilter inner loop (faster CPU cooking and fewer specular fireflies) with zero GPU VRAM, pass, descriptor, or shader-variant increase.

### Negative / Trade-offs

- External `.aenv` v2 artifacts must be re-cooked to schema v3; stale v2 files fail fast with `UnsupportedSchemaVersion`.
- Standard and specialized PBR/IBL image regression goldens (~17, matching Spec 0212's precedent) change intentionally and require human visual review per ADR 0042.

## Alternatives Considered

- **Shader-only mip remap (`r * (1.7 - 0.7 * r) * 8.0`) on linear `.aenv` v2:** Rejected — breaks the cooker↔shader inverse contract by sampling `r = 0.675` for a `r = 0.5` surface and leaves Karis `N·L` horizon suppression intact.
- **Smith-Joint `G` + PIS keeping linear mip spacing (`mip / 8`):** Tested live (`8.8231` vs `8.8106`); rejected in favor of the matched non-linear curve, which allocates better mip resolution to glossy/medium roughnesses and improves Bistro by an additional `−0.0125` MAE with zero extra runtime cost.
- **Adding a 3-channel `diffuseFGD` DFG LUT for Disney diffuse IBL:** Rejected for this slice — changes `.aenv` DFG pixel format (`RG16F → RGBA16F`), breaks ADR 0253's strict `1.000` white-furnace sum without extra normalization, and is separable if later warranted.
