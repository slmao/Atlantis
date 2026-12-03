# ADR-0208 — A Clipped RenderGraph View for One Planar Glass Receiver

- **Status:** Accepted
- **Date:** 2026-12-03
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer joint approval following [PR #494](https://github.com/slmao/Atlantis/pull/494), merged as `95296d74` on 2026-12-03.
- **Related Spec:** [Spec 0165](../specs/0165-single-pane-planar-reflection.md)

## Context

The rightmost Bistro terrace glass combines transmitted interior content with current IBL. Reflected rays hit a nearby facade well outside the main view. They also hit the awning in front of the facade. The camera moves relative to both. The imported material batch includes several orientations and cannot itself identify the reflector plane.

## Decision

Use one persisted per-scene Renderable selection. Eligibility requires a single planar Blend PBR receiver. Derive its plane after world transforms, preserving the matrix/normal rules used for ordinary rendering. Runtime resolves the mark and hands Renderer value-only camera, plane and draw data. The Editor client boundary is unchanged and the mark uses the shared authoring schema.

Renderer schedules an optional offscreen HDR/depth pass through RenderGraph. Reflect the current camera across the plane, correct reflected winding, and clip geometry on the nonreflecting side with an oblique projection. Preserve normal depth testing for reflected opaque and Mask objects. Do not feed the receiver or other Blend draws into the producer. Build that draw list from the uncropped scene, keeping offscreen candidates that the primary camera already culled. Clip and cull it against the reflected frustum and the marked pane's conservative projected aperture. Bound resources by the approved extent and allocate only for an effective visible receiver.

RenderGraph declares the producer-to-receiver sampled dependency before the ordinary Blend draw. Use projectively mapped HDR samples for the receiver's environment specular slot and keep valid color, BRDF, opacity and fallback semantics in the ordinary path. Avoid double counting the old environment specular. Invalid projection or sample falls back to IBL without affecting other draws. Each viewport or isolated capture uses its own camera, target and bindings. Renderer stays within the existing RHI/RenderGraph boundary and no new command submission path is introduced.

## Consequences

- Reflects offscreen geometry and nearer occluders using the current camera without changing glass opacity.
- Adds a bounded second draw stream. Opaque/Mask geometry submission and HDR/depth memory are the main costs. Appending further supported receiver families or multiple panes would need separate review.
- One coplanar Renderable is the authoring unit. The Bistro aperture requires a geometry-preserving split because the imported subset spans more than one plane.

## Alternatives considered

- **Fixed pane texture.** Reuses the material system, but shifts with the surface rather than the reflected scene as the viewer moves. The earlier experiment did not improve the locked image.
- **SSR.** Reuses main-view color and depth, but four measured facade hits project outside both camera images.
- **Local cubemap with parallax correction.** Useful for rough broader highlights, but a single origin and proxy cannot reproduce the measured near awning and the farther facade with correct visibility across this plane. Scene change tracking and cubemap updates would broaden the first feature.
- **Ray tracing.** Can handle broader materials and geometry at the cost of a new acceleration-structure and feature baseline. The single planar case has a bounded raster solution.
