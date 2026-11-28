# Spec 0153 — Metallic and Environment Reflection Diagnostics V1

- **Status:** Approved
- **Approval:** [Maintainer joint approval of a38a3a26](https://github.com/slmao/Atlantis/pull/469#issuecomment-7240001806) on 2026-11-28. The maintainer merged the design as `098623cf`.
- **Author:** Codex
- **Created:** 2026-11-28
- **Design baseline:** `70a3823d` on `main`, maintainer merge of [PR #468](https://github.com/slmao/Atlantis/pull/468)
- **Related Plan:** [Plan 0153](../plans/0153-metal-environment-diagnostics.md)
- **Related ADR:** [ADR-0199](../adr/0199-isolated-environment-specular-diagnostic.md) (Accepted)

## Summary and motivation

Show the effective metallic input of a proved opaque material slot and
compare ordinary shading with the same scene after suppressing only that
slot's environment specular contribution. Use a saved viewpoint to help an
author distinguish material input from the existing environment lighting.

## Existing behavior

- The `PbrDirectLit` material family selects DirectLit or IBL at realization.
  Both variants, with or without normal maps, clamp the realized
  `metallicFactor` to [0,1], then multiply by the sampled linear B channel
  when the metallic/roughness texture is bound. The default factor is 1.0.
  An absent map contributes a multiplier of 1. The same texture's G channel
  controls roughness. Metallicity changes the dielectric-to-base-color
  interpolation of F0 and the diffuse weights. Direct directional and point
  specular use that F0 even in the absence of an environment.
  [Direct PBR](../../shaders/pbr_direct_lit/pbr_direct_lit.slang) ·
  [IBL PBR](../../shaders/pbr_ibl/pbr_ibl.slang) ·
  [Packed map](0098-metallic-roughness-texture.md)
- The IBL shaders evaluate diffuse irradiance using SH along the shading
  normal. They compute `specularIbl` from the environment cubemap sampled
  along the reflected view vector at the roughness-dependent mip, then
  weight it by `F0 × DFG.x + DFG.y`. The existing AO sample scales the
  combined diffuse and specular IBL where bound. The ordinary sky uses
  the environment separately. Direct lighting, shadows, emissive, fog,
  exposure, Bloom and output mapping are separate inputs or stages.
  [Environment scope](0150-scene-environment.md) ·
  [IBL bindings](../adr/0070-ibl-frame-binding-and-cubemap-resource-contract.md)

## Goals and requirements

### R1 — Resolve one current opaque slot

Offer **Compare Metallic & Environment Reflection** beside the existing
material diagnostics for a unique [0138 Locate Material](0138-viewport-material-slot.md)
result and a settled [0147 bookmark](0147-scene-view-bookmarks.md). Limit V1
to one explicit `Renderable.materialAsset` slot in the opaque
`PbrDirectLit` family, including its existing DirectLit and IBL variants
with normal, packed metallic/roughness and AO combinations. Reuse the
source and Runtime binding proof, including document occurrence, mesh and
material GUIDs, settled Apply projection, bookmark and default presented
viewport policy. Apply the same stale-reply checks as existing diagnostics.
Ambiguous, unsupported, stale or unresolved targets produce a refusal,
keeping the existing selection and drafts. A visible metal-like surface or
source name alone provides no evidence of a metallic recipe.

### R2 — Compare the same settled observation

| View | Meaning |
| --- | --- |
| **Normal shading** | Ordinary full-scene shading from the actual environment, camera appearance and lights at the saved view. |
| **Without target environment specular** | The same full scene. Suppress only `specularIbl` for the located draw, before existing IBL occlusion attenuation. Preserve direct directional and point highlights, direct diffuse, environment diffuse and its AO, sky, emissive, shadows and all camera/post-processing settings. Other draws keep their material, including instances sharing the target's material GUID. |
| **Metallic · linear 0–1** | An isolated draw of the located slot. Encode the actual metallic input as equal RGB bytes in `RGBA8 UNORM`, using the same realized factor, bound texture, sampler, UV and mip as production. Covered pixels have PNG Alpha 255, uncovered pixels Alpha 0. Use a neutral checker to distinguish a covered zero from the background. The isolated silhouette can extend behind a foreground object in the shaded images. |

Display node and slot, mesh and material GUIDs, realized factor, optional
packed texture GUID, settled projection, and effective environment state
and GUID when resolvable. Show factor-only behavior when the map is
absent. Refuse a bound texture or an expected environment that cannot be
resolved. A valid DirectLit projection with no active environment still
reports metallic and returns identical shaded images, labeled **No active
environment specular**. Enabling IBL from that state uses the existing
0150 Build/Open flow. Metallic for the same target and observation does
not change with the environment.

The shaded comparison shows the effect of one term in this renderer.
Diffuse IBL and direct specular remain visible. Tone mapping and Bloom can
change the magnitude or spatial extent of the displayed difference, so
subtracting the PNGs does not recover linear reflected radiance. Use the
metallic map to read the material input and the shaded pair to inspect
appearance. The action runs only on explicit request and leaves the document,
asset sources, active camera, Apply state, undo history, viewport and other
clients unchanged.

### R3 — Shared isolated capture

Expose one additive, optional capability and exact shared operation under
[ADR-0199](../adr/0199-isolated-environment-specular-diagnostic.md). Reuse
the existing RuntimeControl and RenderGraph capture path, viewport bounds,
projection and environment snapshots, private descriptor pool, retirement
and output publication. Maintain previously supported client methods and
payloads. Old hosts report unsupported. Retain no permanent preview state.

## Architectural impact

[ADR-0199](../adr/0199-isolated-environment-specular-diagnostic.md) specifies
the one-draw capture substitution, output contract and GPU lifetime. There
are no scene, asset, package or ordinary material ABI changes.

## Alternatives and non-goals

An environment-off capture would change diffuse IBL, sky and material
realization. A black-room second scene would also change the observation.
An ordinary frame debug switch would reach unrelated draws or clients.
Keep the existing observation and isolate one term through capture-owned
resources. SSR, reflection probes, optical or full reflection decomposition,
other PBR families, transparent slots, editable diagnostic parameters and
batch selection are outside V1.

## Verification

[Plan 0153](../plans/0153-metal-environment-diagnostics.md) defines the
controlled comparisons, a verified Bistro metal candidate, isolation,
compatibility and applicable gates.
