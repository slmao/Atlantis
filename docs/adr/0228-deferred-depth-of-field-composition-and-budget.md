# ADR 0228 — Deferred far depth of field, shared continuation and staged allocation

- **Status:** Accepted
- **Date:** 2026-12-11
- **Deciders:** Atlantis maintainers
- **Acceptance:** Atlantis maintainer, 2026-12-11, confirmed acceptance after [PR #527](https://github.com/slmao/Atlantis/pull/527) merged.
- **Related Spec:** [Spec 0181](../specs/0181-windows-deferred-depth-of-field.md)

## Context

[ADR 0216](0216-camera-far-depth-of-field-render-graph.md) uses one RGBA16F
gather output and the existing continuation when one is available.
[ADR 0227](0227-deferred-camera-temporal-history.md) already schedules
Deferred lighting, optional TAA and one Blend continuation. The current
DoF preparation in Runtime treats an existing TAA composition as reusable.
It needs to recognize Deferred's continuation and apply its typed allocation
ledger. At 1080p, allocating DoF while both main depths are retained could
exceed the cap even though the settled resources fit.

## Decision

1. **Insert the existing gather before Deferred Blend.** Use
   `OpaqueRecords` → optional AO → `DeferredResolve` → optional `taa_resolve`
   → optional `depth_of_field` → optional `DeferredBlend` → shared post.
   DoF reads the HDR immediately before it and samples the main D32 with the
   Mask winners. Use the existing point fetch and axis-depth projection terms
   for the matching current raster texel. The depth projection terms are
   unchanged by TAA's x/y jitter. AO may use its separate filtered depth
   without changing the DoF or TAA depth binding. Blur remains outside every
   history texture. Reuse Deferred's single continuation, Blend ordering,
   depth state, and shadow reads. With no Blend, post takes the gather
   output directly. Keep the existing HDR alpha and public output behavior.
   [Deferred continuation](0224-deferred-frame-continuation.md)
   · [Deferred AO depth](0226-deferred-ambient-occlusion-depth-and-composition.md).
2. **Stage the gather image after replacing settled depth.** Use the
   existing Runtime admission key to account for whether DoF needs an image.
   When rebuilding the view, settle old GPU work and retire eligible old
   owners. Prepare the existing D32, material attachments, continuation,
   AO and histories using the current typed caps, charging both depth owners
   while they overlap. After the new sampled depth is ready, release the
   displaced depth and charge the remaining sampled depth once. Use the
   released room to reserve one DoF HDR image before committing the new
   material/route transaction or recording draws. Allocate within the smaller
   of the DoF allowance and remaining peak room. Keep the existing Forward
   path and resource preparation for views that have no Deferred request.
   An admitted view reuses its target across compatible frames. Recompute
   live lens constants without reallocating when the active effect and
   resource key stay the same. Apply the existing TAA reset when a rebuilt
   view replaces its producer or changes path.
3. **Roll back the whole Deferred candidate.** On a typed budget or setup
   refusal, retire uncommitted attachments and restore the existing Forward
   material and depth route before drawing. After the handoff, the candidate
   sampled D32 may become the fallback's sole depth if its extent and usage
   fit. Otherwise retire it before replacing it. Try the authored Forward
   effects within the Deferred-requested budget. DoF setup follows the
   earlier effects and can fall back neutral while keeping them. Preserve
   the camera settings, report the reason and effective effects, and use
   the established retry boundary. [View admission](0223-windows-deferred-view-admission.md)
   · [Allocation policy](0225-deferred-allocation-budget.md).
4. **Give a cold screenshot independent ownership.** Extend the existing
   0180 cold screenshot route for the supported DoF combination. Use
   unjittered current color with DoF active as requested. Allocate one
   private gather output on the admitted Deferred route, borrow the
   screenshot's own sampled main D32 and reuse its sole continuation. No
   history targets are needed. Debit scratch against the actual remainder
   after live and retained ownership. Charge any extra depth and continuation
   needed by the equivalent isolated Forward fallback. Release a failed
   candidate before trying that fallback. If even the necessary fallback
   scratch cannot fit, return the existing capture failure. Live material,
   route, jitter and history do not change.

## Consequences

The table illustrates the high-pressure case on the RX 7900 XT using the
published 0180 filtered-AO/TAA transition and the measured padded size of
one 1080p RGBA16F allocation. These are design estimates until 0181 runs.
[0180 allocation receipt](../images/0180/windows-validation.json)
· [0173 device allocations](../images/0173/implementation/README.md#device-local-allocation).

| Stage | Counted bytes | MiB |
| --- | ---: | ---: |
| Existing pre-DoF set after depth replacement | 130,891,808 | 124.83 |
| Existing live transition, both D32 owners | 140,132,400 | 133.64 |
| Add DoF while still retaining both depths | 156,942,384 | 149.67 |
| Add DoF after retiring the displaced depth | 147,701,792 | 140.86 |
| Room below the unchanged combined cap at that stage | 3,293,152 | 3.14 |

Actual padded factory receipts decide admission. The estimated staged live
peak is the larger of the pre-DoF transition and the later gather allocation.
An independent capture has additional scratch and can refuse at 1080p even
when live rendering fits. Release and retry proofs remain part of acceptance.

## Alternatives Considered

- Allocate during the two-depth transition and raise the peak. That would
  increase the combined pressure beyond the approved bound.
- Blur composed HDR or write in place. Composition pairs transparent color
  with unrelated opaque depth. In-place sampling feeds back the gather output
  against the existing single-producer graph contract.
- Alias a material record or a history image for the gather. That introduces
  new lifetime/synchronization contracts or loses a history consumer to save
  an allocation that fits on the reference machine with staged preparation.
