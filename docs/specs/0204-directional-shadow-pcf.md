# Spec 0204 — Optional directional shadow filtering

- **Status:** Draft
- **Author:** Codex
- **Created:** 2026-12-17
- **Related Plan(s):** [Plan 0204](../plans/0204-directional-shadow-pcf.md)
- **Approval:** Pending joint human review
- **Related ADR(s):** [ADR 0245](../adr/0245-directional-shadow-pcf.md), Proposed

## Summary

Let a scene opt its directional light into four-tap percentage-closer
filtering (PCF) on existing shadow receivers. Keep the one-sample path as
the default. Test the change against the three Bistro Unity exterior views.

## Motivation / Problem Statement

In P5.18 the 32 m directional footprint spans 1,024 texels. Near a caster
edge a single lookup can assign a fully lit or fully blocked value to an
entire 31.25 mm texel. The HDRP captures show many intermediate values.
We replaced only the receiver comparison in offline RenderDoc replays of
the reopened Windows Deferred frames from `5b0bbbe8`. The depth images,
camera, exposure, temporal inputs and downstream passes stayed fixed.

| View | Horizontal visibility MAE | Edge RGB8 MAE | Frame RGB8 MAE | Frame HDR MAE × 1,000 |
|---|---:|---:|---:|---:|
| 01 corner | 0.03800 → 0.03224 | 25.59 → 23.59 | 21.786 → 21.508 | 4.325 → 4.161 |
| 02 scooter | 0.03670 → 0.03415 | 32.39 → 30.38 | 24.856 → 24.615 | 5.864 → 5.802 |
| 03 terrace | 0.03910 → 0.03609 | 31.56 → 29.10 | 22.805 → 22.556 | 5.947 → 5.842 |

Visibility is estimated on the Unity side from direct-light controls.
[Plan 0204](../plans/0204-directional-shadow-pcf.md#image-protocol) fixes the
support and units. These exploratory values informed the proposed bounds.
An actual build with fresh histories still needs independent verification.

The 1,297 matched, fully shaded pixels of the 02 road sample kept their
30.75 RGB8 error. Changing the environment reflection direction and a
material-specific BRDF weight reduced it to 25.50 but increased whole-frame
HDR error in every view. Bypassing SSGI composition raised whole-frame
RGB8 error in all three views. Keep both investigations separate.

## Goals

- Reduce errors along the edges of existing shadows across all three views.
- Preserve authored coverage, old content and direct control over the cost.

## Non-Goals

No cascades, map resizing, camera tracking, new casters or receivers,
point-shadow change, per-material override, artist radius, alternative
renderer, environment adjustment, GI change or automatic scene migration.

## Requirements

### Functional

**R1. Authoring.** Expose reflected `Light.shadowPcf`, Boolean, initially
false. Permit true only on the existing single directional light. Reject
invalid documents atomically. Support setting, resetting, Apply, undo/redo,
save, cooking and independent reopen through existing shared surfaces.
Legacy scenes retain their previous meaning and minimal serialization.
Keep Black background independent and all camera LUT dependencies checked.

**R2. Rendering.** When enabled, take four nearest samples of the existing
directional depth texture and bilinearly weight the four visibility
comparisons as specified in [ADR 0245](../adr/0245-directional-shadow-pcf.md).
Use the same rule wherever Forward or Deferred currently evaluates this
shadow. Attenuate only the existing directional direct term. Keep the
caster pass, outside-volume result, bias, point lights and separate
ambient, specular environment and emissive terms unchanged. Downstream
effects may respond to changed direct light. Respect existing diagnostic
and fallback behavior. A change to effective filtering invalidates temporal
content. Isolated captures must leave live histories intact.

### Non-functional

**R3. Image quality.** Compare against Off in each frozen view. Reduce
horizontal visibility MAE by at least 5% relative and edge RGB8 MAE by
at least 1.0 code value. Neither full-frame RGB8 nor HDR MAE may increase.
Report direct-light error and coverage separately. On stable lit support
at most 0.30% may lose more than 0.01 visibility and none may fall below
0.5. Require exact final RGB8 for the specified 02 controls and exact
linear HDR there except for at most one paint pixel per measured HDR
stage with maximum channel change 0.00005. This exception is limited to
that On versus Off comparison. Inspect motion, thin edges and map borders
with a human reviewer. Existing golden and default comparisons stay intact.

**R4. Compatibility and cost.** With Off keep one in-bounds shadow lookup
and restore original pixels after equivalent history resets. No new GPU
allocation, descriptor, pipeline variant, graph pass or draw. Cap the On
path at four taps. Proposed Windows budget per view is +0.50 ms median
paired change in whole-frame GPU p95 at 1080p on RX 7900 XT. Meet the
separate applicable formal gate and platform checks in the Plan.

## Proposed Design

Store the choice on the light alongside its projection settings. Carry
the effective value in the existing lighting record. Share the comparison
formula across the five current sampling sites. Keep projection and
resource ownership intact.

## Architectural Impact

[ADR 0245](../adr/0245-directional-shadow-pcf.md) specifies the versioned
scene contract, public light value, CPU/shader layout and limited amendment
to [ADR 0072 D-5](../adr/0072-directional-shadow-map-resource-pass-and-pbr-integration.md).
The existing module graph, RHI, Render Graph and transport are unchanged.
Register one shader include dependency in the existing build.

## Alternatives Considered

Reducing the bias increased visibility error in at least one view. Equal
four-tap weights and larger tent kernels increased it on 02. A half blend
with the center tap improved all three but had higher horizontal visibility
error than the proposed kernel in each. See the decision record for costs.

## Testing & Verification Plan

Use the [R1–R4 checklist](../plans/0204-directional-shadow-pcf.md#verification-checklist)
including old/new data, numerical checks, separate Off regressions,
independent captures, motion review and bounded measurements.

## Risks & Open Questions

02 lost more than 0.01 visibility at 468 of 204,819 stable lit pixels.
A single paint pixel changed by 0.00003052 in HDR, with no RGB8 change.
Some initial replay checks failed and recovered on isolated repeats.
The Plan requires disclosure and fresh validation. Review the benefit,
these proposed limits, the Android test device and timing budget together.

## Out of Scope / Future Work

Full-shadow stone color, remaining boundary displacement and diffuse
indirect lighting need separate evidence. Publish revised Bistro scenes
only after reviewing product output.
