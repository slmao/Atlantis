# Spec 0173 — Optional camera depth of field

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-07
- **Related Plan:** [Plan 0173](../plans/0173-camera-depth-of-field.md)
- **Approval:** slmao, 2026-12-08, [PR #511](https://github.com/slmao/Atlantis/pull/511)
- **Related ADR:** [ADR-0216](../adr/0216-camera-far-depth-of-field-render-graph.md), Accepted

## Summary

Add an optional per-camera far depth of field for opaque geometry. Soften the
background of the locked Bistro scooter close-up and keep the focused scooter
sharp. Use the existing camera depth and HDR beauty without introducing a
separate geometry or material buffer.

## Motivation / Problem Statement

The original Unity Game Camera capture is 691 × 343 with a 19.2647° vertical
FOV. The E36441 → E36621 comparison on identical pre-exposed HDR reduces
normalized edges by 23.3% at the far door and 19.5% at the wall, with less than
1% mean luminance movement in both. An Atlantis offline test from its locked
same-shot Vulkan HDR/depth softens the same boxes by 19.0% and 22.7% with the
49-pixel paint highlight unchanged. The later 1920 × 1080 camera 02 has a 26°
vertical FOV and is one of five Off regression fixtures. [Evidence and settings](../images/0173/README.md)

## Goals

- Give authors a controllable far focus transition on the active scene camera.
- Preserve in-focus highlights and prevent focused foreground color from
  appearing on distant surfaces at a depth discontinuity.
- Keep the legacy path and output when the feature is Off.

## Non-Goals

- Near defocus, physical sensor/f-number matching, autofocus, aperture-shaped
  bokeh or blur of separately blended surfaces.
- New geometry passes, material channels, API backends or temporal history.

## Requirements

**R1 — Authoring and persistence.** Expose `Depth of Field` (Off/On, default
Off), `Focus Distance` in camera-axis metres [0.10, 1000] (default 6.0),
`Far Transition` in inverse metres [0.001, 2.0] (default 0.15), and
`Far Blur Radius` in pixels at a 343px reference viewport height [0, 2.0]
(default 1.32). In the Inspector show the latter two as labelled controls
with units and explain that larger transition values soften the onset over a
broader range. The focus distance marks the start of background defocus.
Reject non-finite, malformed and out-of-range settings atomically. Editor
Apply publishes the active camera settings and Save and reopen retain them,
including non-default lens values authored while Off. Unspecified fields
default in old source and artifacts. The shared schema group carries an
Off/On enum and three finite Float32 values. The source adds the optional
group `depth_of_field=<off|on> <focus_m> <transition_inv_m> <radius_343>`
using the existing positional camera-extension and round-trip conventions.
The cooked camera extension uses one mode byte followed by three
little-endian Float32 values under a new version. Compatibility bits retain
the presence of prior optional payloads. Omit the all-default group from saved
source and cooked payloads and preserve existing camera groups. Camera
switching and pose overrides follow the established active scene-camera
setting rules for beauty, Editor, standalone screenshots and headless output.

**R2 — Composition and fallback.** Consume scene-linear opaque HDR after
optional GI and TAA resolves, then apply DoF before ordinary Blend surfaces,
Bloom and the output transform. Leave sky/invalid depth, on-focus and nearer
center pixels unchanged. Samples outside the viewport or without valid
opaque depth contribute no color. Changing focus moves the far transition
without changing the camera projection. DoF does not enter TAA history.
A zero radius, Off or unavailable resources use the existing frame path
and expose at most one bounded diagnostic per failure/extent lifecycle.
Failure of DoF alone leaves other requested features active.
[Pass and ownership decision](../adr/0216-camera-far-depth-of-field-render-graph.md)

**R3 — Visual acceptance.** On the original close-up, same framing, lighting,
exposure, temporal settings and look in each pair, target a 15–30% drop in
normalized linear-HDR Sobel magnitude in **both** recorded far boxes. Mean
linear Y moves by at most 1% in each. In the focused 7 × 7 paint highlight
box, HDR RGB is pixel-identical for the TAA-Off deterministic pair and mean
Y is unchanged. Review the full paint box and handlebar-to-wall crop. For
the deterministic pair, valid focus-side pixels in that crop preserve HDR
RGB, and nearer taps with at least 18% relative view-depth separation have
zero contribution on the background side. Check a rim at a depth jump, a
thin foreground object, the frame border, sky, and stationary and slowly
moving TAA-On output for silhouettes that shimmer or leak. Record residual
discrete sampling or unblurred Blend/sky features and obtain a human image
review. Use the study boxes and a synthetic edge check for unambiguous
occluder and background pixels. [Measurement protocol and crops](../images/0173/README.md)

**R4 — Off regression.** Compare decoded RGB pixel-for-pixel on the locked
691 × 343 close-up, the five 1080p no-DoF camera fixtures, and the already
delivered day corner and terrace. Use each Atlantis fixture's own baseline
with identical active effects and camera, and lock temporal phase for any
TAA-enabled comparisons. Verify default omission, explicit Off, On → Off
after Apply and reopen, zero radius and controlled resource fallback. Off
adds no DoF commands, bindings, declarations, pipeline creation or image
allocations, and never requests sampleable depth solely for DoF.

**R5 — PC budget.** At 1920 × 1080 on the Windows RX 7900 XT reference
machine, use the worst supported locked fixture with visible Blend draws
and compare with all other features fixed. Budget +1.25 ms paired p95
whole-frame GPU time, including any transparent continuation. Report the
DoF pass and any continuation separately. Budget up to 36 MiB extra
device-local image memory steady and 72 MiB peak with one independent
same-size capture. Measure allocation bytes and lifetimes with the
sampleable-depth change included, report host staging separately. Report
actual allocations both with and without TAA reuse. These are acceptance
limits. The design study has no GPU timing or measured allocation result.
PC Vulkan validation and the applicable unmodified formal Windows
performance gate are required. Platform types and platform-specific
paths stay out of Renderer and the shader. This task's runtime verification
scope is PC.

## Proposed Design

Use one spatial fullscreen gather on sampled main D32 and pre-Bloom HDR
with a fixed small disk and attenuated foreground taps. Return the input
for focus and sky pixels. Use a separate graph-owned output and, where
needed, the established depth-tested late Blend route. Reuse the active
camera and sampleable scene-depth contracts. [ADR-0216](../adr/0216-camera-far-depth-of-field-render-graph.md)

## Architectural Impact

Extends the persisted camera schema, reflected Camera values and
Renderer's graph input with one camera-owned spatial effect. ADR-0216
defines its scene-depth and post-color ownership, transparent ordering and
isolation of capture and history. Existing module dependencies are reused.

## Alternatives Considered

See [ADR-0216](../adr/0216-camera-far-depth-of-field-render-graph.md) for the
ungated filter, after-Blend placement and multilayer lens options.

## Testing & Verification Plan

[Plan 0173](../plans/0173-camera-depth-of-field.md) maps R1–R5 to source and
artifact compatibility, real Editor persistence, scene and synthetic image
checks, Vulkan and PC performance.

## Risks & Open Questions

The prototype preserves pixels changed by Blend as a proxy. The GPU
implementation must draw those surfaces in the established late route.
Thin opaque features and sharp transparent surfaces can remain visible
against a softened background. The fixed disk can show its sampling
pattern at the upper radius, particularly with detailed geometry or over
several jitter phases. The locked Unity reference additionally uses
near-field DoF and a second TAA pass, so its foreground and baseline
material/lighting differences remain separate from the proposed effect.

## Out of Scope / Future Work

True near blur and multilayer transparency need distinct evidence and review.
