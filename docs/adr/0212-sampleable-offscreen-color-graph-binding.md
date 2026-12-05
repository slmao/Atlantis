# ADR 0212 — Admit reads of sampleable offscreen color in RenderGraph

- **Status:** Proposed
- **Date:** 2026-12-05
- **Deciders:** Atlantis maintainers
- **Acceptance:** Pending
- **Related Spec:** [Spec 0169](../specs/0169-sampleable-color-render-graph-targets.md)

## Context

Guard 2 treated all RenderTargets as write-only in a single RenderGraph
execution. Sampleable offscreen color was later added for the Editor viewport
in [ADR-0108](0108-editor-host-and-viewport-composition.md). The Vulkan backend
already supports its usage and transitions. The first enabled AO frame
exposed the difference between that existing capability and graph admission.

## Decision

Give RenderTarget an `isSampleable()` query that defaults to false. Offscreen
borrows forward the factory's existing sampled flag. During execution, admit
an explicit ShaderRead of that binding in a subsequent pass with a declared
color attachment producer. Reject other reads, attachment feedback,
and reads of write-only/swapchain targets. Use the existing graph dependency
and transition code. This revises the assumption in
[ADR-0211](0211-camera-owned-forward-screen-space-ao.md) that the current
executor admits the two AO visibility reads as specified.

## Consequences

The AO graph keeps its 1080p storage and expresses all three dependencies in
one existing graph execution. The backend-independent query and a narrow guard
are additional contracts. Passes without a declared color read keep their
existing route.

## Alternatives Considered

- Separate graph executions using ShaderRead final state would render the same
  storage, at the cost of hand-carrying read dependencies across graphs and
  changing the approved AO scheduling.
- The existing sampled HDR color target admits both reads, but its two images
  increase the three-image payload to about 27.69 MiB at 1080p, above the
  22 MiB single-context allocation budget before padding.
- A new resource type or new format adds a broader RHI contract to support
  a usage the existing offscreen factory already exposes.
