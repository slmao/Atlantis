# Spec 0174 — Zero-intensity point-light culling

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-08
- **Related Plan:** [Plan 0174](../plans/0174-zero-intensity-point-light-culling.md)
- **Approval:** Maintainer, 2026-12-08, [PR #513](https://github.com/slmao/Atlantis/pull/513) and explicit joint authorization.
- **Related ADR:** [ADR 0217](../adr/0217-cluster-eligibility-for-zero-intensity-point-lights.md)

## Summary

Omit exactly zero-intensity point lights from Runtime-built camera cluster
masks. A daytime Bistro fixture retains the night lights at zero intensity.
Their spatial masks currently trigger fragment work even though their direct
lighting contribution is zero.

## Motivation / Problem Statement

The CPU-built masks already remove lights outside a fragment's cluster.
The locked Bistro scooter fixture still assigns 2,525 mask bits to 59 silent
point lights with ranges of 2–6 m. The bar fixture has four positive fills and
serves as an active-light control. The design PR records the same-build
GPU timings and the comparison against a tighter spatial test.

## Goals and non-goals

- Reduce point-loop work in views with retained zero-intensity lights.
- Preserve authored light values, mask bit identities, conservative range
  tests for contributing lights, and transparent receivers.
- Keep the release scoped to the existing CPU list builder. GPU-built lists,
  enable toggles, spatial-grid tuning and shadow rendering changes are outside
  this proposal.

## Requirements

- **R1 · Eligibility.** Runtime-generated cluster masks omit a Point light
  whose applied intensity equals zero, including signed zero. Every nonzero
  light uses the existing conservative association and preserves its authored
  slot and accumulation order. A zero-to-nonzero edit takes effect on the
  first frame that consumes the applied value, including capture and preview.
- **R2 · Image equivalence.** With identical camera, inputs and effect state,
  decoded pixels match the old path. Verify both Bistro poses and a small
  mixed-light case with an opaque and a Blend receiver crossing a point light's
  range. Repeat along a deterministic lateral camera trajectory. Exercise a
  re-enabled light and a different, selected point shadow caster.
- **R3 · Frame cost.** On the Windows reference PC at 1920×1080, the scooter
  fixture must save at least 0.10 ms median paired whole-frame GPU p95, with
  consistent direction across the approved runs. For the all-active bar
  control, allow up to +0.20 ms median paired whole-frame GPU p95 and +0.005 ms
  CPU list-build p95. Report opaque, transparent, whole-frame and CPU list
  timings separately. Run the applicable repository baseline gate unchanged.
- **R4 · Resources.** Preserve the camera uniform layout, mapped-write size,
  descriptor bindings, RenderGraph resource count and device allocation sizes.
  The incremental GPU memory budget is 0 B. The predicate is backend-neutral
  within the existing Vulkan path. This Plan verifies Windows PC.

## Proposed Design

Apply the eligibility rule in the existing per-light loop of the CPU spatial
mask builder, before the range-sphere calculation. Keep the deliberately
all-light fill as a reference and existing conservative fallback. Empty masks
already have defined shader behavior. See the ADR for the exact contract.

## Architectural Impact

ADR 0217 narrows ADR 0122's eligibility contract. The change is internal to
Runtime mask construction and uses the existing module boundaries, threading,
light data, RenderGraph, RHI and scene format.

## Alternatives Considered

The ADR compares tighter range bounds, a fragment predicate and GPU-built
light lists with the selected CPU eligibility check.

## Testing & Verification Plan

Plan 0174 maps the mask invariant, visual comparison, Vulkan validation and
performance checks to R1–R4.

## Risks & Open Questions

The cost benefit depends on how many zero-intensity lights overlap visible
fragments. Scenes containing only active lights are the control for the extra
CPU predicate. Maintainers review the paired limits and run budget together.

## Out of Scope / Future Work

Revisit spatial list refinements if an active-light fixture demonstrates a
repeatable whole-frame bottleneck after accounting for list construction.
