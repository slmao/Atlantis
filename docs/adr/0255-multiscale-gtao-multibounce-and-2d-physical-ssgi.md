# ADR 0255 — Multi-Scale Horizon GTAO, Multi-Bounce Diffuse AO, and 2D Screen-Space Physical SSGI

- **Status:** Accepted
- **Date:** 2026-12-19
- **Deciders:** Atlantis maintainer (joint human review, 2026-12-19)
- **Acceptance:** Accepted jointly with [Spec 0214](../specs/0214-multiscale-gtao-multibounce-and-physical-ssgi.md) and [Plan 0214](../plans/0214-multiscale-gtao-multibounce-and-physical-ssgi.md) ([PR #600](https://github.com/slmao/Atlantis/pull/600) merged as `c927a943`, 2026-12-19)
- **Related Spec:** [Spec 0214](../specs/0214-multiscale-gtao-multibounce-and-physical-ssgi.md)

## Context

Atlantis's Screen-Space Ambient Occlusion
([ADR 0211](0211-camera-owned-forward-screen-space-ao.md),
[ADR 0226](0226-deferred-ambient-occlusion-depth-and-composition.md),
[ADR 0253](0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md) D4) and
Screen-Space Diffuse GI
([ADR 0214](0214-forward-diffuse-indirect-composition.md),
[ADR 0229](0229-deferred-ssgi-inputs-and-lifetime.md)) were designed around a
`0.35 m` contact-only AO radius, a `1.5 m` 12-step 3D SSGI trace with `0.12 m`
max thickness, a `0.50` SSGI confidence cap, and a `0.002 + 0.18 * lum`
composition clamp.

P5.23 attribution and 135 offline + 24 live multi-frame experiments on Bistro
Unity (`01`–`05`) and non-Bistro studio scenes established three constraints:

1. Contact-only `0.35 m` AO misses architectural occluders (`1–3 m`: awnings,
   street walls, furniture), leaving mean visibility at `0.91–0.93` and starving
   Spec 0212's Lagarde specular occlusion.
2. Extending black-body AO beyond `~3 m` (e.g., `5.5 m`) over-darkens bright
   interior ceilings and wide sunlit archways because AO assumes occluders emit
   zero bounce radiance.
3. Extending indirect reach from `2.5 m` to `16 m` requires radiance-aware
   screen-space ray marching that (a) steps uniformly in 2D screen space with
   perspective-correct `1/z` interpolation so nearby walls are not skipped,
   (b) continues past thin foreground occluders rather than terminating as sky
   miss, (c) counts backfaces and glossy/metallic solids as sky occlusion rather
   than transparent sky, and (d) uses an unbiased hemisphere-partition estimator
   without artificial `0.50` / `18%` clamps.

## Decision

Adopt a unified, zero-allocation shader upgrade across Forward and Deferred AO
and SSGI passes while preserving all existing RenderGraph ordering, image
formats, allocation budgets, descriptor binding layouts, and push constants.

### D1. Dual-Scale Tangent-Plane GTAO and 5×5 cross-bilateral resolve (amends ADR 0211 D2–D3)

In `shaders/ambient_occlusion/ambient_occlusion.slang`:

1. Keep the half-resolution nearest-depth representative pixel selection
   (`2×2` footprint) and `RGBA8Unorm` encoding (`R` = visibility, `G/B` =
   octahedral geometric view-space normal, `A` = representative pixel index).
2. Replace the fixed 3-tap linear horizon loop (`radius = 0.35 m`) with
   physically-based Ground-Truth Ambient Occlusion (Jimenez et al. 2016) over
   `kSlices = 4` azimuth slices rotated by static spatial Interleaved Gradient
   Noise (`ign(halfPixel)` — zero temporal RNG rotation so cold captures stay
   deterministic) at two scales:
   - Contact scale: `R_near = 0.55 m`, `4` quadratic steps/side, `maxScreenPx = 64`.
   - Architectural scale: `R_far = 2.5 m`, `6` quadratic steps/side, `maxScreenPx = 220`.
   - Combined scalar visibility: `vis = min(visNear, visFar)`.
3. Reference horizon attenuation to the exact per-slice tangent-plane cosine
   (`cosTanPos = -sin(gamma)`, `cosTanNeg = +sin(gamma)`):
   - Smoothly attenuate elevation above `cosTan` over `[0.45 * R, 1.0 * R]` with
     foreground depth-jump damping `1 - 0.55 * saturate((delta.z - 0.35*R) / (0.65*R))`
     and thin-occluder horizon relaxation (`0.08` when `dist >= R`, `0.05` on
     lower samples).
   - Clamp horizon angles to `[gamma - pi/2, gamma + pi/2]` and integrate
     analytically via `projLen * 0.25 * ([-cos(2*h1 - gamma) + cos(gamma) + 2*h1*sin(gamma)] + [-cos(2*h2 - gamma) + cos(gamma) + 2*h2*sin(gamma)])`.
   - Guaranteed identity: an unoccluded flat plane or convex sphere integrates
     to `1.000` at all view angles `[0°, 89°]`.
4. Upgrade `ATLANTIS_AO_RESOLVE` from 3×3 to a 5×5 half-resolution bilateral
   filter (`y, x ∈ [-2, 2]`) weighted by plane offset (`tolerance = min(0.08, max(0.012, -center.z * 0.005))`),
   relative depth (`zDiff / 0.06`), normal agreement (`(dot - 0.65) / 0.35`), and
   spatial distance `1 / (1 + 0.25 * dot(offset, offset))`, writing scalar
   visibility to `R` (`float4(vis, 0, 0, 1)`).

### D2. Shared Jimenez Multi-Bounce Diffuse AO with Raw Specular AO (amends ADR 0211 D4, ADR 0226 D3, ADR 0253 D4)

Add a pure-value helper in `shaders/common/pbr_surface.slang`:

```text
evaluatePbrMultiBounceAo(vis, albedo):
  a =  2.0404 * albedo - 0.3324
  b = -4.7951 * albedo + 0.6417
  c =  2.7552 * albedo + 0.6903
  x = float3(vis)
  return clamp(max(x, ((x * a + b) * x + c) * x), 0.0, 1.0)
```

On all AO-eligible receivers (`ATLANTIS_SCREEN_AO` in Forward `pbr_ibl*`;
`PROBE_SCREEN_AO && payload.a == 2.0` in Deferred `resolve.slang` and
`ssgi_compose.slang`):

```text
aoVis       = lerp(1.0, visibility, ATLANTIS_SCREEN_AO_STRENGTH)
diffuseVis  = min(float3(materialVisibility), evaluatePbrMultiBounceAo(aoVis, baseColor))
specularVis = min(materialVisibility, evaluatePbrSpecularOcclusion(NdotV, aoVis, roughness))
indirect    = diffuseVis * diffuseIbl + specularVis * specularIbl
```

Specular occlusion retains raw `aoVis` because specular reflection occlusion is
single-bounce directional, whereas diffuse indirect lighting gains realistic
albedo-dependent inter-reflection on bright walls and ceilings without lightening
dark crevices.

### D3. 2D Screen-Space Perspective-Correct Physical SSGI Trace (amends ADR 0214 D2, ADR 0229 D1; supersedes Draft ADR 0236)

In `shaders/screen_space_diffuse_gi/ssgi_trace.slang`:

1. Keep the half-resolution `RGBA16F` output target (`960×540` at 1080p) and all
   existing sampler/push-constant bindings (`3` samplers Forward, `4` samplers +
   `camera` UBO Deferred).
2. On Deferred (`ATLANTIS_DEFERRED_SSGI`), decode the receiver normal from
   `sceneShading` (GBuffer octahedral world normal transformed by `(float3x3)camera.view`,
   gently nudged toward `V` when `dot(viewN, V) < 0.05` to avoid grazing
   self-intersection). On Forward, retain depth-reconstructed `normalAt()`.
3. Trace `kRays = 4` IGN-stratified cosine-weighted hemisphere rays
   (`sin^2(theta) ∈ [0.06, 0.94]`, static spatial IGN — zero temporal RNG
   rotation).
4. Project each ray segment `(P0, P1)` (`maxDist = 16.0 m`, clipped to near
   plane `z = -0.08`, viewport `[0.001, 0.999]^2`, and `0.55` max screen span)
   into 2D screen space and march `kSteps = 20` power-spaced (`s = u^1.6`) steps
   interpolating `uv` and `1/z` linearly (exact perspective-correct ray depth
   `rayZ = 1 / lerp(invZ0, invZEnd, s)`):
   - Adaptive thickness: `clamp(max(0.12, max(dzStep * 1.4, sceneZ * 0.055)), 0.12, 1.8)`.
   - Foreground pass-through: when `gap > thickness`, continue marching instead
     of terminating, clearing the foreground-behind flag upon returning to open
     air (`gap < 0`) or entering a deeper background layer (`sceneZ > prevSceneZ + thickness`).
   - Confirmed hit (`0 <= gap <= thickness && !prevBehind`): run 2-step binary
     refinement over `[prevS, s]`.
   - Distance confidence: `edgeConfidence(hitUv) * (1 - smoothstep(0.72 * maxDist, maxDist, hitDist))`.
   - Backface occlusion (`donorFacing <= 0.02`): return `float4(0, 0, 0, conf * 0.85)`
     (opaque backface blocks sky rather than leaking sky SH).
   - Valid front-facing hit: sample current-frame `sceneColor`, damp metallic
     mirror bounce by `1 - metallic * (1 - roughness) * 0.75` (Forward: `0.25`
     scale when `diffuseRecord.a < 0`) while retaining full `conf` occlusion,
     and apply an exposure-invariant luminance clamp (`max(luminance(SH)/pi * 5.0, 0.04)`
     in Deferred; `max(luminance(fallback) * 16.0, 0.25)` in Forward).
5. Encode the unbiased hemisphere partition directly in `traceResult`:
   `float4(pi * radSum / kRays, saturate(covSum / kRays))`, eliminating the
   legacy `sum.rgb / sum.a` singularity and `0.50` weight ceiling.

### D4. 5×5 Bilateral Reconstruction and Energy-Conserving Composition (amends ADR 0214 D2, ADR 0229 D2)

In `shaders/screen_space_diffuse_gi/ssgi_compose.slang`:

1. Gather `traceResult` over a 5×5 half-resolution neighborhood (`dx, dy ∈ [-2, 2]`)
   weighted by Gaussian spatial falloff `exp(-0.22 * (dx^2 + dy^2))`, tangent-plane
   offset (`planeTol = max(0.02, 0.008 * depth)`), relative depth (`<= 0.08`),
   and normal agreement (`nDot >= 0.72`, using decoded GBuffer normals on Deferred
   and depth-reconstructed normals on Forward).
2. Normalize linearly (`hitIrradiance = sum.rgb / total`, `hitCoverage = saturate(sum.a / total)`).
3. Replace the legacy `min(0.5, sum.a/total)` and `0.002 + min(0.065, lum * 0.18)`
   clamp with the energy-conserving hemisphere partition:
   - Deferred IBL (`materialClass == 2.0 || 4.0`):
     `diffuseInBase = diffuseVisInBase * albedoBrdf * shIrrad` (exact match to D2),
     `diffuseNew = albedoBrdf * (matVis * hitIrradiance + diffuseVisInBase * (1 - hitCoverage) * shIrrad)`,
     `output = max(base.rgb + (diffuseNew - diffuseInBase) * transmittance, 0.0)`.
   - Deferred direct-only (`materialClass == 1.0`): add `hitIrradiance * surface.rgb * (1 - metallic) / pi * transmittance` (unchanged semantics).
   - Forward: `output = max(base.rgb + hitIrradiance * response.rgb - hitCoverage * fallback.rgb, 0.0)`.

## Consequences

### Positive

- Cuts 5-view live converged Bistro RGB8 MAE by `−2.765` (`22.521 → 19.756`,
  all 5 views improved) and 3-view linear HDR error by `−27.1%` matched /
  `−42.2%` shadowed (`−44%..−57%` on foliage, streets, overhangs, awnings;
  `−34%..−42%` on interior dark regions).
- Zero new GPU image/buffer allocations (`0 B`), zero new RenderGraph passes,
  zero C++ descriptor or scene-schema changes, and `0.00 MAE` impact when AO/SSGI
  are off (161 existing image regression goldens unaffected).
- Open-sky flat/convex geometry and studio showcase scenes remain neutral with
  zero dark foreground halos, zero bad HDR pixels, and clean Fatal VVL.

### Negative / Trade-offs

- Active 1080p Deferred AO + SSGI GPU time increases from `1.33 ms` to `3.02 ms`
  (`+1.69 ms`) on RX 7900 XT (`ao_evaluate + ao_resolve`: `+0.78 ms`,
  `ssgi_trace + ssgi_compose`: `+0.91 ms`). Both effects remain opt-in per camera.
- Single-bounce current-frame SSGI cannot bounce light from off-screen or
  behind-camera surfaces; surfaces facing directly toward the camera (such as
  `02/menu_shadow`) rely primarily on the `2.5 m` GTAO horizon for overhead
  occlusion until a future Hi-Z or multi-bounce history Spec is considered.
- Static IGN jitter adds `+0.047 RGB8` frame-to-frame TAA subpixel variance
  (`0.292 → 0.340` on `02 f57→f58`), indistinguishable at normal viewing.

## Alternatives Considered

- **Bounded continuation from 1.5 m to 6 m ([Draft ADR 0236](0236-deferred-ssgi-trace-reach.md)).**
  Rejected: retaining the 0.50 confidence cap, 18% correction clamp, and
  ineligible-donor sky-miss behavior cannot eliminate `+40%..+71%` excess diffuse
  SH in shadowed canyons, foliage, or interiors.
- **6 rays × 24 steps (`3.86 ms`) or Bent-Normal SH packing (`3.88 ms`).**
  Rejected for v1: `+0.84–0.86 ms` extra GPU cost yielded no 5-view live MAE
  improvement over 4 rays × 20 steps (`19.80` / `19.81` vs `19.76`), and packing
  bent normals into `ao_half_visibility.gb` weakened bilateral normal-edge
  rejection.
- **Separate Hi-Z depth pyramid or temporal GI history buffer.** Deferred: adds
  new RenderGraph passes, VRAM allocations, reprojection, and reset contracts
  that are unnecessary to capture the primary `−2.76 RGB8 / −42% shadow HDR` win.
