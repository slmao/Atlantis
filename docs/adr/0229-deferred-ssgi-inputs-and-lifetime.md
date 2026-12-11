# ADR 0229 — Deferred SSGI inputs and allocation lifetime

- **Status:** Accepted
- **Date:** 2026-12-11
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer acceptance confirmed on 2026-12-11 after [PR #529](https://github.com/slmao/Atlantis/pull/529) merged.
- **Related Spec:** [Spec 0182](../specs/0182-windows-deferred-ssgi.md)

## Context

[ADR 0214](0214-forward-diffuse-indirect-composition.md) records a current-frame
trace using opaque linear HDR, main D32 and two Forward material outputs.
The Deferred writer already stores base RGB and material visibility, the
octahedral lighting normal with roughness and metallic, and emission with a
material class. The same fragment wins those records and D32, including Mask
at the alpha cutoff. Class 0 is clear, class 3 is already-shaded passthrough,
class 1 is standard without IBL, and classes 2 and 4 are standard IBL with the
existing AO distinction when AO is active. The normal in the shading record
includes normal maps. The filtered AO depth intentionally omits Mask and can
show a different depth winner. TAA history accumulates corrected opaque HDR
once SSGI feeds TAA. [Writer](../../shaders/deferred_opaque_probe/write.slang)
· [Resolve](../../shaders/deferred_opaque_probe/resolve.slang)
· [ADR 0226](0226-deferred-ambient-occlusion-depth-and-composition.md)
· [ADR 0227](0227-deferred-camera-temporal-history.md).

## Decision

1. **Read the existing opaque outputs.** Keep the GBuffer encoding and light
   resolve target. Trace against authoritative D32 using the current jittered
   projection, or the current unjittered projection on reset/capture. Reuse
   depth-derived geometric normals in trace and bilateral rejection. Use
   octahedral lighting normals for the diffuse BRDF and SH irradiance.
   Derive eligibility from the winning class, metallic, roughness, valid
   view depth and existing fog transmittance, using the 0214 donor gates.
   Ineligible winners still block rays. Reconstruct positions and eligible
   neighbor depth from D32 rather than publishing another signed-depth
   image. The existing 0214 trace, confidence and bounded correction remain
   the algorithm. Donors sample the current raw opaque HDR. The current
   colour can contain reflected or emissive scene light as in 0214, and
   retains its existing energy clamp. There is no GI-specific history.
2. **Reconstruct the weighted terms on demand.** Share the Deferred material
   and diffuse-light arithmetic between resolve and the SSGI compose variant,
   preserving the operation order of ordinary resolve. On standard IBL pixels
   compute `kd * base / pi` for response and the current SH diffuse term for
   fallback, with the same Fresnel and view convention as resolve. Use its
   actual diffuse weight: material visibility, with the existing AO minimum
   only for AO receivers. Apply the same fog transmittance to response and
   fallback. On standard direct-only pixels use the 0171 `diffuseColor / pi`
   response and zero fallback with the same fog convention. No indirect
   diffuse term is removed from a direct-only pixel. This keeps AO exclusions
   intact, including the existing point-shadow sampler limit cases. The trace
   needs four sampled images (depth, HDR, shading, payload). Compose needs six
   (depth, HDR, trace and the three records) plus visibility when AO is active.
   Camera data supplies SH and fog. Neither pass needs shadow, light-list or
   specular texture bindings. Existing material and resolve sampler contracts
   stay in place. [0171 output helper](../../shaders/common/diffuse_gi_output.slang).
3. **Compose before temporal processing.** Order `OpaqueRecords` → optional AO
   → `DeferredResolve` → `ssgi_trace` → `ssgi_diffuse_composition` → optional
   TAA → one `DeferredBlend` when needed → shared post. Use a half-size
   RGBA16F trace image, rounded up on odd extents, and a distinct full-size
   RGBA16F composition image. Both are transient view-local owners. Declare
   sampled dependencies explicitly, including visibility only where needed.
   Compose has no depth attachment. Blend uses the existing read-only main
   D32 and its single continuation. History uses corrected opaque HDR and
   existing reprojection. Switch the effective SSGI key before drawing so
   the existing cold reset selects zero jitter in the same frame.
4. **Stage and retire owners inside the cap.** Use the existing 144 MiB common
   limit while building base, AO, TAA and overlapping depth. Before GI reserve,
   settle old work and retire the displaced D32, or hand the sampled candidate
   D32 to the ordinary Deferred route if only GI fails. Retire old GI images
   before allocating replacement resize depth. Reserve the two new images
   within both the 22 MiB active increment and the 152 MiB peak for the
   explicit Deferred SSGI view, while GI is staged or retained. Only GI-active
   or GI-retaining contexts may use the additional peak room. Account for
   partial, retired and private owners as in ADR 0225, after the same ordinary
   resource credit. Release partial GI before trying a downgraded view, and
   use the 144 MiB cap again once no GI owners remain. A GI-only decline
   runs the existing Deferred producers and preserves admitted AO/TAA.
   In a whole-route Forward fallback keep the camera request and existing
   Forward SSGI semantics. Charge its private allocations against the same
   remaining ceiling in a Deferred-requested session. Use Forward with neutral GI
   if that scratch cannot fit. Explicit Forward keeps its 0171 policy. A screenshot owns a separate depth, geometry, GI and
   colour set as needed, uses zero-jitter current colour and allocates no TAA
   history. Try the eligible GI-neutral capture route when just GI fails.
   Preserve any live owner across a screenshot success or refusal.
   [ADR 0225](0225-deferred-allocation-budget.md)
   · [ADR 0228](0228-deferred-depth-of-field-composition-and-budget.md).

## Consequences

The device receipts in 0171 give one 1080p RGBA16F allocation of 16,809,984 B
and one 960 × 540 allocation of 4,751,360 B. Together they predict 21,561,344 B
(20.56 MiB) of new live image space. Applying them to the 0180 filtered-AO/TAA
case yields the following estimates. Typed receipts on the final device
remain the acceptance evidence. A full-size screenshot may still decline.

| Ownership phase | Bytes | MiB |
| --- | ---: | ---: |
| Common AO/TAA settled | 130,891,808 | 124.83 |
| Common preparation with both depths | 140,132,400 | 133.64 |
| Common settled plus staged SSGI | 152,453,152 | 145.39 |
| SSGI together with both depths | 161,693,744 | 154.20 |
| Headroom at proposed 152 MiB after staged SSGI | 6,930,400 | 6.61 |

The trade is additional reads of the material records and diffuse math in
composition in exchange for avoiding two full-size record writes. Forward
and Deferred may differ at alpha-tested edges and in the quantized shading
normal. Measure those differences on corresponding stages. Report host and
driver-owned allocations separately from the application GPU ledger.
[0171 Vulkan allocations](../images/0171/implementation/vulkan-allocations.json)
· [0180 allocation evidence](../images/0180/windows-validation.json).

## Alternatives Considered

- **Have resolve write two more attachments.** This copies the Forward
  record layout at an additional 32.06 MiB on top of trace and composition.
  The material and SH inputs already exist, so the extra outputs and memory
  pressure would not add information.
- **Hold 144 MiB for all combinations.** This fits reduced views, but would
  refuse the representative filtered AO + TAA + SSGI view at 1080p. Propose
  a bounded SSGI-only increase with the old depth retired first.
- **Reuse AO normals/depth, draw the materials again, or sample history colour.**
  The AO caster subset can lose the correct winner, repeating materials adds
  opaque geometry work, and the TAA colour would feed already-corrected
  lighting into later traces.
- **Alias the composition with a material record or write HDR in place.**
  Composition still reads those records and current HDR. This would need a
  new graph lifetime or feedback contract for this slice.
