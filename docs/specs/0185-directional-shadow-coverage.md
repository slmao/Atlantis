# Spec 0185 — Directional shadow coverage

- **Status:** Approved (effective on merge)
- **Author:** Codex
- **Created:** 2026-12-12
- **Related Plan:** [Plan 0185](../plans/0185-directional-shadow-coverage.md)
- **Approval:** Atlantis maintainer, 2026-12-12, [PR #534](https://github.com/slmao/Atlantis/pull/534).
- **Related ADR:** [ADR 0231](../adr/0231-authored-directional-shadow-coverage.md)

## Summary

Let an author widen the existing directional shadow map and position its
depth interval farther toward the sun. Keep every previously representable
scene on its existing projection until edited.

## Motivation / Problem Statement

In the registered Bistro Unity exterior, the scooter road at pixel (210,721)
falls outside the map in Y. At (400,733) the receiver is inside, but the
nearest opaque obstruction is about 4.09 m beyond the sunward plane. Both
draws exist. The current 1.50 m offset limit cannot admit the second caster.
Widening alone leaves both probes lit. Translating too far cuts off receivers
under the arcade. A controlled single-map replay can cover both points and
the nearby terrace without changing the sun, materials or scene transforms.

## Goals and non-goals

Use the same applied light in all consumers of the directional map. Keep
the solution independent of scene names, cameras and material tuning.
Cascades, automatic fitting, filtering, resolution, bias adjustment,
point-light shadows and lighting calibration are outside this change.

## Requirements

### R1 — Authoring and persistence

Expose **Shadow Width (m)** (`Light.shadowWidth`, finite float, inclusive
16–32, default 16) alongside **Shadow Depth Offset (m)** (existing
`shadowDepthOffset`, inclusive 0–8, default 0) for directional lights.
Values are independent. Point lights require both defaults. An author may
reset both and change kind in one transaction. Reject invalid combinations
atomically. Use normal schema-driven editing, Apply, undo/redo, Save and
reopen. Keep selection among multiple lights unchanged.

Use the compatibility contract of [ADR 0231](../adr/0231-authored-directional-shadow-coverage.md).
Writers select the existing format for all old combinations. Preserve the
previous strict bounds for old serialized versions.

### R2 — One shared projection

Use the selected directional light's width for both axes of the fixed,
origin-centered square. Keep the basis and 29.9 m depth span. Translation
toward the light moves both planes equally. Retain the previous arithmetic
at width 16 and every previously legal offset, including the zero path.
Caster and receiver must agree for Forward, Deferred, the reflected view
where used, ordinary captures, headless rendering and both sides of the
directional diagnostic. The no-caster control must retain its original
lighting. A changed effective projection must invalidate affected temporal
history through the existing content-change path.

Keep the Vulkan RenderGraph pass, 1024² D32 image, nearest lookup,
normalized bias 0.0015, draw eligibility and existing resource lifetimes.
Add no GPU allocation, descriptor, shader variant, draw or pass. Retain
existing Windows and Android routes. No platform-specific Renderer logic.

### R3 — Demonstrate coverage and disclose costs

Use the same 32 m width and 8 m offset in all three exterior views at
1920 × 1080. Keep the registered geometry, direction, light power, IBL,
exposure, lens and post settings fixed. At 02 the two road probes must
receive actual caster shadows, also after a 0.25 m camera-right translation.
The pre-output HDR and displayed RGB8 of the fixed paint, sunny paving and
menu controls must be identical to the matched original. Main depth and
opaque records stay byte-identical within each stationary camera pair.

For each locked view compare the common valid ground mask against the
registered Unity hard-shadow proxy. Proposed minimum shadow IoU is 0.96
for 01 and 02 and 0.90 for 03. Report boundary distances, false shadows,
full-frame HDR and output errors, and the same-surface disagreement after
translation. Inspect coarser edges and newly lost far casters with a human
reviewer. Reject clipped control shadows, visible new acne or objectionable
detachment. Do not fit camera-specific values or compensate with exposure.

### R4 — Default and operating cost

Resetting to 16 m and zero must restore each base output exactly. Retain
legacy nonzero-offset coverage, existing lighting goldens and both delivered
daylight views. Verify the formal performance policy and inspect enabled
raster cost separately as specified in the Plan.

## Proposed Design

Extend the authored directional light and its existing projection extraction.
The Runtime computes the projection once per relevant view and passes
matching constants to the existing consumers.

## Architectural Impact

The scene formats, reflected data, World light value and Runtime extraction
contract change. [ADR 0231](../adr/0231-authored-directional-shadow-coverage.md)
records the compatibility and fixed-extent policy. No new module boundary,
dependency, ownership, threading, RHI, Remote verb or build change.

## Alternatives Considered

[ADR 0231](../adr/0231-authored-directional-shadow-coverage.md) compares
a global resize, a larger depth span, a translation alone and cascades.

## Testing and verification

[Plan 0185](../plans/0185-directional-shadow-coverage.md) maps R1–R4 to scene round trips,
projection math, live and independent captures, Vulkan and cost checks.

## Risks and open questions

A 32 m map doubles texel spacing. An 8 m translation loses 8 m at the far
end. Confirm the proposed ranges, visual limits and sampling budget in the
joint review. The replay establishes feasibility only. Indirect lighting
on the shaded road remains separate work.
