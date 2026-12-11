# ADR 0230 — Forward planar producer with Deferred Blend continuation

- **Status:** Accepted
- **Date:** 2026-12-11
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer acceptance confirmed on 2026-12-11 after [PR #531](https://github.com/slmao/Atlantis/pull/531) merged.
- **Related Spec:** [Spec 0183](../specs/0183-windows-deferred-planar-reflection.md)

## Context

[ADR 0208](0208-single-pane-planar-reflection.md) defines the 0165 reflected
Forward opaque/Mask pass and a single marked Blend receiver. The Windows
Deferred view introduced by [Spec 0178](../specs/0178-windows-deferred-frame-integration.md)
has its own main D32 and a sorted transparent continuation. On current main,
the Runtime rejects Deferred when the scene has the marker, before
determining whether the pane is visible. The renderer already shares its
Blend draw routine between paths. Its planar dependency currently targets a
pass that would represent opaque records under Deferred. Deferred now also
owns resources for AO, TAA, DoF and SSGI with bounded live/capture lifetimes.

## Decision

1. Retain the existing planar renderer input and opaque Forward donor pass.
   Use the extracted scene before any main camera or Deferred-only draw
   filtering to select mirror donors. Each selected donor must have an
   explicit Forward producer pipeline compatible with the mirror attachment
   set, even when its main material temporarily holds a Deferred writer.
   Decline the entire optional producer on variant failure. Preserve the
   current mirrored camera, clip, aperture, supported lighting inputs and
   producer draw rules in ADR 0208.
2. The mirror pass writes its private HDR and D32 through RenderGraph and
   reads shared directional-shadow inputs where available. An effective
   Deferred frame declares the mirror HDR read on `DeferredBlend` only.
   The pass writes the existing main HDR continuation and reads main D32
   for Blend depth tests. The selected pane uses the existing planar shader,
   projective sampling, Fresnel and alpha. An ordinary pane draw is the
   alternative when the optional input is absent. There is one draw per
   pane and one shared main post chain. Preserve the established Forward
   graph and optical behavior.
3. Reuse the unjittered main camera for mirror preparation and the existing
   screen-coordinate compensation for raster jitter on the receiver. The
   primary sequence is opaque records, optional AO, Deferred lighting,
   optional SSGI, optional TAA, optional DoF, Blend and post. The mirror
   has an explicit dependency before Blend and its own shadow dependency.
   Leave ordering against independent opaque work to the graph. Mirror
   data has no edge into opaque lighting or temporal history. An optional
   mirror decline or recovery leaves the main route and history in place.
4. The Runtime owns optional live and independent capture planar resources.
   Complete staging and charge actual padded HDR, D32 and camera buffers
   before publication. A partial allocation or failed producer/receiver
   preparation returns ordinary glass in the admitted primary view. Keep
   the existing full Forward fallback for mandatory primary-view refusal.
   Attach diagnostics to the effective reflection outcome separately from
   route admission. An independent Deferred capture uses a cold unjittered
   main view and private planar resources, with a bounded decline or
   refusal that leaves live state untouched.
5. Use the existing typed Deferred peak ledger for staged or retained
   mirror allocations. The 8 MiB context allowance is contained in the
   shared 152 MiB peak when SSGI or planar resources are staged or retained.
   The 144 MiB ordinary peak still applies without those resources. Mirror
   admission comes after the primary path and its other admitted effects.
   Retire displaced resources only after their prior use is safe, or count
   the overlap against the shared limit. Charge any capture or Forward
   fallback scratch retained during a Deferred-requested transaction under
   the existing capture accounting. Preserve each earlier effect's own
   budget. Report host readback separately.

## Consequences

### Positive

- Primary Deferred work, its depth and its history are usable with the
  existing mirror and transparent material.
- The three main material attachments, scene authoring and RHI contract
  remain reusable. Existing renderer scheduling can express the resource
  edge at the actual consumer.
- Reflection can decline without changing main route or temporal history.
  The effect has a bounded local cost and isolated capture failure.

### Negative / Trade-offs

- A second scene view still costs an opaque Forward draw set and private
  allocations. The mirror keeps 0165 limitations, including its exclusion
  of Blend, main post and the selected point-shadow input.
- Large apertures and overlap may trigger ordinary glass within the allowed
  joint peak. In that case the feature report must distinguish live and
  screenshot outcomes.
- Jitter compensation and temporary main material variants require targeted
  verification. A mistaken dependency or draw variant can present a
  plausible pane while using the wrong source.

## Alternatives Considered

- **Keep whole-route Forward fallback.** Preserves the current optics but
  prevents the main view from using Deferred whenever a marker is present.
- **Reuse the Deferred light resolve for the mirror.** Would introduce three
  extra reflected material records, depth reconstruction and a second
  resolve. This adds allocation, projection and lighting work without a
  0165 requirement for a different donor result.
- **Read the mirror in opaque resolve.** The receiver is transparent and
  depends on its sorted Blend position and the opaque scene behind it.
  Opaque sampling also puts reflection into histories and opaque effects
  with different ownership.
