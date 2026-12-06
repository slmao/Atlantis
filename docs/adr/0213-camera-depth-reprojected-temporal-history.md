# ADR 0213 — Depth-reprojected history for camera TAA

- **Status:** Proposed
- **Date:** 2026-12-06
- **Deciders:** Atlantis maintainers
- **Acceptance:** Pending
- **Related Spec:** [Spec 0170](../specs/0170-camera-temporal-antialiasing.md)

## Context

The forward renderer already writes D32 and scene-linear HDR. The ordinary
main-view D32 texture is attachment-only. The AO pass uses a distinct
sampleable depth-only ShadowMap written before forward shading. Its depth
excludes masked geometry and it can be absent when AO is Off or falls back.
Runtime has the current camera matrices. No renderer context retains prior
matrices, object motion vectors or a previous frame. An independent capture
owns separate targets. The editor is an ordinary camera authoring client.

## Decision

1. **Ownership.** Camera stores the authored request. Runtime owns one history
   per enabled rendering context, keyed by scene identity/generation, active
   camera identity, draw context, extent and continuous camera source. The
   renderer consumes the optional input. The context owns ping-pong images,
   the previous unjittered view/projection, a jitter index and a validity bit.
   Use existing frame retirement. Advance only after a frame was successfully
   submitted. Validate resources before using jitter. Capture never borrows the
   viewport history. On switching or a non-camera scene change, reset rather
   than reprojecting moving geometry. While On compare stable draw identity,
   transforms, material bindings and relevant light/environment values against
   the prior frame. Keep authoring generations and progressive resource changes
   explicit reset inputs. Off skips that work.
2. **Depth and stable lookup.** Make main D32 optionally sampleable only on the
   enabled path. Give RenderGraph an explicit typed depth ShaderRead transition
   and loaded read-only depth attachment for later blended drawing. Use one
   producer per resource and retain existing graph validation and barriers.
   The Vulkan backend must check sampled support. No extra depth geometry pass
   or Motion Vectors buffer is needed for the supported camera motion. Select an
   unjittered cold seed, then use mean-centered Halton (2,3), eight phases
   within ±0.5 px. Use exact current jittered inverse VP to reconstruct from
   depth and project to the previous **unjittered** output grid. Confirm signs,
   UV origins, projection conventions and depth agreement with fixtures. Keep
   directional and point fitting stable. AO depth/resolution uses its real
   jittered projection, including the off-center terms. Keep the secondary
   planar view stable and map the receiver from the current raster grid.
3. **Resolve.** Use two RGBA16Float HDR images. Pack previous log view depth
   in alpha, with a reserved invalid value for sky. Sample alpha with point
   lookup and RGB bilinearly. Reject non-finite/out-of-frustum and relative
   depth mismatch before applying the clamped color. Start with a relative
   depth tolerance of 2% plus depth-storage tolerance, a 3×3 YCoCg neighborhood
   clamp, and history weight at most 0.9, reduced by motion and luma difference.
   Sky and a cold or rejected sample use current color. Tune constants on the
   two locked rigs within Spec 0170 thresholds. No exposure-scaled history is
   required for Atlantis's scene-linear HDR.
4. **Composition.** The enabled main view records opaque and masked color and
   depth, then resolves TAA. With blended draws, a graph pass copies resolved
   RGB to a separate HDR composition attachment and draws the existing sorted
   blend list using loaded current depth without depth writes. Without blends,
   later passes read resolved RGB directly. Bloom, shadow grading and output
   transformation keep their existing sequence after the composed HDR. History
   alpha is private. Editor overlays remain outside this chain. The disabled
   path uses the legacy draw path and allocations.

## Consequences

- There is no motion-map allocation or extra depth rasterization. Static
  opaque detail benefits from history. Jitter remains subpixel in the parts
  drawn without accumulation. Animated geometry otherwise requires the
  conservative frame reset and stays outside the supported motion scope.
- At 1920×1080 two RGBA16Float histories require 31.64 MiB of payload. The
  optional blend composition image adds 15.82 MiB. D32 replaces the ordinary
  main depth at the same extent. Backend requirements, overlap and resize may
  raise peak allocation and need actual measurement.
- RHI depth sampling and RenderGraph read-only attachment behavior are narrow,
  explicit additions. The opaque split introduces a full-screen pass when
  blends are present. Validation must cover AO, reflections and local shadows.

## Alternatives Considered

- **Copy AO depth or add another prepass.** AO does not own the required
  coverage and the extra geometry has a measured cost on the terrace.
- **Generate a motion attachment.** Necessary for wider moving geometry support,
  with extra memory and new per-object lifetime rules. Matrix reprojection
  directly supports the selected motion scope.
- **Accumulate full color after transparency.** Depth cannot reproject blended
  color reliably. An added blend mask or multiple material targets would
  increase the first-version surface. Keep transparency out of history.
