# ADR 0241 — Explicit masked backface normal mirroring

- **Status:** Proposed
- **Date:** 2026-12-15
- **Deciders:** Atlantis maintainers
- **Acceptance:** Pending
- **Related Spec:** [Spec 0200](../specs/0200-masked-backface-normals.md)

## Context

The engine already draws both sides of the target cards. Coverage and
normal orientation are independent. Unity's observed multiplier preserves
both tangent-plane components. The same Mask threshold can also describe
a single-sided sign or a two-sided card authored with another convention.

## Decision

1. **Native authoring.** Reserve material source v14 for v10 syntax with
   one required final line `backface_normal: mirror`. Accept it only for
   PbrDirectLit Mask with a normal map, without packed metallic/roughness
   or occlusion maps or lobe extensions. Existing source v10–13 is unchanged
   and implies disabled. Switching off serializes the original v10 form
   for this subset. Generic glTF import keeps its current reporting and
   behaviour. Author the tested choice in isolated native material copies.
2. **Cooked identity.** Emit material metadata v13 with the v9 fields plus
   the same final line. Emit artifact v13 with the v9 layout through byte
   123, schema field set to 13, followed by little-endian uint32 value 1 at
   offset 124, exactly 128 bytes. Only this combination permits mirroring.
   Reject all other values, mismatched versions, illegal material combinations,
   missing, trailing or duplicate fields, and inconsistent catalog schema
   pairs (source 14, artifact 13) in either direction. Preserve the legacy
   catalog rules, texture dependencies and bytes for other combinations.
   Old readers fail closed on the new version.
3. **Transport.** Append a default-false `mirrorBackfaceNormal` boolean to
   the material value records. Add it as read-only data to the reflected
   MaterialAssetData descriptor and increment that type's schema from 1 to 2.
   Runtime passes it by value to a trailing defaulted Renderer material
   parameter with a const accessor. Preserve existing source calls. Assert
   the same eligibility for direct Renderer construction. No world component,
   wire command or mutable global switch.
4. **GPU contract.** Use the second existing standard PBR padding float
   (byte 92) as an exact 0 or 1. Preserve byte 88 including Deferred class
   selection. The Deferred opaque probe shares the writer. Never change
   a lobe layout or specialize a pipeline on this bit. Read raster front
   facing in the relevant normal-map fragment paths. After constructing
   the existing basis, negate only its normal argument on enabled backfaces.
   Keep the [normal-map contract](0074-pbr-normal-map-material-descriptor-and-shader-contract.md)
   and [cofactor transform](0134-lit-normal-transform-by-cofactor.md) for
   all other operations. No change to shader variant axes under
   [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md).

## Consequences

### Positive

A material can opt in without affecting existing content or adding a draw.
The bit is observable and testable from source through recorded commands.

### Negative / Trade-offs

The new cooked version requires an updated reader. The isolated native
overrides must be reapplied after a fresh export. New combinations with
mapped factors need a reviewed format extension. The fragment input may
change generated instructions even for disabled draws.

## Alternatives Considered

- A cutoff, name suffix or glTF double-sided flag leaves the desired
  backface normal convention unspecified.
- Negating the final vector reverses the normal map's tangent-plane detail.
  Negating N before constructing B also reverses B.
- Duplicating reversed triangles with culling disabled creates overlapping
  surfaces. Adding directional culling changes depth and shadow contracts.
- A Deferred-only adjustment would change shading when the renderer falls
  back to Forward.
