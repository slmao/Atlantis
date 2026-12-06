# ADR 0214 — Forward diffuse records and current-frame SSGI

- **Status:** Accepted
- **Date:** 2026-12-06
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer decision recorded in [PR #507](https://github.com/slmao/Atlantis/pull/507), 2026-12-06
- **Related Spec:** [Spec 0171](../specs/0171-screen-space-diffuse-gi.md)

## Context

The forward material evaluates direct light, emissive, specular IBL and diffuse
IBL into one scene-linear HDR target. The AO prepass has a separate raw camera
depth target for its existing caster subset and reconstructs geometry normals.
It cannot provide final opaque ownership or a shading-normal buffer. TAA already
requests sampleable main D32, owns previous camera matrices and log-view-depth
history, and separates opaque colour and blends. Its history colour has been
temporally accumulated and can contain the screen-space correction in this
design. Sampling it as a donor would feed the result back into later frames.
HDRP uses a previous colour pyramid and independent temporal filters, as
observed in the [reference frames](../images/0171/README.md).

## Decision

**D1 — Reuse the main opaque pass and sampled depth.** Reuse the TAA sampled
D32 selection even when TAA is Off. Leave the AO prepass and receiver rules
intact. Add exactly two optional, ordered `RGBA16F` attachments alongside the
normal HDR target for the enabled opaque path. Attachment 1 stores diffuse
response RGB, including the same material and screen AO weighting used by the
primary output. Attachment 2 stores the exact weighted diffuse fallback RGB
already included in primary HDR, and signed linear view depth in alpha. Zero
alpha means no supported receiver, and the sign distinguishes usable matte
donors from receiver-only fragments. Current HDR is a proxy for outgoing donor
radiance. Reject low-roughness, predominantly metallic, ineligible and
back-facing donors, and cap isolated high-energy samples. Support the matte
parts of the main opaque and alpha-tested metallic-roughness PBR family,
including normal-map variants. Use the same authored alpha test, BRDF inputs and
material samplers as the main shader. Unsupported material variants write zero
auxiliary records on coverage so a closer unsupported surface cannot inherit
eligibility from the surface behind it.

**D2 — Bounded trace and spatial filter.** Reconstruct view positions and
geometric normals from current main D32 with the actual current projection.
Use same-surface one-sided depth differences near silhouettes. Use at most four
deterministic hemisphere directions and twelve depth lookups per direction at
half resolution, rounded up on odd extents, with a 1.5 m search cap. Reject
invalid depth, behind-camera, screen exit, self-intersections, incompatible
depth steps, and donor surfaces facing away. Thickness is capped at 0.12 m
and decreases for nearby geometry. Fade support as valid hits or UV margin
drop. Store the estimated incident-light RGB and confidence in one half-size
RGBA16F target. The full-resolution composition uses a small depth/normal
weighted cross with the signed depth records for receiver rejection. Use the
same bounded confidence for the baseline replacement and the corresponding
donor estimate. The resulting scene colour is `main + w * (screenDiffuse -
existingDiffuse)`, with `w` capped at 0.5 and RGB correction bounded in shader.
Zero confidence selects unchanged `main`. AO's already-applied weight enters
the new contribution via the diffuse response. Avoid multiplying the complete
HDR colour by any GI or occlusion signal.

**D3 — Graph order and context.** Runtime owns the sampled depth choice,
two records, half-size trace and full-size composition using existing HDR
target ownership and in-flight retirement. All images are view-local. No
persistent radiance buffer, previous colour pyramid or new motion buffer is
allocated. Renderer borrows bindings and records graph nodes. Normal shadow,
planar and AO setup precedes the main opaque pass. SSGI tracing reads its
depth and colours. Composition reads trace and colour records. With TAA Off,
it also draws the existing blend list using loaded read-only main depth;
the composition shader uses depth from the colour record, so this pass needs
no simultaneous sampling of the depth attachment. With TAA On, composition
contains opaque colour only, feeds TAA, and the current post-TAA blended pass
still draws transparency. Bloom, output transform and overlays follow.
Resource allocation or view/pipeline incompatibility selects the existing
entire frame branch. The already-established TAA context invalidates when the
effective GI branch switches, including late fallback.

**D4 — Narrow colour binding extension.** Extend RHI pipeline and RenderGraph
execution with a bounded ordered colour-attachment list only where needed for
this opaque pass. Preserve existing one-colour and depth-only entry points and
their write/record paths. Validate attachment count, formats, dimensions,
distinct resources, bindings, clears/stores and pass/pipeline compatibility.
The two private attachments are plain single-layer single-sample HDR colour,
cleared to zero and sampled only by downstream graph passes. The Vulkan backend
alone supplies the matching formats to pipeline dynamic-rendering creation and
attachment views to recording. It uses no new extension or device feature for
the attachment list. Enabled-only pipelines must have matching output layouts
including the sky and unsupported materials. No implicit demand on legacy
pipelines or on the nine material sampler bindings is introduced.
[Vulkan dynamic rendering format and count contract](https://docs.vulkan.org/refpages/latest/refpages/source/VkPipelineRenderingCreateInfo.html)

## Consequences

### Positive

- A single geometry pass supplies exact coverage and the actual diffuse
  baseline, so diffuse response can move in either direction independently of
  direct highlights. Fragment outputs preserve sampler headroom.
- No separate GI temporal history can introduce feedback, first-use poisoning or
  lingering irradiance. Deterministic spatial filtering also works in a cold
  screenshot. Existing TAA retains its own temporal trade-offs when enabled.

### Negative / Trade-offs

- Two extra full-resolution writes increase bandwidth. Three full-size and one
  half-size `RGBA16F` image have a 1920×1080 payload of **51.42 MiB** before
  Vulkan alignment, retirement and independent capture. The sampled D32 replaces
  existing main depth; the actual allocation difference is measured separately.
- Screen gaps and ineligible donors fall back and reduce effect coverage. The
  outgoing HDR proxy can include specular and far-field lighting. Conservative
  donor selection and energy bounds trade brightness for fewer leaks. Tight
  intersections and changes of screen alignment can still produce popping.

## Alternatives Considered

- **Full deferred buffers or HDRP-style temporal accumulation.** These add
  broad material, history and synchronization contracts before current-frame
  SSGI has demonstrated enough visual benefit.
- **The AO depth pass or a second material geometry pass.** AO coverage is
  deliberately different. Exact replay would require the same material reads,
  visibility semantics, and another draw across existing Bistro geometry. The
  forward opaque pass already has the two needed diffuse quantities.
- **Additive colour over the final image.** It cannot reduce an overestimated
  fallback, preserve a material-correct diffuse term, or exclude glass and sky
  reliably with depth alone. The reference shows a signed lighting change.
