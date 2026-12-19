# Plan 0217 — Physical Transparent Rendering: Backface Culling, Front-Face Normal Parity, and Premultiplied-Alpha Specular Preservation

- **Spec:** [Spec 0217](../specs/0217-physical-transparent-rendering-culling-and-premultiplied-alpha.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Approved (Design [PR #607](https://github.com/slmao/Atlantis/pull/607) merged as `22069cdf`; implementation PR pending)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement `ColorBlendMode::PremultipliedAlpha`, `CullMode { None, Back }`, the
uniform SPIR-V 1.0 specialization constant `kPremultiplyDiffuseAlpha`
(`constant_id(1)`) across all ten PBR shaders with `SV_IsFrontFace` parity, and
physical `MaterialAlphaMode::Blend` pipeline realization across Runtime and
Renderer, then verify zero regression on all non-`transparency_demo` goldens,
new `[spec0217]` GPU tests, Fatal VVL cleanliness, Bistro 5-view convergence,
and performance gates.

## Milestones / Task Breakdown

1. **R1 (RHI & Vulkan Backend blend and cull enums).**
   - Add `ColorBlendMode::PremultipliedAlpha` and closed
     `enum class CullMode { None, Back }` with defaulted
     `CullMode cullMode = CullMode::None;` on `PipelineCreateParams` (before
     `debugName`) in `src/rhi/include/atlantis/rhi/types.h`.
   - Wire both closed switches in `src/vulkan_backend/src/vulkan_device.cpp`:
     `cullMode → VK_CULL_MODE_NONE / VK_CULL_MODE_BACK_BIT` and
     `PremultipliedAlpha → VK_BLEND_FACTOR_ONE / VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA`
     (both colour and alpha, `VK_BLEND_OP_ADD`). Confirm ThreeHdr MRT validation
     continues rejecting any non-`Disabled` blend mode.
   - Add a `PremultipliedAlpha` ThreeHdr rejection check in
     `tests/vulkan_backend/three_color_gpu_tests.cpp`.
2. **R2 (Shared PBR split helper, `kPremultiplyDiffuseAlpha`, and `SV_IsFrontFace` parity).**
   - Add `PbrDirectTerms` and `evaluatePbrDirectSplit(...)` to
     `shaders/common/pbr_surface.slang`, with `evaluatePbrDirect(...)` returning
     `diffuse + specular`.
   - Add `[[vk::constant_id(1)]] const bool kPremultiplyDiffuseAlpha = false;`
     and premultiplied diffuse + premultiplied height-fog in-scattering across
     all ten PBR shaders (`pbr_direct_lit*`, `pbr_ibl*`, `pbr_clearcoat_ibl*`,
     `pbr_sheen_ibl*`, `pbr_anisotropic_ibl*`), keeping the `false` branch
     mathematically identical to today's opaque/mask output.
   - Add `bool frontFacing : SV_IsFrontFace` normal-mirror parity
     (`!frontFacing && pushConstants.mirrorBackfaceNormal == 1.0`) to
     `shaders/pbr_ibl/pbr_ibl.slang` and
     `shaders/pbr_direct_lit/pbr_direct_lit.slang`.
   - Verify all shader targets compile and pass `spirv-val --target-env vulkan1.0`
     with zero new `.spv` files in `shader_manifest.json`.
3. **R3 (Runtime & Renderer `MaterialAlphaMode::Blend` pipeline wiring).**
   - Extend `AlphaModeRealization` and `alphaModeRealizationFor()` in
     `src/runtime/include/atlantis/runtime/material_realization.h` and
     `src/runtime/src/material_realization.cpp` to return
     `ColorBlendMode::PremultipliedAlpha`, `CullMode::Back`,
     `depthWriteEnabled = false`, and `premultiplyDiffuseAlpha = true` for
     `MaterialAlphaMode::Blend` (unchanged for `Opaque` and `Mask`).
   - Pass `cullMode` and fragment specialization constant `{1U, 1U}` when
     realizing blended PBR materials in:
     - `src/runtime/src/material_realization.cpp`;
     - `src/renderer/src/view_effects.cpp` (local-shadow receiver transparent
       pipelines, combining with `{0U, 1U}` when `omitEnvironmentSpecular`);
     - `src/renderer/src/scene_render_pipeline.cpp` (planar-reflection receiver
       transparent pipelines when `request.planarReceiver` is true).
   - Keep UI/HUD/viewport-overlay pipelines on `ColorBlendMode::AlphaBlend` +
     `CullMode::None`.
4. **R4 (Tests, single intentional golden refresh, and live Bistro verification).**
   - Update `tests/runtime/material_realization_tests.cpp` for the extended
     `AlphaModeRealization` fields.
   - Add `[spec0217]` GPU tests in `tests/runtime/runtime_smoke_gpu_tests.cpp`
     covering clear-glass specular preservation, backface-cull elimination of
     inverted-normal Fresnel spikes, premultiplied height-fog conservation at
     `alpha = 0`, and Fatal VVL cleanliness.
   - Regenerate only `tests/image_regression/goldens/transparency_demo/transparency_demo_512x512_rgba8unorm.{png,sidecar.txt}`
     using the committed golden generator, visually verify before/after, and
     confirm all remaining 159/161 image-regression goldens pass byte-identically.
   - Run full Windows Release & Debug/VVL tests, Android build check, Bistro
     5-view live verification (confirming `04`/`05` transparent MAE drop and
     `01`–`03` invariance), `atlantis_runtime --gate --applies`, and the
     selected Windows performance gate.

## Files / Modules Touched (expected)

| Area | Planned scope |
|---|---|
| RHI & Vulkan Backend | `src/rhi/include/atlantis/rhi/types.h`, `src/vulkan_backend/src/vulkan_device.cpp` |
| Shared & PBR Shaders | `shaders/common/pbr_surface.slang`, `shaders/pbr_direct_lit/pbr_direct_lit.slang`, `shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang`, `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`, `shaders/pbr_clearcoat_ibl/pbr_clearcoat_ibl.slang`, `shaders/pbr_clearcoat_ibl_normal_map/pbr_clearcoat_ibl_normal_map.slang`, `shaders/pbr_sheen_ibl/pbr_sheen_ibl.slang`, `shaders/pbr_sheen_ibl_normal_map/pbr_sheen_ibl_normal_map.slang`, `shaders/pbr_anisotropic_ibl/pbr_anisotropic_ibl.slang`, `shaders/pbr_anisotropic_ibl_normal_map/pbr_anisotropic_ibl_normal_map.slang` |
| Runtime & Renderer Wiring | `src/runtime/include/atlantis/runtime/material_realization.h`, `src/runtime/src/material_realization.cpp`, `src/renderer/src/view_effects.cpp`, `src/renderer/src/scene_render_pipeline.cpp` |
| Unit, GPU & Golden Tests | `tests/runtime/material_realization_tests.cpp`, `tests/vulkan_backend/three_color_gpu_tests.cpp`, `tests/runtime/runtime_smoke_gpu_tests.cpp`, `tests/image_regression/goldens/transparency_demo/transparency_demo_512x512_rgba8unorm.png`, `tests/image_regression/goldens/transparency_demo/transparency_demo_512x512_rgba8unorm.sidecar.txt` |

## Sequencing & Dependencies

1. Merge this design PR (`Spec 0217` + `Plan 0217` + `ADR 0258` + `docs/specs/README.md`)
   after explicit joint human review before editing any code or shader file.
2. Land Milestones 1, 2, and 3 together in one cohesive implementation PR so
   hardware `PremultipliedAlpha` blending is always paired with the shader's
   `kPremultiplyDiffuseAlpha = true` specialization constant (never half-wired).
3. Regenerate the single `transparency_demo` golden only after Milestones 1–3
   compile cleanly and pass all non-`transparency_demo` goldens and `[spec0217]`
   physical unit/GPU tests.

## Verification Checklist

- [ ] **Unit tests (R1, R3):** `material_realization_tests` and all non-GPU
  CTests pass (`alphaModeRealizationFor` covers `Opaque`, `Mask`, `Blend`;
  `shader_system` reflection & manifest tests pass with zero new `.spv` files).
- [ ] **Shader validation (R2):** All shader targets compile cleanly via
  `atlantis_shader_compiler` + `spirv-val --target-env vulkan1.0`; reflection
  records `constantId = 1` (`kPremultiplyDiffuseAlpha`, `bool`) on all ten PBR
  shaders with unchanged descriptor and push-constant contracts.
- [ ] **Headless GPU tests (R1–R4):** `three_color_gpu_tests` rejects
  `PremultipliedAlpha` on ThreeHdr; new `[spec0217]` GPU tests verify clear-glass
  specular preservation, backface-cull elimination of Fresnel spikes, and zero
  double-fogging at `alpha = 0`; existing `ui_overlay_gpu_tests`,
  `viewport_overlay_gpu_tests`, `shadow_gpu_tests`, and `pbr_render_gpu_tests`
  pass unmodified.
- [ ] **Image regression tests (R4):** 159/161 committed goldens pass with zero
  edits; regenerated `transparency_demo` golden passes both original and
  swapped-declaration tests (`countDifferingPixels == 0`) plus opaque-forced
  discriminator, with before/after visual inspection recorded in the PR.
- [ ] **Vulkan Validation Layers clean:** Debug/Fatal VVL runs zero errors and
  zero warnings across all touched GPU tests and live Bistro capture.
- [ ] **Live Bistro 5-view & gates:** Live 5-view P5.24 verification confirms
  `01`–`03` unchanged, `04`/`05` transparent MAE and full-frame MAE drop cleanly
  with `0` bad HDR pixels; `atlantis_runtime --gate --applies`, Windows
  performance gate, and Android build check reported cleanly in PR.

## Rollback Plan

Revert the single implementation PR commit; no persistent on-disk material,
scene, or catalog schema changes exist, so every cooked asset and scene stays
100% compatible immediately after revert.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Delta specific to this plan: regenerating the single `transparency_demo` golden
(`tests/image_regression/goldens/transparency_demo/transparency_demo_512x512_rgba8unorm.{png,sidecar.txt}`)
is explicitly authorized by Spec 0217 R4 / ADR 0258 and must include visual
before/after verification in the implementation PR.
