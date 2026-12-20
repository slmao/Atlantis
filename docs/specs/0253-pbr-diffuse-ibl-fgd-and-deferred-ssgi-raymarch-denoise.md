# Spec 0253 — Analytic Burley Diffuse IBL FGD and Deferred SSGI Projective Raymarch & World-Disk Denoise

- **Status:** Draft
- **Author:** Antigravity
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0253](../plans/0253-pbr-diffuse-ibl-fgd-and-deferred-ssgi-raymarch-denoise.md)
- **Related ADR(s):** [ADR 0292](../adr/0292-analytic-burley-diffuse-ibl-fgd-and-projective-world-disk-ssgi.md) (Proposed)

## Summary

Align indirect diffuse IBL weighting with Atlantis's Burley `DisneyDiffuse` direct BRDF ([ADR 0277](../adr/0277-disney-diffuse-dominant-direction-and-smith-ggx-ibl-v3.md)) and fix two precision/denoising defects in Windows Deferred SSGI ([ADR 0287](../adr/0287-deferred-multi-bounce-temporal-ssgi-and-ping-pong-history.md)) at **zero new shader count, zero new VRAM targets, and zero `.aenv` schema change**:

1. **Unified analytic Burley `DisneyDiffuse` IBL FGD (`shaders/common/pbr_surface.slang`, Forward & Deferred):** Add `evaluatePbrDiffuseIblFgd(normalDotView, perceptualRoughness)` — a 10-term analytic polynomial fit (`mean error 0.00033`, `p99 0.00136`) to the hemisphere-integrated energy-normalized Burley `DisneyDiffuse` (`1 / 1.03571`) pre-integration LUT — and apply `evaluatePbrDiffuseIblFgd(ndotv, roughness) * (1 - metallic)` consistently across Forward (`pbr_ibl.slang`, `pbr_ibl_normal_map.slang`) and Deferred (`diffuse_lighting.slang`, `resolve.slang`, `ssgi_compose.slang`). Because `ssgi_compose.slang` no longer needs `specAlbedo` to derive `kD`, remove its `dfgLutSampler` binding (`SAMPLER_COUNT 7/8 → 6/7`) and its unused DFG fallback binding in `Renderer::drawFrame`.
2. **Deferred SSGI well-conditioned projective raymarch (`shaders/screen_space_diffuse_gi/ssgi_trace.slang`):** Replace near-plane endpoint projection (`tNear = (-0.08 - P0.z) / dir.z`, whose `duvLen` overflow caused `tClip <= 0.002` to silently kill `23%–78%` of camera-facing rays on off-center surfaces) with a near-plane-safe endpoint `P1 = P0 + dir * min(1.0, 0.5 * (-P0.z) / max(dir.z, 1e-4))`, exact screen-frustum `(px, 1/z)` clipping, 64-step dual-regime traversal (`towardsEye` linear `<= 128 px`, forward/lateral full-frustum quadratic), capped `coarseThickness` (`fineThickness + min(forwardDz * 0.6, sceneZ * 0.25)`), unclamped `0.10 · sceneZ` HDRP relative thickness (`max(sceneZ * 0.10, 0.02)`), and binary hit/miss (`conf = 1.0`, removing `maxDist = 32`, `distFade`, and `edgeConfidence` sky leakage).
3. **Deferred SSGI world-space tangent-plane disk bilateral filter (`shaders/screen_space_diffuse_gi/ssgi_compose.slang`):** Replace the fixed `5×5` half-resolution screen-grid filter (`±4 px` support) on the `ATLANTIS_DEFERRED_SSGI` path with a 24-tap Vogel-disk bilateral filter over the receiver's world-space tangent plane (`worldRadius = dist · 0.70 / lerp(5, 50, saturate(dist / 500))`) with tangent-plane depth rejection (`max(0.14, 0.015 · expectedZ)`), normal rejection (`nDot >= 0.65`), and a depth/normal silhouette guard on the half-resolution center tap.

Forward SSGI (`#ifndef ATLANTIS_DEFERRED_SSGI`), specialized Forward IBL shaders (`pbr_clearcoat_ibl*`, `pbr_sheen_ibl*`, `pbr_anisotropic_ibl*`), RHI, Vulkan Backend, RenderGraph, Asset System, `.aenv` v3 schema, Android shader count (`49`), total SPIR-V budget (`199 <= 200`), and all Deferred memory budgets (`kDeferredGiBudget = 26 MiB`, `kDeferredExtendedPeakBudget = 168 MiB`) remain unchanged.

## Motivation / Problem Statement

Post-Spec-0248 (`f3b94a73`, Bistro P5.34 5-view MAE `7.3028`), exact pass-by-pass attribution against Unity 6.3 HDRP isolates two distinct, general-purpose engine gaps (combined exact counterfactual ceiling `−1.6001` MAE, `7.3010 → 5.7009`):

- **Direct vs. indirect diffuse BRDF mismatch (`−0.3746` MAE counterfactual ceiling across 5/5 views):** [Spec 0236](0236-disney-diffuse-and-smith-ggx-ibl-v3.md) adopted energy-normalized Burley `DisneyDiffuse` for direct lighting, while indirect diffuse IBL + SSGI still used `(1 − specAlbedo) · (1 − metallic)`. At grazing angles (`N·V ∈ [0.1, 0.3]`), `(1 − specAlbedo)` drops to `0.59–0.85` where integrated Burley `DisneyDiffuse` retro-reflection is `0.82–1.23` (`+4.0%` to `+5.6%` view-average deficit on streets, floors, tables, and walls).
- **Deferred SSGI near-plane ray-kill bug & narrow `±4 px` denoiser (`−1.3698` MAE counterfactual ceiling across 5/5 views):**
  - Projecting `P1` to `z = -0.08` caused `duvLen` to explode to `60–500` screens on off-center camera-facing geometry, triggering `if (tClip <= 0.002) return 0.0;` and killing **`63.9%` (`V01`), `26.9%` (`V02`), `78.0%` (`V03`), `22.6%` (`V04`), and `32.4%` (`V05`)** of camera-facing normal rays before step 1 — washing out recessed occlusion (`DeepOcc` `2.34×–2.91×` brighter than Unity HDRP on back-bar shelves, under-balcony overhangs, awnings, and doorways).
  - The fixed `±4 px` half-res filter in `ssgi_compose.slang` could not span foreground occluders (bar stools, chairs, railings) along background walls/ceilings, unlike a world-space tangent-plane disk filter.
- **Pre-Spec live 5-view GPU feasibility (`P5.35`, zero scene/asset edits, `dEV = 0`):** Live GPU prototype (`probe5_center_guard`) raises denoised `SSGI_vs_U` Pearson correlation across all 5 views (`V01 0.733 → 0.889`, `V02 0.681 → 0.835`, `V03 0.844 → 0.878`, `V04 0.782 → 0.915`, `V05 0.815 → 0.847`), cuts pure-engine 5-view MAE **`7.3028 → 7.1360 (−0.1668)`** (`V01 7.0229`, `V02 8.4247`, `V04 4.8695`, `shift1 4.3063 → 4.1433`, `0` badHDR; `V03` temporary `+0.80` exposes a separate `−13.5%` legacy `bistro_unity_day.hdr` skybox calibration offset previously masked by the `78%` ray-kill bug), preserves `0.5379 ms` Deferred GPU frame time (`integrated_showcase_demo`, vs `0.5324 ms` baseline), and passes `12/12` Deferred/SSGI/Forward-Deferred parity Fatal-VVL tests (`Spec 0212 #490` included).

## Goals

- Unify Forward (`pbr_ibl`, `pbr_ibl_normal_map`) and Deferred (`resolve`, `ssgi_compose`) indirect diffuse IBL weighting onto `evaluatePbrDiffuseIblFgd(ndotv, roughness) * (1 - metallic)` with zero `.aenv` schema change and remove the now-unused `dfgLutSampler` binding from `deferred/ssgi_compose*`.
- Fix Deferred SSGI's near-plane projection overflow (`tClip <= 0.002` ray kills), remove `maxDist = 32` / `distFade` / `edgeConfidence` / `1.0 m` thickness clamping, and upgrade Deferred `ssgi_compose` to a silhouette-guarded 24-tap world-space tangent-plane disk bilateral filter.
- Preserve Forward SSGI bit-for-bit, keep `totalUnique <= 200` (`199`) and Android `49`, keep Deferred memory budgets unchanged (`kDeferredGiBudget = 26 MiB`, `kDeferredExtendedPeakBudget = 168 MiB`), and refresh only the 4 affected Forward IBL image-regression goldens (`ADR 0042` intentional shading improvement).

## Non-Goals

- Adding a Hi-Z depth mip pyramid, full-resolution SSGI trace buffers, compute shaders, or bumping `.aenv` v3 to v4.
- Modifying Forward SSGI, specialized clearcoat/sheen/anisotropic IBL shaders, RHI, Vulkan Backend, RenderGraph, Asset System, or scene/camera schemas.
- Modifying Bistro scene/environment assets inside this engine PR (any local Bistro Exterior skybox physical calibration is handled separately with explicit user sign-off).

## Requirements

### Functional

- **R1 (Unified analytic Burley `DisneyDiffuse` IBL FGD & `ssgi_compose` DFG removal).**
  - `shaders/common/pbr_surface.slang` provides `evaluatePbrDiffuseIblFgd(float normalDotView, float perceptualRoughness)` returning the clamped `[0.5, 1.5]` 10-term analytic hemisphere integral of energy-normalized Burley `DisneyDiffuse` (`1 / 1.03571`).
  - `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`, `shaders/deferred_opaque_probe/diffuse_lighting.slang`, `shaders/deferred_opaque_probe/resolve.slang`, and `shaders/screen_space_diffuse_gi/ssgi_compose.slang` compute diffuse IBL weight as `float3(evaluatePbrDiffuseIblFgd(ndotv, roughness) * (1.0 - metallic))`.
  - `ssgi_compose.slang` (`ATLANTIS_DEFERRED_SSGI`), `shaders/CMakeLists.txt`, `src/renderer/src/deferred_frame.cpp`, and `src/renderer/src/renderer.cpp` drop `dfgLutSampler` from `deferred/ssgi_compose` (`SAMPLER_COUNT 7 → 6`) and `deferred/ssgi_compose_ao` (`SAMPLER_COUNT 8 → 7`).
- **R2 (Deferred SSGI well-conditioned projective raymarch).**
  - `traceScreenRayDeferred` in `shaders/screen_space_diffuse_gi/ssgi_trace.slang` computes `P1 = P0 + dir * (dir.z > 1e-4 ? min(1.0, 0.5 * (-P0.z) / dir.z) : 1.0)`, projects `(px, 1/z)`, clips `tMax` strictly against `[0.5, W-0.5] × [0.5, H-0.5] × [1/65000, 1/0.06]`, and starts at `tStart = 1.5 / pxLen` with zero near-plane `tClip` ray kills.
  - Marches `kSteps = 64` steps (`towardsEye`: linear `<= 128 px`; forward/lateral: quadratic full-frustum) with 4-step bisection, `fineThickness = max(sceneZ * 0.10, 0.02)`, `coarseThickness = fineThickness + min(forwardDz * 0.6, sceneZ * 0.25)`, self-intersection distance guard `max(0.03, -center.z * 0.004)`, and binary hit/miss (`float4(hitColor, 1.0)` on hit, `0.0` on miss).
- **R3 (Deferred SSGI silhouette-guarded world-space tangent-disk bilateral denoise).**
  - `ssgi_compose.slang` (`#ifdef ATLANTIS_DEFERRED_SSGI`) replaces the `5×5` screen-grid loop with a 24-tap cubic-density Vogel disk rotated by per-pixel IGN in the receiver's view-space tangent plane (`worldRadius = length(here) · 0.70 / lerp(5, 50, saturate(length(here) / 500))`, `sigma = 0.9 · max(worldRadius, 0.02)`), projecting each tap via `projectToUv`, sampling the half-res trace representative pixel (`tapHalf * 2 + 1`) with tangent-plane depth tolerance `max(0.14, 0.015 · expectedZ)` and normal threshold `nDot >= 0.65`, and gating the center half-res sample (`abs(centerHalfDepth - depth) <= max(0.08, 0.012 · depth) && dot(worldN, centerHalfN) >= 0.70`, falling back to `centerSample` only when `total <= 1e-5`).
  - Forward SSGI (`#else` branch in `ssgi_trace.slang` and `ssgi_compose.slang`) remains bit-for-bit unchanged.
- **R4 (Invariance, golden refreshes & verification).**
  - `tests/runtime/runtime_smoke_gpu_tests.cpp` updates Spec 0212's environment-free Deferred SSGI test for the removed DFG binding and adds a `[spec0253]` Fatal-VVL GPU test verifying grazing-angle Burley diffuse IBL lift, Forward/Deferred IBL parity, off-center camera-facing SSGI occlusion (catching the `tClip` regression), finite non-negative HDR, and unchanged GI budget (`<= 26 MiB`).
  - Only the 4 affected Forward IBL committed goldens (`ibl_material_demo`, `integrated_showcase_demo`, `pbr_normal_map_demo`, `pbr_materials_showcase`) are refreshed and visually verified per [ADR 0042](../adr/0042-image-regression-testing-comparison-methodology-and-test-ownership-boundary.md); all other `tests/image_regression` goldens remain untouched.
  - Windows Release Ninja, Android `arm64-v8a`, `spirv-val`, `tests/shader_system` (`totalUnique = 199 <= 200`, `android = 49`), `tests/renderer`, `tests/runtime` (Fatal VVL), `tests/image_regression`, and official `--gate` performance verification pass cleanly.

## Proposed Design

Keep all changes localized to 7 shader files (`pbr_surface.slang`, `diffuse_lighting.slang`, `resolve.slang`, `pbr_ibl.slang`, `pbr_ibl_normal_map.slang`, `ssgi_trace.slang`, `ssgi_compose.slang`), `shaders/CMakeLists.txt`, 2 renderer C++ files (`deferred_frame.cpp`, `renderer.cpp`), `tests/runtime/runtime_smoke_gpu_tests.cpp`, and the 4 affected Forward IBL goldens. Removing `dfgLutSampler` from `deferred/ssgi_compose*` simplifies `Renderer::drawFrame` and eliminates a redundant per-pixel LUT fetch during SSGI composition.

## Architectural Impact

Amends [ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) (D3/D5: diffuse IBL `kD` switches from `(1 − specAlbedo) · (1 − metallic)` to analytic Burley `diffuseFGD · (1 − metallic)`, and `ssgi_compose` drops `dfgLutSampler`), extends [ADR 0277](../adr/0277-disney-diffuse-dominant-direction-and-smith-ggx-ibl-v3.md) (D1: brings indirect diffuse IBL into parity with direct Burley `DisneyDiffuse`), and amends [ADR 0287](../adr/0287-deferred-multi-bounce-temporal-ssgi-and-ping-pong-history.md) (projective screen-space raymarch & world-space tangent-disk bilateral denoise in `ssgi_trace` / `ssgi_compose`) via [ADR 0292](../adr/0292-analytic-burley-diffuse-ibl-fgd-and-projective-world-disk-ssgi.md). Preserves all module boundaries, RHI, RenderGraph, Asset System, `.aenv` v3 schema, Android shader count, and memory budgets.
