# ADR 0253 — Unified Height-Correlated Smith-GGX BRDF, Multi-Scatter DFG v2, and Specular Occlusion Contract

- **Status:** Accepted
- **Date:** 2026-12-18
- **Deciders:** Atlantis maintainer (joint human review, 2026-12-18)
- **Acceptance:** Accepted jointly with Spec 0212 and Plan 0212 on 2026-12-18
- **Related Spec:** [Spec 0212](../specs/0212-unified-pbr-brdf-ibl-and-specular-ao.md)

## Context

Atlantis's standard PBR lighting evolved across separate foundation specs:
[ADR 0067](0067-pbr-direct-lighting-brdf-and-push-constant-contract.md) selected
uncorrelated Schlick-GGX (`k = (r+1)^2 / 8`) for direct lighting (explicitly
deferring height-correlated Smith-GGX until IBL existed),
[ADR 0069](0069-environment-asset-preprocessing-and-ownership.md) introduced
`.aenv` v1 with an uncorrelated Schlick (`k = alpha / 2`) DFG LUT and
`F_roughness` diffuse IBL weighting, and
[ADR 0211](0211-camera-owned-forward-screen-space-ao.md) /
[ADR 0226](0226-deferred-ambient-occlusion-depth-and-composition.md) applied
Screen AO exclusively to diffuse IBL.

P5.21 and P5.22 empirical evidence showed that these mismatched approximations
cause 19%–28% white-furnace energy loss on grazing dielectrics, up to 64.4%
energy loss on rough metals, 2.06×–2.97× grazing direct specular deficit, and
warm horizon reflection tinting on rough grazing surfaces. Furthermore, the
five physical corrections are tightly coupled: fixing reflection direction or
DFG in isolation degrades energy balance or amplifies opposing errors.

## Decision

Adopt one unified, energy-conserving standard metallic-roughness PBR contract
across Asset System baking, Forward PBR shaders, Deferred Resolve, and Deferred
SSGI composition.

### D1. Direct BRDF and multi-scattering (amends ADR 0067 D-1/D-2)

In `shaders/common/pbr_surface.slang`, keep `kMinAlpha = 1e-3`, `kMinDot = 1e-4`,
`alpha = max(roughness * roughness, kMinAlpha)`, GGX NDF `D`, and Schlick
Fresnel `F`. Replace the Schlick-GGX geometry term in `evaluatePbrDirect` with
the height-correlated Smith-GGX visibility term and a caller-supplied
`specularEnergyCompensation` multiplier:

```text
a2    = alpha * alpha
ggxV  = NdotL * sqrt(NdotV * NdotV * (1.0 - a2) + a2)
ggxL  = NdotV * sqrt(NdotL * NdotL * (1.0 - a2) + a2)
vis   = 0.5 / max(ggxV + ggxL, kMinDot)
spec  = D * vis * F * specularEnergyCompensation
diff  = (1.0 - F) * (1.0 - metallic) * diffuseColor / kPi
```

- Paths with `dfgLutSampler` bound (`pbr_ibl*`, `deferred_resolve_{1,3,5,7}`)
  compute `specularEnergyCompensation` once per fragment via D3.
- Direct-only paths without a DFG LUT (`pbr_direct_lit*`, `deferred_resolve_{0,2}`)
  pass `float3(1.0)` (height-correlated single-scatter; no new binding or
  synthetic LUT approximation).

### D2. Offline environment DFG baker and `.aenv` schema v2 (amends ADR 0069)

In `src/asset_system/src/environment_processing.cpp`, replace
`geometrySchlickGgx` inside `integrateDfg()` with the exact height-correlated
Smith-GGX importance-sampling visibility weight (cancelling `NdotV`
analytically for numerical stability near grazing):

```text
lv  = sqrt(a2 + (1.0 - a2) * nDotV * nDotV)
ll  = sqrt(a2 + (1.0 - a2) * nDotL * nDotL)
W   = (2.0 * nDotL * vDotH) / max(nDotH * (nDotL * lv + nDotV * ll), 1e-12)
```

Keep `kCookedEnvironmentFaceSize = 256`, `kCookedEnvironmentMipCount = 9`,
`kCookedEnvironmentDfgSize = 128`, `kCookedEnvironmentSampleCount = 1024`,
Hammersley sequence, cubemap prefiltering, SH projection, and the 60-byte
binary header/payload layout unchanged. Advance
`kEnvironmentArtifactSchemaVersion` from `1` to `2` in
`environment_artifact.h`. `decodeEnvironmentArtifact()`, `scene_load.cpp`, and
`environment_realization.cpp` strictly require schema version `2`, rejecting
legacy v1 artifacts with `UnsupportedSchemaVersion`. Sidecar metadata remains
`atlantis_environment_metadata_version: 2`.

### D3. Shared IBL evaluation, dominant direction, and energy-conserving `kD` (extends ADR 0221)

Add pure-value helpers in `shaders/common/pbr_surface.slang` (no sampler
bindings, preserving ADR 0221 D1) used identically by Forward `pbr_ibl*` and
Deferred `resolve.slang` / `diffuse_lighting.slang`:

```text
dfg            = dfgLutSampler.SampleLevel(float2(NdotV, roughness), 0.0).rg
energyComp     = 1.0 + F0 * (1.0 / max(dfg.x + dfg.y, kMinDot) - 1.0)
specAlbedo     = (F0 * dfg.x + dfg.y) * energyComp
kD             = max(1.0 - specAlbedo, 0.0) * (1.0 - metallic)
diffuseIbl     = kD * baseColor * max(evaluateIrradianceSH(N), 0.0) / kPi
smoothness     = 1.0 - roughness
dominantDir    = normalize(lerp(N, reflect(-V, N), smoothness * (sqrt(smoothness) + roughness)))
prefiltered    = environmentSampler.SampleLevel(dominantDir, roughness * 8.0).rgb
specularIbl    = prefiltered * specAlbedo
```

In Forward `pbr_ibl*`, sample `dfg` and evaluate `energyComp`, `kD`, and
`diffuseIbl` **before** the `if (!kOmitEnvironmentSpecular)` specialization
branch so [ADR 0199](0199-isolated-environment-specular-diagnostic.md) specular
isolation remains strictly additive without shifting direct or diffuse terms.
`ATLANTIS_PLANAR_REFLECTION` continues to override `prefiltered` after the
cubemap sample.

### D4. Screen-AO specular occlusion (amends ADR 0211 Decision 4 and ADR 0226 Decision 3)

Add a shared pure-value helper in `shaders/common/pbr_surface.slang` applying
Lagarde & de Rousiers (2014) specular occlusion on the exact same AO-eligible
receivers (`ATLANTIS_SCREEN_AO` in Forward `pbr_ibl*`; `PROBE_SCREEN_AO` with
`payload.a == 2.0` in Deferred `resolve.slang`):

```text
aoVis          = lerp(1.0, visibility, ATLANTIS_SCREEN_AO_STRENGTH)
diffuseVis     = min(materialVisibility, aoVis)
specAo         = clamp(pow(NdotV + aoVis, exp2(-16.0 * roughness - 1.0)) - 1.0 + aoVis, 0.0, 1.0)
specularVis    = min(materialVisibility, specAo)
indirect       = diffuseVis * diffuseIbl + specularVis * specularIbl
```

Ineligible draws (`payload.a == 4.0`, non-AO variants, Mask/Blend) preserve
`materialVisibility * (diffuseIbl + specularIbl)`.

### D5. Deferred SSGI compose DFG binding (amends ADR 0229)

Bind `dfgLutSampler` at binding `7` on `deferred/ssgi_compose` (sampler count
`6 → 7`) and binding `8` on `deferred/ssgi_compose_ao` (sampler count `7 → 8`),
updating `shaders/CMakeLists.txt`, `src/renderer/src/deferred_frame.cpp`, and
`src/renderer/src/renderer.cpp`. When `environmentLighting != nullptr`, bind
`environmentLighting->dfgLut` and `environmentLighting->dfgSampler`. When
`environmentLighting == nullptr`, every standard opaque receiver has
`materialClass == 1.0` and returns before reading `dfgLutSampler`; bind
`*opaqueProbe->records[0]` with `recordSampler` (already in `ShaderRead`) to
satisfy descriptor validity with zero dummy allocations. Both `resolve.slang`
and `ssgi_compose.slang` thus compute identical `kD` from the same GPU DFG LUT.

## Consequences

### Positive

- White-furnace reflectance equals `1.000` across all roughnesses, metallic
  values, and angles on IBL-lit standard materials (eliminating 19%–64% loss).
- Direct lighting, DFG baking, Forward IBL, Deferred Resolve, and Deferred SSGI
  share one exact microfacet model with zero new GPU allocations or shader
  permutations.
- Schema bump `1 → 2` makes stale v1 `.aenv` artifacts a fail-fast load error
  rather than silent visual corruption.

### Negative / Trade-offs

- All existing `.aenv` artifacts (repository and external) must be re-cooked to
  schema v2; legacy v1 artifacts are rejected.
- All standard PBR/IBL and showcase image regression goldens change visibly
  (especially rough metals and grazing angles) and require human re-review.
- Direct-only shaders without an environment (`pbr_direct_lit*`,
  `deferred_resolve_{0,2}`) use single-scatter correlated Smith-GGX
  (`energyComp = 1.0`), so rough metals without an environment are dimmer than
  with a zero-radiance environment until a future standalone DFG LUT exists.
- Specialized `pbr_clearcoat_ibl*`, `pbr_sheen_ibl*`, and
  `pbr_anisotropic_ibl*` inherit the v2 correlated DFG LUT while retaining
  their existing lobe formulas until separately updated.

## Alternatives Considered

- **Single-scatter without Turquin multi-scattering.** Rejected: preserves
  42%–64% energy loss on rough conductors (`r = 0.75–0.95`) while saving only
  one `rcp` + `fma` per fragment and yielding nearly identical dielectric error
  (`0.0014` difference across 5 Bistro views).
- **Analytic `E_ss` approximation inside `ssgi_compose.slang` instead of D5.**
  Rejected: introduces approximation drift between Resolve diffuse fallback and
  SSGI recomposition when the exact `dfgLut` texture is already resident in
  `Renderer::drawFrame()`.
- **Analytic `E_ss` approximation in `pbr_direct_lit*` for multi-scatter.**
  Rejected for this slice: adds a second non-LUT mathematical approximation to
  maintain and validate; keeping `energyComp = 1.0` on no-environment paths is
  simpler and explicitly clean.
- **Accepting both `.aenv` v1 and v2 in the decoder.** Rejected: v1 embeds an
  incompatible Schlick DFG LUT that violates the white-furnace contract when
  paired with D3 multi-scatter compensation.
