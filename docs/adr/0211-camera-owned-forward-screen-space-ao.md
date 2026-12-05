# ADR 0211 — Camera-owned AO in the forward RenderGraph

- **Status:** Proposed
- **Date:** 2026-12-05
- **Deciders:** Atlantis maintainers
- **Acceptance:** Pending
- **Related Spec:** [Spec 0168](../specs/0168-screen-space-ambient-occlusion.md)

## Context

Forward PBR already calculates direct and IBL lighting separately in
`pbr_ibl` and `pbr_ibl_normal_map`. The normal material pass owns a depth
attachment for depth tests. Sampling an image while it is the writable
attachment in that pass would require a different resource contract. The
existing depth-only `ShadowMap` resource supports both D32 depth attachment
and shader reads. A camera-space visibility signal needs geometric depth and
a stable normal estimate, and belongs to the same view that consumes it.

## Decision

The active camera owns the authored Off/On setting. Each consuming render
context owns its AO targets at its actual extent. Only eligible AO-enabled
main views with opaque PBR diffuse IBL add this branch:

1. **Camera opaque depth.** Rasterize the main view's opaque scene geometry using the
   forward camera view/projection, transforms, geometry and matching
   front-face/cull/depth rules. Use a position-only depth pipeline with the
   existing depth-only RenderGraph binding and a distinct sampleable D32
   `ShadowMap` bound with point sampling and no comparison. Retain the main
   material pass's existing depth behavior. Walk the same opaque draw stream
   for both passes. Sky, editor overlays, masked and blended surfaces are outside AO coverage.
2. **Half-resolution horizon AO.** Reconstruct view-space positions from
   Vulkan depth and the exact inverse draw projection. At each half-size
   pixel use the closest valid full-size sample of its 2×2 footprint. Build
   the normal from the lower-depth-slope neighbor on each axis and orient it
   toward the camera. Evaluate four screen axes in both directions at three
   distances each, with fixed pixel-pattern rotation and distance falloff.
   Use an initial world radius of 0.35 m with self-bias away from the tangent
   plane, and an initial fixed strength of 0.70. Reject invalid depth and
   out-of-viewport taps. A degenerate normal, clear depth or empty valid
   support yields neutral visibility. There is no jitter or frame history.
3. **Full-resolution cross-bilateral resolve.** Resolve a 3×3 neighborhood
   of half-size visibility using the same full-size depth-derived positions
   and normals. Weight by distance, relative depth and normal agreement.
   Reject taps across depth discontinuities. Return neutral visibility when
   support is empty. Use existing sampled linear RGBA8 targets and store
   visibility in the red channel. Other usages and formats stay as they are.
4. **Forward lighting.** Declare the resolved image as a graph shader-read
   dependency of the main opaque PBR draw. Bind it on an AO-enabled shader
   and pipeline variant. In that variant compute
   `min(materialAO, lerp(1, visibility, strength)) * diffuseIBL` and keep
   `materialAO * specularIBL`. Material AO defaults to one where absent. The
   legacy variant retains its prior arithmetic and bindings. Reflection
   captures and ineligible draws continue through their existing variants.

Graph dependencies record the attachment/read transitions and order. The
existing `ShadowMap` plumbing is used as sampled depth here with a distinct
image and pass, extending the depth-only resource's use beyond the shadow
example in [ADR-0072](0072-directional-shadow-map-resource-pass-and-pbr-integration.md). Windowed,
headless and independent camera captures assemble the same branch under
their existing ownership models. Allocation errors use the current Off
graph and submission retires any previously used targets normally.

## Consequences

### Positive

- The visibility signal reads camera depth and attenuates indirect diffuse
  before exposure and tone mapping. Direct, emissive, specular and planar
  reflection terms retain their existing lighting semantics.
- Uses existing sampleable target and depth bindings. Off requires no extra
  per-draw work, descriptors, passes or AO allocation.

### Negative / Trade-offs

- Depth prepass duplicates opaque raster work. At 1920×1080 the three images
  have 18,662,400 payload bytes (~17.80 MiB) per context before allocation
  granularity, overlap and retirement. Each eligible forward fragment adds a
  visibility read.
- Depth-derived normals omit shading normal detail. Thin legs, depth edges
  and off-screen occluders are reconstruction limits. A short radius and a
  bilateral reject reduce halos at the expense of some contact coverage.
- An enabled runtime must carry an additional PBR variant with its binding.
  Adding a single-channel R8 target would reduce nominal color storage, with
  a cost to the formats and pooling contracts. Measure current storage first.

## Alternatives Considered

- **Full normal prepass:** supports known geometric or shading normals on
  silhouettes at the cost of a full-resolution allocation and extra raster
  bandwidth. Start with reconstruction and use image criteria to judge it.
- **Deferred GBuffer:** could provide reusable depth, normals and material
  channels but changes the lighting architecture and the scope of this slice.
- **Post-tone-map or whole-frame darkening:** would also attenuate direct and
  specular light. The captured sunlit control and forward IBL split support
  applying AO inside indirect lighting instead.
- **Temporal denoising:** adds motion/depth history, invalidation on cuts
  and extra storage. A fixed sampling pattern and spatial resolve give
  same-frame reproducibility for the limited contact radius.
