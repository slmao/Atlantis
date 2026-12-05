# ADR 0209 — Camera-Owned Shadow Grading in the Existing Output Transform

- **Status:** Accepted
- **Date:** 2026-12-05
- **Deciders:** Atlantis maintainers
- **Acceptance:** Maintainer confirmed acceptance on 2026-12-05 after [PR #497](https://github.com/slmao/Atlantis/pull/497) merged.
- **Related Spec:** [Spec 0166](../specs/0166-camera-shadow-grading.md)

## Context

A held-exposure test using the locked Bistro scooter HDR frame separates output color from HDR lighting. A luminance band with a deep-shadow toe reduces the road's color error and protects median furniture and menu color, though mid-dark material pixels can shift. The look is authored per camera. It must use the same result for viewport and ordinary capture without changing legacy output.

[ADR 0068](0068-hdr-color-pipeline-output-transfer-architecture-and-tone-mapping-contract.md) establishes Reinhard, the SDR target classes and their output variants. [ADR 0075](0075-manual-camera-exposure-data-and-output-transform-contract.md) establishes camera exposure. The proposed additional graded variants extend ADR 0068 D-6 and D-10 for the opt-in path, preserving the existing Reinhard and transfer functions and both original variants.

## Decision

The scene camera owns the persisted group. Runtime passes the selected camera's look as per-view values alongside exposure through the existing Renderer call. Renderer retains ownership of output recording. The effect neither changes scene lighting nor needs a G-buffer or new RenderGraph pass. Editor data flows through the existing authoring schema and transaction interface.

Use the renderer's current output pass. For Off or zero strength, select the original target-specific shader and binding path. For On with positive strength, select the graded variant for the same target class. Compute the same exposure and Reinhard operators, then apply the following in display-linear RGB. For Y at or outside the band edges, use the original RGB. Otherwise, normalized band position t = (Y − lower)/(upper − lower). Use smoothstep(0, 0.25, t) × (1 − smoothstep(0.5, 1, t)) × strength. Multiply original RGB by (0.38, 1.15, 1.75), then scale that target RGB to the original weighted Y using weights (0.2126, 0.7152, 0.0722). Interpolate from original RGB to the target with that band weight. Black bypasses normalization. Apply the existing target-specific output transfer and write unchanged Alpha.

## Consequences

The original output paths stay available exactly as before. Enabled rendering adds arithmetic and one small group of constants to the output pass and an additional variant for each supported SDR target class. A luminosity band acts globally, so similarly lit surfaces can share the tint. A single camera with Off selected has no per-pixel grading work. Enabled cost and frame-path applicability are measured after approval.

## Alternatives considered

A one-sided shadow ramp cooled too much of the menu and awning. A separate pass and a 3D LUT introduce additional GPU resources and lifetime contracts. Grading before exposure or Reinhard would move tone-curve transitions and mix the validated output effect with lighting. Keeping an exact disabled variant makes default behavior easier to verify than running the grading arithmetic at zero strength.
