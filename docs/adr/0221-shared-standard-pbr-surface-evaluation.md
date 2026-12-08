# ADR 0221 — Shared standard PBR surface evaluation

- **Status:** Accepted
- **Date:** 2026-12-08
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer joint approval, 2026-12-08, [PR #516](https://github.com/slmao/Atlantis/pull/516) merged and implementation explicitly authorized.
- **Related Spec:** [Spec 0176](../specs/0176-shared-surface-three-color-contract.md)
- **Related ADRs:** [ADR 0218](0218-deferred-opaque-records-and-forward-continuation.md) D1–D2 and [ADR 0214](0214-forward-diffuse-indirect-composition.md)

## Context

`pbr_direct_lit`, `pbr_direct_lit_normal_map`, `pbr_ibl` and `pbr_ibl_normal_map` implement the standard metallic-roughness family. Their packed-channel, local-shadow, AO, planar, diagnostic and SSGI wrappers expand these source files under compile-time flags. Fragment texture derivatives and alpha rejection are part of coverage. IBL's current material-AO-only branch weights diffuse plus specular together, while the screen-AO branch weights the diffuse and specular terms separately. SSGI also consumes the pre-existing separately weighted diffuse response and fallback. A common helper must preserve both contracts.

## Decision

1. **Share evaluated values, not bindings.** Use a private Slang include for the standard evaluated surface: linear base RGB, coverage alpha, metallic, perceptual roughness, world shading normal, material visibility and emitted RGB. Pass sampled values and interpolated inputs into shared arithmetic. Keep texture and sampler declarations, concrete sample operations, implicit derivatives or explicit LOD, specialization flags, and Mask discard in the respective entry source. Preserve original placement and order, including clamp-before-packed-factor multiplication, the existing tangent basis and handedness, and late emissive sampling. An unsampled material visibility is its current neutral value. The struct is a shader-local value boundary, not a packed record or a host ABI.
2. **Extract only matching arithmetic.** Move common arithmetic for decoding those values and the existing per-light standard BRDF term. Keep light loops, finite-range predicate, cluster order, attenuation, shadow placement and accumulation with the caller. Keep IBL sampling/AO mode policy, fog, effect ordering, donor classification and all target packing in the existing path. Preserve separate expressions where the current shaders differ. Reuse the existing GI output include unchanged in behavior. Specialized clearcoat, sheen and anisotropy shader math stays outside this extraction.
3. **Preserve compilation.** Existing entries, output locations, reflected resource layout, uniform and push constants and precision remain compatible. Continue to build each existing variant through the existing Slang compiler and dependency rules. Register the new include as an explicit source dependency for all relevant base and wrapper targets, including generated SSGI and AO/local-shadow combinations. An incremental build must rebuild those consuming pairs. SPIR-V instructions may be rescheduled by the compiler; production image equivalence and reflected contracts remain the acceptance criteria.

## Consequences

- A later record producer can consume the same evaluated surface without a second material definition or an extra evaluation loop. A later resolver can call the same direct response term.
- This extraction gains no new rendering capability. Pixel or deterministic HDR differences block inclusion of the changed expression until the cause is fixed. The Forward and SSGI paths do not receive new sampling or arithmetic tolerances.

## Alternatives considered

- Create a universal material evaluator that takes an array of samplers, all view state and effect policy. This would couple the later resolve to raster texture derivatives and widen the existing binding contract.
- Copy standard Forward equations into a future deferred shader. That leaves duplicate alpha, packed-factor and normal handling and makes later correctness fixes harder to keep consistent.
