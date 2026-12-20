# Plan 0253 — Analytic Burley Diffuse IBL FGD and Deferred SSGI Projective Raymarch & World-Disk Denoise

- **Status:** Draft
- **Spec:** [Spec 0253](../specs/0253-pbr-diffuse-ibl-fgd-and-deferred-ssgi-raymarch-denoise.md)
- **ADR:** [ADR 0292](../adr/0292-analytic-burley-diffuse-ibl-fgd-and-projective-world-disk-ssgi.md)
- **Author:** Antigravity
- **Created:** 2026-12-20

## File Scope

| File | Change | Maps to |
|---|---|---|
| `shaders/common/pbr_surface.slang` | Add 10-term analytic `evaluatePbrDiffuseIblFgd(normalDotView, perceptualRoughness)` | R1 |
| `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang` | Switch `kD` from `evaluatePbrDiffuseIblWeight(specAlbedo, metallic)` to `float3(evaluatePbrDiffuseIblFgd(NdotV, surface.roughness) * (1.0 - surface.metallic))` | R1 |
| `shaders/deferred_opaque_probe/diffuse_lighting.slang`, `shaders/deferred_opaque_probe/resolve.slang` | Update `DEFERRED_DIFFUSE_IBL_TERMS` to take `(ndotv, roughness, metallic, baseColor, normal)` and evaluate `evaluatePbrDiffuseIblFgd` | R1 |
| `shaders/screen_space_diffuse_gi/ssgi_trace.slang` | Replace Deferred `traceScreenRayDeferred` near-plane `P1`/`tClip` setup with near-plane-safe projective `(px, 1/z)` frustum-clipped 64-step raymarch, capped `coarseThickness`, unclamped `0.10 · sceneZ` thickness, and binary hit/miss | R2 |
| `shaders/screen_space_diffuse_gi/ssgi_compose.slang` | Remove `dfgLutSampler`/DFG locals on `ATLANTIS_DEFERRED_SSGI`; use updated `DEFERRED_DIFFUSE_IBL_TERMS`; replace `5×5` screen-grid denoise with silhouette-guarded 24-tap world-space tangent-plane Vogel-disk bilateral filter | R1, R3 |
| `shaders/CMakeLists.txt` | Lower `deferred/ssgi_compose` `SAMPLER_COUNT 7 → 6` and `deferred/ssgi_compose_ao` `8 → 7` | R1 |
| `src/renderer/src/deferred_frame.cpp`, `src/renderer/src/renderer.cpp` | Match `ao ? 7 : 6` sampled texture binding count for `deferred/ssgi_compose*` and remove the unused `dfgLut`/fallback bind block in `Renderer::drawFrame` | R1 |
| `tests/runtime/runtime_smoke_gpu_tests.cpp` | Update Spec 0212 environment-free Deferred SSGI test comments for removed DFG binding; add `[spec0253]` Fatal-VVL GPU test covering grazing Burley diffuse IBL lift, Forward/Deferred parity, off-center camera-facing SSGI occlusion, finite HDR, and `<= 26 MiB` GI budget | R1–R4 |
| `tests/image_regression/goldens/{ibl_material_demo,integrated_showcase_demo,pbr_normal_map_demo,pbr_materials_showcase}/` | Refresh & visually inspect the 4 affected Forward IBL goldens and provenance sidecars (`ADR 0042` intentional shading improvement) | R4 |

## Ordered Tasks

1. **T1 — Unified analytic Burley `diffuseFGD` & `ssgi_compose` DFG binding cleanup (R1):** Update `pbr_surface.slang`, `pbr_ibl.slang`, `pbr_ibl_normal_map.slang`, `diffuse_lighting.slang`, `resolve.slang`, `ssgi_compose.slang`, `shaders/CMakeLists.txt`, `deferred_frame.cpp`, and `renderer.cpp`.
2. **T2 — Deferred SSGI projective raymarch & world-disk bilateral denoise (R2, R3):** Update `ssgi_trace.slang` and `ssgi_compose.slang` (`ATLANTIS_DEFERRED_SSGI` only, preserving Forward SSGI bit-for-bit); compile all shader targets through `spirv-val` and verify `tests/shader_system` and `tests/renderer`.
3. **T3 — Fatal-VVL GPU test & controlled 4-golden refresh (R1–R4):** Update Spec 0212 test and add `[spec0253]` Fatal-VVL GPU test in `tests/runtime/runtime_smoke_gpu_tests.cpp`; run `tests/image_regression`, visually inspect before/after diffs on the 4 affected Forward IBL goldens, and refresh only those 4 goldens + sidecars.
4. **T4 — Full verification, Android cross-compile, perf gate & Bistro 5-view delivery (R1–R4):** Build Windows Release Ninja (`ATLANTIS_PROFILING=ON`, `TRACY=OFF`) and Android `arm64-v8a`; run `tests/shader_system`, `tests/renderer`, `tests/runtime -LE gpu`, `tests/runtime -L gpu` (Fatal VVL), and `tests/image_regression`; run `atlantis_runtime --gate --applies` and selected Windows performance gate; capture & visually verify live 5-view Bistro delivery plates (`dEV = 0`, `0` badHDR) and archive under `content/bistro-unity/Alignment/P5.35/`.

## Verification Checklist

- [ ] `R1`: `evaluatePbrDiffuseIblFgd` matches `IntegrateGGXAndDisneyDiffuseFGD.z` (`mean <= 0.0004`) across Forward and Deferred IBL; `deferred/ssgi_compose*` compiles cleanly with `SAMPLER_COUNT 6/7` (`spirv-val` clean), `tests/shader_system` (`totalUnique = 199 <= 200`, `android = 49`) and `tests/renderer` pass, and Spec 0212 Forward/Deferred parity + environment-free SSGI tests pass under Fatal VVL.
- [ ] `R2`: `[spec0253]` Fatal-VVL GPU test confirms off-center camera-facing recessed surfaces receive non-zero SSGI occlusion (catching `tClip <= 0.002` regression), finite non-negative HDR, and `<= 26 MiB` GI allocation.
- [ ] `R3`: `ssgi_compose` tangent-plane 24-tap Vogel-disk bilateral filter with center silhouette guard passes `[spec0246]`, `[spec0214]`, and `[spec0253]` under Fatal VVL while Forward SSGI stays unchanged.
- [ ] `R4`: Windows Release Ninja and Android `arm64-v8a` build cleanly with `0` warnings; `tests/runtime -LE gpu`, `tests/runtime -L gpu` (Fatal VVL; distinguishing any pre-existing base failures), and `tests/image_regression` (`222/222`, only the 4 declared Forward IBL goldens refreshed and visually inspected) pass; official `--gate` and live 5-view Bistro delivery (`dEV = 0`, `0` badHDR) are verified and archived under `content/bistro-unity/Alignment/P5.35/`.

## Rollback Plan

Revert the implementation commit: `pbr_surface.slang` and all 4 IBL call sites return to `evaluatePbrDiffuseIblWeight(specAlbedo, metallic)`, `deferred/ssgi_compose*` restores `SAMPLER_COUNT 7/8` with `dfgLutSampler`, `ssgi_trace.slang` / `ssgi_compose.slang` revert to ADR 0287, and the 4 refreshed Forward IBL goldens revert cleanly with zero asset or schema migration.
