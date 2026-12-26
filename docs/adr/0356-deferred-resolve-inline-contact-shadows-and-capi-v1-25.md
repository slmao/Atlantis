# ADR 0356: Inline `DeferredResolve` Directional Contact Shadows & Additive C ABI `v1.25`

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Human Maintainer
- **Acceptance:** Human maintainer joint sign-off (2026-12-27); `feat/0313-0315-terrain-water-contact-shadows` (shares additive C ABI `v1.25` with Spec 0321)
- **Related Spec:** [Spec 0322](../specs/0322-directional-screen-space-contact-shadows.md)

## Context

In outdoor and tactical RTS scenes (`80–180 m` view distances), 4-cascade CSM shadow maps exhibit texel quantization and normal-bias gaps that cause small props (bushes, rocks, fences, sandbags, wheels, crates) to visually detach from the ground. Adding a dedicated screen-space contact shadow RenderGraph pass would allocate a new fullscreen target and consume an additional sampled-texture slot in `DeferredResolve` (which already uses up to 9 texture bindings on set 0 when G-Buffer + depth + CSM + local shadow + IBL + AO are all active, right at `kIsolatedSamplersPerSet = 9`). Packing contact shadows into GTAO's `Rgba8Unorm` buffer would fail whenever GTAO is off and smear fine contacts through GTAO's 4×4 spatial filter.

## Decision

1. **Evaluate Directional Screen-Space Contact Shadows inline inside `shaders/deferred_opaque_probe/resolve.slang`** during the existing `DeferredResolve` pass (covering both standard `deferred/resolve_*` and ProbeWorld/Surfel GI `deferred/resolve_gi_*`).
2. **Pass parameters via a trailing `float4 contactShadowParams` in `DeferredFrameConstants` (`80 B → 96 B`)**, well within Vulkan 1.0's guaranteed `128 B` `maxPushConstantsSize` and requiring **zero new descriptor bindings, zero new VRAM, zero new RenderGraph passes, and zero new shader manifest entries**.
3. **Default `strength = 0.0f` (Off)** with an exact early-out before tracing so all existing `165/165` image-regression goldens and disabled frames incur zero cost and zero pixel change. When active, run a 12-step IGN-jittered depth march with distance-adaptive ray length (`clamp(baseLen + viewDist * distanceScale, baseLen, 6.0)`) and normal-offset origin on sun-lit pixels only, multiplying CSM visibility.
4. **Expose configuration via `ViewEffectsSettings`, `DynamicLightHost`, additive C ABI (`AtlantisContactShadowSettings` / `atlantis_rt_set_contact_shadows`), and `Atlantis.Engine.ILightView`** with live and `frame_capture` parity.

## Consequences

### Positive

- `0 B` extra VRAM, `0` new RenderGraph passes, `0` extra descriptor bindings (keeps `DeferredResolve` safely within `kIsolatedSamplersPerSet = 9`), and `0` new shader manifest entries.
- Full native resolution (razor-sharp contact crevices on twigs, fences, wheels, and foliage) and completely independent of GTAO.
- Automatically grounds all opaque Deferred G-Buffer geometry including `PbrTerrainSplat` (Spec 0320), static/instanced/skinned meshes, and masked foliage.
- Zero Android impact (Deferred Resolve is Windows-only).

### Negative / Trade-offs

- Deferred-path only (Forward / Android does not gain contact shadows without a future depth-prepass spec).
- Primary directional sun light (`directionalLights[0]`) only; local Point/Spot lights are unaffected.
- Screen-space depth trace cannot detect occluders outside the viewport or occluded behind foreground surfaces (naturally covered by CSM macro shadows).

## Alternatives Considered

- **Separate fullscreen contact-shadow RenderGraph pass + R8 target:** Would exceed `kIsolatedSamplersPerSet = 9` in `DeferredResolve` when AO + local shadow + IBL are all active, and add fullscreen VRAM + bandwidth.
- **Packing into GTAO `visibilitySampler`:** Incompatible with GTAO's `Rgba8Unorm` layout (`.r` pow AO, `.g` temporal raw AO, `.ba` 16-bit depth), couples contact shadows to GTAO on/off state, and blurs crisp contacts.
- **Hardware ray-traced shadows (`VK_KHR_ray_query`):** Violates Phase 1 pure Vulkan 1.0 Core SPIR-V constraint.
