# Spec 0168 — Optional screen-space ambient occlusion

- **Status:** Draft
- **Author:** Codex
- **Created:** 2026-12-05
- **Related Plan:** [Plan 0168](../plans/0168-screen-space-ambient-occlusion.md)
- **Approval:** Pending
- **Related ADR:** [ADR-0211](../adr/0211-camera-owned-forward-screen-space-ao.md)

## Summary

Add one default-Off camera setting for screen-space ambient occlusion (AO).
When enabled, visible opaque geometry reduces indirect diffuse lighting in
nearby creases and contacts. Keep the forward lighting path.

## Motivation / Problem Statement

In the Bistro NoDOF DX11 replays, neutralizing the captured AO texture lifts
contact around the terrace planters and the bar stool feet. Restoring AO lowers
mean pre-exposed HDR luminance by 18–29% in the planter samples and 26–56% in
the stool samples. The sunlit paving control changes by 0.47%. The reviewing
PR contains the event references, samples and matched Atlantis views.
Directional and point shadows affect light visibility from those light sources.
Diffuse IBL in Atlantis currently has material occlusion but lacks a visibility
term for nearby visible geometry.

## Goals

- Improve readable contact at the planter bases and bar stool feet with the
  same camera, lighting, materials and exposure within each A/B.
- Give the scene author one camera setting shared by the product Editor,
  runtime and headless/capture paths.
- Preserve the existing rendering and resource path for Off.

## Non-Goals

Global illumination, diffuse color bounce, specular occlusion, off-screen
geometry, alpha-tested and transparent geometry, moving-light shadow changes,
temporal reconstruction, and public radius or strength controls are outside
this slice.

## Requirements

### Functional

- **R1 — Authoring.** Expose `Ambient Occlusion` on Camera as Off/On using the
  existing enum-shaped reflection access and Editor Inspector. Edit, Apply,
  Save and reopen through the regular Editor path. Capture and headless use
  the active scene camera's setting. When the main view is drawn from a
  viewport pose override, the setting still comes from the active scene
  camera and AO uses the actual draw pose and projection. New cameras and
  existing sources without the field resolve to Off. Omit Off in source.
  Preserve compatibility for existing cooked scenes and reject invalid inputs
  under the existing codec rules.
- **R2 — Lighting.** Apply the new term to the eligible main-view opaque PBR
  indirect diffuse term only. Material occlusion caps diffuse visibility.
  Preserve direct lighting, specular IBL, emissive and reflection contributions. Preserve
  legacy shading for masked, blended, unlit and direct-only draws. Glass
  reflection views keep their current rendering. Source saved as On remains
  On if the current backend/device cannot allocate the AO resources. Draw
  that frame through the existing path with one diagnostic per failure episode.
- **R3 — Picture acceptance.** Use the 1920×1080 matched 03 and 04 fixtures
  with locked lights, materials and exposure. Keep the four 04 capture fills
  on and remove the static contact decals from this fixture. Record paired
  original Off, On and restored Off images, matching HDR sample values and
  visibility output. Use geometry-anchored polygons or boxes for a primary
  planter-base sample and a stool-foot sample, plus sunlit 03 paving and
  open 04 floor controls. Lock the Atlantis sample coordinates against the
  baseline before tuning. On must lower mean linear HDR luminance by at least
  4% at each primary contact. Both controls may change by at most 1% of
  baseline HDR luminance. In a controlled direct-only fixture, On must leave
  the direct contribution and final pixels unchanged. Reviewers check both
  full frames and native-size crops for clear contact, clean silhouettes and
  absence of visible halos on open surfaces. Use Unity to verify the
  location and direction of the effect. Its magnitude is reference evidence.
- **R4 — Off.** With the same relevant inputs, the prior release path and the
  new default/explicit Off path must produce pixel-identical output on both
  fixtures and both delivered daytime street corner and terrace cameras.
  Turning On then Off and reopening the saved Off scene must reproduce the
  Off pixels. Off skips AO creation, preparatory draw selection, pass
  registration, AO descriptor work and command recording. Release AO targets
  when the owning context stops using them, using normal in-flight retirement.

### Non-functional

- **R5 — PC performance and memory.** For each Bistro fixture at 1920×1080,
  on the RX 7900 XT Windows/Vulkan reference machine in Release, the median
  of five paired On-minus-Off end-to-end GPU frame p95 deltas must be at most
  **2.00 ms**. Record all pairs and individual GPU pass timings. Incremental
  measured peak device-local allocation must be at most **22 MiB** for one
  active rendering context, including alignment and retirement. With one
  independent same-size capture context present as well, the incremental peak
  must be at most **44 MiB**. Report image payload, measured steady state
  and peak separately. The applicable formal Windows gate uses the existing
  baseline, protocol and tolerances.
- **R6 — Integration.** Windows Vulkan windowed and headless/capture must run
  without Validation Layer errors; exercise resizing, odd extents, target
  allocation fallback, and coexistence with enabled directional shadows,
  local point shadow and planar reflections. Use existing resource types and
  the existing RenderGraph execution path. This proposal uses a Windows-only
  acceptance matrix.

## Proposed Design

Use the full-resolution opaque camera depth pass, half-resolution
finite-radius horizon evaluation, and full-resolution cross-bilateral resolve
in [ADR-0211](../adr/0211-camera-owned-forward-screen-space-ao.md). Reconstruct
geometric normals from camera depth. Sample resolved linear visibility by the
actual camera target pixel when shading eligible draws. The camera supplies
the setting, and the renderer owns derived resources.

## Architectural Impact

[ADR-0211](../adr/0211-camera-owned-forward-screen-space-ao.md) records camera
ownership, optional forward-graph resource/pass boundaries and application at
the material lighting split. A camera scene field and reflected member are
added. Vulkan device/backend interfaces, the RenderGraph executor and
renderer module dependencies keep their existing contracts.

## Alternatives Considered

See the [ADR](../adr/0211-camera-owned-forward-screen-space-ao.md) for the
normal prepass, deferred lighting and post-process alternatives.

## Testing & Verification Plan

[Plan 0168](../plans/0168-screen-space-ambient-occlusion.md) maps R1–R6 to
authoring, shader, visual, Vulkan and performance evidence. Follow the
[testing strategy](../process/testing-strategy.md) for image and golden review.

## Risks & Open Questions

Thin stool legs and viewport edges can lose samples or halo on disocclusion.
HDR effect size depends on how much a sample receives from diffuse IBL. The
fixed radius, depth thresholds and half-resolution filter must satisfy both
contact and control criteria within the PC budget. Reviewers should decide
whether the proposed scope and performance sampling budget are appropriate.

## Out of Scope / Future Work

Temporal filtering, normal or material prepasses, a new AO render-target
format, reflection-view AO, author-adjustable tuning and transparent or
alpha-tested occluders require separate evaluation.
