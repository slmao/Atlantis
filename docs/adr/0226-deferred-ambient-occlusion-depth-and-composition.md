# ADR 0226 — Deferred ambient occlusion depth and composition

- **Status:** Proposed
- **Date:** 2026-12-10
- **Deciders:** Atlantis maintainers
- **Acceptance:** Pending joint human review
- **Related Spec:** [Spec 0179](../specs/0179-windows-deferred-ambient-occlusion.md)

## Context

The Deferred writer discards when `base.a < alphaCutoff`. Surviving samples, including equality at the cutoff, participate in the same depth test and win all three material records and D32 together. Main D32 therefore contains surviving Mask and passthrough geometry. At any sample won by a mask, main D32 has already lost the opaque depth behind it. The existing AO depth pass skips Mask and Blend, while allowing opaque casters independently of whether their material can receive AO. The stored octahedral normal is a lighting normal affected by normal maps. Spec 0168 derives its geometric normal from depth. [0178 Mask witness](../images/0178/mask-cutoff.json).

The record class already encodes sky/clear (`0`), standard without IBL (`1`), standard IBL (`2`) and already-shaded passthrough (`3`). Opaque and Mask standard IBL both use `2` today. Material visibility is a numeric authored AO signal. Neither that signal nor the main depth can encode the existing receiver exclusions. [Existing writer](../../shaders/deferred_opaque_probe/write.slang) · [Existing resolve](../../shaders/deferred_opaque_probe/resolve.slang) · [ADR 0212](0212-sampleable-offscreen-color-graph-binding.md).

## Decision

1. **Keep one authoritative main D32.** For an admitted AO view, reuse the main depth for the two existing AO visibility passes when all potential casters have the existing depth-only raster coverage and no Mask draw can contribute. Unknown or intersecting Mask bounds are sufficient to retain the existing filtered opaque camera-depth pass. Reevaluate any view-dependent reuse proof when the camera or relevant geometry moves. Prove the reuse guard against the old pass with stock writers and depth samples, including clip boundaries and coplanar layers. Use filtered depth whenever raster equivalence has not been established. Both sources feed the existing geometric-normal reconstruction and spatial filter. Only the main D32 feeds Deferred position reconstruction, transparent depth testing and later consumers. The RenderGraph declares each producer and samples each depth after its write has finished.
2. **Mark receivers in the existing record.** With an active AO resolve distinguish class `2` receiving standard IBL from class `4` excluded standard IBL. Both use the same ordinary IBL material and shading terms. Use the existing material class value carried by the writer. Keep class `0`, `1`, `3`, the other record channels and Off encodings unchanged. Determine receiver eligibility from the original opaque material and realized point-shadow and environment setup before Deferred substitutes its writer. Share the existing Forward predicate. Preserve the exclusion for the normal+packed+material-AO material receiving the chosen local point shadow, and the existing packed-without-material-AO exclusion. An `On` camera with no eligible receiving draw has no AO graph or AO resolve variant.
3. **Resolve screen visibility with the diffuse IBL term.** Use a separate resolve variant for AO with IBL, with or without the admitted local atlas. It binds one extra sampled image after the existing depth, record, shadow and IBL bindings, for at most nine combined image samplers. Sample the full-resolution visibility at the pixel center with the existing coordinate convention. Keep the ordinary resolve arithmetic for excluded or neutral pixels. On eligible pixels change only the diffuse term as specified in R2. Preserve shared fog, Blend, Bloom and output ordering. Existing sorted Blend reads the authoritative main depth and uses its original material shading. Behind-Blend opaque AO may legitimately change the composed RGB.
4. **Preflight and charge the combined view.** Keep ADR 0225's 72 MiB settled allowance for the existing Deferred part and 144 MiB peak. Add a settled allowance of 12 MiB or 22 MiB only for active AO, according to the depth source. The peak ledger charges the actual padded device allocations for AO in live Deferred, preparation, retirement and an independent capture, including extra AO in a Forward fallback while the live resources remain. The original matching Forward common-cost baseline still applies. Existing typed factory limits must refuse before committing an over-budget allocation. Prepare or restore the whole view transactionally using the existing pipeline lifetime and capture isolation. A capture with insufficient room even for Forward scratch returns the existing failure. The live route remains independently observable.

## Consequences

- An eligible view can run Deferred with the existing lighting meaning and no added color attachment. A reuse view avoids the AO depth geometry submission.
- Mixed Mask views still pay the opaque-only depth pass. Keeping the renderer-private class tag and one resolve variant suffices to preserve the excluded surfaces without widening the material record.
- Earlier application-managed allocation receipts give 11,550,720 bytes for half/full visibility, plus 9,240,592 bytes for filtered D32 at 1080p. The measured Deferred base with Blend was 64.125 MiB. Adding those amounts makes the 72 MiB base cap insufficient for the measured image layout. Retaining the 144 MiB peak can cause Deferred capture to fall back sooner than before. Driver-owned bytes are recorded as unmeasured. [AO allocation receipts](../images/0168/device-local-allocations.json) · [Deferred allocation receipts](../images/0178/README.md) · [ADR 0225](0225-deferred-allocation-budget.md).

## Alternatives considered

- **Always sample main depth.** Rejecting masked winners at AO evaluation time cannot recover an opaque caster behind those winners. This changes contact visibility in mixed views.
- **Always render filtered depth.** Preserves the established coverage and remains the safe path for mixed or unproven raster coverage. It spends depth geometry time and memory even in a view with demonstrably equivalent main depth.
- **Use GBuffer normals.** The stored normal includes material perturbation, which would change the AO pattern on textured surfaces.
- **Multiply resolved HDR by visibility or add a full-screen recompose.** A multiply darkens direct light, specular and emission. A split-and-recompose pass would need another HDR signal and allocation even though resolve already separates the terms.
