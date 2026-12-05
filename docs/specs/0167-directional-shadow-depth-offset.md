# Spec 0167 — Optional Directional Shadow Depth Offset

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-05
- **Design baseline:** `f907f974` on `main`
- **Related Plan:** [Plan 0167](../plans/0167-directional-shadow-depth-offset.md)
- **Approval:** Maintainer joint approval confirmed 2026-12-05. Design merged in [PR #499](https://github.com/slmao/Atlantis/pull/499).
- **Related ADR:** [ADR-0210](../adr/0210-directional-light-owned-shadow-depth-offset.md), Accepted

## Summary and motivation

A roof across from the Bistro is partially clipped by the fixed directional shadow volume in the scooter close-up. A projection-depth-only Vulkan replay restores the missing rooftop shadow and preserves the foreground paving control. Applying the same projection to both delivered daytime views changes their images. Let an author move the existing depth interval toward the light for the selected directional light in an individual scene.

## Goals

- Restore the known rooftop occlusion at the curb while preserving near foreground light and the existing shadow resolution and bias scale.
- Preserve default images and existing scene workflows.

## Non-goals

Automatic fitting, cascades, changes to the footprint in light-space X/Y, shadow filtering, numerical bias retuning, screen-space or indirect lighting, and sun or building repositioning are outside this slice.

## Requirements

### R1 — Author and persist one light-local value

Expose **Shadow Depth Offset (m)** for a Directional light in the existing authoring Inspector and shared reflective authoring surface. The finite range is 0 to 1.50 m inclusive and the default is zero. Positive values move the shadow interval toward the light. A nonzero Point value or an invalid float is refused by the existing atomic validation. A kind change to Point must clear a nonzero value in the same transaction. Use the ordinary edit, undo/redo, Apply, Save and reopen flow. Existing source and cooked scenes load with zero. Existing light selection decides which authored value is effective.

### R2 — Preserve the shadow map contract

Translate the existing orthographic depth interval in light space and keep its 29.9 m span. Zero uses the original calculation exactly. Keep the existing light-space view, 16 m X/Y footprint, 1024² D32 map, comparison bias, draw eligibility and directional lighting inputs. The caster and receiver use the same projection for a settled frame. Viewport, ordinary and headless capture, and the normal half of the directional-shadow diagnostic use the applicable applied value. The no-shadow comparison still clears the map and retains the same lighting. No new GPU pass, texture, descriptor, shader variant or Vulkan feature is needed.

### R3 — Verify the controlled image and unchanged defaults

Use the saved scooter camera at 691×343, exposure +2.25 EV, with sun, environment, appearance and transforms locked within the pair. At 1.50 m, pixels (123,287) and (129,287) must receive the traced roof shadow. The shadow mask must gain at least 300 of the 1,406 existing wide curb pixels. The 7×7 HDR region at the near paving control (132,325) and road center (120,278) must preserve their original pixels. Inspect full-frame diffs and contact edges for unexpected far-side clipping, acne or separation. Reset to zero and show exact output restoration. Saved street and terrace at zero must match their respective delivered images pixel for pixel.

## Proposed design

Add the directional-light authoring field and pass the applied value associated with the selected light to the existing shared Runtime shadow matrix calculation. Shift only the depth translation term of the projection. Use the source and cooked compatibility route already used for optional light data.

## Architectural Impact

This extends scene light semantics and changes how the existing directional projection is selected. [ADR-0210](../adr/0210-directional-light-owned-shadow-depth-offset.md) records the ownership, compatibility and fixed-span projection decision. Module boundaries and RenderGraph resource ownership stay in place.

## Alternatives Considered

[ADR-0210](../adr/0210-directional-light-owned-shadow-depth-offset.md) evaluates a new global range, a near-only extension and camera ownership against the measured changes.

## Testing and verification

[Plan 0167](../plans/0167-directional-shadow-depth-offset.md) maps light data, projection math, image checks, Vulkan validation and the applicable Windows performance gate to these requirements.

## Risks and open questions

Translating the volume trades an equal segment from the far side. The change is scene-authored so reviewers can inspect that trade-off before applying it to existing content. Confirm the light-local ownership and initial 1.50 m limit in joint review. The captured scooter and daytime views bound this decision to the requested use case.
