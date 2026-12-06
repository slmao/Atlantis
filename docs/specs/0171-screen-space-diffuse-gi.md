# Spec 0171 — Optional screen-space diffuse indirect lighting

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-06
- **Related Plan:** [Plan 0171](../plans/0171-screen-space-diffuse-gi.md)
- **Approval:** Maintainer approval and design merge, 2026-12-06 ([PR #507](https://github.com/slmao/Atlantis/pull/507))
- **Related ADR:** [ADR 0214](../adr/0214-forward-diffuse-indirect-composition.md)

## Summary

Add camera-owned, default-Off screen-space diffuse indirect lighting (SSGI) to
the forward Vulkan renderer. Use visible surfaces for one short-range diffuse
bounce. Reduce the contribution when screen evidence is weak and retain the
scene's existing diffuse fallback when there is no usable hit.

## Motivation / Problem Statement

The true Unity HDRP volume switch at the locked Bistro 02 and 04 cameras changes
the balance between indirect lighting and its fallback. In linear HDR before TAA,
the menu face darkens by 2.27%, the bar fascia by 15.82%, and directly sunlit
stone changes by 0.52%. The older 70.8% replay shader substitution only identified
a signal path. The scene-wide colour gap and the outdoor lack of fill cannot be
attributed to SSGI by these captures. The Atlantis bar fixture has the four
capture fills and no scene environment. It can gain visible bounce, but lacks
the equivalent pre-existing diffuse fallback that HDRP can replace. See the
[locked views, captures and measurements](../images/0171/README.md).

## Goals

- Improve the local distribution of indirect diffuse light where visible, matte
  surfaces supply a plausible bounce. Preserve direct lighting and specular.
- Make confidence and fallback observable on a short camera slide and at a
  viewport exit. Preserve the exact default-Off output and resource path.

## Non-Goals

Baked GI, light or reflection probe authoring, off-screen tracing, multiple
bounces, specular reflections, GI on blended surfaces or planar reflection
views, a new deferred pipeline or GI history, and Android acceptance this round.

## Requirements

### Functional

- **R1 — Authoring.** Add a reflected `Camera.screenSpaceDiffuseGi` Off/On enum
  using the existing Inspector, Apply, save and reopen path. Older sources and
  cooked scenes default to Off. Omit Off from source, reject unknown enum values,
  and use the active scene camera preference under a viewport pose override.
- **R2 — Lighting.** On the main view, preserve the direct, specular, emissive and
  sky terms. For supported opaque and alpha-tested diffuse PBR materials, blend
  the existing diffuse fallback toward one screen-space bounce using bounded
  hit confidence. AO and material occlusion weight the same diffuse term once.
  Reuse existing material sampling. Every other main opaque depth winner masks
  any record underneath. Transparency, planar reflections and Editor overlays
  use existing lighting paths. Compose before TAA and bloom.
- **R3 — Reliability.** Invalid or unconfirmed hits contribute zero, and a miss or
  unsupported receiver returns legacy HDR. Reduce confidence at screen edges
  and disocclusions. Unsupported attachments or partial allocation failure keep
  the On preference and fall back to the entire Off frame. No dedicated GI
  history or indexing survives a cut, capture or resize. TAA may keep its own
  existing history, with normal camera-cut semantics and reset when usable SSGI
  state changes.
- **R4 — Image acceptance.** On locked 02 and 04 at 1920×1080, log the RGB and Y
  of receiver, directly lit controls and the isolated diffuse correction in
  scene-linear HDR. Keep the four interior fills. In each receiver box require
  a geometry-consistent contribution on at least 10% of pixels with absolute
  correction over 1% of that box's median Off Y, above the scene's Off repeat
  noise. This is a coverage floor, with human review of sign, scale, and spatial
  shape. Require ≤3% mean HDR Y change on the fixed bright stone and fill-lit
  wall controls. Keep the menu legible and preserve bar wood grain. Review the
  bar with the measured HDRP signed change and Atlantis's different fallback in
  mind. In a two-surface control, moving a lit matte donor into view must produce
  directional coloured bounce while a wall between the surfaces blocks it.
  Use a second case with existing diffuse IBL to show a lower visible estimate
  can reduce only that contribution.
- **R5 — Motion, fallback and Off.** Track 02 menu edge and 04 bar/stool edge
  during a locked slow lateral slide and hold. With TAA Off, the first fully
  uncovered sample with no valid hit must match the same-pose fallback within
  one linear HDR half-float ULP. No correction may cross a depth-rejected edge.
  With TAA On, the one-frame cut must match a cold frame; by held frame 8,
  at most 5% of the tracked pixels may differ from the last-eight-frame median
  by over four 8-bit luma levels and no persistent trails may remain on review.
  In a separate wider slide keep the receiver visible while the donor leaves
  the viewport. Verify edge fade and return to existing lighting. Explicit Off,
  absent, restored and reopened Off must match merged-main decoded RGB exactly
  in both locked views and both delivered daytime views. Repeat the locked Off
  checks with AO and TAA On using matching context and frame index. Off records
  no GI pass, auxiliary attachment or per-draw material selection and allocates
  no GI image.

### Non-functional

- **R6 — Windows PC budget.** On RX 7900 XT at 1920×1080, median paired
  whole-frame GPU p95 increment ≤**2.50 ms** per locked view. Report main opaque,
  trace, diffuse composition, and any included blend draws separately. Run the
  applicable formal Windows gate with unchanged baseline and policy.
- **R7 — Memory and validation.** At 1920×1080, additional actual device-local
  allocation ≤**64 MiB** in one active context and ≤**160 MiB** peak with an
  independent capture and resize in flight. Measure incremental allocations
  against equal AO/TAA configurations. Vulkan validation must be clean across
  On, Off, odd extents, resize, switches and resource fallback.

## Proposed Design

Extend the enabled forward opaque pass with two auxiliary material records.
Reconstruct geometric normals and contact depth from its existing sampled D32.
Trace bounded rays at half resolution against current depth and use the current
opaque HDR as the donor signal. Filter and compose the signed correction in
full-resolution HDR before TAA. See ADR 0214 for attachment layout and order.

## Architectural Impact

[ADR 0214](../adr/0214-forward-diffuse-indirect-composition.md) proposes ordered
colour attachments for the enabled opaque pass and frame-context ownership of
transient images. It records the choice to avoid a separate material replay and
history. Existing frame and module ownership, graphics backend and submission
rules continue to apply.

## Alternatives Considered

See ADR 0214 for trade-offs between two narrow forward outputs, geometry replay,
an additive HDR filter and a reprojected history path.

## Testing & Verification Plan

[Plan 0171](../plans/0171-screen-space-diffuse-gi.md) defines the schedule,
verification cases and measurement stop conditions.

## Risks & Open Questions

Strong screen-edge losses, donor specular contamination and low-confidence
surfaces can limit useful coverage. The current bar pack lacks HDRP's material
and ambient balance. Per-view colour matching requires its own lighting work if
fixed-input SSGI cannot improve the fascia. The implementation is eligible for
human merge only after the image and cost checks above.

## Out of Scope / Future Work

Specialized donor radiance, motion-guided GI accumulation, a depth pyramid,
and a world-space fallback beyond Atlantis's existing diffuse lighting.
