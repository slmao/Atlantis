# ADR 0205: Expose Windowed Presentation Acceptance

- **Status:** Accepted
- **Date:** 2026-12-01
- **Deciders:** Atlantis maintainer
- **Acceptance:** Maintainer accepted `8090cfcd` on 2026-12-01 in [PR #489](https://github.com/slmao/Atlantis/pull/489#issuecomment-7313285490).
- **Related Spec:** [Spec 0163](../specs/0163-playtest-present-outcome.md)

## Context

[ADR-0019](0019-presentation-acquire-present-and-rendertarget-frame-borrow-contract.md)
classifies an out-of-date or suboptimal present as routine and defers
recreation to the next acquire. Its empty success hides whether presentation
was accepted. The 0162 hosted play view needs that distinction to implement
[ADR-0204](0204-hosted-playtest-view-ownership.md) D1.

## Decision

**D1 — Return a two-outcome success payload.** Use
`Result<PresentOutcome, PresentationError>` for `Presentation::present`,
with backend-neutral `Accepted` and `OutOfDate`. Preserve the following
mapping and next-acquire behavior.

| Vulkan present result | RHI result | Swapchain action |
| --- | --- | --- |
| `VK_SUCCESS` | `Ok(Accepted)` | No new recreation request |
| `VK_SUBOPTIMAL_KHR` | `Ok(Accepted)` | Request recreation on next acquire |
| `VK_ERROR_OUT_OF_DATE_KHR` | `Ok(OutOfDate)` | Request recreation on next acquire |
| Other errors | Existing `Err(PresentationError)` | Existing error handling |

Vulkan treats a suboptimal result as successful presentation with a need
to recreate the swapchain. Here, acceptance means the presentation API
accepted the frame. Physical display and its timing are outside this
contract. See the [Vulkan swapchain reference](https://docs.vulkan.org/refpages/latest/refpages/source/VK_KHR_swapchain.html)
and [present reference](https://docs.vulkan.org/refpages/latest/refpages/source/vkQueuePresentKHR.html).

**D2 — Preserve presentation ownership.** This refines only the return
payload of ADR-0019. Keep consumption of the target and submission signal
on all outcomes. Preserve deferred recreation, zero-extent handling,
acquire, graphics submit and fatal errors. Vulkan enums stay in the
backend. No second API, additional wait or Renderer dependency.

**D3 — Settle against the rendered transition.** The Runtime pairs
`Accepted` with the frame's recorded transition only if it still matches
the current pending connection, intent, mode and projection. Store the
first such marker for that transition. Recreating the swapchain alone
provides no marker. Returning `OutOfDate` leaves the current transition
pending and follows the existing next-acquire recreation path.
Skip and invalidation follow Spec 0163 R2. The existing 0162 status carries
the marker without a new wire value for the backend outcome.

## Consequences

- Runtime gains enough evidence to settle Play and Stop after recoverable
  swapchain aging. Other callers can retain their current error checks.
- The RHI signature changes for implementations and source callers that
  name the previous success type. Existing backend-neutral callers must
  be rebuilt. Existing captures, frame controls and client protocol keep
  their contracts.
- A pending transition can span multiple frames while the drawable is
  unavailable. Existing input inhibition and invalidation stay in force.

## Alternatives Considered

- **Keep empty success and infer presentation from extent or frame count.**
  Neither establishes that the matching image was accepted.
- **Return a fatal error on out-of-date.** Conflicts with routine recreation
  and turns resize into a Runtime failure.
- **Add a presentation timing extension or wait.** Acceptance is sufficient
  for the 0162 marker and requires no additional synchronization.
