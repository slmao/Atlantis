# ADR 0231 — Authored directional shadow coverage

- **Status:** Accepted
- **Date:** 2026-12-12
- **Deciders:** Atlantis maintainer
- **Acceptance:** Atlantis maintainer, 2026-12-12, [PR #534](https://github.com/slmao/Atlantis/pull/534).
- **Related Spec:** [Spec 0185](../specs/0185-directional-shadow-coverage.md)

## Context

[ADR 0072](0072-directional-shadow-map-resource-pass-and-pbr-integration.md)
established the directional shadow pass.
[ADR 0210](0210-directional-light-owned-shadow-depth-offset.md) kept its
16 m square and translated the 29.9 m interval. The registered exterior
requires both additional transverse coverage and more sunward reach.
Receiver bounds, caster depth and the visibility of the far side are
independent of the viewer's instantaneous position.

## Decision

If accepted, supersede ADR 0210 only as to the fixed width and offset
limit. Keep its light ownership, depth-span policy and default behavior.
Use the independent values in [R1](../specs/0185-directional-shadow-coverage.md#r1--authoring-and-persistence).
For width W and offset O in metres use projection scales +2/W and −2/W.
Keep the current Z scale and translation (O − 0.1)/29.9. The map stays
world anchored. Applying either setting changes no camera or scene pose.

### Compatibility

- Add one reflected float at the end of the light value. Advance the shared
  scene semantic and source/artifact projection guards together from 9 to 10.
  No new transport operation or typed World editing endpoint.
- Use source v21 only for a non-default width or offset above 1.50 m.
  It includes v20 capabilities. In the directional light suffix the optional
  existing `shadow_depth_offset=` comes first, followed by optional
  `shadow_width=`. Omit each default on write. Require a valid directional
  target, canonical order and no duplicates. Absent values use the R1
  defaults. Versions through 20 reject the new width and retain their
  previous offset admission rules.
- Use cooked scene v18 under the same condition. Preserve the v17 header
  and existing optional fields, with extension bit 512 indicating presence
  of the formerly implied depth-of-field group. Bit 16 retains the offset
  group. Append one little-endian float width at the end of each v18 node
  record, after existing fields. Write 16 for a missing or point light.
  Validate flags, length, finite values, light kind and schema selection.
  Older versions retain all previous validation, including the 1.50 m
  bound. Restore the previous minimal format when values again fit it.

## Consequences

### Positive

A single orthographic map retains existing shading and sampling cost per
receiver. Its comparison bias still represents 44.85 mm. A saved light
has identical meaning across views, cameras and diagnostic captures.

### Negative / Trade-offs

At 32 m the map covers 31.25 mm per texel. More surfaces can contribute
to rasterization. The translated interval discards an equal length at
the far end. Previous readers cannot open extended scenes. Preserve
originals or reset the two controls and resave before downgrading.

## Alternatives Considered

- A global resize loses precision on already approved scenes.
- Translation alone leaves out-of-footprint receivers unshadowed.
  Changing bias cannot introduce absent casters.
- Extending only the near plane changes world bias unless all samplers
  compensate. The tested 8 m translation retains the three measured ground
  windows with the existing span. A 10 m translation already clips the arcade.
- A wider 48 m square improves some distant surfaces but further coarsens
  contact edges. An automatic fit or cascades adds moving projections or
  new resource and sampling decisions. Revisit if measured requirements
  outgrow the single fixed map.
