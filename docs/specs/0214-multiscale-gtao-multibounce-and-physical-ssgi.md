# Spec 0214 — Multi-Scale Horizon GTAO, Multi-Bounce Diffuse AO, and Screen-Space Perspective-Correct Physical SSGI

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0214](../plans/0214-multiscale-gtao-multibounce-and-physical-ssgi.md)
- **Approval:** Approved in joint human review ([PR #600](https://github.com/slmao/Atlantis/pull/600) merged as `c927a943`, 2026-12-19; implementation authorized)
- **Related ADR(s):** [ADR 0255](../adr/0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md), Accepted

## Summary

Upgrade Atlantis's Screen-Space Ambient Occlusion (AO) and Screen-Space Diffuse
Global Illumination (SSGI) shaders to a physically principled, exposure-invariant
indirect lighting stack — Dual-Scale Tangent-Plane Ground-Truth Ambient Occlusion
(GTAO), Jimenez Multi-Bounce Diffuse AO paired with raw-visibility Lagarde
Specular AO, and 2D screen-space perspective-correct cosine-weighted SSGI —
within the existing RenderGraph passes, image allocations, and descriptor
contracts (zero new GPU allocations, zero new passes, and zero C++ binding or
scene-schema changes).

## Motivation / Problem Statement

Post-Spec-0212 (`5cdcb4d3`) five-view pass-by-pass attribution of Bistro Unity
(Exterior `01`–`03` with PCF On + Interior `04`–`05`, 1920×1080 Vulkan Deferred)
identified indirect diffuse lighting and large-scale sky visibility as the single
largest remaining physical discrepancy in Atlantis:

1. **Counterfactual headroom.** On exterior views `01`–`03`, replacing only
   Atlantis's indirect diffuse (`A_diff_gi`) with Unity HDRP's `U_gi` reduces
   matched linear HDR MAE×1000 by **37.0%–52.2%** and shadowed-region HDR error
   by **69.4%–75.6%**. Replacing both indirect diffuse and sky specular reduces
   shadowed-region HDR error by **98.4%–99.2%**. On interior views `04`–`05`,
   dark areas (`49%–56%` of the frame) are **+18.2 to +21.1 RGB8** too bright
   because unoccluded indoor diffuse SH and specular IBL leak through walls and
   furniture while current SSGI reduces diffuse luminance by only `1.2%–2.1%`.
2. **Short-range contact-only Screen AO (`0.35 m`).**
   `shaders/ambient_occlusion/ambient_occlusion.slang` traces a `0.35 m` world
   radius with 3 taps per direction and linear `1 - d/r` attenuation. Mean
   exterior/interior visibility sits at `0.91–0.93` (`0.996` under awnings such
   as `02/menu_shadow`), starving both diffuse occlusion and Spec 0212's Lagarde
   specular occlusion (`skyDiff = +0.60..+3.14` HDR×1000 in shadows).
3. **Truncated, biased, and artificially clamped SSGI.**
   `shaders/screen_space_diffuse_gi/ssgi_trace.slang` terminates at `1.5 m` (12
   steps, `0.12 m` max thickness), reconstructs normals from depth even when the
   Deferred GBuffer shading normal is already bound, treats glossy/metallic hits,
   backfaces, and thick foreground intersections as open-sky misses (`return 0`),
   uses floor-biased directions instead of cosine-weighted hemisphere sampling,
   and caps confidence at `0.50`. `ssgi_compose.slang` further clamps any
   correction to `0.002 + min(0.065, lum(base) * 0.18)`, making it mathematically
   impossible to remove `+40%..+71%` excess diffuse SH in shadowed canyons,
   awnings, foliage, or enclosed rooms.

In P5.23 offline ablations (27 shader configurations × 5 views = 135 NoTAA runs)
followed by **real multi-frame live converged captures** (55–63 frames with TAA +
AO + SSGI active at 1920×1080 on RX 7900 XT, zero NaN/Inf/negative HDR, Fatal
VVL clean), the proposed configuration (`G2_fast_r4s20`) improved all five views
simultaneously while keeping open-sky controls and non-Bistro studio scenes safe:

| Live 60-Frame Converged Variant | 01 | 02 | 03 | 04 | 05 | 5-View RGB8 MAE (Δ) | 3V Matched HDR1k | 3V Shadow HDR1k | AO+SSGI 1080p ms | `02 f57→f58` MAE |
|---|---:|---:|---:|---:|---:|---|---|---|---:|---:|
| `BASE_0212` (`5cdcb4d3`) | 21.57 | 24.98 | 21.71 | 21.69 | 22.66 | 22.5211 (0.000) | 4.40 | 3.49 | 1.33 ms | 0.292 |
| `G0b_gtao30_mb` (GTAO+MB only) | 19.32 | 22.91 | 19.76 | 18.69 | 18.79 | 19.8930 (−2.628) | 3.90 (−11.3%) | 2.94 (−15.9%) | 2.03 ms | 0.282 |
| **`G2_fast_r4s20` (proposed)** | **18.01** | **20.58** | **21.21** | **19.06** | **19.91** | **19.7564 (−2.765)** | **3.21 (−27.1%)** | **2.02 (−42.2%)** | **3.02 ms** | **0.340** |
| `G2_full` (6 rays × 24 steps) | 18.05 | 20.51 | 21.30 | 19.10 | 20.02 | 19.7962 (−2.725) | 3.20 (−27.4%) | 2.00 (−42.7%) | 3.86 ms | 0.329 |

Non-Bistro verification confirmed `0.00 MAE` bit-identical output when AO/SSGI
are off (`integrated_showcase_demo`, `pbr_materials_showcase`, `ibl_material_demo`)
and clean open-sky behavior when AO+SSGI+TAA are explicitly enabled
(`integrated_showcase_demo` MAE `0.25`, signed `+0.04`; `pbr_materials_showcase`
MAE `0.82`, zero VVL warnings, zero foreground halos).

## Goals

- Replace short-range 0.35 m linear AO with physically-based Dual-Scale
  Tangent-Plane GTAO (`0.55 m` contact + `2.5 m` architectural) and 5×5
  cross-bilateral upsampling shared identically by Forward and Deferred paths.
- Apply Jimenez (2016) Multi-Bounce Diffuse AO alongside raw-visibility Lagarde
  Specular AO consistently across Forward IBL, Deferred Resolve, and Deferred
  SSGI composition.
- Upgrade SSGI tracing and composition to 2D screen-space perspective-correct
  cosine-weighted ray marching (`4 rays × 20 steps`, `16 m` reach, 2-step binary
  refinement, foreground pass-through, backface occlusion, exposure-invariant
  firefly clamping) with unbiased hemisphere-partition composition and 5×5
  plane/normal bilateral reconstruction.
- Deliver all upgrades strictly inside existing RenderGraph passes, VRAM budgets,
  descriptor layouts, and push-constant contracts.

## Non-Goals

- No bent-normal channel packing in `ao_visibility.gb` (evaluated in P5.23 as
  `G3_bent`; deferred so `ao_half_visibility.gb` keeps geometric normals for
  sharp bilateral upsampling and Forward/Deferred AO contracts stay scalar `.r`).
- No hierarchical depth pyramid (Hi-Z), separate temporal GI history buffer, or
  multi-bounce previous-frame color feedback (deferred to a future Spec if
  needed; current-frame 1-bounce SSGI avoids temporal runaway and keeps zero new
  VRAM allocations).
- No scene-source schema changes, camera authoring properties, CLI flags,
  material variants, or Bistro scene-file promotions in this Spec.
- No changes to the C++ RHI, RenderGraph, Renderer descriptor layouts, or
  allocation budgets (`kDeferredAoBudget`, `kDeferredGiBudget`).

## Requirements

### Functional

**R1. Dual-Scale Tangent-Plane GTAO and 5×5 cross-bilateral resolve.**
Upgrade `shaders/ambient_occlusion/ambient_occlusion.slang` (compiled for both
`ambient_occlusion/ao` and `ambient_occlusion/resolve` via
`ambient_occlusion_resolve.slang`) to evaluate physically-based Ground-Truth
Ambient Occlusion (Jimenez et al. 2016) over 4 IGN-jittered slices at two world
scales (`R_near = 0.55 m`, 4 steps/side, `maxScreenPx = 64`; `R_far = 2.5 m`, 6
steps/side, `maxScreenPx = 220`), taking `min(visNear, visFar)`. Horizon
distance falloff must interpolate toward the surface tangent-plane horizon
cosine (`±sin(gamma)`) over the outer 55% of each radius with foreground depth-jump
attenuation, ensuring open planar/convex surfaces evaluate to `1.0` without dark
foreground halos. Upgrade `ao_resolve` to a 5×5 half-resolution plane-, depth-,
and normal-weighted cross-bilateral filter preserving the existing `RGBA8Unorm`
red-channel visibility contract (`ao_half_visibility` and `ao_visibility` layouts
and 32-byte push constants unchanged).

**R2. Shared Jimenez Multi-Bounce Diffuse AO with Raw-Visibility Specular AO.**
Add a pure-value helper `evaluatePbrMultiBounceAo(float aoVisibility, float3 baseColor)`
to `shaders/common/pbr_surface.slang` implementing Jimenez (2016)'s cubic
albedo-dependent multi-bounce approximation, bounded below by `aoVisibility` and
clamped to `[0, 1]`. On all AO-eligible receivers (`ATLANTIS_SCREEN_AO` in
Forward `pbr_ibl.slang` and `pbr_ibl_normal_map.slang`; `PROBE_SCREEN_AO` with
`payload.a == 2.0` in Deferred `resolve.slang` and `ssgi_compose.slang`),
modulate diffuse IBL by `min(float3(materialVisibility), evaluatePbrMultiBounceAo(aoVis, baseColor))`
while keeping raw `aoVis` as the input to `evaluatePbrSpecularOcclusion(NdotV, aoVis, roughness)`.
Ineligible draws (`payload.a == 4.0`, non-AO variants, Mask/Blend) retain
`materialVisibility * (diffuseIbl + specularIbl)`.

**R3. 2D Screen-Space Perspective-Correct Physical SSGI Trace and Energy-Conserving Composition.**
Upgrade `shaders/screen_space_diffuse_gi/ssgi_trace.slang` and
`shaders/screen_space_diffuse_gi/ssgi_compose.slang` per
[ADR 0255](../adr/0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md) D3–D4:
- Trace `4` IGN-stratified cosine-weighted hemisphere rays per half-resolution
  receiver using 2D screen-space perspective-correct interpolation (`uv` and `1/z`)
  over `20` power-spaced (`u^1.6`) steps up to `maxDist = 16.0 m` (`0.55` max
  screen span) with 2-step binary intersection refinement, depth/step-adaptive
  thickness, foreground pass-through continuation, and backface sky occlusion.
- In Deferred (`ATLANTIS_DEFERRED_SSGI`), use decoded GBuffer shading normals
  (`sceneShading`), damp mirror-metallic donor radiance by
  `1 - metallic * (1 - roughness) * 0.75` while preserving full sky occlusion,
  and apply an exposure-invariant luminance clamp relative to local SH radiance
  (`max(shRadiance * 5.0, 0.04)`).
- In Forward (`!defined(ATLANTIS_DEFERRED_SSGI)`), share the same 2D screen-space
  ray marcher, unbiased `float4(pi * radSum / N, hitCoverage)` trace encoding,
  and 5×5 bilateral composition using depth-reconstructed normals,
  `diffuseRecord.a` signed eligibility (treating non-matte donors `a < 0` as
  occluders with damped bounce), and a fallback-relative luminance clamp.
- Reconstruct the trace buffer in `ssgi_compose.slang` with a 5×5 half-resolution
  plane-, depth-, and normal-aware bilateral filter and apply energy-conserving
  hemisphere-partition composition (`diffuseNew = albedoBrdf * (bounceVis * hitIrradiance + diffuseVisInBase * (1 - hitCoverage) * shIrrad)`
  in Deferred; `response * hitIrradiance - hitCoverage * fallback` in Forward),
  removing the legacy `0.50` weight cap and `0.002 + 0.18 * lum` correction clamp.
- Preserve direct-only (`materialClass == 1.0`) additive bounce behavior and
  zero-environment DFG fallback safety (`ADR 0253` D5).

### Non-functional

- **Performance:** Zero new passes or CPU draw overhead. On RX 7900 XT at
  1920×1080 Deferred with AO + SSGI active, `ao_evaluate + ao_resolve + ssgi_trace + ssgi_diffuse_composition`
  stays within `3.2 ms` (`3.02 ms` measured in P5.23, `+1.69 ms` over baseline).
  When AO and SSGI are disabled (including the default `integrated_showcase_demo`
  performance gate), zero additional GPU work is executed.
- **Memory:** Zero new GPU image/buffer allocations (`0 B` increase over
  existing `kDeferredAoBudget` / `kDeferredGiBudget` / `152 MiB` peak caps).
- **Portability:** Core Vulkan 1.0 / SPIR-V 1.0 across all modified shaders;
  compiles and passes `spirv-val` cleanly on Windows and Android (Deferred
  remains Windows-only per existing policy).
- **Determinism & Safety:** Purely spatial IGN sampling (no frame-varying RNG
  rotation) keeps static-camera cold captures deterministic and TAA stability
  within `+0.05 RGB8` of baseline. Zero NaN, Inf, or negative linear HDR output
  across all standard, open-studio, and Bistro scenes; zero Vulkan Validation
  Layer warnings or errors.

## Proposed Design

Keep all C++ render-graph passes, image formats, sampler binding slots, and push
constants untouched. Implement the dual-scale GTAO evaluator and 5×5 bilateral
resolve inside `ambient_occlusion.slang`, add `evaluatePbrMultiBounceAo` to
`pbr_surface.slang`, wire it identically into Forward `pbr_ibl*.slang` and
Deferred `resolve.slang` / `ssgi_compose.slang`, and replace the 1.5 m 3D trace
and clamped 9-tap gather in `ssgi_trace.slang` / `ssgi_compose.slang` with the
shared 2D perspective-correct ray marcher and unbiased 5×5 energy-conserving
composition. Exact mathematical contracts are recorded in
[ADR 0255](../adr/0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md).

## Architectural Impact

[ADR 0255](../adr/0255-multiscale-gtao-multibounce-and-2d-physical-ssgi.md)
records the multi-scale GTAO, multi-bounce diffuse AO, and 2D physical SSGI
algorithmic contract, amending:
- [ADR 0211](../adr/0211-camera-owned-forward-screen-space-ao.md) Decisions 2, 3,
  and 4 (AO sampling/resolve algorithm and multi-bounce diffuse modulation),
- [ADR 0226](../adr/0226-deferred-ambient-occlusion-depth-and-composition.md)
  Decision 3 (multi-bounce diffuse AO in Deferred Resolve),
- [ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) D4
  (multi-bounce diffuse AO paired with unchanged raw-visibility Lagarde specular AO),
- [ADR 0214](../adr/0214-forward-diffuse-indirect-composition.md) Decision 2 and
  [ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md) Decisions 1–2
  (2D screen-space ray marching, GBuffer normal use in Deferred, exposure-invariant
  donor clamp, unbiased encoding, and energy-conserving composition).

This spec also supersedes the unapproved Draft
[Spec 0195](0195-deferred-ssgi-trace-reach.md) /
[ADR 0236](../adr/0236-deferred-ssgi-trace-reach.md) bounded-continuation
proposal, which kept the 0.50 cap and 18% clamp and could not resolve large-scale
sky occlusion or interior SH leakage.

No module boundary, C++ public API, RHI interface, RenderGraph capability,
descriptor count, scene schema, asset format, or transport protocol changes.

## Alternatives Considered

- **AO-only upgrade (`G0b_gtao30_mb`, `+0.70 ms`).** Improves 5-view RGB8 MAE
  by `−2.628` (`22.52 → 19.89`), but leaves 3-view matched/shadow linear HDR
  reduction at only `−11.3% / −15.9%` and leaves dense foliage/canyon indirect
  lighting (`02/left_foliage`: `12.16 → 12.17`) completely unaddressed because
  black-body AO cannot model multi-meter bounce or long-range canopy occlusion.
- **6 rays × 24 steps (`G2_full`, `3.86 ms`) or Bent Normal SH (`G3_bent`, `3.88 ms`).**
  `G2_full` costs `+0.84 ms` more than `G2_fast_r4s20` (`3.02 ms`) with slightly
  worse live 5-view MAE (`19.80` vs `19.76`) and near-identical shadow HDR1k
  (`2.00` vs `2.02`). `G3_bent` improves a few grazing/overhang ROIs (`02/paint`,
  `03/road`) but replaces `ao_half_visibility.gb` geometric normals with bent
  normals, weakening bilateral edge rejection and raising 5-view MAE to `19.81`;
  deferred as a separate future study.
- **Single wider GTAO radius (`R = 5.5 m`, P5.23 Round 2 `D1`/`F2`).** Rejected:
  black-body AO at `5.5 m` exceeds room and archway scales, crushing bright
  plaster ceilings and sunlit stone arches (`03/arch`, `04/05 ceiling`) by
  `−17..−28 RGB8`. Keeping architectural GTAO at `2.5 m` and delegating `2.5–16 m`
  transport to radiance-aware 2D SSGI resolves the over-darkening physically.

## Testing & Verification Plan

- **Shader reflection & contract tests (`atlantis_shader_system_tests`):** Verify
  all AO, Forward PBR IBL, Deferred Resolve, and Forward/Deferred SSGI shaders
  compile cleanly through `atlantis_shader_compiler` + `spirv-val` with zero
  descriptor-count or push-constant regressions.
- **GPU unit & parity tests (`atlantis_runtime_tests` under Fatal VVL):**
  - Open-sky flat plane & convex sphere neutrality under Dual-Scale GTAO + 2D SSGI.
  - Concave corner occlusion and Jimenez multi-bounce albedo monotonicity (bright
    albedo retains higher effective diffuse visibility than dark albedo at equal AO).
  - Forward vs Deferred IBL + AO parity (existing Spec 0212 R3 check:
    `meanAbsDiff < 0.25`, `over2Pct < 1.0%`), plus `kOmitEnvironmentSpecular`
    additive isolation and zero-environment Deferred SSGI fallback.
  - 2D SSGI directional color bleed (lit colored wall onto adjacent matte receiver)
    and dark-enclosure sky-SH occlusion, on both Deferred and Forward paths, with
    zero NaN/Inf/negative linear HDR.
- **Image regression (`atlantis_image_regression_gpu_tests`):** Confirm all 161
  existing tests pass with zero golden churn (default scenes keep AO/SSGI off).
- **Non-Bistro active-AO+SSGI sanity & Bistro 5-view live verification:** Verify
  `integrated_showcase_demo` and `pbr_materials_showcase` with AO+SSGI+TAA active
  and confirm Bistro 5-view live convergence matches P5.23 (`~19.76` 5V MAE,
  `~−42%` shadow HDR1k, zero bad HDR pixels).
- **Portability & Performance gate:** Clean Windows Release + Android build;
  execute `atlantis_runtime --gate --applies` and selected Windows performance
  gate per [docs/process/performance-contract.md](../process/performance-contract.md).

## Risks & Open Questions

- **GPU budget on lower-tier hardware / Android:** At 1080p on RX 7900 XT,
  AO+SSGI increases from `1.33 ms` to `3.02 ms` (`+1.69 ms`). Both AO and SSGI
  remain opt-in per-camera switches (`Off` by default). If future mobile profiles
  enable them, a half-step quality tier or Hi-Z acceleration can be added in a
  follow-up Spec without changing the visual contract.
- **Enclosed interior ceiling darkness when direct point lights are dim:** In
  Bistro `04`/`05`, physically removing unoccluded SH on ceilings exposes dim
  interior lamp direct intensity (`dir ≈ 0.05` vs `diffRaw ≈ 200`); this is a
  scene lighting balance item tracked separately from engine shaders.

## Out of Scope / Future Work

- Hi-Z depth pyramid acceleration for even longer screen-space ray reach at lower
  texture bandwidth.
- Optional bent-normal directional SH evaluation (P5.23 `G3_bent` follow-up).
- Multi-bounce temporal radiance feedback and dedicated spatio-temporal GI
  denoising (requires a separate temporal history & invalidation Spec).
- Re-publishing Bistro Unity scenes with v2 `.aenv` and interior light calibration
  after this Spec merges.
