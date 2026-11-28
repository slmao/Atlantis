# Spec 0152 — Glass Material Diagnostics V1

- **Status:** Approved
- **Approval:** [Maintainer joint approval of 9b80a229](https://github.com/slmao/Atlantis/pull/467#issuecomment-7239230496) on 2026-11-28. The maintainer merged the design as `c366ac5a`.
- **Author:** Codex
- **Created:** 2026-11-28
- **Design baseline:** `296f51ac` on `main`, maintainer merge of [PR #466](https://github.com/slmao/Atlantis/pull/466)
- **Related Plan:** [Plan 0152](../plans/0152-glass-material-diagnostics.md)
- **Related ADR:** [ADR-0198](../adr/0198-shared-glass-opacity-diagnostic.md) (Accepted)

## Summary

Compare ordinary shading with the opacity contributed by a single verified
foreground glass slot at a saved viewpoint.

## Motivation and current behavior

A shop window can appear clear, dark or reflective while the object behind
it remains visible. The author needs to identify the bound pane and inspect
its contribution to blending at the same viewpoint as ordinary shading.

- PBR derives fragment Alpha from the sampled base-color texture Alpha times
  `baseColorFactor.a`. The default factor is 1. The texture's sRGB view
  decodes RGB only. Alpha is sampled as a linear scalar using the bound
  sampler, UVs and mip. The glTF importer binds an opaque white fallback
  when the texture is absent. A required texture that failed to resolve is
  an error.
- Opaque draws with blending disabled and writes depth. Mask uses the same
  product as a cutoff test. Fragments below the cutoff are discarded and
  retained fragments write depth with blending disabled. Blend uses the
  product as the source weight in straight-alpha RGB composition, with
  depth testing on and depth writes off. Its RGB result before later frame
  processing is `sourceRgb × Alpha + destinationRgb × (1 - Alpha)`.
  The regular renderer draws
  opaque/cutout geometry first, then Blend draw items farthest first by
  distance from the camera to the transformed bounds centre, with stable
  ties. [ADR-0090](../adr/0090-transparency-blend-state-draw-order-and-depth-write.md)
- The Bistro importer maps a positive supported glTF transmission factor
  `t` to Blend and multiplies the source factor Alpha by `1 - t`. The
  transmission texture is dropped. The resulting material carries a blend
  weight, with no physical transmission or refraction term in that mapping.
  [Spec 0046](0046-bistro-finale.md)
- [0138 Locate Material](0138-viewport-material-slot.md) establishes one
  nearest geometric binding and currently admits only opaque `PbrDirectLit`.
  [0147 bookmarks](0147-scene-view-bookmarks.md) pin camera and output extent.
  [0148](0148-material-lighting-diagnostics.md) and
  [0151](0151-normal-roughness-diagnostics.md) already pair ordinary
  offscreen shading with isolated numeric views of a resolved binding.

## Goals

Identify the glass binding separately from the objects seen through it.
Show the scalar that Blend uses at the chosen viewpoint and explain the
limits of that measurement.

## Requirements and proposed design

### R1 — Prove the foreground slot

Add a one-shot **Locate Glass** action at a settled bookmark in an editable
scene. The Editor maps a click in the matching presented viewport framing to a
physical output pixel, excluding letterbox bars. Wait for the corresponding
presentation and default viewport policy. Capture and pick use the same
camera basis and dimensions.

Use the existing 0147 viewport fit for that bookmark. Capture stays
unavailable while the camera or image rectangle is unconfirmed.

Reuse the bounded 0138 geometric traversal, its near/far interval and
ambiguity rule. Find the nearest geometric candidate across all Renderables
before testing its material. A distinct Renderable within the tie tolerance
is ambiguous even if it shares the material. Accept a unique foreground
`Renderable.materialAsset` slot with an exact realized entity, mesh and
material binding and cooked `PbrDirectLit` with `Blend` (including its
existing IBL and normal-map variants). Other material families, Opaque and
Mask are ineligible. Geometry in front blocks a deeper pane even when that
geometry appears cut out or transparent. A farther object visible through
the pane does not become the result. This is a geometric pick. For a target
itself to qualify for the pair, the isolated draw must also cover the
reviewed pixel at the saved framing.

Report the refusal and tell the user to adjust the viewpoint or click
another part of the pane on a miss, ambiguity, missing geometry, budget
exhaustion, unsupported front binding or stale observation. Do not select a
rear candidate. Recheck the observed pixel, exact slot, editable document and
settled Apply projection when capturing and when accepting the response.
Keep current selection and active drafts on refused or stale results. The
comparison panel shows the proved binding without requiring a selection
change. Preserve the existing Locate Material action.

### R2 — Compare normal shading and effective opacity

Show two equisized PNGs at the same bookmark and settled projection.

| View | Contents |
| --- | --- |
| **Normal shading** | Full scene through the existing offscreen path, including visible objects behind glass, normal transparency ordering, lighting, reflections available to the material, exposure, fog and Bloom. |
| **Blend Alpha** | Target Renderable only. Reuse the bound base-color sampling and ordinary transform/cull/clip state. The nearest covered fragment of that Renderable wins using private depth. Encode `clamp(sampled Alpha × baseColorFactor.a, 0, 1)` as equal linear RGB bytes in `RGBA8 UNORM`, with no color transfer, lighting or post processing. Covered pixels have PNG Alpha 255 even when the value is zero. Uncovered pixels are transparent black and shown over a neutral checker. |

Label the scalar `0–1` as the source weight for the ordinary Blend pass.
Display the resolved node and slot, mesh and material GUIDs, bound base-color
texture GUID, mode, and factor Alpha. This identifies where low or high
source weight lets the background contribute more or less in ordinary
compositing. It cannot attribute reflection strength, refraction, or
overlap-order artifacts. Several panes can change the normal image without
changing the diagnosed slot's values. Glass-like source names are never
eligibility evidence.

### R3 — Keep the operation read-only and shared

Use an additive shared RuntimeControl capability and two closed calls
documented in ADR-0198. Use the existing capture extent and admission bounds,
capture-owned RenderGraph resources, GPU completion and safe file
publication. The explicit operation may write the two requested PNGs. It
never writes scene or material source, changes the active scene camera or
main viewport render policy, creates a draft or history item, or triggers
Apply. An ordinary second client sees the usual output. The diagnostic runs
only on demand. Keep existing methods and closed request/reply shapes and
report unsupported on old hosts.

## Alternatives and trade-offs

The shared alternatives are recorded in [ADR-0198](../adr/0198-shared-glass-opacity-diagnostic.md).
The geometric rule can require another sightline for cutout blockers or
coincident panes. This keeps the target identity independently checkable.

## Acceptance

[Plan 0152](../plans/0152-glass-material-diagnostics.md) defines the numeric
fixture, foreground/backdrop refusal cases, Bistro storefront evidence,
return-to-bookmark check, client isolation and applicable gates.

## Non-goals

No new glass or transparency rendering behavior. No translucent material
editing, Mask diagnostic, layer picker, transmission or reflection
decomposition, optical refraction, order-independent transparency, or new
RGBA import behavior.

## Architectural Impact

[ADR-0198](../adr/0198-shared-glass-opacity-diagnostic.md) records the shared
foreground proof, pair capture contract and isolated GPU work. It extends
the shared surface without changing production transparency, scene formats
or module dependencies.
