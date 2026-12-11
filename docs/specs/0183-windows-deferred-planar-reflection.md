# Spec 0183 — Windows Deferred with single-pane planar reflection

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-11
- **Related Plan:** [Plan 0183](../plans/0183-windows-deferred-planar-reflection.md)
- **Approval:** Maintainer joint approval and design merge confirmed in [PR #531](https://github.com/slmao/Atlantis/pull/531) on 2026-12-11.
- **Related ADR:** [ADR 0230](../adr/0230-deferred-planar-reflection-continuation.md)

## Summary

Admit the existing planar receiver on eligible Windows Vulkan Deferred views
as a separate [Plan 0175](../plans/0175-optional-deferred-rendering.md) Slice 3
delivery. Render the mirror camera through the existing Forward pass. Sample
that result when the selected pane is drawn in the Deferred Blend continuation.

## Motivation / Problem Statement

Main at `37534e26` runs the locked Bistro terrace with unmarked glass in
Deferred. The same Deferred request with the delivered receiver marked reports
`effect-planar` and runs Forward. That refusal also applies when the marked
pane is outside the view. The current renderer already has a Forward mirror
producer and a shared Blend draw routine that can bind the planar receiver.
The Deferred graph needs the mirror HDR dependency at its actual consumer, and
the Runtime needs to admit that optional resource independently.
[Current route check](../../src/runtime/src/deferred_frame.cpp)
· [Producer and Blend continuation](../../src/renderer/src/renderer.cpp)
· [Delivered optical controls](../images/0165/verification.md).

## Goals

- Preserve [Spec 0165](0165-single-pane-planar-reflection.md) authoring,
  reflected geometry, Fresnel replacement, transparent sorting and transmission.
- Keep the eligible primary view Deferred with or without the planar result.
  Preserve the already supported opaque effects, temporal history and post.
- Bound the additional allocation and measure the full cost at the two
  delivered terrace poses.

## Non-Goals

Additional receivers, reflected transparent surfaces, recursive reflections,
new artist controls, material or scene schema changes, changes to the awning
or other Bistro assets, and Android validation are outside this Windows slice.
The existing SSGI + DoF combination continues to use its established fallback.

## Requirements

### Functional

| ID | Requirement |
| --- | --- |
| **R1 · Route and authoring** | The existing marker selects at most one eligible Blend pane. Requested Deferred remains effective with the marked pane active, unmarked, offscreen, or otherwise ineligible, provided the main view is eligible. Default and explicit Forward keep the existing behavior. Apply, Save, reopen and viewport pose override retain the established marker semantics. Report requested and effective rendering path and the separate planar disposition for live and capture views. |
| **R2 · Rendering contract** | The reflected camera uses the existing unjittered pane solution and Forward opaque/Mask variants, with isolated aperture-sized RGBA16F and D32. Preserve the retained-plane clip, handedness, reflected culling, directional shadow and environment rules of 0165. The selected pane draws once in sorted Deferred Blend over authoritative main D32 after opaque effects, using the mirror HDR as a sampled resource. Preserve 0165 Fresnel, alpha, transmission and IBL fallback. A shared-material Blend object without the mark retains ordinary shading. |
| **R3 · Picture** | Use both locked 1920 × 1061 terrace poses at EV +2.10. With other effects Off, require equal same-pose Forward/Deferred reflected D32 and HDR at valid mirror pixels and matching mirror crop/projection. On an analytic marker control, the visible reflected landmark must land within 2 output pixels of the pane-projected ray at each pose. Across the Bistro poses require the documented direction of facade parallax, awning occlusion at the upper probes, and visible curtains and furnishings through the pane. Preserve the receiver's material alpha and exact display RGB outside the receiver coverage within each path. |
| **R4 · Temporal and post ordering** | With AO and TAA active, also admit planar reflection with either SSGI or DoF when resources fit. The main opaque HDR and D32 consumed by those effects are independent of mirror visibility. TAA history remains pre-Blend. Use the existing receiver sampling compensation for current raster jitter. A change to planar effectiveness alone must preserve live opaque history and sequence. Ordinary cut, reload, and effective path or opaque-effect resets retain their approved semantics. Apply post once to the completed main frame. |
| **R5 · Failure, recovery and capture** | Decline the reflection when its resources or variants cannot be prepared, release partial resources, and draw the ordinary pane in the otherwise eligible Deferred frame. Preserve the authored marker and recover at the existing useful retry boundary. A mandatory main-view admission failure uses the existing whole-route fallback. An independent Deferred screenshot uses cold opaque history semantics and private planar resources. It may omit reflection first, take the existing whole-route fallback, or refuse the request if its mandatory resources cannot fit. Screenshot success or failure leaves the next live route, planar state, history and output unchanged. |
| **R6 · Off compatibility** | Match pre-change decoded RGB exactly under the same actual path and temporal phase for both terrace poses and the two delivered default-Forward day views. Compare representative opaque HDR and D32 at the same path. When the marker is absent, restored, or reopened Off, add no reflection classification, allocation or graph work. An offscreen or declined marked pane produces the same current frame as ordinary glass at the same path, camera and opaque history phase. |

### Non-functional

- **R7 · GPU.** Propose a **+2.00 ms** limit on the median paired whole-frame
  GPU p95 increment in each of the four Windows RX 7900 XT groups in Plan 0183.
  Report the mirror pass, the Blend continuation and the whole frame separately.
  Run the applicable default-Forward Windows gate independently under its
  existing baseline and tolerance.
- **R8 · Allocation and Vulkan.** Propose at most **8 MiB per planar context**
  in actual padded mirror HDR, D32 and two camera-buffer allocations, and a
  **152 MiB joint peak** when SSGI or planar resources are staged or retained.
  Keep the **144 MiB** ordinary Deferred ceiling when neither is present.
  Use the existing typed allocation receipts for committed and released
  resources, including resize overlap and independent screenshots. Publish the
  peak and its contributors. Run affected live, headless and fallback routes
  cleanly with Vulkan Validation Layers.

## Proposed Design

Resolve the main view through the existing Deferred stages. Build the planar
donor set from the scene extraction using the reflected aperture and select
explicit Forward donor pipelines. Publish the mirror HDR to the existing
transparent receiver only after its resources and bindings are ready.
When the optional work declines, continue through ordinary Blend with the
same main view resources. [ADR 0230](../adr/0230-deferred-planar-reflection-continuation.md).

## Architectural Impact

[ADR 0230](../adr/0230-deferred-planar-reflection-continuation.md) records the
Forward producer to Deferred Blend dependency and bounded Runtime ownership.
The proposal reuses scene controls, renderer inputs, and the RHI allocation
contract. Vulkan remains the sole backend.

## Alternatives Considered

Full Forward fallback, Deferred shading for the mirror camera, and planar
sampling during opaque resolve are compared in
[ADR 0230](../adr/0230-deferred-planar-reflection-continuation.md#alternatives-considered).

## Testing & Verification Plan

[Plan 0183](../plans/0183-windows-deferred-planar-reflection.md) maps each
requirement to locked image, replay, persistence, failure, Vulkan or
performance evidence.

## Risks & Open Questions

The terrace awning already intersects upper reflection rays. Its coverage
against the ORCA image is a separate scene difference. Preserve the current
geometry and identify those rays during review.
[Spec 0165 image evidence](../images/0165/verification.md).

The largest valid aperture or a simultaneous capture can exceed the joint
limit. The proposed budget prioritizes previously admitted main-view work.
The delivered apertures measured about 2.91 and 3.72 MiB in mirror attachments.
The latter added to the previously documented 1080p DoF and SSGI stress peaks
would yield about 144.6 and 149.1 MiB respectively before the mirror camera
buffers. These are sizing estimates. Committed allocations and transition
peaks will be measured on the candidate.
[Mirror allocation receipts](../images/0165/windows-capture-allocations.txt)
· [DoF verification](../images/0181/README.md)
· [SSGI verification](../images/0182/README.md).

## Out of Scope / Future Work

Multiple panes, richer mirror-view lighting and broader effect combinations
require separate review.
