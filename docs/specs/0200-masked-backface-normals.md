# Spec 0200 — Masked backface normals

- **Status:** Draft
- **Author:** Codex
- **Created:** 2026-12-15
- **Related Plan:** [Plan 0200](../plans/0200-masked-backface-normals.md)
- **Related ADR:** [ADR 0241](../adr/0241-masked-backface-normals.md)
- **Approval:** Pending

## Summary

Let a normal-mapped cutout explicitly mirror its normal component on a
back-facing fragment. Preserve present behaviour for every existing asset.

## Motivation / Problem Statement

Bistro Unity renders both sides of foliage cards. In the 02 scooter capture,
the depth prepass clips the hedge, then the GBuffer shader uses the face
input with a (1, 1, −1) backface multiplier. Atlantis keeps the same basis
on both faces. Its converted glTF carries the cutoff but loses the shading
policy. The current importer would also drop a generic double-sided flag.

On matching triangles in 12 draw pairs across 01–03, changing only the
backface normal term in replay reduced mean backface error from 155°, 141°
and 139° to 6°, 12° and 11°. Different covered triangles still cause errors
near silhouettes. A cutoff or a material name cannot identify the intended
shading policy.

## Goals

- Preserve an explicit artist choice through cooking, loading and rendering.
- Keep primary Deferred and Forward shading consistent, including fallback.
- Verify on identical surfaces independently of coverage and colour grading.

## Non-Goals

No changes to culling, winding, vertex transforms, tangent handedness, UVs,
mip filtering, coverage, shadow casting, AO eligibility, Blend, transmission,
SSS, or editor controls. No automatic Unity or glTF material inference.

## Requirements

### Functional

- **R1 — Explicit opt-in.** Support the native source, metadata and cooked
  contract in [ADR 0241](../adr/0241-masked-backface-normals.md) for plain
  PbrDirectLit Mask materials with a normal map. Reject malformed, unsupported
  or inconsistent declarations before GPU use. Previously supported inputs
  keep their existing bytes, dependencies, defaults and rejection rules.
- **R2 — Stable delivery.** Carry the choice through the material schema,
  catalog, realization and any copies or rebindings. Preserve it for direct
  and environment lighting, renderer fallback, independent captures and
  the Deferred opaque probe. Keep Opaque-only diagnostics closed to Mask.
  Reloading the same cooked catalog reproduces the choice.
  No inference from alpha cutoff, texture, asset name, or scene identity.
- **R3 — Shading.** Build the original orthonormal T, B, N first. For an
  enabled raster backface evaluate the existing normal-map function with
  T, B and −N. Preserve the sampled X and Y terms. Use the resulting normal
  wherever the unmodified shading normal was used. Keep the existing path
  for front faces and disabled materials. Respect the rasterizer result
  under reflected transforms without a second determinant adjustment.
- **R4 — Isolation.** On a fixed capture the enabled and disabled material
  must produce identical depth, coverage, base colour, material class,
  factors and emissive data. Front and non-target shading normals must be
  unchanged. Lighting, indirect contributions and temporal output can
  respond to a changed backface. Returning to the original material with
  matched history must restore the original output.
- **R5 — Demonstrated benefit.** On each locked 01, 02 and 03 shot, use the
  same preselected corresponding backface samples for both states. Require
  a nonempty sample, at least 75% lower mean angle to Unity and lower final
  RGB8 mean absolute error there. Require no increase in whole-frame RGB8
  error. Report differing coverage separately. Human review covers motion,
  leaf edges, colour and any changes outside the selected foliage.

### Non-functional

- **R6 — Cost and portability.** Keep the 112-byte standard PBR push range,
  existing shader variants, render passes, attachments, bindings, draw count
  and GPU allocations. No per-frame material scan. Require clean Vulkan
  validation, platform build and regression checks, and the applicable
  performance gate under the existing policy. Windows exercises both
  paths. Android retains its existing path and capability limits.

## Proposed Design

[ADR 0241](../adr/0241-masked-backface-normals.md) defines a versioned
material choice and one draw constant. Use the existing fragment-facing
input available in Vulkan. Exercise native material copies in an isolated
Bistro catalog so that reimport remains reproducible.

## Architectural Impact

Changes the Asset System material format and reflection contract, Renderer
material API and a private shader constant. No new module dependency, RHI
operation, allocation owner, thread, protocol or backend. The decision
requires acceptance of ADR 0241 before implementation.

## Alternatives Considered

The ADR evaluates deriving the choice from coverage, flipping the entire
normal and editing mesh data.

## Testing & Verification Plan

[Plan 0200](../plans/0200-masked-backface-normals.md) maps R1–R6 to
round trips, refusal tests, GPU controls, paired captures and release gates.

## Risks & Open Questions

Thin cards frequently expose another leaf after a subpixel projection
change. Matching depth alone cannot isolate the normal response. Cross-device
facing conventions and diagnostic shader copies also need explicit checks.
Review the proposed format scope and R5 thresholds together.

## Out of Scope / Future Work

An import mapping for authored face modes, materials without normal maps,
packed maps and alpha-sampling parity require separate evidence and review.

## R6 revision for PR 575

On 2026-12-17 the maintainer directed that Android acceptance be deferred
for [PR #575](https://github.com/slmao/Atlantis/pull/575). This revision
moves the strict Android build and applicable device checks to the
[Android follow-up in Plan 0200](../plans/0200-masked-backface-normals.md#android-follow-up-for-pr-575).
They remain outstanding when the Windows implementation merges. The
[recorded build failure](../images/0200/README.md#final-verification)
remains a failure. No Android readiness claim follows from this merge.

Only the timing of Android acceptance changes. R1–R5, Windows checks,
Android capability limits, warning policy and ADR 0241 remain unchanged.
