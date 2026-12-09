# ADR 0224 — Deferred mixed opaque, Blend and post continuation

- **Status:** Accepted
- **Date:** 2026-12-09
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer joint review in [PR #520](https://github.com/slmao/Atlantis/pull/520).
- **Related Spec:** [Spec 0178](../specs/0178-windows-deferred-frame-integration.md)
- **Related decisions:** [ADR 0218](0218-deferred-opaque-records-and-forward-continuation.md), [ADR 0220](0220-ordered-three-hdr-attachment-contract.md), [ADR 0221](0221-shared-standard-pbr-surface-evaluation.md), [ADR 0223](0223-windows-deferred-view-admission.md)

## Context

2A tested one opaque ownership pass and a basic output transform. The normal graph must continue with glass, output grading and overlays. RenderGraph has one producer per logical resource. The existing DoF/TAA continuation already uses a full-screen HDR copy followed by sorted Blend in a single pass over attached read-only depth. Current Vulkan Blend RGB uses source alpha and one minus source alpha, independent of destination alpha. The stock output transform carries HDR alpha through, while ordinary opaque display and Runtime screenshots treat the result as opaque.

## Decision

1. **Keep one geometric depth owner.** Pass non-Blend draws through the same existing opaque order, vertex variants, culling, transforms, depth comparison, Mask cutoff and sampling. The 0218 records retain tags 0 for clear/sky, 1 for standard direct, 2 for standard IBL and 3 for passthrough. Standard `PbrDirectLit` Opaque/Mask writes its sampled record values, including occlusion and emission. Compatible `UnlitTextured`, `LitTextured`, `PbrClearcoat`, `PbrSheen`, `PbrAnisotropic` and the built-in fallback draw use the original Forward fragment color computation and emit scene-linear shaded RGB in Payload with tag 3, zeroing the other records. All three slots and depth update together. Choose an existing-compatible shader/layout explicitly for each admitted draw, including mapped and Mask variants where the original supports them. A draw without a compatible writer causes pre-recording whole-view Forward.
2. **Reuse actual lighting policies.** Share the named directional and selected-point shadow producers, casters, CPU point masks and environment inputs. Resolve class 0 to sky/clear and classes 1/2 with the 2A inverse projection, point loads and light/fog ordering. Class 3 returns the existing Forward color with fog already applied. Preserve Forward's selected-point receiver eligibility and bias. In particular `LitTextured` passthrough can need a point-atlas variant, and the current dedicated clearcoat, sheen and anisotropic shaders do not acquire that receiver merely because they are passthrough. Blend uses its existing eligible receiver pipeline. Admit a complete caster/receiver combination, or use ordinary Forward if the selected combination cannot be prepared. Leave authored material AO on the existing IBL terms.
3. **Use one HDR continuation only when needed.** `DeferredResolve` reads records and sampleable main D32, and writes opaque linear HDR. For a nonempty Blend list, `DeferredBlend` point-copies that HDR 1:1 into a distinct HDR attachment and, in the same pass, issues the existing back-to-front Blend draws with original depth tests, depth writes off, and main D32 attached read-only. Declare the actual shadow reads required by the reused draws. The pass does not sample main D32, and never reads its own output. A view with an empty Blend list uses the resolved HDR directly and allocates no copy target. Ship the copy under the existing single-producer graph contract. No attachment aliasing, extra depth copy or native submission path.
4. **Use the common output boundary.** Treat the admitted opaque image as opaque for display: resolve writes alpha 1 for surface and passthrough classes, retains sky/clear semantics, and never changes a source Blend material's alpha or its compositing math. Coverage comes from winning D32 and the tag. The shared HDR copy preserves all channels, and the existing Bloom/output and capture encoder remain as implemented. Validate that the RGB chain and public opaque captures do not depend on Forward Mask destination alpha. The shared Bloom path consumes the post-Blend HDR. Exposure, shadow grading, tone mapping, 3D LUT and SDR encoding keep their existing order. Editor overlays continue after the scene output with its reported final color/depth state.
5. **Keep the initial effect envelope explicit.** The admitted branch includes analytic fog, Bloom, exposure, shadow grading and the look LUT, individually and together. Active screen AO, SSGI, TAA, DoF or an active planar receiver makes the whole view Forward, including shots where the ordinary Forward renderer later declines that effect for its own existing reason. Preserve camera/scene settings and use the stock effect ordering. This leaves future coexistence free to require different depth, alpha or temporal semantics.

## Consequences

Mixed materials preserve original ownership across depth ties and cutouts. The Deferred path can differ in intermediate opaque alpha where a Forward material supplied an alpha less than one. Alpha is exported as a separate verification plane. The Blend continuation adds one full-resolution HDR image and copy. Empty Blend scenes avoid both costs.

## Alternatives considered

- Redraw passthrough in a later opaque pass. Equal-depth ownership and Mask winners could change.
- Resolve and draw into the same attachment or attach depth while reading it in the same pass. That requires a different graph and synchronization contract.
- Quantize coverage alpha together with the existing material tag, or add a fourth record. Neither is needed for this RGB/opaque-output envelope. An effect that consumes destination alpha requires its own decision.
