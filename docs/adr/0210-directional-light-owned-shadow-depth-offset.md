# ADR 0210 — Directional-Light-Owned Shadow Depth Offset

- **Status:** Accepted
- **Date:** 2026-12-05
- **Deciders:** Atlantis maintainer
- **Acceptance:** Maintainer joint approval confirmed 2026-12-05. Design merged in [PR #499](https://github.com/slmao/Atlantis/pull/499).
- **Related Spec:** [Spec 0167](../specs/0167-directional-shadow-depth-offset.md)

## Context

[ADR-0072](0072-directional-shadow-map-resource-pass-and-pbr-integration.md) establishes one directional shadow map and its caster and receiver contract. The Runtime uses a fixed 16 m footprint and 29.9 m depth span. The Bistro scooter scene has roof geometry slightly beyond the sunward end. Replaying only the depth translation restores its shadow. The daytime street and terrace use the same renderer but show visible changes when the translation is applied globally.

## Decision

Store a single nonnegative depth offset in the authored directional Light. Resolve it with the light the Runtime already uses for the directional pass. Zero and absent values use the legacy projection. The scene snapshot supplies it to the ordinary viewport and captures. A view or a screenshot request cannot override the shadow volume independently of the applied scene.

Positive `offset` maps legacy normalized light depth `z` to `z + offset / 29.9 m`. Keep the light-space view and the other projection terms. Both caster and receiver consume that projection. This moves the interval sunward by `offset` and preserves its span, spatial footprint, texture, sampler and bias mapping. The fixed-volume choice in ADR-0072 remains the default, with this bounded depth translation available on an authored light.

## Consequences

### Positive

Existing scenes keep their projection, and authors can tune the affected scene without changing the sun direction, camera or geometry. A 1024² map over 16 m still covers 15.625 mm per texel in plane. The existing normalized comparison bias represents the same world-space distance. Resource and draw topology are unchanged.

### Trade-offs

Moving the near boundary also moves the far boundary toward the light. Some geometry can leave the volume at the far end. The verified first use therefore needs a full-frame review. The authoring and cooked scene paths carry one additional optional value.

## Alternatives considered

- **A new global range.** The 1.50 m shift changes 59,437 street pixels and 1,050 terrace pixels at stock delivery framing. Keep those views on their verified default.
- **Expand the near end while preserving the far end.** In replay it restores the curb but grows the span to 31.4 m. The 0.0015 comparison bias grows in world units from 44.85 to 47.10 mm. The scooter control loses 685 previously shaded screen pixels according to the same depth test. A fixed-span shift recovers the same curb area without that loss in this capture.
- **A camera or Renderer option.** Scene geometry and the selected directional light define the volume. Keeping ownership on the light also keeps windowed, headless and comparison captures consistent under camera changes, with no RHI or renderer setting.
- **Automatic fit or cascades.** Those change coverage policy, texel density or resource topology beyond this use case.
