# ADR 0218 — Deferred opaque records and Forward continuation

- **Status:** Proposed
- **Date:** 2026-12-08
- **Deciders:** Atlantis maintainers
- **Acceptance:** Pending
- **Related Spec:** [Spec 0175](../specs/0175-optional-deferred-rendering.md)
- **Related decisions:** [ADR 0122](0122-clustered-light-association.md), [ADR 0212](0212-sampleable-offscreen-color-graph-binding.md), [ADR 0214](0214-forward-diffuse-indirect-composition.md), [ADR 0219](0219-deferred-render-path-admission.md)

## Context

Current Forward sends material inputs and shadow/lighting bindings to the original mesh shader. The surface fragment writes HDR alongside D32; the optional AO depth subset cannot stand in for final opaque ownership. SSGI already records exactly three cleared RGBA16F draw attachments plus writable D32, but its RHI method and graph guard name diffuse GI. Graph compilation permits one producer per logical resource. The existing post-effect transparency route uses a fresh HDR target with read-only scene depth. These are the constraints for the smallest useful deferred variant.

## Decision

1. **One opaque ownership pass.** Retain the current draw order, material vertex input, depth comparison and alpha discard. All covered opaque/masked fragments write the records, including fallback fragments. The MRT outputs carry their winner with D32, even at equal depth in mixed material scenes. A nearer passthrough replaces every older record. Blend is absent here. No AO prepass or second material raster supplies ownership.

   | Record | Initial format | Contents |
   | --- | --- | --- |
   | Surface | RGBA16F | linear base RGB; material visibility/occlusion in A |
   | Shading | RGBA16F | octahedral world shading normal in RG; perceptual roughness in B; metallic in A |
   | Payload | RGBA16F | emissive RGB for a deferred surface, or ordinary scene-linear shaded RGB for a passthrough; class in A |
   | Visibility | sampleable D32_SFLOAT | current main depth, typed as depth through RHI |

   Use exact class tags in half precision: 0 uncovered, 1 standard direct, 2 standard environment-lit, 3 Forward passthrough. For passthrough, write neutral placeholders to the first two records and the existing shading result to Payload, including fog exactly once. For deferred, resolve position from D32 and current inverse view-projection at the pixel center; use the same normal orientation, camera parameters and material expressions. Use point reads to avoid mixing classes and surfaces. Share material and BRDF source for equivalent expressions and relative order; evaluate material textures at original derivatives during mesh raster. Verify half conversion and depth reconstruction at light-range and shadow boundaries.

2. **Lighting and final HDR.** Reuse directional and selected-point shadow producer passes, atlases and bias/filter conventions. Resolve uses their visibility, the existing per-camera CPU cluster mask and point indices, existing direct BRDF and material emission, plus existing SH/DFG/prefiltered environment terms where selected. For the background class, evaluate the existing sky/clear semantics without applying surface lighting. The resolve uses at most eight combined sampled bindings (three records, depth, two shadow maps, environment and DFG); material pipelines retain their own layout. Preserve existing linear HDR and exposure placement. Later indirect effects must keep emissive, direct, specular and diffuse terms distinguishable where their current contracts require it.

3. **Transparency and post.** With Blend, the resolve writes one HDR target; a subsequent pass copies that ungraded HDR into a new target and draws the existing sorted Blend list in the same pass with depth attached read-only. This follows the established continuation shape and avoids a second writer, attachment feedback and simultaneous shader/attachment use of main depth. Skip the continuation allocation and copy for views with no Blend. Output consumes the resulting HDR through the common Bloom and output path. Reflective donor views remain Forward when planar coexistence is later admitted. Screen effects outside v1 use the admission rule in ADR 0219.

4. **Bounded graph/RHI extension.** Share the current three-color, writable-depth dynamic-rendering machinery through a semantic-neutral ordered HDR attachment contract. Keep the SSGI entry and behavior compatible. Validate dimensions, formats, samples, distinct image bindings, unique producers and exact pass/pipeline attachment order. Introduce no extra Vulkan feature requirement, render-pass API fork, storage binding, general graph aliasing or Renderer submission. Future compact Android formats or new in-place attachment continuations require a reviewed extension and proof of benefit.

## Consequences

- The geometry pass is the only place that samples material textures, resolves coverage and establishes the visible surface. Supported lighting runs per visible pixel. Passthrough keeps the original opaque material expression and preserves depth ownership without an opaque redraw.
- Three additional records cost 24 bytes/pixel. A Blend continuation adds 8 bytes/pixel. Estimated extra payload is 47.46/63.28 MiB at 1080p without/with Blend, 21.09/28.13 MiB at 720p, and 189.84/253.13 MiB at 4K. Figures exclude allocation padding, resize overlap and the measured delta for sampleable depth. Minimum uncompressed record traffic at 1080p is about 99.53 MB/frame for one write plus one read; the transparent HDR copy adds about 33.18 MB/frame. This is a traffic estimate, not a GPU timer or a compression guarantee.
- A cold capture uses the same record definitions and render graph. Legacy Forward needs no allocations or new shader bindings.

## Alternatives considered

- A partition that resolves deferred opaque followed by separate Forward opaque is simpler to encode, but can change equal-depth ownership and demand a second coverage pass for effects. A tagged passthrough preserves ordering and interpolants in one opaque pass.
- Fusing lighting and Blend requires reading and attaching the same depth simultaneously or a depth copy. The initial implementation would reuse the existing separate continuation and measure its cost. A graph-owned load/continuation or tile-local optimization becomes interesting only if the copy controls the result.
- A packed or mixed-format record reduces traffic. It needs a format/attachment extension and quantization decisions beyond the current bounded HDR MRT contract. Review it with Android enablement or if Windows measurements justify it.
