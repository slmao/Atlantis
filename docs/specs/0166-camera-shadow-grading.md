# Spec 0166 — Optional Camera Shadow Grading

- **Status:** Approved
- **Author:** Codex
- **Created:** 2026-12-05
- **Related Plan:** [Plan 0166](../plans/0166-camera-shadow-grading.md)
- **Approval:** Maintainer confirmed joint approval and implementation authorization on 2026-12-05 after [PR #497](https://github.com/slmao/Atlantis/pull/497) merged as `3c760d95`.
- **Related ADR:** [ADR 0209](../adr/0209-camera-owned-shadow-grading-in-output-transform.md)

## Summary

Add an opt-in camera control that cools a feathered band of display-linear shadows. The Bistro scooter offline controls show that protecting the deepest shadows lets the street stones move toward the reference while preserving the sampled bright paint, bright paving and dark furniture. Some intermediate shadows still pick up blue. Treat the preview as evidence for a limited control and keep the delivered scene's default appearance.

## Goals and scope

Give the Editor App a small scene-authored camera control. Preserve exposure, brightness, current SDR output behavior when disabled, and consistency between presentation and ordinary camera capture. Keep one fixed cooling direction and one continuous band. General grading, LUT assets, spatial masks, local lighting changes, additional buffers and a Deferred renderer are outside this scope.

## Requirements

- **R1 — Camera authoring.** Add one optional look group to the existing scene camera, exposed in the reflective Editor App inspector. Provide Off/On, strength in [0,1], and the lower and upper display-linear luminance limits. Use the established two-value enum for the reflective switch. Values must be finite, with limits in [0,1] and lower strictly below upper. Default is Off, strength zero and limits 0.030/0.110. Use the existing atomic scene transaction, Apply and Save. Persist non-default values even while Off. Reopening must recover the fields. A supported legacy scene with the group absent resolves to Off.
- **R2 — Camera output.** The selected scene camera owns the look. A viewport pose override follows the existing camera-exposure ownership semantics. For On with positive strength, apply the operation in [ADR 0209](../adr/0209-camera-owned-shadow-grading-in-output-transform.md) after exposure and Reinhard, before the explicit or attachment sRGB transfer. Unmodified pixels outside the band and Alpha retain their values. Off and zero strength use the existing path, including ordinary viewport, camera Screenshot and headless rendering. UI and diagnostics that intentionally output buffers bypass the look.
- **R3 — Rendering and compatibility.** Use the existing Vulkan output RenderGraph pass and HDR input. No added per-frame render pass, image, descriptor update or readback for the effect. Off must preserve the pre-feature RG passes, binding shape, default output and images bit for bit at a fixed extent and configuration. Keep the same arithmetic and look semantics on the existing Vulkan output format routes. Focus this review's runtime validation on Windows PC.
- **R4 — Controlled image acceptance.** On the same Bistro scooter inputs, compare both established road regions, the menu face and lower edge, the awning region, and the bright paint and stone controls. In each road region require at least 30% lower representative D65 ΔE76 to Unity against Off. The three dark protection regions may increase by at most 2.00 ΔE76. Preserve RGB for all A pixels with display-linear Y ≥ 0.125 in the two 7 × 7 bright controls and preserve the RGB8 channel medians of both patches. Allow at most 0.0005 absolute change to decoded mean Y in each measured region. Review full frames and local color tails with a maintainer, especially the middle shadows of wood, vegetation and the scooter. Test delivery with an unmodified camera and the feature on a scene copy.

## Proposed design

Store the parameters on the scene camera like its other look data. Author through the shared scene schema. Select a graded output variant only for an active On look with nonzero strength. The opt-in action writes the existing SDR target from the existing HDR input. Exact sample bounds and operational checks are in [Plan 0166](../plans/0166-camera-shadow-grading.md).

## Architectural impact

The proposal adds a scene camera schema and per-view Renderer input, and extends the output-variant policy. [ADR 0209](../adr/0209-camera-owned-shadow-grading-in-output-transform.md) records ownership, pass position and the relationship to ADR 0068. Existing module boundaries and the Vulkan backend interface remain in place.

## Alternatives and limits

The original single-sided shadow ramp made the menu base and awning too blue. The two-sided band preserves the deepest shadows. Lighting changes remain appropriate for the road's brightness and shadow coverage. A standalone color pass would increase frame work and require a distinct image lifecycle.

## Verification

Use the mapped checks in [Plan 0166](../plans/0166-camera-shadow-grading.md). Keep the [offline frames](../images/0166/shadow-grade-frames.jpg) and [crop comparison](../images/0166/shadow-grade-crops.jpg) available for review. The offline result measures color on one locked camera, and makes no timing or runtime-persistence claim.
