# ADR 0227 — Reuse camera temporal history on the Windows Deferred path

- **Status:** Accepted
- **Date:** 2026-12-11
- **Deciders:** Atlantis maintainers
- **Acceptance:** Atlantis maintainer, 2026-12-11, during the joint Spec/Plan 0180 authorization following [PR #525](https://github.com/slmao/Atlantis/pull/525).
- **Related Spec:** [Spec 0180](../specs/0180-windows-deferred-temporal-antialiasing.md)

## Context

The current Deferred route refuses a TAA request. Deferred writes winning
Opaque/Mask depth into sampleable main D32 and lights its three material
records into opaque HDR. Its optional Blend continuation follows immediately.
Forward TAA already has a RenderGraph resolve, a read of the jittered main
depth and two HDR histories, with a continuation after the temporal stage.
AO on Deferred either samples main D32 or renders filtered opaque-only
depth. The latter can contain the surface behind a covered Mask pixel and
cannot serve as that pixel's reprojection depth.

## Decision

1. **Reuse the 0170 temporal stage and the 0178 continuation.** On an admitted
   live view, declare `OpaqueRecords`, optional existing AO, `DeferredResolve`,
   `taa_resolve`, optional `DeferredBlend`, then the shared output chain.
   Sample current opaque HDR and the same main D32 used by Deferred lighting.
   The temporal shader uses its existing camera reconstruction, neighborhood
   clamp and depth rejection. It writes the next RGBA16F history with private
   log-depth alpha. `DeferredBlend` consumes resolved RGB and uses the
   existing continuation attachment, with the original shadow resource reads
   and main D32 loaded read-only. Reuse the TAA RGB copy with destination
   alpha one for this continuation, keeping the existing Blend material alpha
   and blend factors. With an empty Blend list, post consumes resolved RGB
   directly. History alpha stays private in either case. Off uses the current
   graph and bindings. [ADR 0213](0213-camera-depth-reprojected-temporal-history.md)
   · [ADR 0224](0224-deferred-frame-continuation.md).
2. **Use one raster grid and keep AO depth selection distinct.** Keep existing
   jitter amplitude and phase sequence. Derive GBuffer clip transforms,
   Deferred lighting reconstruction, TAA's current inverse and AO raster and
   reconstruction from the same actual projection. Keep the prior history
   grid unjittered and shadow fitting stable. If AO uses filtered depth, keep
   both depth inputs. For TAA On, base the AO depth-mode choice and caster
   culling on a frustum that covers all jitter phases and the cold sample.
   This conservatively includes potential Mask/passthrough contributors near
   the viewport boundary without cycling the allocation key with each phase.
   Preserve the receiver classification and diffuse-only composition from
   [ADR 0226](0226-deferred-ambient-occlusion-depth-and-composition.md).
3. **Admit the whole view and key one history by its actual producer.** Runtime
   prepares the shared temporal pipelines and history pair as part of the
   candidate before enabling jitter and committing Deferred materials. Reuse
   Runtime's existing view-local history state. In addition to the 0170
   identity, generation, projection, content and continuity checks, invalidate
   on actual Forward/Deferred transitions and changes of effective AO/depth
   mode that affect the opaque image. The existing camera-cut tests and
   current-only seeding still govern. Preserve meaningful retry semantics and
   do not treat jitter phase as a change of admission. A recoverable setup
   refusal keeps the view transaction atomic and tries the matching Forward
   variant with the authored effects preserved. Forward history starts cold
   when it replaces Deferred history. Ordinary submission and device-loss
   handling continue to apply, with history committed only after success.
4. **Keep a one-shot screenshot cold and independent.** For an isolated
   screenshot in this supported effect combination, use the existing
   current-color chain at zero jitter. The cold shader already returns
   current RGB, with depth encoded only for a future sample. Bypass that
   history write in both admitted and matching isolated Forward fallback
   screenshots, with decoded RGB and pre-output RGB equivalence to the
   corresponding seeded frame required. Keep AO and shared output in the
   screenshot, plus the actual path and cold TAA disposition in its receipt.
   A sequential context that accumulates TAA owns its own history. It never
   borrows textures, matrices, phase or validity from the live view.
5. **Charge the two histories.** At 1920×1080 the observed Vulkan allocation
   for one RGBA16F target is 16,809,984 B, so two are approximately 32.06 MiB.
   Charge actual allocations with existing typed factory accounting against
   the allowance in [Spec 0180](../specs/0180-windows-deferred-temporal-antialiasing.md#non-functional).
   Main D32 and the single Blend target are already counted in the Deferred
   baseline. Include live temporal allocations with the Deferred request's
   peak accounting, including any owner still alive during transition, and
   independent capture scratch under the existing rules. Preserve the 144 MiB
   peak. If a capture cannot fit, use its existing isolated Forward fallback
   or capture failure. A cold screenshot allocates no history pair. Account for
   replacement and release through existing settlement. Report actual totals
   according to [ADR 0225](0225-deferred-allocation-budget.md), including what
   is shared with the control and the distinction from process-wide VRAM.

## Consequences

- The three material attachments, main depth producer, existing TAA shader
  and post-processing stages serve the combined path. One additional resolve
  and two HDR history images are sufficient for a continuous admitted view.
- Cold capture saves the history bandwidth and memory. A full-size isolated
  capture can still hit the peak alongside an admitted live view. The route
  receipt must expose the fallback and a smaller capture must demonstrate
  that the independent Deferred path can be admitted.
- Forward and Deferred history are incompatible across a route transition.
  The first transitioned frame loses accumulation and starts from current HDR.

## Alternatives Considered

- Run TAA after Deferred Blend. An opaque depth result cannot reproject
  a transparent foreground.
- Allocate a second transparent-composition image or copy main depth for
  TAA. The existing single continuation and sampled D32 already satisfy
  their respective colour and depth roles.
- Share live history with a screenshot. That couples the screenshot to live
  jitter and previous views, and makes capture failures change live history.
- Increase the joint peak so all matching 1080p screenshots fit. That raises
  concurrent resource pressure for an isolated operation already allowed to
  fall back, while the cold capture can use the existing peak limit.
