# Spec 0172 — Optional camera 3D look LUT

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-06
- **Approval:** Maintainer approval and design merge, 2026-12-06 ([PR #509](https://github.com/slmao/Atlantis/pull/509))
- **Related Plan:** [Plan 0172](../plans/0172-camera-3d-look-lut.md)
- **Related ADR:** [ADR 0215](../adr/0215-display-linear-look-lut-in-output-transform.md)

## Summary

Give a camera an optional SDR look table that can adjust the hue and saturation
of particular colors after the existing tone mapping. Preserve the current
output for scenes with no table and provide the same look in the Editor and
independent captures.

## Motivation / Problem Statement

The accepted shadow grade applies a luminance band. It cannot target the blue
paint and the red wall independently while preserving similarly lit neutrals.
In 02 and 04, Unity binds the same LogC-to-display-linear table with ACES baked
in. Holding its ACES mapping fixed reveals an authored chromatic change in the
paint, road, wall, wood and plates. Atlantis does not need the Unity tone curve
to obtain part of this benefit. Its 33³ offline table, evaluated on the recorded
HDR after the existing Reinhard transform, changed sampled paint ΔE76 from
4.21 to 1.94 and the wall from 6.62 to 3.45. The sunlit stone and foreground
plate samples retained their output values. Shadow coverage and differences
already visible in HDR remain separate scene issues. See the [locked study](../images/0172/README.md).

## Goals

- Give shots separate looks over the entire view using a color lookup.
- Preserve the delivered SDR pipeline and make the enabled cost measurable.

## Non-Goals

HDR display output, ACES integration, scene-linear or LogC LUTs, spatial masks,
automatic look fitting, general-purpose color-management or LUT authoring inside
the Editor, support for LUT sizes other than 33³, and lighting or material fixes.

## Requirements

### Functional

- **R1 — Input and persistence.** Accept one fixed-size 33³ `.cube` table in the
  existing asset cooker. Require finite RGB triples in `[0,1]`, red changing
  fastest, unit domain, and exactly 35,937 samples. Accept comments and an
  optional title and unit-domain declarations. Reject mixed 1D/3D tables, other
  domains and dimensions, extra/truncated rows and invalid ranges. The file
  contract is display-linear Rec.709/D65 in both directions. The author selects
  a cooked compatible texture asset and strength in `[0,1]` in the camera
  Inspector. Apply, save/reopen and scene validation use the shared authoring
  path. Default strength is zero and the asset is absent. A viewport pose
  override uses the active scene camera's settings.
- **R2 — Output and fallback.** Apply the same sequence in every SDR path.
  Scene-linear HDR → camera exposure → existing Reinhard → optional shadow
  grade → optional LUT → existing sRGB transfer. The LUT blends its result
  with its input using strength. Preserve alpha. Absent asset or zero strength
  selects the existing appropriate output variant, with the same shadow-grade
  behavior. Old sources and artifacts default to the absent state. Default
  Off and restored Off reproduce decoded RGB pixel for pixel and do not add a
  lookup, extra fullscreen draw, resource binding or LUT upload. Report invalid
  authoring inputs atomically. If an existing valid reference cannot be realized
  on the device, retain the saved settings and use the existing output for the
  full frame with a diagnostic. Independent captures share immutable LUT data.
- **R3 — Visible outcome.** At the registered 1920×1080 Bistro cameras, replay
  the study's tables with 0.65 baked into their looks and camera strength 1.
  Match the recorded exposure, HDR and shadow grade. Relative to the better applicable built-in
  state, lower CIELAB a*/b* error by at least 2 in the blue paint and red wall
  samples. Compare the shadow road and bar wood separately. Hold each recorded
  Atlantis ROI's mean display-linear Y within 1% of its corresponding pre-LUT
  input for this particular authored look. Sunlit paving and white plate
  controls allow ≤1 sRGB8 code value at p95. Menu chromatic-error increase ≤2.
  Verify identity, trilinear interpolation including slice boundaries, output
  target transfer, clipping endpoints, smooth ramps and no visible banding.
  Include dark blue flank and neutral surfaces in human review.

### Non-functional

- **R4 — Cost.** On Windows RX 7900 XT at 1920×1080, paired median whole-frame
  GPU p95 increment ≤0.25 ms per locked view. Report output-pass GPU timing
  separately without adding it to the frame delta. Budget ≤1 MiB additional
  actual device-local memory for one enabled active view, ≤2 MiB peak across
  one camera-LUT switch with an independent capture in flight. Report resource
  allocations and retirement separately from image payload and staging. The
  repository's default-Off formal Windows performance gate still applies when
  selected. Keep its baseline and policy. PC is the acceptance platform.

## Proposed Design

Use the current Renderer output pass and existing sampled-texture upload path.
The ordinary texture asset gains one linear half-float layout. The cooker
packs the cube as blue slices along a 2D row, so two bilinear reads and a blue
blend recover trilinear interpolation with the current 2D RHI texture type.
Only enabled SDR output variants select this binding. Runtime resolves the
camera's cooked asset and passes a borrowed binding to Renderer.

## Architectural Impact

[ADR 0215](../adr/0215-display-linear-look-lut-in-output-transform.md) records
the interchange and cooked-texture decision, camera reference and lifetime,
and output/pipeline compatibility. The shared authoring surface grows by two
camera fields. The Engine module boundaries and GPU ownership remain in the
existing Asset System, Runtime, RenderGraph and Renderer paths.

## Alternatives Considered

See [ADR 0215](../adr/0215-display-linear-look-lut-in-output-transform.md) for
the rejected LogC/ACES substitution, native 3D images and 8-bit strip options.
The measured shadow-grade-only baseline preserves useful road tint but lacks
the independently measured paint and wall changes.

## Testing & Verification Plan

Use [Plan 0172](../plans/0172-camera-3d-look-lut.md) and the [evidence and
reproduction receipts](../images/0172/README.md).

## Risks & Open Questions

Other colors close in RGB also follow the look. A globally authored LUT cannot
distinguish two surfaces with identical input RGB. The authored road and plate
examples demonstrate visible mismatches that should remain scene work. Agree
on the proposed GPU and allocation budget and the strict `.cube` contract in
joint review before implementation.
