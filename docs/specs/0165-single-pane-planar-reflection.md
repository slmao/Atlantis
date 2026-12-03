# Spec 0165 — Planar Reflection for One Glass Pane

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-03
- **Design baseline:** main at f187d98c
- **Approval:** Maintainer approved Spec 0165 and Plan 0165 together and authorized implementation on 2026-12-03 after merging [PR #494](https://github.com/slmao/Atlantis/pull/494) as `95296d74`.
- **Related Plan:** [Plan 0165](../plans/0165-single-pane-planar-reflection.md)
- **Related ADR:** [ADR-0208](../adr/0208-single-pane-planar-reflection.md) (Accepted)

## Summary

Give one authored glass pane a view-dependent reflection of the surrounding scene. The Bistro terrace is the first fixture. Its rightmost storefront pane needs the barred arch and masonry across the street while the curtains and furniture behind the glass remain readable.

## Existing behavior

The [Bistro investigation](../images/0165/README.md) matches the rightmost pane to the official FBX and the imported mesh. In current Atlantis, its Blend material sees the back of the window through ordinary compositing and receives specular from a global environment cubemap. The opposite facade exists in the scene. Rays reflected at the pane hit that facade outside the main camera's image at both tested positions. An earlier texture baked from the locked mirrored view did not improve the delivered image and was removed. Its projected detail was fixed on the receiver surface.

## Goals

- Show recognizable offscreen architecture with view-correct relative motion and foreground occlusion.
- Preserve the glass's existing Blend opacity, material detail and visible interior.
- Keep authoring, validation and GPU work bounded to one optional pane per scene.

## Non-goals

Multiple mirrors, curved receivers, recursion, reflections of other Blend surfaces, physical refraction, general reflection probes, SSR, and ray tracing are outside this proposal.

## Requirements

- **R1 — Authoring and compatibility.** Mark one single-plane Blend PBR Renderable explicitly. In the Bistro fixture split only the selected physical pane from the imported material batch, preserving its triangles, transform, material and visual output. Persist the mark through Save, reopen and Apply. Reject ambiguous or ineligible selections atomically. Legacy scenes and Off use their existing rendering behavior without reflection allocations, passes or descriptor writes. Temporary ineffectiveness or allocation failure falls back to ordinary shading.
- **R2 — Reflection and composition.** Reflect the opposite stone facade, barred arch and surrounding opaque details even outside the main camera image. Include nearer blockers such as the awning and window frame when they intersect reflected visibility. The reflected view changes with the current viewport or capture camera. Its contribution stays within the eligible pane and respects ordinary foreground depth. Use the existing glass Blend opacity and world-space diffuse, emissive and lighting. Apply scene tone mapping, exposure and postprocessing once.
- **R3 — Cost and portability.** Use one reflected raster view only when a valid marked pane is visible from its front side. Propose a maximum target of 960 × 531 at a 1920 × 1061 main extent, with aperture-scoped rendering and no temporal accumulation. At RGBA16F plus D32 the logical attachment payload is 6,117,120 bytes (5.83 MiB), or 11.67 MiB with two independent targets for viewport and capture. Actual allocations and driver overhead depend on the backend. The potential CPU/GPU cost is roughly one additional extraction/frustum test and opaque/Mask draw stream restricted to the reflected frustum and aperture, plus one sample in the receiving material. The target's lower pixel count reduces fill, while draw and vertex work can still dominate. Measure both before finalizing a feature budget. Propose +2.0 ms p95 GPU on the RX 7900 XT for the enabled fixture as a review target. Vulkan is the only backend. Verify Windows first and build and exercise Android on a compatible Vulkan device before claiming Android support.

## Proposed design

Use a reflected camera with the pane as a clip plane, a bounded HDR color and depth target, and projective sampling from the marked receiver. Main-view IBL remains the fallback. For valid samples, the planar result replaces only environment specular through the existing Fresnel/BRDF and blend path. Reuse opaque and Mask drawing, with culling from the reflected aperture and ordinary occlusion and shadow inputs where they are valid for that view. Preserve existing depth and blending order for the pane.

## Architectural impact

[ADR-0208](../adr/0208-single-pane-planar-reflection.md) proposes scene ownership of the mark, Runtime extraction, a Renderer-owned RenderGraph producer and receiver binding, and resource isolation between viewport and capture. It retains current module and threading boundaries. The scene schema, material binding and production frame graph change.

## Alternatives considered

See [ADR-0208](../adr/0208-single-pane-planar-reflection.md). The observed offscreen facade rules out a screen-space-only solution. The observed parallax and nearer blockers favor a reflected view over a baked overlay or a single locally captured cubemap.

## Verification

[Plan 0165](../plans/0165-single-pane-planar-reflection.md) covers controlled camera and object motion, foreground and clip-plane occlusion, Blend preservation, PC/Android validation, both daytime views, GPU and memory measurements, and the stock performance gate.

## Open review decisions

Approve the single-pane scope and measured-budget target together. If a correct reflection exposes the delivered awning silhouette as the dominant mismatch, review any change to the awning as a separate scene adjustment using both daytime cameras.
