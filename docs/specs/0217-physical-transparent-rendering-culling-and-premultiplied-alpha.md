# Spec 0217 — Physical Transparent Rendering: Backface Culling, Front-Face Normal Parity, and Premultiplied-Alpha Specular Preservation

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0217](../plans/0217-physical-transparent-rendering-culling-and-premultiplied-alpha.md)
- **Approval:** Approved (joint review, Design [PR #607](https://github.com/slmao/Atlantis/pull/607) merged as `22069cdf`; implementation PR pending)
- **Related ADR(s):** [ADR 0258](../adr/0258-physical-transparent-rendering-backface-culling-and-premultiplied-alpha.md), Accepted (supersedes [ADR-0090](../adr/0090-transparency-blend-state-draw-order-and-depth-write.md) Decisions 1 and 4 in part for PBR `Blend` materials; retains ADR-0090 Decisions 2 and 3 and straight-alpha `ColorBlendMode::AlphaBlend` unchanged)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Upgrade PBR `MaterialAlphaMode::Blend` rendering across Forward, Deferred,
local-shadow receiver, and planar-reflection receiver paths to a physically
correct glass and translucent shading model: hardware backface culling
(`CullMode::Back`) for single-sided blended volumes, `SV_IsFrontFace` parity
across non-normal-mapped PBR shaders, and premultiplied-alpha compositing
(`ColorBlendMode::PremultipliedAlpha`: `ONE, ONE_MINUS_SRC_ALPHA`) where
fragment diffuse and fog in-scattering scale by coverage alpha while Fresnel
specular and emissive lighting are preserved at full physical strength. No
material, scene, or catalog schema version is bumped, no new SPIR-V files are
added to `shader_manifest.json` (the shader switch is a core Vulkan 1.0 /
SPIR-V 1.0 fragment specialization constant per [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md)),
and straight-alpha `ColorBlendMode::AlphaBlend` stays unchanged for UI, HUD,
and viewport overlays.

## Motivation / Problem Statement

Following P5.24 live five-view alignment on unmodified `origin/main` (`2a7529ab`,
five-view RGB8 MAE `16.3657`, down from `22.7303` at P5.20 and `19.7564` at
P5.23), pass-by-pass error decomposition and RenderDoc `PixelHistory` on Bistro
Interior views `04` and `05` isolate PBR transparent rendering as the single
largest remaining engine-side error source:

- On View `04` (`15.8004` total MAE), opaque surfaces (`93.51%` of pixels) have
  already converged to **`13.64` MAE**, whereas transparent glass pixels — only
  **`6.49%`** of the image — suffer **`46.99` MAE** (`+28.6 / +24.8 / +28.4`
  RGB8 mean error) and account for **`19.3%`** of all error in the frame.
- On View `05` (`13.3338` total MAE), opaque surfaces (`96.73%` of pixels) sit
  at **`12.46` MAE**, while transparent glass (`3.27%` of pixels) suffers
  **`39.26` MAE** (`9.6%` of total error).

RenderDoc `PixelHistory` on View `04` foreground wine bottle `(620, 870)`
(`Mat 18: TransparentGlassWine`, `alpha = 0.5355`, `roughness = 0`, `metallic = 0`)
and bar water glass `(1260, 470)` (`Mat 0: Water_Glass`, `alpha = 0.0613`,
`roughness = 0`) proves two coupled engine defects:

1. **Backface grazing-Fresnel explosion (`14×` excess radiance on closed glass
   volumes).** `src/vulkan_backend/src/vulkan_device.cpp:1432` hardcodes
   `rasterizationState.cullMode = VK_CULL_MODE_NONE` for every pipeline, and
   `shaders/pbr_ibl/pbr_ibl.slang:276` (unlike `pbr_ibl_normal_map.slang:279`
   and `deferred_opaque_probe/write.slang:56`) has no `SV_IsFrontFace` handling.
   Because `MaterialAlphaMode::Blend` pipelines disable depth writes
   (ADR-0090 Decision 3), every closed glass mesh draws both front and back
   faces (4 layers instead of Unity HDRP's 2 front-facing layers on hollow wine
   bottles). On every back face, `dot(N, V) < 0` clamps `NdotV` to `kMinDot = 1e-4`,
   driving Schlick Fresnel `F → 1.0` and reflecting into the lower hemisphere
   (`-Y` ground radiance):
   - Atlantis `E15893` back faces output **`[5.817, 3.345, 1.970, 0.5355]`**
     (`14×` brighter than its own front face `[0.429, 0.409, 0.576, 0.5355]`),
     turning all 303 wine bottles into flat milky-white silhouettes (`ROI MAE =
     47.5–48.0`, final HDR `[0.917, 0.576, 0.441]` vs Unity `[0.203, 0.199, 0.289]`).
   - Unity `04-interior-bar.rdc` (`E45764`) culls back faces and draws only the
     2 front-facing bottle surfaces (`shOut = [0.1411, 0.1382, 0.2002, 0.5355]`,
     `post = [0.2031, 0.1992, 0.2891]`).
2. **Straight alpha crushes clear-glass Fresnel reflections by up to `94%`.**
   `ColorBlendMode::AlphaBlend` (`SRC_ALPHA, ONE_MINUS_SRC_ALPHA`, ADR-0090
   Decision 1) multiplies specular reflection and emission by `coverageAlpha`.
   On `Water_Glass` (`alpha = 0.0613`), Atlantis loses `93.9%` of Fresnel
   specular (`Bar_Glass` linear delta `[+0.213, +0.111, +0.041]` vs Unity
   `[+0.682, +0.383, +0.164]`). Unity's `ForwardTransparent` pass uses
   premultiplied alpha (`ONE, ONE_MINUS_SRC_ALPHA`) on 80/80 sampled draws,
   preserving full Fresnel specular and emissive output while scaling only
   diffuse by coverage alpha — the exact extension ADR-0090 Decision 1 reserved
   for a future spec.

## Goals

- Extend RHI `PipelineCreateParams` with two minimal, closed, backward-compatible
  pipeline-state controls: `ColorBlendMode::PremultipliedAlpha` and
  `CullMode { None, Back }`.
- Eliminate backface grazing-Fresnel explosions and double-overdraw on closed
  PBR `MaterialAlphaMode::Blend` volumes via `CullMode::Back` across Forward,
  Deferred transparent, local-shadow receiver, and planar-reflection receiver
  pipelines.
- Preserve physical Fresnel specular and emissive radiance on PBR
  `MaterialAlphaMode::Blend` materials via premultiplied-alpha compositing
  (`diffuse * alpha + specular + emissive`, premultiplied height-fog
  in-scattering `fog * alpha`, unmodified `alpha` output) controlled by a
  uniform SPIR-V 1.0 specialization constant across all ten PBR shaders (zero
  new `.spv` artifacts).
- Bring `pbr_ibl.slang` and `pbr_direct_lit.slang` into `SV_IsFrontFace` parity
  with their normal-mapped counterparts (`ADR 0241` contract unchanged).
- Keep all `Opaque`, `Mask`, UI/HUD, and viewport-overlay pipelines — and all
  159 non-`transparency_demo` image-regression goldens — byte-identical.

## Non-Goals

- **No material, scene, or catalog schema bump.** Explicit per-material
  `doubleSided` authoring or glTF `doubleSided` import is deferred to a future
  spec when double-sided transparent cards are needed (no Bistro Interior or
  Exterior `Blend` instance uses negative-determinant transforms: 0 of 796).
- **No refraction, screen-space reflection, transmission Beer-Lambert absorption,
  or order-independent transparency (OIT).** Per-object back-to-front sorting
  and depth-write-off from ADR-0090 Decisions 2 and 3 remain unchanged.
- **No changes to `Opaque` or `Mask` culling.** Opaque and cutout pipelines
  retain `CullMode::None` so existing open shells, foliage cards, and shadow
  casters stay byte-identical.
- **No changes to camera post-processing / Vignette.** Camera lens vignette is
  tracked separately as a follow-up spec.

## Requirements

### Functional

- **R1 — Closed RHI blend & cull controls (`ADR 0258` D1).**
  - Extend `atlantis::rhi::ColorBlendMode` with `PremultipliedAlpha`:
    colour `src * 1 + dst * (1 - srcAlpha)`, alpha `src * 1 + dst * (1 - srcAlpha)`
    (`VK_BLEND_FACTOR_ONE`, `VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA`,
    `VK_BLEND_OP_ADD` for both colour and alpha). Retain `Disabled` and
    straight-alpha `AlphaBlend` unchanged.
  - Add closed `enum class CullMode { None, Back }` and defaulted
    `CullMode cullMode = CullMode::None;` on `PipelineCreateParams` (positioned
    before trailing `debugName` so all existing designated initializers keep
    compiling with zero changes). Map `None → VK_CULL_MODE_NONE` and
    `Back → VK_CULL_MODE_BACK_BIT` with existing
    `VK_FRONT_FACE_COUNTER_CLOCKWISE` in `VulkanDevice::createPipeline()`.
  - Three-HDR MRT pipelines (`threeColors`) continue to reject any
    `colorBlendMode != ColorBlendMode::Disabled`, including `PremultipliedAlpha`.
- **R2 — Uniform premultiplied-alpha PBR shading via SPIR-V 1.0 specialization
  constant (`ADR 0258` D2).**
  - Add a clean split helper `evaluatePbrDirectSplit(...)` returning
    `PbrDirectTerms{diffuse, specular}` in `shaders/common/pbr_surface.slang`,
    with `evaluatePbrDirect(...)` delegating to it (`diffuse + specular`) so
    opaque and deferred paths share one single source of truth.
  - Declare `[[vk::constant_id(1)]] const bool kPremultiplyDiffuseAlpha = false;`
    uniformly across all ten PBR shaders (`pbr_direct_lit`,
    `pbr_direct_lit_normal_map`, `pbr_ibl`, `pbr_ibl_normal_map`,
    `pbr_clearcoat_ibl`, `pbr_clearcoat_ibl_normal_map`, `pbr_sheen_ibl`,
    `pbr_sheen_ibl_normal_map`, `pbr_anisotropic_ibl`,
    `pbr_anisotropic_ibl_normal_map`), keeping `constant_id(0)` untouched for
    `kOmitEnvironmentSpecular` on `pbr_ibl*`.
  - When `kPremultiplyDiffuseAlpha` is `false`: emit the exact existing
    `diffuse + specular + emissive` and height-fog formula (`Opaque` and `Mask`
    remain bit-identical).
  - When `kPremultiplyDiffuseAlpha` is `true`: emit
    `color = diffuse * alphaOut + specular + emissive` (for Clearcoat,
    `diffuse = diffuseIbl * (1 - Fc)` and
    `specular = specularIbl * (1 - Fc) + clearcoatSpecularIbl * Fc`; for Sheen,
    `specular = specularIbl + sheenLayer`), apply premultiplied height fog
    `color = color * (1 - fog) + fogColor * (fog * alphaOut)` when
    `camera.fog.density > 0.0`, and write unmodified `alphaOut` in `.a`.
  - Add `bool frontFacing : SV_IsFrontFace` to `pbr_ibl.slang` and
    `pbr_direct_lit.slang` mirroring the geometric normal when
    `!frontFacing && pushConstants.mirrorBackfaceNormal == 1.0` (parity with
    `*_normal_map.slang` and `ADR 0241`; inert when `mirrorBackfaceNormal == 0`).
- **R3 — Consistent PBR `Blend` pipeline realization (`ADR 0258` D3).**
  - Extend `atlantis::runtime::AlphaModeRealization` (`alphaModeRealizationFor`)
    with `atlantis::rhi::CullMode cullMode = atlantis::rhi::CullMode::None;` and
    `bool premultiplyDiffuseAlpha = false;`.
  - For `MaterialAlphaMode::Opaque` and `MaterialAlphaMode::Mask`:
    `ColorBlendMode::Disabled`, `depthWriteEnabled = true`,
    `CullMode::None`, `premultiplyDiffuseAlpha = false`.
  - For `MaterialAlphaMode::Blend`:
    `ColorBlendMode::PremultipliedAlpha`, `depthWriteEnabled = false`,
    `CullMode::Back`, `premultiplyDiffuseAlpha = true`.
  - Wire this exact realization identically at every PBR `Blend` pipeline
    creation site:
    1. `src/runtime/src/material_realization.cpp` (primary Forward/Deferred
       material realization, passing `SpecializationConstant{1U, 1U}` when
       `premultiplyDiffuseAlpha` is true);
    2. `src/renderer/src/view_effects.cpp` (local-shadow receiver transparent
       pipelines, combining `{0U, 1U}` when `omitEnvironmentSpecular` and
       `{1U, 1U}` when `blend`);
    3. `src/renderer/src/scene_render_pipeline.cpp` (planar-reflection receiver
       transparent pipelines when `request.planarReceiver` is true).
  - Leave all UI/HUD (`hud_host.cpp`, `runtime_application.cpp`) and viewport
    overlay pipelines on straight-alpha `ColorBlendMode::AlphaBlend` +
    `CullMode::None`.
- **R4 — Regression & visual convergence contract.**
  - All 159 non-`transparency_demo` image-regression goldens pass byte-identically
    with zero golden edits.
  - `transparency_demo` (`transparency_demo_512x512_rgba8unorm`) golden is
    intentionally regenerated once under the new physical `Blend` contract,
    while preserving back-to-front swapped-order byte identity
    (`countDifferingPixels(original, swapped) == 0`) and the opaque-forced
    discriminator.
  - On Bistro Unity P5.24 live scenes, View `04` and `05` transparent-glass
    MAE drops sharply without introducing any NaN, Inf, negative HDR pixel, or
    Vulkan Validation Layer warning.

### Non-functional

- **Performance:** Zero additional draw calls, zero additional descriptor writes,
  zero additional pipeline binds, and zero new GPU memory allocations.
  `CullMode::Back` reduces transparent fragment invocations by ~50% on closed
  glass meshes (2 front layers instead of 4 layers on hollow bottles).
- **Memory:** Zero new image/buffer allocations; zero new compiled `.spv`
  artifacts (`shader_manifest.json` file count unchanged).
- **Portability (Vulkan-only Phase 1):** Uses core Vulkan 1.0 blend factors
  (`VK_BLEND_FACTOR_ONE`, `VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA`), core
  rasterization state (`VK_CULL_MODE_BACK_BIT`), and core SPIR-V 1.0
  specialization constants (`SpecId 1`). No extensions or feature bits required;
  Android builds cleanly.

## Proposed Design

1. **RHI & Vulkan Backend (`R1`):** Add `PremultipliedAlpha` to
   `ColorBlendMode` and `CullMode { None, Back }` to `PipelineCreateParams`. In
   `VulkanDevice::createPipeline()`, switch exhaustively on both enums (no
   `default:` case so future enumerators trigger a compiler warning, preserving
   ADR-0090's safety rule).
2. **Shaders (`R2`):** Split direct diffuse and specular in
   `shaders/common/pbr_surface.slang`, wire `[[vk::constant_id(1)]] const bool
   kPremultiplyDiffuseAlpha = false;` into all ten PBR shaders with premultiplied
   diffuse and premultiplied height-fog in-scattering, and add `SV_IsFrontFace`
   parity to `pbr_ibl.slang` and `pbr_direct_lit.slang`. Because Vulkan 1.0
   pipelines specialize `kPremultiplyDiffuseAlpha` at pipeline creation time,
   opaque pipelines keep dead-code-eliminated straight shading with zero extra
   SPIR-V variants.
3. **Pipeline Realization (`R3`):** Route `alphaModeRealizationFor(Blend)` and
   Renderer effect caches (`view_effects.cpp`, `scene_render_pipeline.cpp`)
   through `PremultipliedAlpha` + `CullMode::Back` + `{constantId=1, value=1}`.
   Verify winding empirically under Atlantis's right-handed, Y-flipped
   projection (`result[5] = -f`, positive `viewport.height`,
   `VK_FRONT_FACE_COUNTER_CLOCKWISE`), where world-space CCW front faces have
   positive signed area per Vulkan §25.10.1 and survive `VK_CULL_MODE_BACK_BIT`.

## Architectural Impact

**Yes — [ADR 0258](../adr/0258-physical-transparent-rendering-backface-culling-and-premultiplied-alpha.md)
(`Proposed`).**

This spec modifies the public RHI `PipelineCreateParams` contract
(`ColorBlendMode::PremultipliedAlpha`, `CullMode { None, Back }`), extends the
SPIR-V 1.0 specialization-constant contract (`constant_id(1)` across all ten PBR
shaders under ADR 0238), and amends the PBR `MaterialAlphaMode::Blend`
realization contract established in [ADR-0090](../adr/0090-transparency-blend-state-draw-order-and-depth-write.md)
Decisions 1 and 4 (superseding straight-alpha blending and unculled backfaces
for PBR `Blend` materials while preserving ADR-0090 Decisions 2 and 3 and
straight-alpha `AlphaBlend` for UI/HUD/overlays). No module boundary,
dependency edge, RenderGraph pass topology, threading model, or asset schema
version changes.

## Alternatives Considered

- **Opt-in material schema v15 (`blend_model: physical_premultiplied` + `cull: back`):**
  Rejected. Forces a coordinated material/metadata/artifact/catalog/reflection/SDK
  schema bump and leaves a proven `14×` backface Fresnel explosion and `94%`
  specular loss as the engine's default PBR `Blend` behavior solely to avoid
  regenerating one synthetic sphere golden (`transparency_demo`).
- **Keep `CullMode::None` and only flip back-face normals via `SV_IsFrontFace`:**
  Rejected. Eliminates the `NdotV → 1e-4` Fresnel spike, but still renders 4
  blended layers on hollow glass bottles (producing `95.3%` opacity instead of
  Unity's `78.4%` for `alpha = 0.5355`) and doubles transparent overdraw with
  incorrect self-sorting order between back and front shells.
- **Compile separate `_premult` `.frag.spv` variants instead of a specialization
  constant:** Rejected. Violates [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md)
  D1, which mandates collapsing layout-invariant switches onto SPIR-V 1.0
  specialization constants rather than multiplying compiled `.spv` files.

## Testing & Verification Plan

- **Unit tests (GPU-independent):**
  - Update and expand `tests/runtime/material_realization_tests.cpp` to assert
    `alphaModeRealizationFor(Opaque|Mask|Blend)` returns the exact
    `colorBlendMode`, `depthWriteEnabled`, `cullMode`, `premultiplyDiffuseAlpha`,
    and `rendererAlphaMode` tuple.
  - Verify `shaders/` compilation (`atlantis_shader_compiler` + `spirv-val
    --target-env vulkan1.0`) and `tests/shader_system/` reflection tests confirm
    `constantId = 1` (`kPremultiplyDiffuseAlpha`, `bool`) is reflected cleanly
    with unchanged descriptor/push-constant layouts and unchanged manifest size.
- **Headless Vulkan / GPU tests (Fatal VVL clean):**
  - Extend `tests/vulkan_backend/three_color_gpu_tests.cpp` to verify
    `ColorBlendMode::PremultipliedAlpha` is rejected on ThreeHdr MRT pipelines.
  - Add targeted `[spec0217]` GPU tests verifying:
    1. **Clear-glass specular preservation:** a low-alpha dielectric (`alpha =
       0.06`, `roughness = 0.05`) under IBL and direct light retains high
       specular highlight luminance under `PremultipliedAlpha` + `SpecId 1 = 1`
       (far brighter than straight-alpha `AlphaBlend`), while its diffuse body
       contribution vanishes as `alpha → 0`.
    2. **Backface culling eliminates inverted-normal Fresnel explosion:** a
       closed `MaterialAlphaMode::Blend` sphere/box renders front-face-only
       under `CullMode::Back` with no back-face grazing spike and strictly lower
       opacity than a `CullMode::None` control.
    3. **Premultiplied height-fog conservation:** at `alpha = 0.0` with active
       height fog, a blended quad adds zero fog in-scattering over the fogged
       opaque background (no double-fogging).
    4. **UI/HUD straight-alpha isolation:** existing `ui_overlay_gpu_tests`,
       `viewport_overlay_gpu_tests`, `shadow_gpu_tests` (planar reflection), and
       `pbr_render_gpu_tests` pass unmodified.
- **Image regression:**
  - Regenerate only `transparency_demo_512x512_rgba8unorm` golden via
    `atlantis_image_regression_transparency_demo_golden_generator` and inspect
    before/after visually; confirm all remaining 159/161 goldens pass with zero
    diffs and `transparency_demo` swapped-order byte identity holds.
- **Live Bistro 5-view verification & gates:**
  - Capture all 5 Bistro Unity P5.24 views (`01`–`05`) live on the new Release
    binary, verify `01`–`03` remain unchanged, verify `04` and `05` transparent
    glass MAE & full-frame MAE drop cleanly with `0` bad HDR pixels and Fatal
    VVL clean, and run `atlantis_runtime --gate --applies` plus Windows
    performance gate and Android build check.

## Risks & Open Questions

- **Risk — reflected (`det < 0`) transparent instances:** A mesh instance with
  negative-determinant scale inverts triangle winding under `CullMode::Back`.
  Measured across Bistro Exterior (0 `Blend` instances) and Bistro Interior (796
  `Blend` instances), **0 instances** have negative scale determinant. Future
  scenes with mirrored transparent instances can be handled either via explicit
  `doubleSided` material authoring or a `CullMode::Front` runtime switch.
- **Risk — single-quad double-sided transparent cards:** Thin decals or foliage
  cards authored with `alpha_mode: blend` that are viewed from both sides will
  only show their front face under `CullMode::Back`. Today all Bistro cutout
  foliage uses `alpha_mode: mask` (`CullMode::None`), and Bistro Exterior has
  zero `Blend` instances; double-sided `Blend` cards belong to a future explicit
  `doubleSided` material spec.
- **Risk — single expected golden update (`transparency_demo`):** Requires
  explicit human review of the before/after `transparency_demo` image during
  implementation PR review (scoped explicitly in Plan 0217).

## Out of Scope / Future Work

- Explicit per-material `doubleSided` authoring and glTF `doubleSided` import.
- Physical refraction, screen-space reflection, transmission absorption, and OIT.
- Camera lens vignette (`Lens.asset`: `intensity = 0.25, smoothness = 0.2`),
  tracked separately as a follow-up post-processing spec.
