# Plan 0212 — Unified Height-Correlated GGX PBR BRDF, Energy-Conserving IBL DFG, and Specular Occlusion

- **Spec:** [Spec 0212](../specs/0212-unified-pbr-brdf-ibl-and-specular-ao.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Approved jointly with [Spec 0212](../specs/0212-unified-pbr-brdf-ibl-and-specular-ao.md) and [ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) on 2026-12-18, explicitly authorizing implementation through verification and a review-ready PR.

## Objective

Implement the unified height-correlated Smith-GGX BRDF, multi-scatter v2 `.aenv`
DFG baker, dominant-direction IBL, energy-conserving `kD`, and Lagarde specular
occlusion across Asset System, Forward/Deferred shaders, and Deferred SSGI, then
verify physical invariants, parity, goldens, validation, and performance gates.

## Milestones / Task Breakdown

1. **R2 (Asset System baker & `.aenv` v2).** Update `integrateDfg()` in
   `environment_processing.cpp` to height-correlated Smith-GGX and advance
   `kEnvironmentArtifactSchemaVersion` `1 → 2`. Add CPU white-furnace and v1
   rejection unit tests in `tests/asset_system/`. Re-cook committed/build
   environment artifacts (`ibl_studio.aenv` and any test environments).
2. **R1, R3 (Shared PBR shader helpers & Forward/Deferred wiring).** Add the
   pure-value BRDF, multi-scatter, dominant-direction, energy-conserving `kD`,
   and Lagarde `specAo` helpers to `shaders/common/pbr_surface.slang`. Update
   `pbr_direct_lit*.slang`, `pbr_ibl*.slang`, `deferred_opaque_probe/{resolve,diffuse_lighting}.slang`,
   and `screen_space_diffuse_gi/ssgi_compose.slang`. Update `shaders/CMakeLists.txt`,
   `src/renderer/src/deferred_frame.cpp`, and `src/renderer/src/renderer.cpp`
   for the Deferred SSGI compose `dfgLutSampler` binding.
3. **R3, R4 (Build, CPU/shader/GPU parity & golden review).** Build Windows
   and Android targets. Run unit, shader reflection/contract, Forward/Deferred
   parity, `kOmitEnvironmentSpecular` additivity, and GPU smoke tests.
   Regenerate affected image regression goldens, capture before/after diffs
   (including `pbr_materials_showcase`, `ibl_material_demo`,
   `integrated_showcase_demo`, and Bistro 5-view check with re-cooked v2
   `.aenv`), and present golden updates for human review per ADR 0042.
4. **R5 (Validation, performance gate & PR).** Confirm zero Vulkan Validation
   Layer warnings/errors across all GPU tests and runs. Execute
   `atlantis_runtime --gate --applies` and the selected Windows performance
   gate; record verdicts, golden categorization, and any environment blocks in
   the implementation PR.

## Files / Modules Touched (expected)

| Area | Planned scope |
|---|---|
| Asset System | `src/asset_system/include/atlantis/asset_system/environment_artifact.h`, `src/asset_system/src/environment_processing.cpp` (confirm `cook_environment.cpp`, `environment_artifact.cpp`, `src/tools/asset_cooker/cook_command.cpp`, `src/runtime/src/scene_load.cpp`, and `src/runtime/src/environment_realization.cpp` pick up `kEnvironmentArtifactSchemaVersion` cleanly without extra edits). |
| Shaders & Manifest | `shaders/common/pbr_surface.slang`, `shaders/pbr_direct_lit/pbr_direct_lit.slang`, `shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang`, `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`, `shaders/deferred_opaque_probe/resolve.slang`, `shaders/deferred_opaque_probe/diffuse_lighting.slang`, `shaders/screen_space_diffuse_gi/ssgi_compose.slang`, `shaders/CMakeLists.txt` (`deferred/ssgi_compose` & `deferred/ssgi_compose_ao` sampler counts `6→7` and `7→8`, plus `pbr_surface.slang` dependency coverage). |
| Renderer | `src/renderer/src/deferred_frame.cpp` (`prepareDeferredGi` sampler counts `7`/`8`) and `src/renderer/src/renderer.cpp` (bind `dfgLut`/`dfgSampler` or fallback read-only record texture on `ssgi_diffuse_composition`). |
| Tests & Goldens | `tests/asset_system/{environment_processing_tests,environment_artifact_tests,cook_environment_tests,load_environment_tests}.cpp`, `tests/shader_system/{descriptor_contract_tests,pbr_ibl_reflection_tests,shader_manifest_tests}.cpp`, `tests/runtime/{pbr_reflection_cross_check_tests,pbr_render_gpu_tests,material_ibl_selection_gpu_tests,runtime_smoke_gpu_tests}.cpp`, and affected `tests/image_regression/` goldens and fixtures (PBR direct/IBL/normal/shadow/fog/emissive/showcase/clearcoat/sheen/anisotropic). Do not touch published P5.20 Bistro scenes in `content/bistro-unity/` during implementation. |

## Sequencing & Dependencies

1. Merge this design PR (Spec 0212 + Plan 0212 + ADR 0253) after explicit joint
   human review before editing any engine code or shader.
2. Land Milestone 1 (`.aenv` v2 baker) before Milestone 2 (shaders) so cooked
   environments and shader consumers are built and tested together in one
   atomic implementation PR.
3. Host GPU verification requires a validation-clean Vulkan environment (no
   duplicate `VK_LAYER_AMD_switchable_graphics` host registry warning aborting
   `validation.cpp:33`).

## Verification Checklist

- [ ] **R1 (Direct & IBL math).** Verify `pbr_surface.slang` helpers compile
  across all Forward (`pbr_direct_lit*`, `pbr_ibl*`, AO/SSGI/local-shadow/planar
  variants) and Deferred (`deferred_resolve_{0,1,2,3,5,7}`, `deferred_ssgi_compose*`)
  targets with `spirv-val` and explicit descriptor contract validation. Confirm
  `pbr_direct_lit*` and `deferred_resolve_{0,2}` remain descriptor-unchanged.
- [ ] **R2 (Baker & `.aenv` v2).** Unit tests verify deterministic v2 DFG
  baking, 60-byte header with schema `2`, rejection of schema `1` and `3` with
  `UnsupportedSchemaVersion`, and white-furnace reflectance within `±0.005` of
  `1.000` for `F0 = 0.04` and `F0 = 1.0` over `r ∈ [0.05, 0.95]`,
  `N·V ∈ [0.05, 1.0]`. Confirm all build-time environments re-cook to
  `artifact_schema=2`.
- [ ] **R3 (Forward/Deferred/SSGI/diagnostic parity).** Verify Forward vs
  Deferred output equivalence on IBL + AO + SSGI test scenes (including
  `materialClass == 1.0` no-environment Deferred SSGI fallback with no validation
  error). Verify `kOmitEnvironmentSpecular` preserves exact additive specular
  isolation (`lit_with_spec - lit_without_spec == specularIbl`).
- [ ] **R4 (Image quality, multi-material & goldens).** Verify zero NaN/Inf/
  negative HDR across `pbr_materials_showcase`, `ibl_material_demo`,
  `integrated_showcase_demo`, and `r = 0.0` / grazing stress cases. Categorize
  every golden diff per ADR 0042 for human review; confirm unaffected unlit /
  lit-textured / sky / shadow-caster goldens stay unchanged. On re-cooked v2
  Bistro 5-view local verification, confirm `02/main_road` convergence, 5-view
  improvement, and zero regression on `02/paint` and `01/shop`.
- [ ] **R5 (Portability, validation & performance gate).** Confirm clean
  Windows and Android builds, zero Vulkan Validation Layer warnings/errors on
  every GPU test, zero new GPU allocations or shader variants, and run
  `atlantis_runtime --gate --applies` + selected Windows performance gate
  reporting raw verdict without unauthorized baseline edits.

## Rollback Plan

Revert the implementation PR cleanly; `kEnvironmentArtifactSchemaVersion`
reverts `2 → 1`, shaders revert to prior Schlick-GGX equations, and re-cooking
restores v1 `.aenv` artifacts. No persistent scene-source or catalog-source
schema changes require migration rollback.

## Definition of Done

Follow [docs/process/definition-of-done.md](../process/definition-of-done.md).
Record build commands, unit/GPU test counts, human-reviewed golden update list,
Android build status, Vulkan validation confirmation, and performance gate
verdict in the implementation PR. Separate any Bistro published scene promotion
into a follow-up step after merge.
