# ADR 0236 — Bounded continuation for Deferred SSGI

- **Status:** Proposed
- **Date:** 2026-12-13
- **Deciders:** Atlantis maintainers
- **Acceptance:** Pending
- **Related Spec:** [Spec 0195](../specs/0195-deferred-ssgi-trace-reach.md)
- **Partially supersedes on acceptance:** [ADR 0214 D2](0214-forward-diffuse-indirect-composition.md) as adopted for Deferred by [ADR 0229 D1](0229-deferred-ssgi-inputs-and-lifetime.md)

## Context

The current half-resolution trace cannot distinguish running out of range
from a rejected first surface at composition time. Extending all four rays
from the origin also moves the original depth samples. The existing
cross-shaped reconstruction means even an unchanged near result can be
perturbed by a new neighbour. The [four-view study](../images/0195/README.md)
isolates these effects from changes to the authored scene.

## Decision

1. **Keep the near pass within the existing trace shader.** Retain all
   four original directions, sample locations, donor checks, weights and
   reduction. If any ray has positive weight, keep the near result, even
   when a later fade or storage conversion removes its confidence. Preserve
   rejection at camera and screen exits. Track which rays ended the search
   in front of valid depth at the 1.5 m limit with no earlier blocker.
   Do not restart a terminated ray or continue through clear depth.
2. **Bound additional work.** Only when the receiver has no near hit, continue
   up to two such directions from their last clear-in-front sample in the
   same fragment pass. Select deterministically using the
   existing spatial phase and a stable direction order. No frame rotation.
   Per continued ray allow at most 12 extra traversal D32 probes, including
   refinement, up to 6 m from the original ray origin. The total traversal
   bound is 72 probes per half-resolution receiver, excluding the existing
   normal reconstruction loads, which must be counted separately in review.
   Use at most one candidate donor normal evaluation per continued ray.
3. **Prove the crossing.** Stop at the first sampled transition from in
   front of a surface to on or behind it. Refine within that bracket only.
   Reject clear, nonfinite or off-screen samples, incompatible depth steps
   and unconfirmed brackets. Require the final bracket to pass the
   existing composition depth and plane continuity bounds, a positive separation within the
   existing thickness rule on the far side, and the original donor, facing,
   material, fog and edge tests. Reject ambiguous silhouettes. Never search
   behind a failed transition. Keep the current radiance cap. Apply distance
   falloff to zero at 6 m, with the original 0.5 confidence ceiling.
4. **Preserve near priority.** Keep the same half-size RGBA16F resource.
   In Deferred only, positive alpha remains near confidence, zero means
   absent, negative alpha encodes the negative of distant confidence.
   Both signed zeros are absent. RGB retains the incident-light convention.
   During the existing nine-tap gather, detect any positive alpha in bounds
   before receiver-specific rejection. In that case run the original near
   reduction, treating negative entries exactly as empty entries, including
   their original kernel normalization. Otherwise reconstruct distant
   samples using absolute confidence, the same surface tests and the same
   bounded diffuse-only correction. Never add the two estimates. Keep
   Forward unchanged. No new sampler, attachment, pass or history.

## Consequences

### Positive

A long query can only fill a previously unsupported footprint. The original
near lighting and rejection semantics remain independently testable. The
existing RenderGraph order and resource lifetime remain valid.

### Negative / Trade-offs

More divergent D32 reads, a second confidence class and increased register
pressure may exceed the frame budget. Requiring a continuous visible surface
will reject some actual intersections. Screen-space data cannot prove
visibility between samples or behind the camera. The distant estimate can
still expose the fixed spatial phase. Reject a result with visible bands
or insufficient benefit.

## Alternatives Considered

- **Keep the current result.** Prefer this if the trial misses its targets.
- **Global distance, steps or gain.** Increasing both reach and step count
  made the menu response worse. Removing the correction cap cannot light
  regions without samples. Widening thickness risks crossing silhouettes.
- **Change fallback or cache history first.** Unity's two temporal filters
  substantially retain earlier lighting, but the measured mean separation
  survives a replay with invalid GI filter history. Its reflection atlas
  made no measured contribution in these four reproject dispatches.
  Independent history or hierarchical depth would add separate resource,
  reprojection, reset and validation decisions.
