# ADR 0258: Physical Transparent Rendering — Pipeline Backface Culling and Premultiplied-Alpha Specular Preservation

- **Status:** Accepted
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** Accepted (Design [PR #607](https://github.com/slmao/Atlantis/pull/607) merged as `22069cdf`)
- **Related Spec:** [Spec 0217](../specs/0217-physical-transparent-rendering-culling-and-premultiplied-alpha.md)
- **Related ADR(s):**
  - Supersedes [ADR-0090](0090-transparency-blend-state-draw-order-and-depth-write.md) Decisions 1 and 4 in part for PBR `MaterialAlphaMode::Blend` materials (extends `ColorBlendMode` with `PremultipliedAlpha` as reserved in ADR-0090 Decision 1, adds pipeline backface culling, and routes PBR `Blend` materials to premultiplied-alpha compositing). Retains ADR-0090 Decision 2 (CPU back-to-front draw order), Decision 3 (depth test on, depth write off), and straight-alpha `ColorBlendMode::AlphaBlend` unchanged for UI/HUD/overlays.
  - Follows [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md) D1 (SPIR-V 1.0 specialization constant rather than new compiled fragment variants) and [ADR-0086](0086-rhi-index-type-public-expression-and-backward-compatibility.md) (closed RHI enums).
  - Preserves [ADR 0241](0241-masked-backface-normals.md) (`mirrorBackfaceNormal` opt-in bit unchanged).

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

[ADR-0090](0090-transparency-blend-state-draw-order-and-depth-write.md) shipped
straight-alpha blending (`ColorBlendMode::AlphaBlend`: `SRC_ALPHA,
ONE_MINUS_SRC_ALPHA`) while leaving `rasterizationState.cullMode =
VK_CULL_MODE_NONE` hardcoded in `src/vulkan_backend/src/vulkan_device.cpp:1432`.
At that time, Bistro's only `Blend` materials were three flat wall decals, and
ADR-0090 explicitly noted both the trade-off (*"Emissive and specular on a
blended surface are scaled by its alpha, so a clear glass highlight is dimmer
than a premultiplied model would draw"*) and the extension path (*"Additive or
premultiplied modes would be new enumerators when a Spec needs them"*).

Real-world transparent glass alignment in Bistro Interior (796 `Blend` instances
across 8 materials, 0 negative-determinant transforms; RenderDoc `PixelHistory`
on `04-interior-bar` and `05-interior-dining`) exposed two severe physical
failures under the legacy defaults:

1. **Backface Fresnel explosion on closed blended meshes.** With
   `depthWriteEnabled = false` and `VK_CULL_MODE_NONE`, every closed glass
   bottle and cup renders both front and back shells. On back faces (`dot(N, V)
   < 0`), clamping `NdotV` to `kMinDot = 1e-4` forces Schlick Fresnel `F → 1.0`
   and reflects downward into the bright ground hemisphere, outputting
   `[5.817, 3.345, 1.970]` (`14×` brighter than the front face `[0.429, 0.409,
   0.576]`) and turning 303 wine bottles milky white (`MAE = 46.99`, accounting
   for `19.3%` of all error in View `04` from just `6.49%` of pixels).
2. **Specular loss on clear glass.** Straight alpha scales Fresnel specular by
   `coverageAlpha`, eliminating `93.9%` of specular reflection on `Water_Glass`
   (`alpha = 0.0613`), whereas Unity HDRP's `ForwardTransparent` pass uses
   premultiplied alpha (`ONE, ONE_MINUS_SRC_ALPHA`) on 80/80 sampled draws.

Meanwhile, UI/HUD (`hud_host.cpp`, `runtime_application.cpp`), viewport
overlays, and existing direct-RHI GPU tests rely on straight-alpha
`ColorBlendMode::AlphaBlend`, and `Opaque`/`Mask` geometry (including double-sided
foliage cards) relies on `VK_CULL_MODE_NONE`.

## Decision

1. **Extend closed RHI pipeline state (`PipelineCreateParams`).**
   - Append `ColorBlendMode::PremultipliedAlpha` (`srcColor = ONE`,
     `dstColor = ONE_MINUS_SRC_ALPHA`, `srcAlpha = ONE`,
     `dstAlpha = ONE_MINUS_SRC_ALPHA`, `op = ADD`), keeping `Disabled` and
     straight-alpha `AlphaBlend` intact.
   - Add closed `enum class CullMode { None, Back }` and defaulted field
     `CullMode cullMode = CullMode::None;` on `PipelineCreateParams` (placed
     before trailing `debugName`), wired exhaustively in
     `VulkanDevice::createPipeline()` alongside existing
     `VK_FRONT_FACE_COUNTER_CLOCKWISE` (under Atlantis's right-handed,
     Y-flipped clip convention `P[1][1] < 0` with positive `viewport.height`,
     world-space CCW front faces have positive framebuffer area per Vulkan
     §25.10.1 and survive `VK_CULL_MODE_BACK_BIT`).
   - Three-HDR MRT pipelines continue rejecting every `colorBlendMode !=
     ColorBlendMode::Disabled`.
2. **Use one uniform SPIR-V 1.0 fragment specialization constant (`SpecId 1`)
   for premultiplied PBR shading (`ADR 0238` D1).**
   - Declare `[[vk::constant_id(1)]] const bool kPremultiplyDiffuseAlpha = false;`
     across all ten PBR shaders (`pbr_direct_lit*`, `pbr_ibl*`,
     `pbr_clearcoat_ibl*`, `pbr_sheen_ibl*`, `pbr_anisotropic_ibl*`), leaving
     `constant_id(0)` untouched for `kOmitEnvironmentSpecular` on `pbr_ibl*`.
   - Split direct diffuse and specular in `shaders/common/pbr_surface.slang`
     (`evaluatePbrDirectSplit`). When `kPremultiplyDiffuseAlpha` is `true`,
     output `float4(diffuse * alphaOut + specular + emissive, alphaOut)` and
     apply premultiplied height-fog in-scattering
     `color * (1 - fog) + fogColor * (fog * alphaOut)` so transparent surfaces
     at `alpha → 0` neither scatter diffuse colour nor double-fog the opaque
     backdrop, while `alpha = 1` matches opaque shading identically. When
     `false`, emit the exact legacy sum.
   - Add `bool frontFacing : SV_IsFrontFace` normal-mirror parity
     (`!frontFacing && pushConstants.mirrorBackfaceNormal == 1.0`) to
     `pbr_ibl.slang` and `pbr_direct_lit.slang` so all standard PBR shaders
     share the same front-facing contract.
3. **Make physical premultiplied alpha + backface culling the default
   realization for PBR `MaterialAlphaMode::Blend`.**
   - `alphaModeRealizationFor(MaterialAlphaMode::Blend)` returns
     `ColorBlendMode::PremultipliedAlpha`, `CullMode::Back`,
     `depthWriteEnabled = false`, and `premultiplyDiffuseAlpha = true`.
   - All three PBR `Blend` pipeline construction sites — primary material
     realization (`material_realization.cpp`), local-shadow receivers
     (`view_effects.cpp`), and planar-reflection receivers
     (`scene_render_pipeline.cpp`) — apply this exact combination, with no
     material/scene/catalog schema bump.
   - `Opaque`, `Mask`, UI/HUD, and viewport-overlay pipelines stay unchanged
     (`CullMode::None`; `Disabled` or straight `AlphaBlend`).
   - Update the single committed `transparency_demo` golden
     (`transparency_demo_512x512_rgba8unorm`) to reflect physical single-shell
     premultiplied spheres while keeping all 159 other goldens byte-identical.

## Consequences

### Positive

- Eliminates the `14×` backface grazing-Fresnel explosion on closed glass
  volumes and restores physical Fresnel specular highlights on clear glass
  across Forward, Deferred, local-shadow, and planar-reflection paths.
- Halves transparent fragment overdraw on closed glass geometry with zero new
  draw calls, zero new descriptor writes, zero new GPU allocations, and zero
  new compiled `.spv` artifacts (`shader_manifest.json` unchanged).
- Zero material, scene, or catalog schema bump: existing Bistro scenes and
  future glTF glass imports benefit immediately.
- Zero churn on UI/HUD/overlays and 159/161 image-regression goldens.

### Negative / Trade-offs

- The single synthetic `transparency_demo` golden changes and must be
  regenerated and visually inspected in the implementation PR.
- Single-quad double-sided transparent (`Blend`) surfaces and negatively scaled
  (`det < 0`) transparent instances will cull their back/inverted face until a
  future spec adds explicit per-material `doubleSided` authoring or dynamic
  winding handling (verified: 0 of 796 Bistro `Blend` instances have `det < 0`,
  and Bistro foliage uses `Mask` with `CullMode::None`).
- Premultiplied alpha without refraction/transmission does not model thick-glass
  IOR bending or coloured Beer-Lambert attenuation; those remain future work.

## Alternatives Considered

- **Material schema v15 opt-in (`blend_model: physical_premultiplied` + `cull: back`):**
  Rejected because it forces an 8-layer schema/SDK bump and preserves a broken
  `14×` Fresnel spike as the engine's default `Blend` behavior just to keep one
  synthetic golden untouched.
- **Unconditional `SV_IsFrontFace` normal flip with `CullMode::None`:**
  Rejected because closed hollow bottles still composite 4 layers instead of 2
  (over-darkening/over-opacifying translucent glass and doubling fragment cost).
- **Separate compiled `_premult.frag.spv` shader variants:** Rejected under
  [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md)
  D1 because `kPremultiplyDiffuseAlpha` does not change vertex attributes,
  descriptor layouts, or attachment counts.
- **Changing `ColorBlendMode::AlphaBlend` in place:** Rejected because UI, HUD,
  viewport overlays, and existing straight-alpha GPU tests require straight
  alpha (`SRC_ALPHA, ONE_MINUS_SRC_ALPHA`).
