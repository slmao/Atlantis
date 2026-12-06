# Spec 0170 — Optional camera temporal antialiasing

- **Status:** Draft
- **Author:** Codex
- **Created:** 2026-12-06
- **Related Plan:** [Plan 0170](../plans/0170-camera-temporal-antialiasing.md)
- **Approval:** Pending joint human review
- **Related ADR:** [ADR 0213](../adr/0213-camera-depth-reprojected-temporal-history.md)

## Summary

Add a camera-owned, default-Off temporal antialiasing option to the existing
forward renderer. The first version uses camera motion and main-view depth to
stabilize opaque edges and fine details in a rigid scene. The active render
context owns the history. The editor saves the preference with the scene camera.

## Motivation / Problem Statement

Thin wheel features, terrace rails, and the awning edge move by fractions of a
pixel during a camera move. The combined AO main at `ffbf19cc` has depth and
linear HDR for the current frame. It exposes no motion target or retained view
history. In the locked Unity reference, HDRP lowers tracked motion-time luma
variation by 14%, 33%, and 26% in those three samples. The same test shows
initial settling residue and weaker stationary edge gradients. The proposed
feature must measure both effects. See [Bistro evidence](../images/0170/README.md).

## Goals

- Stabilize static opaque and alpha-tested scene geometry during stationary
  viewing and slow rigid camera translation or rotation at native resolution.
- Reset history on a cut, scene change, invalid input, or incompatible frame.
- Preserve the current output, allocation and record path when TAA is Off.

## Non-Goals

Per-object or skinned motion vectors, animated shading, motion blur, temporal
upscaling, dynamic resolution, history in reflection views, sky accumulation,
and temporal accumulation of blended materials are outside the first version.
Android performance and visual acceptance are outside this PC verification scope.

## Requirements

### Functional

- **R1 — Camera authoring.** Use the existing reflected Off/On enum convention.
  Expose TAA in the Editor camera Inspector. Apply, save and reopen through
  the existing authoring connection. Default and absent fields resolve to Off.
  Omit the default in scene source and preserve previously readable scenes.
  Viewport pose overrides take their TAA setting from the active scene camera.
- **R2 — Motion and composition.** Accumulate rigid main-view opaque and
  alpha-tested geometry using the current jittered depth and previous camera
  matrices. Use current color on a history rejection. Draw blended surfaces,
  including the supported planar receiver, after resolving the opaque image,
  and keep editor overlays outside history. Sky receives current-frame color.
  AO continues to calculate indirect visibility with a matched jittered
  projection. See ADR 0213 for resource boundaries and pass order.
- **R3 — Reset and fallback.** Invalidate on initial use, Off/On, scene
  replacement or Apply, camera identity or viewport source switch, lens or
  extent change, cut, known moving scene content, and failed acquisition or
  submission that breaks frame continuity. A one-frame jump over 1 world
  metre or 20 degrees qualifies as an implicit cut. Camera jitter alone does
  not invalidate. Render an unjittered current-only seed with no stale history.
  Unsupported sampled depth or resource failure renders the legacy view, keeps
  the authored value and retires any incomplete allocation. A capture context
  owns separate history. An independent single-frame capture or headless
  render is a deterministic cold sample, while sequential rendering can
  accumulate its own history.
- **R4 — Image acceptance.** Run 02 and 03 at 1920×1080 using the same
  fixed-resolution and fixed-camera trajectories, and keep lighting, exposure,
  materials and AO identical within each Off/On pair. Initial comparison uses AO
  Off. Re-run with AO On to verify coexistence and current legacy fallback.
  Use the wheel hub fine detail, railing and awning edge documented in the
  evidence. With identical motion registration, require a reduction of at
  least 10% in mean adjacent-frame motion-time luma residual at the wheel and
  15% at the railing and awning. At rest, TAA may add at most one 8-bit luma
  level to mean adjacent-frame residual compared with Off. The last eight held
  frames must retain at least 85% of Off edge-gradient RMS in each box. At the
  eighth held frame, at most 5% of pixels per tracked region may differ by
  more than four luma levels from the settled median. Review short sequences
  for persistent trails, silhouette loss and window artifacts. The first
  post-cut frame must match an independently initialized first frame under
  the same deterministic Atlantis inputs.
- **R5 — Off and persistence regression.** Require byte-identical decoded
  pixels against merged AO main for absent and explicit Off, and for saved
  Off after On across reopen. Repeat the two locked fixtures with AO Off and
  On and the two previously delivered daytime views. A default-Off frame
  allocates no TAA image and records no jitter, history processing or pass.

### Non-functional

- **R6 — PC performance.** Proposed enabling budget at 1920×1080 on the
  RX 7900 XT reference PC, Release Vulkan. Each locked view has a median
  paired GPU frame p95 increment of at most **1.25 ms**. Report the resolve
  and optional blend-composite timings separately from the frame delta.
  Run the applicable formal Windows Off gate under the existing baseline and
  policy. [Plan 0170](../plans/0170-camera-temporal-antialiasing.md) describes
  the proposed sampling protocol for approval.
- **R7 — Allocation and validation.** Additional device-local allocation is
  at most **64 MiB** at 1920×1080 for one active context and **128 MiB** peak
  when a matching independent context coexists, including retirement. Measure
  actual Vulkan allocation and peak during normal use, resize and capture.
  Require Vulkan validation clean for Off, On, odd extent, resize, switching,
  fallback and independent capture. Render work remains inside RenderGraph.

## Proposed Design

Use an eight-phase Halton subpixel sequence and a native-resolution HDR resolve
before bloom and display transform. Reconstruct a world sample from current
D32 using the actual jittered inverse view-projection. Project it to the
previous unjittered history grid. Reject by viewport, finite depth,
disocclusion and local color range. Clamp bilinear history to a 3×3 YCoCg
neighborhood and reduce history weight with motion and luma disagreement.
Store prior log view depth alongside HDR color in history alpha. Render the
existing blend list on top of resolved color with the current depth. The
[ADR](../adr/0213-camera-depth-reprojected-temporal-history.md) defines ownership,
phase and attachment rules rather than introducing a new motion pass.

## Architectural Impact

ADR 0213 records view-local history, the sampled main depth and read-only
loaded depth attachment supported by RHI/RenderGraph, and the opt-in split
between opaque and blended composition. This extends an existing forward
pipeline. No scheduling dependency, renderer-to-platform dependency, or
external package is added.

## Alternatives Considered

A dedicated per-object motion target adds a writing stage and motion lifetime
rules beyond the rigid-scene acceptance. Repeating a depth-only geometry pass
would duplicate work already produced by main; prior Bistro AO measured that
cost directly. Resolving after all blend draws would accumulate a foreground
color that has no matching depth. MSAA or edge-only post-AA helps individual
frames and does not resolve the requested temporal instability.

## Testing & Verification Plan

Use matched exposures and camera matrices, continuous image sequences,
comparison after the camera cut, relevant tests for reprojection, history
ownership, authoring and graph barriers, and logged Vulkan and performance
verification. [Plan 0170](../plans/0170-camera-temporal-antialiasing.md) maps
these checks to R1–R7.

## Risks & Open Questions

- Large parallax near newly exposed surfaces may need a stricter depth and
  neighborhood clamp. Settling and sharpness are explicit review samples.
- A compositing copy can dominate the added bandwidth when blends are present.
  Test terrace and scooter separately before considering another design.
- Single-frame captures start cold by design. A time-stabilized still export
  or a wider moving-geometry scope is a separate feature decision.

## Out of Scope / Future Work

Per-object velocity, temporal upscaling and time-stabilized still capture.
