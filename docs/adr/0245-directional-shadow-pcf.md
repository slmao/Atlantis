# ADR 0245 — Scene-owned directional shadow filtering

- **Status:** Proposed
- **Date:** 2026-12-17
- **Deciders:** Atlantis maintainer, pending
- **Acceptance:** Pending joint review
- **Related Spec:** [Spec 0204](../specs/0204-directional-shadow-pcf.md)

## Context

The existing single directional light has scene-owned projection controls
under [ADR 0231](0231-authored-directional-shadow-coverage.md). Widening
coverage increases the world size of a texel. A nearest depth comparison
produces abrupt transitions. P5.19 found a consistent benefit from four
weighted comparisons with the same casters and projection. Wider filters
caused substantially more darkening on the 02 scooter view.

## Decision

### Scene and authoring

Append `shadowPcf` to the light as a reflected Boolean defaulting to false.
Keep one directional light at most. A point light requires false. Validate
the completed transaction so a kind change and reset can be atomic. Reuse
the Inspector, shared authoring and document validation. Advance scene
semantic and source/artifact projection versions together from 11 to 12.
Keep existing field identities stable.

- When enabled write source v23. Retain the v21 capabilities and v22
  Black declaration in its existing position, optional in v23. Omission
  means the usual background. Append exactly `shadow_pcf=1` to the
  directional light after optional depth offset and width, in that order.
  Reject duplicate, reordered, empty, zero or unknown values, invalid
  targets, v23 without an enabled light and the token in older versions.
  v22 continues to require Black.
- Cook enabled scenes as artifact v20. Retain the v19 record order and
  extension bits 0–10, including width mask 1024. Mask 2048 independently
  indicates Black. Reject higher bits. Append one little-endian uint32
  to each node after the existing fields including any width. Encode 1
  for enabled, 0 otherwise. Validate canonical flags, optional groups,
  lengths, values and kind. Require exactly one enabled directional light.
  Reject a nonzero value on an absent or point light. v19 still implies
  Black and rejects mask 2048.
- Carry the source v23 / cooked v20 pair through cooker, catalog and loader
  admission. Include v20 in the closed camera LUT owner check based on a
  decoded valid scene with either background. Retain actual GUID, payload
  and inactive-camera checks. Follow [ADR 0234](0234-scene-sky-background.md)
  for old data. The light setting adds no dependency edge.
- Older formats decode as Off. Disabling restores prior minimal writer
  selection including v22/v19 when Black is required. Older readers reject
  the new versions. No transport method, external file or second authoring
  path is introduced.

### Runtime and rendering

Use the reserved float at offset 12 in the existing 32-byte
`FrameLightingData::DirectionalLightGpu` record for `shadowPcf` (0 or 1).
Keep direction, color, intensity, record stride and enclosing block layout
unchanged. Set an absent entry to zero. Account for the effective light
in existing temporal invalidation and use the same record on capture.

Amend only the enabled in-bounds comparison of
[ADR 0072 D-5](0072-directional-shadow-map-resource-pass-and-pbr-integration.md).
Use the original center and depth bounds. Outside returns 1. Off retains
the original nearest comparison. For On, with `N = 1024`, `uv` in shadow
texture coordinates and `z` in the existing projected depth convention:

```text
f = fract(uv * N - 0.5)
for x,y in {0,1}:
    q = uv + (float2(x,y) - 0.5) / N
    v[x,y] = (z - 0.0015 <= nearestClampD32(q, lod=0)) ? 1 : 0
return lerp(lerp(v[0,0], v[1,0], f.x), lerp(v[0,1], v[1,1], f.x), f.y)
```

Filter visibility after each comparison. Clamp taps at map edges with
the existing sampler. Share the helper between current Forward PBR
receivers and Deferred Resolve. Keep the existing single-map producer,
matrix, depth bias, direct-light ownership and diagnostic controls.
No new permutation or backend capability is needed.

## Consequences

### Positive

A saved scene controls the trade-off. Existing authored scenes keep their
rendering and storage. The existing map and uniform allocations suffice.

### Negative / Trade-offs

An enabled receiver reads up to three additional depth texels. Filtering
can darken adjacent lit surfaces, especially thin features. Changing a
public padding member requires updating host and shader declarations
together. Enabled files require a new reader.

## Alternatives Considered

- A global switch would change unrelated views or require another
  persistence path. A light setting follows the existing projection owner.
- Equal weights disregard subtexel position. In 02 they raised horizontal
  visibility MAE from 0.03670 to 0.03834. A 3×3 tent darkened 4,014 stable
  lit pixels by more than 0.01, versus 468 with weighted 2×2 PCF.
- Larger maps or cascades change coverage costs. A comparison sampler
  expands the RHI contract. Neither is required to test the observed benefit.
