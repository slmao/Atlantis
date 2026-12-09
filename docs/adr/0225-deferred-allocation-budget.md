# ADR 0225 — Deferred view allocation budget

- **Status:** Accepted
- **Date:** 2026-12-09
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer joint review in [PR #520](https://github.com/slmao/Atlantis/pull/520).
- **Related Spec:** [Spec 0178](../specs/0178-windows-deferred-frame-integration.md)
- **Related decisions:** [ADR 0219](0219-deferred-render-path-admission.md), [ADR 0223](0223-windows-deferred-view-admission.md), [ADR 0224](0224-deferred-frame-continuation.md)

## Context

At 1920×1080, 2A captured three Vulkan allocations of 16,809,984 bytes each, totaling 48.09 MiB. Ordinary and sampleable D32 each used 9,240,592 bytes on the reference GPU. An equal fourth HDR attachment would bring one mixed view to 64.125 MiB before any other delta. Two such image sets alone would reach 128.25 MiB. The budget also has to account for replacement depth and capture scratch that the existing screenshot would share with the live view. Width × height estimates alone cannot enforce a limit on the actual allocations.

## Decision

1. **Budget preparation at the typed factory.** Add optional backend-neutral allocation accounting to the typed factories used for the new path's incremental HDR, depth, shadow and buffer allocations. A budgeted call receives a ceiling in bytes and returns the actual committed allocation size on success. The Vulkan implementation compares the exact memory requirement it would pass to its existing allocator against the ceiling before allocation. A refused call returns the appropriate typed budget error and owns no allocation. On allocation or later factory failure, destroy any local resources and charge zero. Calls without accounting follow their existing creation behavior. Only the backend sees Vulkan memory types, padding or requirement structures. The existing allocator, unrelated factory types and RenderGraph state model are unchanged.
2. **Charge live ownership and additional scratch.** The 72 MiB steady ledger charges every Deferred-only record, the Blend target when used, any positive sampleable-D32 delta against ordinary D32 at the same extent, and other app-managed allocations required only by Deferred. The ordinary depth and sampled replacement use exclusive steady ownership. During partial preparation, resize or retirement, charge both copies until the displaced allocation actually retires, using the 144 MiB peak ledger. Runtime stores each counted byte receipt with its owner and releases the charge on destruction after settlement.
3. **Compare a capture with the equivalent current Forward operation.** The peak ledger includes the live delta plus any additional independent capture targets or buffers. Costs common to the matching existing Forward capture are shared baselines in the comparison. Count any formerly shared HDR, depth, Bloom, directional shadow or uniform resources if the new isolation gives the capture its own allocation. Include new staging or readback storage if introduced beyond the existing capture. Apply the peak limit to whichever isolated route is selected, including an isolated Forward fallback taken from a Deferred-requested session. An over-budget capture may fall back to Forward with its own receipt, or return the existing capture failure if it cannot allocate even the Forward scratch. Keep the live view admitted throughout. Hold at most one capture or one retiring view beside the live/prepared set and release incomplete candidates before retry.
4. **Report where bytes are measured.** Count app-managed backend memory allocation requests, including actual padding, irrespective of the underlying heap choice. Separately state resident/peak image and buffer totals, old/new D32, which resources are common to the control, and descriptor, pipeline and sampler counts. Driver-owned per-object bytes have no allocation receipt here. Report them as unmeasured, retain the existing descriptor bounds, and avoid presenting this ledger as process-wide VRAM. Verify the ledger against matched Vulkan allocations and exercise limits with a fixture cap or a deliberately insufficient request, rather than device-wide memory exhaustion.

## Consequences

A higher-alignment device may fall back at a smaller extent. Capture eligibility depends on actual peak allocation including scratch, even when a live 1080p view fits. The optional factory interface gives a finite preflight with evidence, and ordinary Forward callers need no budget owner.

## Alternatives considered

- Budget on unpadded pixel counts. This cannot account for alignment or duplicate capture/replacement owners.
- Measure driver-wide residency after scene render. It mixes unrelated consumers and finds over-budget usage after allocation.
- Add a global memory manager or transient allocator. The existing typed allocation calls are sufficient for this bounded admission problem.
