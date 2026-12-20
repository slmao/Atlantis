# Plan 0236 — Burley Disney Diffuse, `N·V`-Aware Dominant Direction, and `.aenv` v3 Smith-Joint GGX Prefiltering

- **Status:** Approved (PR #644, `003aee68`)
- **Spec:** [Spec 0236](../specs/0236-disney-diffuse-and-smith-ggx-ibl-v3.md)
- **ADR:** [ADR 0277](../adr/0277-disney-diffuse-dominant-direction-and-smith-ggx-ibl-v3.md)
- **Author:** Antigravity
- **Created:** 2026-12-20

## File Scope

| File | Change | Maps to |
|---|---|---|
| `src/asset_system/include/atlantis/asset_system/environment_artifact.h` | Bump `kEnvironmentArtifactSchemaVersion` `2 → 3` | R3 |
| `src/asset_system/src/environment_processing.cpp` | Cubemap-pyramid PIS, `MipmapLevelToPerceptualRoughness`, and Smith-Joint `G` specular prefiltering | R3, R4, R5 |
| `shaders/common/pbr_surface.slang` | Burley `DisneyDiffuse` (remove double `1 - metallic`, clamp Schlick bases), `N·V`-aware `evaluatePbrSpecularDominantDirection`, add `evaluatePbrEnvironmentMipLevel` | R1, R2, R5 |
| `shaders/deferred_opaque_probe/resolve.slang` | Sample specular IBL at `evaluatePbrEnvironmentMipLevel(surface.roughness, 8.0)` | R2 |
| `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang` | Sample specular IBL at `evaluatePbrEnvironmentMipLevel(surface.roughness, kSpecularMipCount - 1.0)` | R2 |
| `shaders/pbr_clearcoat_ibl/pbr_clearcoat_ibl*.slang`, `shaders/pbr_sheen_ibl/pbr_sheen_ibl*.slang`, `shaders/pbr_anisotropic_ibl/pbr_anisotropic_ibl*.slang` | Apply matching `r * (1.7 - 0.7 * r) * (kSpecularMipCount - 1.0)` curve to specular cubemap `SampleLevel` calls | R2 |
| `tests/asset_system/environment_artifact_tests.cpp` | Update 60 B header pin (`0x02 → 0x03`) and assert rejection of schema `1`, `2`, and `4` | R3 |
| `tests/asset_system/environment_processing_tests.cpp` | Add mip-curve inverse round-trip test and two-hemisphere Smith-Joint `G` + PIS horizon-energy test; keep constant-HDR, determinism, and DFG white-furnace checks | R3, R4 |
| `tests/runtime/pbr_render_gpu_tests.cpp` (or `runtime_smoke_gpu_tests.cpp`) | Add Fatal-VVL GPU check for `DisneyDiffuse` + partial-metallic `m = 0.5` non-squared diffuse, Forward/Deferred parity, `kOmitEnvironmentSpecular` additivity, and zero non-finite/negative HDR | R1, R4, R5 |
| `tests/image_regression/` (affected PBR/IBL goldens & sidecars) | Regenerate & visually verify affected PBR/IBL goldens (~17, ADR 0042 category: intentional physically-based shading improvement) for human review | R4 |

*(Confirmed: `cook_environment.cpp`, `environment_artifact.cpp`, `cook_command.cpp`, `scene_load.cpp`, and `environment_realization.cpp` already reference `kEnvironmentArtifactSchemaVersion` directly and require no edits.)*

## Ordered Tasks

1. **T1 — `.aenv` v3 baker & Asset System tests (R3, R4, R5):** Bump `kEnvironmentArtifactSchemaVersion` `2 → 3`, implement cubemap-pyramid PIS + `MipmapLevelToPerceptualRoughness` + Smith-Joint `G` in `environment_processing.cpp`, and update/extend `environment_artifact_tests.cpp` and `environment_processing_tests.cpp`.
2. **T2 — Shared PBR & IBL shaders (R1, R2, R5):** Update `pbr_surface.slang` and the 9 IBL shader files; compile all shader targets with `spirv-val` and run `atlantis_shader_system_tests` + `pbr_reflection_cross_check_tests`.
3. **T3 — Unit, Fatal-VVL GPU & golden verification (R1–R5):** Build full Release Ninja (and Android check if NDK present), run `tests/asset_system`, `tests/shader_system`, `tests/renderer`, `tests/runtime -L gpu` (Fatal VVL), and `tests/image_regression`. Categorize every golden diff per ADR 0042, visually inspect before/after diffs, and regenerate only the affected PBR/IBL goldens for human review.
4. **T4 — Performance gate & Bistro 5-view verification (R5):** Run `atlantis_runtime --gate --applies` and selected Windows performance gate (`-DATLANTIS_PROFILING=ON -DATLANTIS_PROFILING_TRACY=OFF`), re-cook Bistro `.aenv` artifacts to v3 in the isolated verification sandbox, capture live 5-view Bistro comparison (`01`–`05`, `dEV = 0`, `0` badHDR), inspect plates, and archive under `content/bistro-unity/Alignment/P5.31/`.

## Verification Checklist

- [x] `R1`: `pbr_surface.slang` implements energy-normalized Burley `DisneyDiffuse` without duplicate `(1 - metallic)` and compiles cleanly across all direct/IBL/deferred targets (`spirv-val` clean; `[spec0236]` GPU test `28/28` assertions passes within `±1` sRGB8 of analytic BRDF).
- [x] `R2`: `evaluatePbrSpecularDominantDirection` (`N·V`-aware) and `r * (1.7 - 0.7 * r) * maxMip` are applied consistently across Deferred Resolve, Forward `pbr_ibl*`, and specialized clearcoat/sheen/anisotropic IBL shaders.
- [x] `R3`: `tests/asset_system` passes (`660/660`, `23,412` assertions) with `.aenv` schema `3`, rejecting schemas `1`, `2`, and `4`; inverse mip curve, Smith-Joint `G` horizon weighting, constant-HDR binary16 identity, determinism, and DFG white-furnace (`±0.005`) all pass; build-time environments re-cook to `artifact_schema=3`.
- [x] `R4`: `tests/runtime -L gpu` (`104/104`, Fatal VVL) and `tests/runtime -LE gpu` (`480/480`) pass; `tests/image_regression` passes (`221/221`, `162` GPU tests) with the exact 17 PBR/IBL goldens regenerated against commit `9760cd86` (ADR 0042 category: intentional physically-based shading improvement) and all non-PBR goldens unchanged.
- [x] `R5`: Windows Release (`1,125/1,125`) and Android `arm64-v8a` (`159/159`, NDK `29.0.14206865`, Clang 21) build cleanly with zero warnings; official `--gate` executed (`conformant: true`, `verdict: "incomparable"`, `exit_code: 5` due to host driver `2.0.424` vs baseline `2.0.416`); Bistro P5.31 live 5-view verification confirms `0` badHDR, 5/5 improvement (`9.1118 → 8.8139`, `−0.2979`, `shift1 5.8097 → 5.5727`, `gradRMS 11.62` vs Unity `11.56`), and clean visual inspection archived under `content/bistro-unity/Alignment/P5.31/`.

## Rollback Plan

Revert the implementation PR cleanly: `kEnvironmentArtifactSchemaVersion` returns `3 → 2`, shaders and `environment_processing.cpp` revert to ADR 0253, and build-time re-cooking restores `.aenv` v2 artifacts and prior goldens.
