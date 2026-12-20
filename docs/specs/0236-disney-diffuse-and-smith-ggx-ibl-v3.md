# Spec 0236 — Burley Disney Diffuse, `N·V`-Aware Dominant Direction, and `.aenv` v3 Smith-Joint GGX Prefiltering

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0236](../plans/0236-disney-diffuse-and-smith-ggx-ibl-v3.md)
- **Approval:** Approved in PR #644 (`003aee68`)
- **Related ADR(s):** [ADR 0277](../adr/0277-disney-diffuse-dominant-direction-and-smith-ggx-ibl-v3.md) (Accepted)

## Summary

Complete the physical PBR/IBL contract started in [Spec 0212](0212-unified-pbr-brdf-ibl-and-specular-ao.md) / [ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) by upgrading:
1. Direct PBR diffuse in `pbr_surface.slang` from Fresnel-subtracted Lambertian (which also double-multiplied `(1 - metallic)`) to energy-normalized Burley `DisneyDiffuse`.
2. Specular IBL dominant direction in `pbr_surface.slang` to Frostbite/HDRP's `N·V`-aware formulation.
3. Offline `.aenv` specular cubemap prefiltering (`environment_processing.cpp`, schema `2 → 3`) from Karis `N·L` weighting and linear mip roughness to height-correlated Smith-Joint `G` weighting with cubemap-pyramid Prefiltered Importance Sampling (PIS) and the exact inverse pair `MipmapLevelToPerceptualRoughness` ↔ `PerceptualRoughnessToMipmapLevel` (`r * (1.7 - 0.7 * r) * maxMip`) across all IBL shaders.

Zero RHI, Vulkan Backend, RenderGraph, Renderer, World, Scene, SDK, Editor, VRAM, descriptor-binding, or shader-manifest count changes.

## Motivation / Problem Statement

Post-Spec-0234 (`48d1c39e`, Bistro P5.30: 5-view RGB8 MAE `9.1118`), residual analysis against Unity 6.3 HDRP isolates three physical defects explicitly left untouched by Spec 0212:

- **Direct diffuse deficit & double-`(1 - metallic)` bug:** `pbr_surface.slang:92` computes `(1 - F) * (1 - surface.metallic) * diffuseColor / kPi` even though every caller already passes `diffuseColor = baseColor * (1 - metallic)` (squaring `(1 - metallic)` on partial metals) and suppresses grazing retro-reflection on rough sunlit masonry (`V03` sunlit `−0.252 EV`).
- **Narrow, cyan-biased Karis cubemap prefiltering:** `environment_processing.cpp:150–169` filters specular mips with linear `mip / (mipCount - 1)` roughness, unprefiltered equirectangular taps, and Karis `N·L` weighting instead of height-correlated Smith-Joint `G`. Against Unity's `SkyboxCubemapConvolution` on identical `mip 0` radiance (`+Y R/B = 0.290` vs `0.292`), `.aenv` v2 exhibits a `−38%` `+Y` red deficit at `r = 0.50` (`R/B = 0.342` vs `0.440`), tinting rough specular reflections cyan-blue across all 5 views. Smith-Joint `G` + PIS closes this to `0.435` vs `0.440` (`1%`).
- **`N·V`-blind dominant direction:** `evaluatePbrSpecularDominantDirection` bends rough reflections toward `N` independently of view angle rather than tracking Frostbite/HDRP's `N·V`-dependent lobe shift.
- **Live 5-view Bistro verification (`P5.31`):** The matched cooker+shader `.aenv` v3 candidate drops 5-view MAE `9.1118 → 8.8106` (`−0.3012`, **5/5 views improve** by `−0.18` to `−0.38` each: `V01 8.64`, `V02 10.08`, `V03 11.29`, `V04 6.85`, `V05 7.19`; `dEV = 0`, `0` badHDR).

## Goals

- Replace `evaluatePbrDirectSplit`'s direct diffuse term with energy-normalized Burley `DisneyDiffuse` (`1 / 1.03571`) and remove the redundant `(1 - surface.metallic)` factor.
- Upgrade `evaluatePbrSpecularDominantDirection` to the `N·V`-aware Frostbite/HDRP formulation.
- Upgrade `.aenv` specular prefiltering (`environment_processing.cpp`) to height-correlated Smith-Joint `G`, cubemap-pyramid PIS, and non-linear mip spacing (`MipmapLevelToPerceptualRoughness`), paired with `evaluatePbrEnvironmentMipLevel` across all standard and specialized IBL shaders, advancing `kEnvironmentArtifactSchemaVersion` `2 → 3`.
- Preserve ADR 0253 white-furnace energy conservation (`±0.005` of `1.000`), exact constant-HDR identity, deterministic baking, Forward/Deferred parity, and `kOmitEnvironmentSpecular` additivity.

## Non-Goals

- Changing `.aenv` binary header/payload layout (`60` B header, `faceSize = 256`, `mipCount = 9`, `dfg = 128×128`, `sampleCount = 1024`), SH irradiance projection, DFG LUT integration, or `kD = max(1 - specAlbedo, 0) * (1 - metallic)` diffuse IBL energy conservation.
- Adding a third DFG channel (`diffuseFGD`), runtime GPU cubemap convolution, or new shader permutations/bindings.
- Deferred SSGI or inverse-square point-light attenuation (tracked separately for P5.32+).

## Requirements

### Functional

- **R1 (Direct Burley `DisneyDiffuse` & metallic fix).** In `shaders/common/pbr_surface.slang`, `evaluatePbrDirectSplit` must compute:
  ```hlsl
  float lightDotView = dot(light, view);
  float fd90 = 0.5 + surface.roughness * (1.0 + lightDotView);
  float lightScatter = 1.0 + (fd90 - 1.0) * pow(clamp(1.0 - normalDotLight, 0.0, 1.0), 5.0);
  float viewScatter = 1.0 + (fd90 - 1.0) * pow(clamp(1.0 - normalDotView, 0.0, 1.0), 5.0);
  terms.diffuse = diffuseColor * (lightScatter * viewScatter) / (1.03571 * kPi);
  ```
  with clamped Fresnel base `clamp(1.0 - viewDotHalfway, 0.0, 1.0)` and no duplicate `(1.0 - surface.metallic)`. Every caller continues to pass `diffuseColor = baseColor * (1.0 - metallic)`.
- **R2 (`N·V`-aware dominant direction & environment mip helper).** In `shaders/common/pbr_surface.slang`:
  - `evaluatePbrSpecularDominantDirection(normal, view, roughness)` uses `ndotv = clamp(dot(normal, view), 0.0, 1.0)`, `r2 = roughness * roughness`, `a = 1.0 - r2`, `lerpFactor = (sqrt(max(a, 0.0)) + r2) * clamp(a * a + a * ndotv * ndotv, 0.0, 1.0)`, returning `normalize(lerp(normal, reflection, lerpFactor))`.
  - Add `evaluatePbrEnvironmentMipLevel(roughness, maxMipLevel)` returning `r * (1.7 - 0.7 * r) * maxMipLevel` (for clamped `r ∈ [0, 1]`).
  - Update `resolve.slang`, `pbr_ibl*.slang`, `pbr_clearcoat_ibl*.slang`, `pbr_sheen_ibl*.slang`, and `pbr_anisotropic_ibl*.slang` so every specular cubemap `SampleLevel` uses the matching `r * (1.7 - 0.7 * r) * maxMip` curve.
- **R3 (`.aenv` v3 Smith-Joint `G` + cubemap-pyramid PIS baker).** In `src/asset_system/`:
  - Bump `kEnvironmentArtifactSchemaVersion` `2 → 3` (`environment_artifact.h`); reject schema `1`, `2`, and `4+` with `UnsupportedSchemaVersion`. Keep 60-byte header layout, SH9 projection, and DFG LUT integration unchanged.
  - In `environment_processing.cpp`, sample `mip 0` from the equirectangular source, build a box-filtered `2×2` cubemap mip pyramid (`sourceMips[0..mipCount-1]`), map `mip ∈ [1, mipCount - 1]` via `m = mip / (mipCount - 1)` and `roughness = clamp((1.7 - sqrt(max(0.0, 2.89 - 2.8 * m))) / 1.4, 0.0, 1.0)`, and prefilter with Hammersley GGX samples (`alpha = max(r * r, 1e-3)`), cubemap-pyramid PIS (`invOmegaP = (6 * faceSize^2) / (4 * pi)`, `pdf = 0.25 * D_GGX(NdotH, alpha)`, `mipLevel = clamp(0.5 * log2(1 / (sampleCount * pdf) * invOmegaP) + alpha, 0.0, maxMip)`), and Smith-Joint `G` weight `0.5 * NdotL / (NdotL + sqrt(a2 + (1 - a2) * NdotL^2))` accumulated in `double`.
- **R4 (Parity, invariance, and goldens).** Constant-HDR inputs must preserve exact binary16 cubemap values across all mips; baking remains byte-deterministic; Forward vs Deferred PBR parity and `kOmitEnvironmentSpecular` additivity hold; affected PBR/IBL image regression goldens (~17, matching Spec 0212's precedent) are categorized per [ADR 0042](../adr/0042-image-regression-testing-comparison-methodology-and-test-ownership-boundary.md) for human visual review while unlit/sky/shadow-caster goldens stay unchanged.

### Non-functional

- **R5 (Safety, performance, and portability).** Zero `NaN`/`Inf`/negative HDR pixels across `r ∈ [0, 1]`, `m ∈ [0, 1]`, and grazing angles; zero Vulkan Validation Layer warnings/errors; zero new GPU memory or shader variants; faster CPU environment cooking (no `atan2`/`acos` inside the 1024-sample loop); Windows + Android builds clean; official performance gate executed and reported honestly.

## Proposed Design

All shader math lives in `shaders/common/pbr_surface.slang` (pure-value helpers, preserving ADR 0221 D1) plus minimal mip-curve call-site updates in the 9 IBL shaders (zero descriptor/manifest changes). Offline prefiltering stays strictly inside `src/asset_system/src/environment_processing.cpp` (preserving ADR 0043/0069), and every existing `.aenv` consumer (`cook_command.cpp`, `scene_load.cpp`, `environment_realization.cpp`) already keys off `kEnvironmentArtifactSchemaVersion`.

## Architectural Impact

Amends [ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) Decisions D1, D2, and D3 (direct diffuse BRDF, `.aenv` specular prefiltering & schema `2 → 3`, dominant direction, and specular mip mapping) via [ADR 0277](../adr/0277-disney-diffuse-dominant-direction-and-smith-ggx-ibl-v3.md). No module boundary, RHI, Vulkan Backend, RenderGraph, Renderer, World, Authoring, Connection, Remote, SDK, or Editor changes.
