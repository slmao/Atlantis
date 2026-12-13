# Spec 0195 — Deferred SSGI trace reach

- **Status:** Draft
- **Author:** Codex
- **Created:** 2026-12-13
- **Related Plan:** [Plan 0195](../plans/0195-deferred-ssgi-trace-reach.md)
- **Related ADR:** [ADR 0236](../adr/0236-deferred-ssgi-trace-reach.md)
- **Approval:** Pending

## Summary

Allow a Windows Deferred SSGI ray that ran out of distance in open space to
search farther for a visible matte surface. Give the existing near trace
priority at both trace and composition. Preserve the current fallback on
unconfirmed intersections.

## Motivation / Problem Statement

On matched surfaces, enabling SSGI darkens the Unity Bistro 04 wall by
11.66% and the 05 ceiling by 19.16%. Atlantis changes them by 0.00% and
−0.09%. Respectively 98.75% and 87.0% of the four rays per eligible
half-resolution receiver exhaust the 1.5 m search there. In the Unity
replay, invalidating both GI denoiser histories still produces most of
the mean change. Forcing all samples to fallback as well removes most of it.

The [replay study](../images/0195/README.md) shows that extending every
ray also changes near lighting, increases menu striping and produces
little ceiling improvement. The constrained proposal remains unmeasured.

## Goals

Recover a measurable part of the missing response in both indoor views,
protect short-range bounce and test whether the extra reach justifies its cost.

## Non-Goals

Unity pixel parity, new authoring or scene data, wider thickness limits,
a depth pyramid, new histories, replacing the sky or SH model, reflected
lighting, new passes, Forward changes and Android enablement.

## Requirements

### Functional

- **R1 — Scope.** Only the existing effective Windows Deferred SSGI On path
  may change. Retain the graph, inputs, outputs, eligibility, projection,
  AO weighting, TAA ordering, camera semantics, allocation and fallback rules
  of [Spec 0182](0182-windows-deferred-ssgi.md). Preserve effective Off,
  unsupported routes and Forward exactly.
- **R2 — Visibility.** Follow [ADR 0236](../adr/0236-deferred-ssgi-trace-reach.md)
  for bounded continuation. Only a confirmed, compatible first surface may
  supply a distant sample. Never turn a miss, an edge fade, a failed donor
  or a depth discontinuity into darkening by itself. A foreground blocker
  cannot be skipped to use a brighter surface behind it. Preserve geometric
  rejection, the scene-linear correction bound and the existing signed
  replacement of diffuse lighting. Keep direct, specular and emissive terms.
- **R3 — Near priority and stability.** At identical inputs, every pixel with
  a positive stored near sample anywhere in the original nine-tap footprint
  retains its original composed opaque HDR RGB exactly, including where a
  tap is later rejected. With no accepted near or distant input return the
  original HDR exactly. No new bands, silhouette leakage, disocclusion
  trails or unstable transitions on human review. Keep the 0182 motion,
  exclusion, screenshot isolation and Off guarantees.
- **R4 — Benefit.** Use the frozen [areas and procedure](../images/0195/README.md).
  With AO active and TAA off, reduce the absolute gap to Unity's signed
  On/Off change by at least 1.0 percentage point on 04 wall and 0.5 on
  05 ceiling relative to the measured implementation base. Increase effective
  coverage by at least 5 percentage points on each, with new corrections
  traceable to confirmed hits. Keep the absolute gap on 02 menu, 03 awning,
  04 wood and 05 corner within 0.25 points of baseline or improve it.
  Maintain the 0171/0182 receiver and bright controls. At delivery settings
  keep each indoor full-frame RGB8 MAE to Unity within 0.10 code value
  of baseline or improve it. No retuning of lighting, exposure, LUTs or masks.

### Non-functional

- **R5 — Cost.** No new images, buffers, bindings, graph nodes, dispatches,
  scene traversals or persistent state. On the RX 7900 XT at 1080p,
  propose at most +0.50 ms median paired whole-frame GPU p95 in every
  Plan 0195 group against the same effective SSGI On base. Keep the
  existing 0182 allocation limits.
  The formal Windows gate remains independent.

## Architectural Impact

ADR 0236 partially supersedes the shared trace bound of
[ADR 0214](../adr/0214-forward-diffuse-indirect-composition.md) and its
Deferred adoption in [ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md).
It specifies a private signal convention between two Deferred shaders.
No API, module, build, dependency or serialized format changes.

## Alternatives Considered

See ADR 0236 for the measured limits of changing global settings and the
trade-offs of temporal reconstruction.

## Testing & Verification Plan

[Plan 0195](../plans/0195-deferred-ssgi-trace-reach.md) maps R1–R5 to
static captures, motion, GPU fixtures, validation, regression and timing.

## Risks & Open Questions

Thin foreground surfaces and long steps can create false intersections.
Conservative rejection can also leave too little useful signal. The review
decision covers both continuation limits and the proposed quality and cost
thresholds. A failed trial must remain a negative result.
