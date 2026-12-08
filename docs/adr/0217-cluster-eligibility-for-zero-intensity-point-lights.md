# ADR 0217 — Cluster eligibility for zero-intensity point lights

- **Status:** Accepted
- **Date:** 2026-12-08
- **Deciders:** Maintainer
- **Acceptance:** Maintainer, 2026-12-08, [PR #513](https://github.com/slmao/Atlantis/pull/513) and explicit joint authorization.
- **Related Spec:** [Spec 0174](../specs/0174-zero-intensity-point-light-culling.md)
- **Related ADRs:** [0122](0122-clustered-light-association.md),
  [0121](0121-point-light-association-model.md),
  [0206](0206-scene-owned-point-shadow-selection.md)

## Context

ADR 0122's spatial association is already useful. Its rule also includes
lights with exactly zero intensity when they overlap a cluster. Bistro's
saved daytime setup keeps the night light entities and their ranges so they
can be edited or relit. Current masks visit these overlapping lights in the
forward fragment loop. The valid direct-light radiance term is proportional
to light intensity. An exact zero term can be excluded before the CPU
calculates sphere bounds. The approved local shadow selection already
requires a positive light intensity to create an effective shadow slot.

## Decision

Refine ADR 0122 D4 for the Runtime's spatial mask builder. An otherwise
spatially eligible light of exactly zero applied intensity needs no bit.
Retain the existing conservative spatial rule for every other point light.
The authored/collected data, original slot numbers, iteration order and
shader formulas stay as defined by ADR 0122 D1–D3. The controlled all-lights
fill remains a valid conservative reference and fallback per D2. The
selection contract in ADR 0206 continues to own shadow eligibility.

## Consequences

- A frame with silent lights avoids their sphere tests and the matching
  fragment loop iterations. The existing UBO and GPU resource footprints
  remain fixed.
- The comparison runs once per point on the frame thread. Scenes with all
  active lights retain the current masks and pay one comparison per light.
  The benefit depends on the visible clusters that formerly contained silent
  lights. The comparison deliberately uses exact zero to preserve all dim
  nonzero lighting.

## Alternatives Considered

- Tighter projected bounds per depth slice reduce false positives, but leave
  silent lights in any cluster they overlap. The two Bistro scenes give
  limited evidence for a broadly profitable spatial change.
- A fragment-side intensity branch would still iterate and fetch the rejected
  indices. Removing their mask bits also saves the list construction work.
- GPU list construction introduces compute work, bindings and synchronization.
  These fixtures expose a cheaper eligibility decision in the existing list.
